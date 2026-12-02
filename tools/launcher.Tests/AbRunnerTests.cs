using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The A/B protocol arithmetic: interleaved order, the noise verdict, and the
/// native/displayed split. Pure functions, no game and no GPU.
/// </summary>
public class AbRunnerTests
{
    public AbRunnerTests()
    {
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("en");
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en");
    }

    private static LauncherPrefs Prefs(string profile, bool fg) => new(profile, fg, SkipIntro: false);

    private static AbConfig Config(string label, string profile, bool fg = false, CustomOverrides? custom = null) =>
        new(label, Prefs(profile, fg), custom);

    private static RunMetrics Run(double fps, double p95 = 33, double p99 = 45, int over50 = 1, int vram = 11000, int commit = 21000) =>
        new(fps, p95, p99, 1000.0 / p99, over50, vram, commit, Frames: 1800, FromPresentMon: false);

    private static ConfigSummary Summary(AbConfig config, params double[] fps) =>
        new(config, fps.Select(f => Run(f)).ToList());

    // ---- order -----------------------------------------------------------

    [Fact]
    public void Three_runs_per_configuration_alternate_A_B_A_B_A_B()
    {
        Assert.Equal(
            new[]
            {
                RunConfiguration.A, RunConfiguration.B,
                RunConfiguration.A, RunConfiguration.B,
                RunConfiguration.A, RunConfiguration.B
            },
            AbRunner.InterleavedOrder(3));
    }

    [Fact]
    public void The_order_never_puts_two_runs_of_one_configuration_together()
    {
        foreach (var n in new[] { 1, 2, 4, 5 })
        {
            var order = AbRunner.InterleavedOrder(n);
            Assert.Equal(n * 2, order.Count);
            for (int i = 1; i < order.Count; i++)
                Assert.NotEqual(order[i - 1], order[i]);
            Assert.Equal(n, order.Count(c => c == RunConfiguration.A));
            Assert.Equal(n, order.Count(c => c == RunConfiguration.B));
        }
    }

    [Fact]
    public void The_first_run_is_A_so_a_short_session_still_compared_both()
    {
        Assert.Equal(RunConfiguration.A, AbRunner.InterleavedOrder(1)[0]);
        Assert.Equal(RunConfiguration.B, AbRunner.InterleavedOrder(1)[1]);
    }

    [Fact]
    public void A_zero_or_negative_run_count_produces_no_order()
    {
        Assert.Empty(AbRunner.InterleavedOrder(0));
        Assert.Empty(AbRunner.InterleavedOrder(-3));
    }

    [Fact]
    public void Defaults_follow_the_measurement_protocol()
    {
        Assert.Equal(3, AbRunner.DefaultRunsPerConfig);
        Assert.Equal(60, AbRunner.DefaultSkipSeconds);
    }

    // ---- summaries -------------------------------------------------------

    [Fact]
    public void The_summary_is_mean_and_sample_standard_deviation()
    {
        var summary = Summary(Config("A", "balanced"), 31.0, 33.0, 32.0);
        var fps = summary.Metric("Native FPS");

        Assert.Equal(32.0, fps.Mean!.Value, 3);
        Assert.Equal(1.0, fps.StdDev!.Value, 3);   // sample SD of 31, 33, 32
        Assert.Equal(31.0, fps.Min);
        Assert.Equal(33.0, fps.Max);
        Assert.Equal(3, fps.Count);
        Assert.Equal("32.0 ± 1.0", fps.Display);
    }

    [Fact]
    public void A_single_run_has_a_mean_and_no_spread()
    {
        var summary = Summary(Config("A", "balanced"), 31.5);
        var fps = summary.Metric("Native FPS");

        Assert.Equal(31.5, fps.Mean!.Value, 3);
        Assert.Null(fps.StdDev);
        Assert.Equal("31.5", fps.Display);
    }

    [Fact]
    public void A_configuration_with_no_runs_reads_as_not_available()
    {
        var summary = new ConfigSummary(Config("A", "balanced"), Array.Empty<RunMetrics>());
        Assert.False(summary.Metric("Native FPS").HasValue);
        Assert.Equal("n/a", summary.Metric("Native FPS").Display);
        Assert.All(summary.AllMetrics, m => Assert.False(m.HasValue));
    }

    [Fact]
    public void A_metric_a_run_did_not_have_is_left_out_instead_of_counted_as_zero()
    {
        var summary = new ConfigSummary(Config("A", "balanced"), new[]
        {
            Run(31),
            Run(33) with { PeakVramMb = null }
        });

        var vram = summary.Metric("VRAM peak MB");
        Assert.Equal(1, vram.Count);
        Assert.Equal(11000, vram.Mean);
    }

    [Fact]
    public void The_summary_covers_every_headline_metric()
    {
        var summary = Summary(Config("A", "safe"), 20, 21, 22);
        Assert.Equal(
            new[] { "Native FPS", "p95 ms", "p99 ms", "1% low FPS", "frames >50 ms", "VRAM peak MB", "commit peak MB" },
            summary.AllMetrics.Select(m => m.Metric));
    }

    // ---- the verdict -----------------------------------------------------

    [Fact]
    public void A_difference_smaller_than_the_spread_is_noise()
    {
        var a = Summary(Config("A", "balanced"), 31.0, 33.0, 32.0);      // mean 32.0, SD 1.0
        var b = Summary(Config("B", "safe"), 32.0, 34.0, 33.0);          // mean 33.0, SD 1.0

        var verdict = AbRunner.Compare("Native FPS", a.Metric("Native FPS"), b.Metric("Native FPS"));
        Assert.True(verdict.IsNoise, "a 1.0 difference against a 1.0 spread is inside the noise");
        Assert.Equal("No measurable gain (within noise)", verdict.Text);
    }

