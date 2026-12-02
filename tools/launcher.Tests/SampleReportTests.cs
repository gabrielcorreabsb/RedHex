using System.Globalization;
using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// Builds the sample report the commit carries, from the hand-written
/// measure-parse fixtures, and checks it is summary-only: no raw capture, no
/// personal path, no screenshot reference. This runs as a normal test, so the
/// sample cannot drift from the writer.
/// </summary>
public class SampleReportTests
{
    public SampleReportTests()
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

    private static string Fixtures() =>
        Path.Combine(RepoRoot(), "tools", "launcher.Tests", "Fixtures", "measure");

    /// <summary>
    /// Assembles a throwaway run folder from the fixtures. The fixture log is
    /// <c>.txt</c> so the asset policy keeps its allowlist; the run folder the
    /// parser reads wants <c>run.log</c>, so it is copied under that name here.
    /// </summary>
    private static string MakeRunFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "redhex-sample-run-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(folder);

        File.Copy(Path.Combine(Fixtures(), "A1-run.log.txt"), Path.Combine(folder, "run.log"), overwrite: true);
        File.WriteAllText(
            Path.Combine(folder, "peaks.txt"),
            "peak_commit_mb=21400\nlowest_commit_headroom_mb=16800\ninterval_ms=2000\nsampled_utc=2026-12-01T09:44:07Z\n");
        return folder;
    }

    /// <summary>
    /// The sample's numbers come from the parsed fixture plus the fixture run
    /// folder's peaks. A and B differ only in profile here, so both are native
    /// runs and the verdict compares like with like.
    /// </summary>
    private static IReadOnlyList<ConfigSummary> Configs(string runFolder)
    {
        var a1 = MeasureParser.Parse(Path.Combine(Fixtures(), "A1.md"))!;
        var withPeaks = MeasureParser.WithPeaks(a1, runFolder)!;
        Assert.NotNull(withPeaks.PeakVramMb);
        Assert.NotNull(withPeaks.PeakCommitMb);

        var configA = new ConfigSummary(
            new AbConfig("Balanced (A)", new LauncherPrefs("balanced", false, false), null),
            new[]
            {
                withPeaks,
                withPeaks with { MeanFps = 30.9, P95Ms = 40.4, P99Ms = 53.0 },
                withPeaks with { MeanFps = 31.4, P95Ms = 40.1, P99Ms = 52.6 }
            });
        var configB = new ConfigSummary(
            new AbConfig("Safe Mode (B)", new LauncherPrefs("safe", false, false), null),
            new[]
            {
                withPeaks with { MeanFps = 31.3, P95Ms = 39.6, P99Ms = 51.2 },
                withPeaks with { MeanFps = 31.6, P95Ms = 39.2, P99Ms = 50.8 },
                withPeaks with { MeanFps = 31.8, P95Ms = 38.9, P99Ms = 50.4 }
            });

        return new[] { configA, configB };
    }

    [Fact]
    public void The_sample_report_is_written_and_is_summary_only()
    {
        var runFolder = MakeRunFolder();
        try
        {
            var configs = Configs(runFolder);
            var reports = Path.Combine(RepoRoot(), "docs", "reports");
            var path = ReportWriter.Write(
                reports,
                configs,
                AbRunner.Headline(configs[0], configs[1]),
                new RunHardware("AMD Radeon RX 9070 XT", 16.0, "32.0.21001.7005", "Sample CPU 8C/16T", 16, 32.0, 32768, 24.5),
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "redhex (example build)",
                "1.0.0",
                new DateTimeOffset(2026, 12, 1, 9, 41, 7, TimeSpan.Zero),
                "warm shader cache, no heavy process running, runtime files match the manifest");

            // The committed sample is this file, so it comes from the same code
            // as a real report and cannot drift from the writer.
            var sample = Path.Combine(reports, "sample-ab-report.md");
            if (path != sample) File.Move(path, sample, overwrite: true);

            Assert.True(File.Exists(sample));
            var text = File.ReadAllText(sample);

            Assert.Contains("# A/B measurement: launcher smoke", text);
            Assert.Contains("## Native FPS (frame generation off)", text);
            Assert.Contains("| VRAM peak MB | 11380.0 | 11380.0 |", text);
            Assert.Contains("| commit peak MB | 21400.0 | 21400.0 |", text);

            // Summary only: no capture files, no screenshots, no personal paths.
            Assert.DoesNotContain(".csv", text);
            Assert.DoesNotContain(".png", text);
            Assert.DoesNotContain(@"C:\Users\", text);
            Assert.DoesNotContain("Z:\\", text);
        }
        finally
        {
            try { Directory.Delete(runFolder, recursive: true); } catch { }
        }
    }
}
