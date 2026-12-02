using System.Globalization;

namespace RedHexLauncher.Services;

/// <summary>One configuration of the A/B: a profile plus any overrides on top of it.</summary>
public sealed record AbConfig(string Label, LauncherPrefs Prefs, CustomOverrides? Custom)
{
    public bool FrameGen => Prefs.FrameGen;
}

/// <summary>
/// The run numbers read back from one run's <c>measure-parse.ps1</c> output.
/// A missing number stays null instead of turning into a zero, so an absent
/// measurement can never look like a fast one.
/// </summary>
public sealed record RunMetrics(
    double? MeanFps,
    double? P95Ms,
    double? P99Ms,
    double? Low1Fps,
    int? FramesOver50Ms,
    int? PeakVramMb,
    int? PeakCommitMb,
    int Frames,
    bool FromPresentMon,
    int? CommitHeadroomLowMb = null)
{
    /// <summary>The metric names the summary table reports, in order.</summary>
    public static readonly string[] HeadlineMetrics =
    {
        "Native FPS", "p95 ms", "p99 ms", "1% low FPS", "frames >50 ms", "VRAM peak MB", "commit peak MB"
    };

    public double? this[string metric] => metric switch
    {
        "Native FPS" => MeanFps,
        "p95 ms" => P95Ms,
        "p99 ms" => P99Ms,
        "1% low FPS" => Low1Fps,
        "frames >50 ms" => FramesOver50Ms,
        "VRAM peak MB" => PeakVramMb,
        "commit peak MB" => PeakCommitMb,
        _ => null
    };
}

/// <summary>Mean and spread of one metric across a configuration's runs.</summary>
public sealed record MetricSummary(string Metric, double? Mean, double? StdDev, double? Min, double? Max, int Count, int Digits = 1)
{
    public bool HasValue => Count > 0 && Mean.HasValue;

    /// <summary>
    /// Display form: mean with the spread when more than one run and the spread
    /// is not zero. A count that did not vary reads as the count, not "28 ± 0".
    /// </summary>
    public string Display => !HasValue
        ? "n/a"
        : Count > 1 && StdDev is > 0
            ? $"{Mean!.Value.ToString("F" + Digits, CultureInfo.InvariantCulture)} ± {StdDev!.Value.ToString("F" + Digits, CultureInfo.InvariantCulture)}"
            : Mean!.Value.ToString("F" + Digits, CultureInfo.InvariantCulture);
}

/// <summary>One configuration's runs and their per-metric summaries.</summary>
public sealed record ConfigSummary(AbConfig Config, IReadOnlyList<RunMetrics> Runs)
{
    public MetricSummary Metric(string name)
    {
        var values = Runs.Select(r => r[name]).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        if (values.Count == 0) return new MetricSummary(name, null, null, null, null, 0);
        // Counts (frames over 50 ms) are whole numbers; the rest read to one decimal.
        int digits = name == "frames >50 ms" ? 0 : 1;

        var mean = values.Average();
        // Sample standard deviation: these are runs of the same configuration,
        // not the whole population, and the verdict compares a mean to a spread.
        double? stdDev = values.Count > 1
            ? Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1))
            : null;
        return new MetricSummary(name, mean, stdDev, values.Min(), values.Max(), values.Count, digits);
    }

    public IReadOnlyList<MetricSummary> AllMetrics =>
        RunMetrics.HeadlineMetrics.Select(Metric).ToList();
}

/// <summary>
/// The verdict on an A/B. The protocol is one rule: a difference no bigger than
/// the run-to-run spread is noise, not a gain.
/// </summary>
public sealed record AbVerdict(bool IsNoise, string Metric, double MeanA, double MeanB, double Spread, string Text)
{
    /// <summary>True when B is faster than A and the difference is outside the spread.</summary>
    public bool BFaster => !IsNoise && MeanB > MeanA;

    /// <summary>Percent difference of B from A, positive when B is higher.</summary>
    public double PercentBFromA => MeanA == 0 ? 0 : (MeanB - MeanA) / MeanA * 100.0;
}

/// <summary>
/// The A/B protocol: interleaved order, the 60 s warm-up the parser drops, the
/// verdict arithmetic, and the report. Pure functions over metrics, so the
/// whole protocol is testable without a running game.
/// </summary>
public static class AbRunner
{
    /// <summary>Default runs per configuration, from docs/measurement.md.</summary>
    public const int DefaultRunsPerConfig = 3;

    /// <summary>Default warm-up dropped, matching measure-parse.ps1's -SkipSeconds.</summary>
    public const int DefaultSkipSeconds = 60;

    /// <summary>
    /// A B A B ... so heat and background noise spread over both configurations
    /// instead of landing on whichever ran second.
    /// </summary>
    public static IReadOnlyList<RunConfiguration> InterleavedOrder(int runsPerConfig)
    {
        if (runsPerConfig <= 0) return Array.Empty<RunConfiguration>();
        var order = new List<RunConfiguration>(runsPerConfig * 2);
        for (int i = 0; i < runsPerConfig; i++)
        {
            order.Add(RunConfiguration.A);
            order.Add(RunConfiguration.B);
        }
        return order;
    }

    /// <summary>
    /// The verdict for one metric: noise when |meanA - meanB| is at most the
    /// larger of the two spreads, else the delta with its direction.
    /// </summary>
    public static AbVerdict Compare(string metric, MetricSummary a, MetricSummary b)
    {
        if (!a.HasValue || !b.HasValue)
            return new AbVerdict(true, metric, a.Mean ?? 0, b.Mean ?? 0, 0,
                Strings.Get("Smoke_VerdictNoise"));

        double meanA = a.Mean!.Value, meanB = b.Mean!.Value;
        // With a single run per side there is no spread to compare against, so
        // the difference cannot be told from noise.
        if (a.Count < 2 || b.Count < 2)
            return new AbVerdict(true, metric, meanA, meanB, 0, Strings.Get("Smoke_VerdictNoise"));

        double spread = Math.Max(a.StdDev ?? 0, b.StdDev ?? 0);
        bool noise = Math.Abs(meanA - meanB) <= spread;

        var direction = meanB > meanA ? "higher" : "lower";
        var percent = meanA == 0 ? 0 : Math.Abs(meanB - meanA) / meanA * 100.0;
        var text = noise
            ? Strings.Get("Smoke_VerdictNoise")
            : Strings.Get("Smoke_VerdictDelta", "B", direction, percent);

        return new AbVerdict(noise, metric, meanA, meanB, spread, text);
    }

    /// <summary>
    /// The verdict shown first: native FPS is the score, so it decides the
    /// headline. A displayed-FPS pair is never used for it.
    /// </summary>
    public static AbVerdict Headline(ConfigSummary a, ConfigSummary b) =>
        Compare("Native FPS", a.Metric("Native FPS"), b.Metric("Native FPS"));

    /// <summary>
    /// True when the two configurations disagree on frame generation, in which
    /// case native and displayed blocks must be reported apart and never mixed.
    /// </summary>
    public static bool FrameGenDiffers(AbConfig a, AbConfig b) => a.FrameGen != b.FrameGen;

    /// <summary>
    /// Splits configurations by frame generation so a displayed-FPS run is
    /// never averaged with a native one.
    /// </summary>
    public static (IReadOnlyList<ConfigSummary> Native, IReadOnlyList<ConfigSummary> Displayed)
        SplitByFrameGen(IEnumerable<ConfigSummary> configs)
    {
        var all = configs.ToList();
        return (all.Where(c => !c.Config.FrameGen).ToList(), all.Where(c => c.Config.FrameGen).ToList());
    }
}