    [Fact]
    public void A_difference_equal_to_the_spread_is_still_noise()
    {
        var a = new MetricSummary("Native FPS", 32.0, 2.0, 30, 34, 3);
        var b = new MetricSummary("Native FPS", 34.0, 1.0, 33, 35, 3);

        var verdict = AbRunner.Compare("Native FPS", a, b);
        Assert.True(verdict.IsNoise, "the rule is <= max(stdA, stdB)");
    }

    [Fact]
    public void A_difference_wider_than_the_spread_is_a_gain_with_direction()
    {
        var a = Summary(Config("A", "balanced"), 30.0, 31.0, 30.5);      // mean 30.5, SD 0.5
        var b = Summary(Config("B", "safe"), 38.0, 39.0, 38.5);          // mean 38.5, SD 0.5

        var verdict = AbRunner.Compare("Native FPS", a.Metric("Native FPS"), b.Metric("Native FPS"));
        Assert.False(verdict.IsNoise);
        Assert.True(verdict.BFaster);
        Assert.Contains("higher", verdict.Text);
        Assert.Contains("%", verdict.Text);
        Assert.True(verdict.PercentBFromA > 25);
    }

    [Fact]
    public void A_slower_B_is_reported_as_lower_and_not_as_a_gain()
    {
        var a = new MetricSummary("Native FPS", 40.0, 0.5, 39.5, 40.5, 3);
        var b = new MetricSummary("Native FPS", 30.0, 0.5, 29.5, 30.5, 3);

        var verdict = AbRunner.Compare("Native FPS", a, b);
        Assert.False(verdict.IsNoise);
        Assert.False(verdict.BFaster);
        Assert.Contains("lower", verdict.Text);
        Assert.True(verdict.PercentBFromA < 0);
    }

    [Fact]
    public void One_run_per_side_cannot_be_told_from_noise()
    {
        var a = Summary(Config("A", "balanced"), 30.0);
        var b = Summary(Config("B", "safe"), 60.0);

        var verdict = AbRunner.Compare("Native FPS", a.Metric("Native FPS"), b.Metric("Native FPS"));
        Assert.True(verdict.IsNoise, "with a single run each there is no spread, so no verdict");
    }

    [Theory]
    [InlineData(40.0, 40.0, true)]      // identical
    [InlineData(40.0, 40.5, false)]     // outside a 0.2 spread
    public void The_verdict_requires_the_difference_to_exceed_the_spread(double meanB, double meanA, bool expectNoise)
    {
        var a = new MetricSummary("Native FPS", meanA, 0.2, meanA - 0.2, meanA + 0.2, 3);
        var b = new MetricSummary("Native FPS", meanB, 0.2, meanB - 0.2, meanB + 0.2, 3);
        Assert.Equal(expectNoise, AbRunner.Compare("Native FPS", a, b).IsNoise);
    }

    [Fact]
    public void The_larger_of_the_two_spreads_is_the_threshold()
    {
        // stdA is large, stdB is tiny; the difference must beat stdA.
        var a = new MetricSummary("Native FPS", 32.0, 3.0, 29, 35, 3);
        var b = new MetricSummary("Native FPS", 34.5, 0.1, 34.4, 34.6, 3);
        Assert.True(AbRunner.Compare("Native FPS", a, b).IsNoise);
    }

    [Fact]
    public void A_missing_side_is_noise_rather_than_a_gain()
    {
        var a = new MetricSummary("Native FPS", 32.0, 0.5, 31.5, 32.5, 3);
        var none = new MetricSummary("Native FPS", null, null, null, null, 0);
        Assert.True(AbRunner.Compare("Native FPS", a, none).IsNoise);
    }

    [Fact]
    public void The_headline_verdict_is_native_fps()
    {
        var a = Summary(Config("A", "balanced"), 30.0, 31.0, 30.5);
        var b = Summary(Config("B", "safe"), 39.0, 40.0, 39.5);
        var verdict = AbRunner.Headline(a, b);
        Assert.Equal("Native FPS", verdict.Metric);
        Assert.False(verdict.IsNoise);
    }

    // ---- native vs displayed --------------------------------------------

    [Fact]
    public void Native_and_displayed_configurations_are_split_and_never_mixed()
    {
        var native = Summary(Config("A", "balanced", fg: false), 31, 32, 31);
        var displayed = Summary(Config("B", "balanced", fg: true), 60, 61, 62);

        var (n, d) = AbRunner.SplitByFrameGen(new[] { native, displayed });
        Assert.Single(n);
        Assert.Single(d);
        Assert.False(n[0].Config.FrameGen);
        Assert.True(d[0].Config.FrameGen);
    }

    [Fact]
    public void Two_configurations_that_disagree_on_frame_generation_are_flagged()
    {
        Assert.True(AbRunner.FrameGenDiffers(Config("A", "b", fg: false), Config("B", "b", fg: true)));
        Assert.False(AbRunner.FrameGenDiffers(Config("A", "b", fg: false), Config("B", "s", fg: false)));
    }

    [Fact]
    public void A_configuration_only_counts_as_displayed_when_frame_generation_is_on()
    {
        var (n, d) = AbRunner.SplitByFrameGen(new[]
        {
            Summary(Config("A", "balanced"), 30),
            Summary(Config("B", "safe"), 30)
        });
        Assert.Equal(2, n.Count);
        Assert.Empty(d);
    }
}
