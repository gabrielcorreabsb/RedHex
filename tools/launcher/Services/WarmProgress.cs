using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

/// <summary>Snapshot of a running or finished <c>redhex warm</c> pass.</summary>
public sealed record WarmProgressState(
    int Known,
    int MadeBefore,
    int BadBefore,
    int ToMake,
    int DoneThisRun,
    int BadThisRun,
    int Jobs,
    string Fingerprint,
    double ElapsedSeconds,
    bool Completed,
    bool NoPipelinesRecorded,
    int TranslatedShaders = 0,
    int TranslateFailed = 0,
    double TranslateSeconds = 0)
{
    public static WarmProgressState Initial => new(0, 0, 0, 0, 0, 0, 0, "", 0, false, false);

    public int ProcessedThisRun => Math.Min(ToMake, Math.Max(0, DoneThisRun + BadThisRun));

    /// <summary>0..100 percentage across the pipelines selected for this run.</summary>
    public double Percent
    {
        get
        {
            if (Completed)
            {
                if (NoPipelinesRecorded) return 0.0;
                return 100.0;
            }
            if (ToMake <= 0)
                return Known > 0 && MadeBefore >= 0 && !NoPipelinesRecorded && !string.IsNullOrEmpty(Fingerprint)
                    ? 100.0
                    : 0.0;
            return Math.Clamp(ProcessedThisRun * 100.0 / ToMake, 0.0, 100.0);
        }
    }

    public bool IsIndeterminate =>
        !Completed && !NoPipelinesRecorded && string.IsNullOrEmpty(Fingerprint);

    public double? EstimatedRemainingSeconds
    {
        get
        {
            if (Completed || ToMake <= 0 || ProcessedThisRun <= 0 || ProcessedThisRun >= ToMake || ElapsedSeconds < 1.0)
                return null;
            double rate = ProcessedThisRun / ElapsedSeconds;
            if (rate <= 0.001) return null;
            return (ToMake - ProcessedThisRun) / rate;
        }
    }
}

