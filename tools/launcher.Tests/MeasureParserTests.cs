using System.Globalization;
using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// Reading measure-parse.ps1's output and writing report.md. The fixture .md
/// files are the shape the script prints; the numbers are hand-written.
/// </summary>
public class MeasureParserTests
{
    public MeasureParserTests()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        CultureInfo.CurrentCulture = new CultureInfo("en");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, ".redhex-root")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string MeasureFixture(string name) =>
        Path.Combine(RepoRoot(), "tools", "launcher.Tests", "Fixtures", "measure", name);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "redhex-report-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---- parsing ---------------------------------------------------------

    [Fact]
    public void The_runtimes_own_frame_times_are_preferred_over_PresentMon()
    {
        var metrics = MeasureParser.Parse(MeasureFixture("A1.md"));
        Assert.NotNull(metrics);
        Assert.False(metrics!.FromPresentMon);
        Assert.Equal(31.2, metrics.MeanFps!.Value, 2);
        Assert.Equal(39.9, metrics.P95Ms!.Value, 2);
        Assert.Equal(52.1, metrics.P99Ms!.Value, 2);
        Assert.Equal(5400, metrics.Frames);
    }

    [Fact]
    public void A_PresentMon_only_table_is_read_and_flagged_as_such()
    {
        var metrics = MeasureParser.Parse(MeasureFixture("B1.md"));
        Assert.NotNull(metrics);
        Assert.True(metrics!.FromPresentMon);
        Assert.Equal(59.6, metrics.MeanFps!.Value, 2);
        Assert.Equal(9, metrics.FramesOver50Ms);
    }

    [Fact]
    public void The_frames_over_fifty_column_is_read_as_a_count()
    {
        var metrics = MeasureParser.Parse(MeasureFixture("A1.md"));
        Assert.Equal(28, metrics!.FramesOver50Ms);
    }

    [Fact]
    public void The_one_percent_low_comes_from_the_table_not_from_a_guess()
    {
        var metrics = MeasureParser.Parse(MeasureFixture("A1.md"));
        Assert.Equal(19.2, metrics!.Low1Fps!.Value, 2);
    }

    [Fact]
    public void A_file_that_does_not_exist_reads_as_no_metrics()
    {
        Assert.Null(MeasureParser.Parse(Path.Combine(RepoRoot(), "no-such-run.md")));
    }

    [Fact]
    public void An_empty_or_unrelated_document_reads_as_no_metrics()
    {
        Assert.Null(MeasureParser.ParseText(""));
        Assert.Null(MeasureParser.ParseText("# Notes\n\nNothing measured here.\n"));
    }

    [Fact]
    public void A_missing_number_stays_null_rather_than_becoming_zero()
    {
        const string onlyFrames =
            "| Source | Frames | Avg FPS | Mean ms | p50 ms | p95 ms | p99 ms | 1% low FPS | Max ms | >50 ms | >100 ms |\n" +
            "|---|---|---|---|---|---|---|---|---|---|---|\n" +
            "| runtime dt_ms | 100 | 25.0 | 40.00 | 39.00 | 55.00 | 62.00 | 16.1 | 90.0 | 4 | 0 |";
        var metrics = MeasureParser.ParseText(onlyFrames);
        Assert.NotNull(metrics);
        Assert.Null(metrics!.PeakVramMb);
        Assert.Null(metrics.PeakCommitMb);
    }

    // ---- peaks -----------------------------------------------------------

    [Fact]
    public void The_peaks_come_from_the_runtimes_own_memory_lines()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "run.log"), new[]
            {
                "INFO redhex_gpu::host: gpu memory heartbeat vram_mb=10400 vram_budget_mb=15800",
                "INFO redhex_gpu::host: gpu memory heartbeat vram_mb=11500 vram_budget_mb=15800",
                "INFO redhex_gpu::host: gpu memory heartbeat vram_mb=9800 vram_budget_mb=15800",
                "INFO redhex_gpu::copystat: memory: 6800 MB private (5100 MB of it in memory; the PC has 4100 MB free and 22000 MB left to commit)",
                "INFO redhex_gpu::copystat: memory: 7000 MB private (5300 MB of it in memory; the PC has 2100 MB free and 17400 MB left to commit)"
            });

            var (vram, headroom) = MeasureParser.ParseLogPeaks(Path.Combine(dir, "run.log"));
            Assert.Equal(11500, vram);
            Assert.Equal(17400, headroom);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void The_log_peak_vram_and_the_sampler_commit_fill_a_gap_the_parser_left()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "run.log"), new[]
            {
                "INFO redhex_gpu::host: gpu memory heartbeat vram_mb=11500 vram_budget_mb=15800"
            });
            File.WriteAllLines(Path.Combine(dir, "peaks.txt"), new[]
            {
                "peak_commit_mb=21400",
                "lowest_commit_headroom_mb=16800"
            });

            var metrics = MeasureParser.Parse(MeasureFixture("B1.md"))!;
            var merged = MeasureParser.WithPeaks(metrics, dir)!;

            Assert.Equal(11500, merged.PeakVramMb);
            Assert.Equal(21400, merged.PeakCommitMb);
            Assert.Equal(16800, merged.CommitHeadroomLowMb);
            Assert.Equal(59.6, merged.MeanFps!.Value, 2);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_parser_peak_is_not_overwritten_by_the_log()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "run.log"), new[]
            {
                "INFO redhex_gpu::host: gpu memory heartbeat vram_mb=1 vram_budget_mb=15800"
            });
            var metrics = new RunMetrics(30, 33, 40, 25, 1, 11000, null, 100, false);
            Assert.Equal(11000, MeasureParser.WithPeaks(metrics, dir)!.PeakVramMb);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_run_folder_without_a_log_leaves_the_peaks_absent()
    {
        var dir = TempDir();
        try
        {
            Assert.Equal((null, null), MeasureParser.ParseLogPeaks(Path.Combine(dir, "run.log")));
            var metrics = MeasureParser.Parse(MeasureFixture("B1.md"))!;
            Assert.Null(MeasureParser.WithPeaks(metrics, dir)!.PeakVramMb);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_log_line_without_the_fields_is_ignored()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "run.log"), new[]
            {
                "INFO redhex_gpu::host: 31.0 fps, 32.2 ms/frame",
                "INFO redhex_gpu::host: gpu memory heartbeat vram_mb=unknown"
            });
            Assert.Equal((null, null), MeasureParser.ParseLogPeaks(Path.Combine(dir, "run.log")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ---- the report ------------------------------------------------------

    private static RunHardware Hardware() => new(
        "AMD Radeon RX 9070 XT", 16.0, "32.0.21001.7005", "Sample CPU 8C/16T", 16, 32.0, 32768, 24.5);

    private static ConfigSummary Summary(string label, string profile, bool fg, params double[] fps) =>
        new(new AbConfig(label, new LauncherPrefs(profile, fg, false), null),
            fps.Select(f => new RunMetrics(f, 33, 45, 1000.0 / 45, 1, 11000, 21000, 1800, false)).ToList());

    [Fact]
    public void The_report_has_the_sections_the_reports_folder_uses()
    {
        var dir = TempDir();
        try
        {
            var configs = new[]
            {
                Summary("A", "balanced", false, 31, 32, 31.5),
                Summary("B", "safe", false, 40, 41, 40.5)
            };
            var path = ReportWriter.Write(
                dir, configs, AbRunner.Headline(configs[0], configs[1]), Hardware(),
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "redhex 13.0.0", "1.0.0", DateTimeOffset.UtcNow);

            var text = File.ReadAllText(path);
            Assert.Contains("# A/B measurement: launcher smoke", text);
            Assert.Contains("## Verdict", text);
            Assert.Contains("## Native FPS (frame generation off)", text);
            Assert.Contains("| Metric | A | B |", text);
            Assert.Contains("| Native FPS | 31.5 ± 0.5 | 40.5 ± 0.5 |", text);
            Assert.Contains("higher", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_displayed_configuration_lands_in_its_own_block()
    {
        var dir = TempDir();
        try
        {
            var configs = new[]
            {
                Summary("A", "balanced", false, 31, 32, 31.5),
                Summary("B", "balanced", true, 60, 62, 61)
            };
            var path = ReportWriter.Write(dir, configs, null, Hardware(), "sha", "v", "1.0.0", DateTimeOffset.UtcNow);

            var text = File.ReadAllText(path);
            Assert.Contains("## Native FPS (frame generation off)", text);
            Assert.Contains("## Displayed FPS (frame generation on)", text);
            Assert.Contains("never averaged together", text);

            // The displayed mean must not appear in the native block.
            var nativeBlock = text.Split("## Displayed FPS")[0];
            Assert.DoesNotContain("61.0", nativeBlock);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void The_report_says_out_loud_that_raw_captures_are_not_included()
    {
        var dir = TempDir();
        try
        {
            var configs = new[] { Summary("A", "balanced", false, 31), Summary("B", "safe", false, 32) };
            var text = File.ReadAllText(ReportWriter.Write(
                dir, configs, null, Hardware(), "sha", "v", "1.0", DateTimeOffset.UtcNow));
            Assert.Contains("stay in the run folder", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_hardware_name_with_a_user_path_is_sanitized()
    {
        var dir = TempDir();
        try
        {
            var hardware = Hardware() with { Cpu = @"Sample CPU (report made under C:\Users\RealPerson\Documents)" };
            var configs = new[] { Summary("A", "balanced", false, 31), Summary("B", "safe", false, 32) };
            var text = File.ReadAllText(ReportWriter.Write(
                dir, configs, null, hardware, "sha", "v", "1.0", DateTimeOffset.UtcNow));

            Assert.DoesNotContain("RealPerson", text);
            Assert.Contains(@"C:\Users\<USER>\Documents", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void The_report_is_utf8_without_bom()
    {
        var dir = TempDir();
        try
        {
            var configs = new[] { Summary("A", "balanced", false, 31), Summary("B", "safe", false, 32) };
            var path = ReportWriter.Write(dir, configs, null, Hardware(), "sha", "v", "1.0", DateTimeOffset.UtcNow);
            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_noise_verdict_is_written_as_noise()
    {
        var dir = TempDir();
        try
        {
            var configs = new[]
            {
                Summary("A", "balanced", false, 31, 33, 32),
                Summary("B", "safe", false, 32, 34, 33)
            };
            var text = File.ReadAllText(ReportWriter.Write(
                dir, configs, AbRunner.Headline(configs[0], configs[1]), Hardware(), "sha", "v", "1.0", DateTimeOffset.UtcNow));
            Assert.Contains("No measurable gain (within noise)", text);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
