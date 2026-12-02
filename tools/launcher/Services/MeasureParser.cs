using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

/// <summary>
/// Reads back what <c>scripts\measure-parse.ps1</c> wrote for one run. The
/// parser owns the arithmetic; the launcher only reads the numbers it printed,
/// so the launcher can never disagree with the documented tool.
/// </summary>
public static class MeasureParser
{
    /// <summary>The table row the script prints per frame-time source.</summary>
    private static readonly Regex FrameRow = new(
        @"^\|\s*(?<source>[^|]+?)\s*\|\s*(?<frames>\d+)\s*\|\s*(?<fps>[\d.]+)\s*\|\s*(?<mean>[\d.]+)\s*\|" +
        @"\s*(?<p50>[\d.]+)\s*\|\s*(?<p95>[\d.]+)\s*\|\s*(?<p99>[\d.]+)\s*\|\s*(?<low1>[\d.]+)\s*\|" +
        @"\s*(?<max>[\d.]+)\s*\|\s*(?<over50>\d+)\s*\|\s*(?<over100>\d+)\s*\|",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The memory line's VRAM and budget fields. This is the runtime's own
    /// heartbeat (host.rs), so it is the same number the overlay shows.
    /// </summary>
    private static readonly Regex VramFields = new(
        @"vram_mb=(?<used>\d+)\s+vram_budget_mb=(?<budget>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The commit figure the runtime reports it has left.</summary>
    private static readonly Regex CommitFields = new(
        @"(?<left>[\d.]+) MB left to commit",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The metric rows the script prints under the frame-times table.</summary>
    private static readonly Regex MetricRow = new(
        @"^\|\s*(?<metric>[A-Za-z0-9_/ ]+?)\s*\|\s*(?<mean>[\d.]+)\s*\|\s*(?<p95>[\d.]+)\s*\|\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads <c>&lt;Out&gt;.md</c>. The runtime's own <c>dt_ms</c> row is
    /// preferred over a PresentMon row, because it is the figure the title's
    /// own pacing produced; PresentMon is the fallback.
    /// </summary>
    public static RunMetrics? Parse(string markdownPath)
    {
        if (!File.Exists(markdownPath)) return null;
        try
        {
            return ParseText(File.ReadAllText(markdownPath));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The same read over the text, so a test can drive it without a file.</summary>
    public static RunMetrics? ParseText(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;

        string? bestSource = null;
        (int Frames, double Fps, double Mean, double P95, double P99, double Low1, int Over50)? best = null;

        foreach (var line in markdown.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r').Trim();
            if (trimmed.Length == 0) continue;

            var frame = FrameRow.Match(trimmed);
            if (frame.Success)
            {
                var source = frame.Groups["source"].Value.Trim();
                var row = (
                    Frames: int.Parse(frame.Groups["frames"].Value, CultureInfo.InvariantCulture),
                    Fps: Num(frame.Groups["fps"].Value),
                    Mean: Num(frame.Groups["mean"].Value),
                    P95: Num(frame.Groups["p95"].Value),
                    P99: Num(frame.Groups["p99"].Value),
                    Low1: Num(frame.Groups["low1"].Value),
                    Over50: int.Parse(frame.Groups["over50"].Value, CultureInfo.InvariantCulture));

                // The runtime's own frame times win; PresentMon is the fallback.
                bool preferThis = best == null || (source.Contains("dt_ms", StringComparison.OrdinalIgnoreCase)
                                                   && bestSource != null
                                                   && !bestSource.Contains("dt_ms", StringComparison.OrdinalIgnoreCase));
                if (preferThis)
                {
                    best = row;
                    bestSource = source;
                }
            }
        }

        if (best is null) return null;
        var b = best.Value;

        return new RunMetrics(
            MeanFps: b.Fps,
            P95Ms: b.P95,
            P99Ms: b.P99,
            Low1Fps: b.Low1,
            FramesOver50Ms: b.Over50,
            PeakVramMb: null,
            PeakCommitMb: null,
            Frames: b.Frames,
            FromPresentMon: bestSource?.Contains("PresentMon", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>
    /// Reads the peaks out of the run's own log: the highest VRAM the runtime
    /// reported and the lowest commit headroom it saw. Both come from lines the
    /// runtime already writes, so no extra sampling is needed.
    /// </summary>
    public static (int? VramMb, int? CommitHeadroomMb) ParseLogPeaks(string logPath)
    {
        if (!File.Exists(logPath)) return (null, null);

        int? peakVram = null;
        double? minHeadroom = null;
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var vram = VramFields.Match(line);
                if (vram.Success &&
                    int.TryParse(vram.Groups["used"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var used))
                {
                    if (peakVram is null || used > peakVram) peakVram = used;
                }

                var commit = CommitFields.Match(line);
                if (commit.Success &&
                    double.TryParse(commit.Groups["left"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var left))
                {
                    if (minHeadroom is null || left < minHeadroom) minHeadroom = left;
                }
            }
        }
        catch
        {
            return (null, null);
        }

        return (peakVram, minHeadroom.HasValue ? (int)Math.Round(minHeadroom.Value) : null);
    }

    /// <summary>
    /// Fills the peaks the parser could not print. The log gives the highest
    /// VRAM the runtime reported; <c>peaks.txt</c>, written by
    /// <see cref="RunPeakSampler"/>, gives the highest commit Windows reached.
    /// </summary>
    public static RunMetrics? WithPeaks(RunMetrics? metrics, string runFolder)
    {
        if (metrics == null) return null;
        var (vram, _) = ParseLogPeaks(Path.Combine(runFolder, "run.log"));
        var (commitPeak, headroomLow) = ParseSamplerPeaks(runFolder);
        return metrics with
        {
            PeakVramMb = metrics.PeakVramMb ?? vram,
            PeakCommitMb = metrics.PeakCommitMb ?? commitPeak,
            CommitHeadroomLowMb = metrics.CommitHeadroomLowMb ?? headroomLow
        };
    }

    /// <summary>The peaks the sampler recorded while the run was in flight.</summary>
    public static (int? CommitPeakMb, int? HeadroomLowMb) ParseSamplerPeaks(string runFolder)
    {
        var path = Path.Combine(runFolder, "peaks.txt");
        if (!File.Exists(path)) return (null, null);

        int? commitPeak = null, headroomLow = null;
        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                var at = line.IndexOf('=');
                if (at <= 0) continue;
                var key = line[..at].Trim();
                if (!int.TryParse(line[(at + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) continue;
                if (key.Equals("peak_commit_mb", StringComparison.OrdinalIgnoreCase)) commitPeak = value;
                else if (key.Equals("lowest_commit_headroom_mb", StringComparison.OrdinalIgnoreCase)) headroomLow = value;
            }
        }
        catch
        {
            return (null, null);
        }
        return (commitPeak, headroomLow);
    }

    private static double Num(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
