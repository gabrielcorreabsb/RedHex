using System.Globalization;
using System.IO;
using System.Text;

namespace RedHexLauncher.Services;

/// <summary>
/// Writes <c>runs\&lt;session&gt;\report.md</c> in the shape of
/// <c>docs/reports/</c>: summary tables only. No raw captures, no screenshots,
/// no personal paths — those stay on the machine that made them
/// (docs/measurement.md, docs/asset-policy.md).
/// </summary>
public static class ReportWriter
{
    public static string Write(
        string runFolder,
        IReadOnlyList<ConfigSummary> configs,
        AbVerdict? headline,
        RunHardware hardware,
        string runtimeSha256,
        string runtimeVersion,
        string launcherVersion,
        DateTimeOffset createdUtc,
        string? preflightNote = null,
        int runsPerConfig = AbRunner.DefaultRunsPerConfig,
        int skipSeconds = AbRunner.DefaultSkipSeconds)
    {
        var stats = new RedactionStats();
        var (native, displayed) = AbRunner.SplitByFrameGen(configs);
        var md = new StringBuilder();

        md.AppendLine("# A/B measurement: launcher smoke");
        md.AppendLine();
        md.AppendLine($"- **Date:** {createdUtc.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        md.AppendLine($"- **Runtime:** SHA-256 `{Sanitize(runtimeSha256, stats)}`, version `{Sanitize(runtimeVersion, stats)}`");
        md.AppendLine($"- **Launcher:** {Sanitize(launcherVersion, stats)}");
        md.AppendLine(
            $"- **Bench:** {Sanitize(hardware.Gpu, stats)} ({hardware.VramGb.ToString("0.#", CultureInfo.InvariantCulture)} GB VRAM, driver {Sanitize(hardware.Driver, stats)}), " +
            $"{Sanitize(hardware.Cpu, stats)} ({hardware.Threads}T), {hardware.RamGb.ToString("0.#", CultureInfo.InvariantCulture)} GB RAM, " +
            $"pagefile {hardware.PagefileAllocatedMb} MB, {hardware.CommitHeadroomGb.ToString("0.#", CultureInfo.InvariantCulture)} GB left to commit");
        md.AppendLine($"- **Protocol:** alternating A B A B... {runsPerConfig} runs per configuration, first {skipSeconds} s of each run dropped.");
        if (!string.IsNullOrWhiteSpace(preflightNote))
            md.AppendLine($"- **Pre-flight:** {Sanitize(preflightNote, stats)}");
        md.AppendLine();
        md.AppendLine("Native FPS (frame generation off) is reported apart from displayed FPS (frame generation on). A difference no bigger than the run-to-run spread is noise.");
        md.AppendLine();

        if (headline != null)
        {
            md.AppendLine("## Verdict");
            md.AppendLine();
            md.AppendLine(headline.Text);
            md.AppendLine();
        }

        if (native.Count > 0)
            AppendBlock(md, "Native FPS (frame generation off)", "Native FPS", native, stats);
        if (displayed.Count > 0)
        {
            if (native.Count > 0)
            {
                md.AppendLine(Strings.Get("Smoke_MixedNotice"));
                md.AppendLine();
            }
            AppendBlock(md, "Displayed FPS (frame generation on)", "Displayed FPS", displayed, stats);
        }

        md.AppendLine("## Runs");
        md.AppendLine();
        md.AppendLine("| Configuration | Frame generation | Runs | Profile |");
        md.AppendLine("|---|---|---|---|");
        foreach (var config in configs)
        {
            md.AppendLine(
                $"| {Escape(config.Config.Label)} | {(config.Config.FrameGen ? "on" : "off")} | {config.Runs.Count} | " +
                $"{Escape(Sanitize(config.Config.Prefs.Profile, stats))} |");
        }
        md.AppendLine();
        md.AppendLine("Raw captures (PresentMon CSV, run log, frame-time CSV) and run cards stay in the run folder on this machine and are not part of this report.");
        md.AppendLine();

        Directory.CreateDirectory(runFolder);
        var path = Path.Combine(runFolder, "report.md");
        File.WriteAllText(path, md.ToString(), new UTF8Encoding(false));
        return path;
    }

    /// <param name="fpsLabel">What the mean FPS is in this block: native with
    /// frame generation off, displayed with it on.</param>
    private static void AppendBlock(StringBuilder md, string title, string fpsLabel, IReadOnlyList<ConfigSummary> configs, RedactionStats stats)
    {
        md.AppendLine($"## {title}");
        md.AppendLine();

        var labels = configs.Select(c => Escape(c.Config.Label)).ToList();
        md.AppendLine("| Metric | " + string.Join(" | ", labels) + " |");
        md.AppendLine("|---|" + string.Concat(labels.Select(_ => "---|")));
        foreach (var metric in RunMetrics.HeadlineMetrics)
        {
            var cells = configs.Select(c => c.Metric(metric).Display).ToList();
            var name = metric == "Native FPS" ? fpsLabel : metric;
            md.AppendLine($"| {name} | " + string.Join(" | ", cells) + " |");
        }
        md.AppendLine();

        if (configs.Count == 2)
        {
            var verdict = AbRunner.Compare("Native FPS", configs[0].Metric("Native FPS"), configs[1].Metric("Native FPS"));
            md.AppendLine($"Verdict ({fpsLabel.ToLowerInvariant().Replace("fps", "FPS")}): {verdict.Text}");
            md.AppendLine();
        }
    }

    private static string Sanitize(string text, RedactionStats stats) => Sanitizer.Clean(text, stats);

    /// <summary>A label is a profile name from the launcher, never a user path; escape the pipe anyway.</summary>
    private static string Escape(string text) => text.Replace("|", "\\|");
}