/// <summary>
/// Tracks <c>redhex warm</c> progress from both stdout lines and incremental
/// reads of <c>&lt;cache&gt;\pipelines\warm-done.txt</c>, so the UI updates
/// smoothly between the runtime's 1000-pipeline stdout prints.
/// </summary>
public sealed class WarmProgressTracker
{
    private static readonly Regex TranslateProgressRegex = new(
        @"^(\d+)\s+shaders\s+in\s+the\s+cache,\s+([\d.]+)\s+s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TranslateSummaryRegex = new(
        @"^(\d+)\s+shaders\s+in\s+the\s+cache,\s+(\d+)\s+do\s+not\s+translate,\s+([\d.]+)\s+s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HeaderRegex = new(
        @"^(\d+)\s+pipelines\s+known,\s+(\d+)\s+made\s+before\s+\(([^)]+)\),\s+(\d+)\s+bad;\s+(\d+)\s+to\s+make,\s+(\d+)\s+processes",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MilestoneRegex = new(
        @"^(\d+)\s+of\s+(\d+),\s+([\d.]+)\s+s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BadLineRegex = new(
        @"^pipeline\s+\d+\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SummaryRegex = new(
        @"^(\d+)\s+made\s+in\s+([\d.]+)\s+s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private WarmProgressState _state = WarmProgressState.Initial;

    public WarmProgressState Snapshot
    {
        get { lock (_gate) return _state; }
    }

    public WarmProgressState ParseLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return Snapshot;

        var trimmed = line.Trim();
        lock (_gate)
        {
            var tp = TranslateProgressRegex.Match(trimmed);
            if (tp.Success)
            {
                int count = int.Parse(tp.Groups[1].Value, CultureInfo.InvariantCulture);
                double secs = double.Parse(tp.Groups[2].Value, CultureInfo.InvariantCulture);
                _state = _state with
                {
                    TranslatedShaders = Math.Max(_state.TranslatedShaders, count),
                    TranslateSeconds = Math.Max(_state.TranslateSeconds, secs)
                };
                return _state;
            }

            var ts = TranslateSummaryRegex.Match(trimmed);
            if (ts.Success)
            {
                int count = int.Parse(ts.Groups[1].Value, CultureInfo.InvariantCulture);
                int failed = int.Parse(ts.Groups[2].Value, CultureInfo.InvariantCulture);
                double secs = double.Parse(ts.Groups[3].Value, CultureInfo.InvariantCulture);
                _state = _state with
                {
                    TranslatedShaders = Math.Max(_state.TranslatedShaders, count),
                    TranslateFailed = failed,
                    TranslateSeconds = Math.Max(_state.TranslateSeconds, secs)
                };
                return _state;
            }

            var hm = HeaderRegex.Match(trimmed);
            if (hm.Success)
            {
                int known = int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture);
                int madeBefore = int.Parse(hm.Groups[2].Value, CultureInfo.InvariantCulture);
                string fp = hm.Groups[3].Value.Trim();
                int badBefore = int.Parse(hm.Groups[4].Value, CultureInfo.InvariantCulture);
                int toMake = int.Parse(hm.Groups[5].Value, CultureInfo.InvariantCulture);
                int jobs = int.Parse(hm.Groups[6].Value, CultureInfo.InvariantCulture);

                bool noPipelines = known == 0 && toMake == 0;
                bool alreadyDone = known > 0 && toMake == 0;
                _state = new WarmProgressState(
                    Known: known,
                    MadeBefore: madeBefore,
                    BadBefore: badBefore,
                    ToMake: toMake,
                    DoneThisRun: 0,
                    BadThisRun: 0,
                    Jobs: jobs,
                    Fingerprint: fp,
                    ElapsedSeconds: 0,
                    Completed: alreadyDone,
                    NoPipelinesRecorded: noPipelines,
                    TranslatedShaders: _state.TranslatedShaders,
                    TranslateFailed: _state.TranslateFailed,
                    TranslateSeconds: _state.TranslateSeconds);
                return _state;
            }

            var mm = MilestoneRegex.Match(trimmed);
            if (mm.Success)
            {
                int done = int.Parse(mm.Groups[1].Value, CultureInfo.InvariantCulture);
                int total = int.Parse(mm.Groups[2].Value, CultureInfo.InvariantCulture);
                double secs = double.Parse(mm.Groups[3].Value, CultureInfo.InvariantCulture);
                int toMake = _state.ToMake > 0 ? _state.ToMake : total;
                _state = _state with
                {
                    ToMake = toMake,
                    DoneThisRun = Math.Max(_state.DoneThisRun, Math.Min(done, toMake)),
                    ElapsedSeconds = Math.Max(_state.ElapsedSeconds, secs)
                };
                return _state;
            }

            if (BadLineRegex.IsMatch(trimmed))
            {
                _state = _state with { BadThisRun = _state.BadThisRun + 1 };
                return _state;
            }

            var sm = SummaryRegex.Match(trimmed);
            if (sm.Success)
            {
                int made = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
                double secs = double.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture);
                int toMake = _state.ToMake > 0 ? _state.ToMake : made;
                _state = _state with
                {
                    ToMake = toMake,
                    DoneThisRun = Math.Max(_state.DoneThisRun, Math.Min(made, toMake)),
                    ElapsedSeconds = Math.Max(_state.ElapsedSeconds, secs),
                    Completed = true
                };
                return _state;
            }

            return _state;
        }
    }

    /// <summary>
    /// Counts lines matching the active fingerprint in <c>&lt;cacheDir&gt;\pipelines\warm-done.txt</c>
    /// so percentage progress advances smoothly even for runs under 1,000 pipelines.
    /// </summary>
    public WarmProgressState PollDoneFile(string cacheDir, DateTimeOffset startedUtc)
    {
        WarmProgressState current = Snapshot;
        if (current.Completed || current.ToMake <= 0 || string.IsNullOrEmpty(current.Fingerprint))
            return current;

        var donePath = Path.Combine(cacheDir, "pipelines", "warm-done.txt");
        int matchingLines = 0;
        if (File.Exists(donePath))
        {
            try
            {
                var prefix = current.Fingerprint + " ";
                using var fs = new FileStream(donePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                while (sr.ReadLine() is { } line)
                {
                    if (line.StartsWith(prefix, StringComparison.Ordinal))
                        matchingLines++;
                }
            }
            catch
            {
                return current;
            }
        }

        double elapsed = Math.Max(0, (DateTimeOffset.UtcNow - startedUtc).TotalSeconds);
        int doneFromFile = Math.Max(0, matchingLines - current.MadeBefore);

        lock (_gate)
        {
            if (_state.Completed || _state.ToMake <= 0)
                return _state;

            int updatedDone = Math.Max(_state.DoneThisRun, Math.Min(doneFromFile, _state.ToMake));
            _state = _state with
            {
                DoneThisRun = updatedDone,
                ElapsedSeconds = Math.Max(_state.ElapsedSeconds, elapsed)
            };
            return _state;
        }
    }

    public WarmProgressState MarkCompleted(bool success, DateTimeOffset startedUtc)
    {
        double elapsed = Math.Max(0, (DateTimeOffset.UtcNow - startedUtc).TotalSeconds);
        lock (_gate)
        {
            if (success && _state.ToMake > 0 && !_state.NoPipelinesRecorded)
            {
                _state = _state with
                {
                    DoneThisRun = Math.Max(_state.DoneThisRun, Math.Max(0, _state.ToMake - _state.BadThisRun)),
                    ElapsedSeconds = Math.Max(_state.ElapsedSeconds, elapsed),
                    Completed = true
                };
            }
            else if (success)
            {
                _state = _state with
                {
                    ElapsedSeconds = Math.Max(_state.ElapsedSeconds, elapsed),
                    Completed = true
                };
            }
            else
            {
                _state = _state with
                {
                    ElapsedSeconds = Math.Max(_state.ElapsedSeconds, elapsed)
                };
            }
            return _state;
        }
    }
}
