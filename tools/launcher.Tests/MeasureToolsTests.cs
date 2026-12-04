using System.Globalization;
using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The phase clock, the PresentMon lookup and the measure-parse command line.
/// Nothing here starts PresentMon or the game; only the argument strings and the
/// file lookup are exercised.
/// </summary>
public class MeasureToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-tools-" + Guid.NewGuid().ToString("n"));

    public MeasureToolsTests()
    {
        Directory.CreateDirectory(_root);
        CultureInfo.CurrentUICulture = new CultureInfo("en");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- phases ----------------------------------------------------------

    [Fact]
    public void The_phase_follows_the_configured_lengths_in_order()
    {
        var phases = new RoutePhases(10, 25, 25);

        Assert.Equal("Idle", phases.PhaseAt(TimeSpan.FromSeconds(0)));
        Assert.Equal("Idle", phases.PhaseAt(TimeSpan.FromSeconds(9.9)));
        Assert.Equal("On foot", phases.PhaseAt(TimeSpan.FromSeconds(10)));
        Assert.Equal("On foot", phases.PhaseAt(TimeSpan.FromSeconds(34.9)));
        Assert.Equal("Driving", phases.PhaseAt(TimeSpan.FromSeconds(35)));
        Assert.Equal("Driving", phases.PhaseAt(TimeSpan.FromSeconds(59.9)));
        Assert.Equal("Route finished", phases.PhaseAt(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void A_zero_length_phase_is_skipped()
    {
        var phases = new RoutePhases(0, 10, 10);
        Assert.Equal("On foot", phases.PhaseAt(TimeSpan.FromSeconds(0)));
        Assert.Equal("Driving", phases.PhaseAt(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void The_countdown_to_the_next_phase_boundary_is_reported()
    {
        var phases = new RoutePhases(10, 25, 25);
        Assert.Equal(10, phases.RemainingInPhase(TimeSpan.FromSeconds(0)));
        Assert.Equal(1, phases.RemainingInPhase(TimeSpan.FromSeconds(9)));
        Assert.Equal(25, phases.RemainingInPhase(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, phases.RemainingInPhase(TimeSpan.FromSeconds(60)));
        Assert.Equal(0, phases.RemainingInPhase(TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void The_total_is_the_sum_and_negative_lengths_are_floored_at_zero()
    {
        Assert.Equal(60, new RoutePhases(10, 25, 25).TotalSeconds);
        Assert.Equal(20, new RoutePhases(-5, 10, 10).TotalSeconds);
        Assert.Equal(0, new RoutePhases(0, 0, 0).TotalSeconds);
    }

    [Fact]
    public void An_elapsed_time_before_the_start_reads_as_idle()
    {
        Assert.Equal("Idle", new RoutePhases(10, 25, 25).PhaseAt(TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public void The_default_phases_cover_the_documented_route()
    {
        var phases = RoutePhases.Default;
        Assert.True(phases.TotalSeconds > 0);
        Assert.Equal(phases.TotalSeconds, phases.IdleSeconds + phases.OnFootSeconds + phases.DrivingSeconds);
    }

    // ---- PresentMon ------------------------------------------------------

    [Fact]
    public void An_absent_PresentMon_folder_reports_no_tool_instead_of_throwing()
    {
        Assert.Null(PresentMonTool.Find(_root, pathEnv: ""));
    }

    [Fact]
    public void Finds_PresentMon_in_release_tools_folder_and_on_PATH()
    {
        var releaseDir = PresentMonTool.ReleaseToolsDir(_root);
        Directory.CreateDirectory(releaseDir);
        var relExe = Path.Combine(releaseDir, "PresentMon.exe");
        File.WriteAllText(relExe, "");
        Assert.Equal(relExe, PresentMonTool.Find(_root, pathEnv: ""));

        Directory.Delete(releaseDir, recursive: true);
        var pathDir = Path.Combine(_root, "bin-on-path");
        Directory.CreateDirectory(pathDir);
        var pathExe = Path.Combine(pathDir, "PresentMon-2.9.2-x64.exe");
        File.WriteAllText(pathExe, "");
        Assert.Equal(pathExe, PresentMonTool.Find(_root, pathEnv: pathDir));
    }

    [Fact]
    public void The_newest_PresentMon_build_wins()
    {
        var dir = PresentMonTool.ToolsDir(_root);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "PresentMon-2.6.0-x64.exe"), "");
        File.WriteAllText(Path.Combine(dir, "PresentMon-2.9.1-x64.exe"), "");
        File.WriteAllText(Path.Combine(dir, "PresentMon-2.4.0-x64.exe"), "");
        File.WriteAllText(Path.Combine(dir, "readme.txt"), "");

        var found = PresentMonTool.Find(_root);
        Assert.NotNull(found);
        Assert.Equal("PresentMon-2.9.1-x64.exe", Path.GetFileName(found));
    }

    [Fact]
    public void A_32_bit_build_is_not_offered()
    {
        var dir = PresentMonTool.ToolsDir(_root);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "PresentMon-x86-2.6.0.exe"), "");
        Assert.Null(PresentMonTool.Find(_root, pathEnv: ""));
    }

    [Fact]
    public void The_capture_arguments_match_the_documented_line_and_end_after_the_run()
    {
        var args = PresentMonTool.Arguments(@"X:\runs\A1\presentmon.csv", 180);

        Assert.Contains("--process_name redhex.exe", args);
        Assert.Contains("--process_name redhex.exe",
            PresentMonTool.Arguments("out.csv", 180, "redhex.exe"));
        Assert.Contains("--terminate_after_timed", args);
        Assert.Contains("--stop_existing_session", args);
        Assert.Contains("--no_console_stats", args);
        Assert.Contains(@"--output_file ""X:\runs\A1\presentmon.csv""", args);
        // The timer runs one second past the run so the last frame is captured.
        Assert.Contains("--timed 181", args);
    }

    [Fact]
    public void A_zero_length_run_still_gets_a_positive_timer()
    {
        Assert.Contains("--timed 1", PresentMonTool.Arguments("out.csv", 0));
        // A negative length has no meaning, so it clamps to the one-second minimum.
        Assert.Contains("--timed 1", PresentMonTool.Arguments("out.csv", -5));
    }

    // ---- measure-parse ---------------------------------------------------

    [Fact]
    public void The_measure_command_line_names_the_label_the_output_and_the_skip()
    {
        var args = MeasureScriptRunner.Arguments(@"X:\scripts\measure-parse.ps1", "A run 1", @"X:\out\summary-A", 60);

        Assert.Contains(@"X:\scripts\measure-parse.ps1", args);
        Assert.Contains("A run 1", args);
        Assert.Contains(@"X:\out\summary-A", args);
        Assert.Contains("-SkipSeconds", args);
        Assert.Equal("60", args[args.ToList().IndexOf("-SkipSeconds") + 1]);
        // No inputs were given, so no input switches are passed.
        Assert.DoesNotContain("-PresentMon", args);
        Assert.DoesNotContain("-FrameTimes", args);
        Assert.DoesNotContain("-Log", args);
    }

    [Fact]
    public void Only_the_inputs_that_exist_are_passed()
    {
        var args = MeasureScriptRunner.Arguments(
            "measure-parse.ps1", "A", "out", 60,
            presentMonCsv: null,
            frameTimesCsv: @"X:\run\frame-times.csv",
            log: @"X:\run\run.log");

        Assert.DoesNotContain("-PresentMon", args);
        Assert.Contains("-FrameTimes", args);
        Assert.Contains(@"X:\run\frame-times.csv", args);
        Assert.Contains("-Log", args);
        Assert.Contains(@"X:\run\run.log", args);
    }

    [Fact]
    public void The_script_is_only_found_where_the_repository_puts_it()
    {
        Assert.Null(MeasureScriptRunner.ScriptPath(_root));

        var scripts = Path.Combine(_root, "scripts");
        Directory.CreateDirectory(scripts);
        File.WriteAllText(Path.Combine(scripts, "measure-parse.ps1"), "# fixture");
        Assert.Equal(Path.Combine(scripts, "measure-parse.ps1"), MeasureScriptRunner.ScriptPath(_root));
    }

    [Fact]
    public void The_skip_seconds_argument_is_invariant_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
            var args = MeasureScriptRunner.Arguments("s.ps1", "A", "out", 60);
            Assert.Equal("60", args[args.ToList().IndexOf("-SkipSeconds") + 1]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task MeasureScriptRunner_parses_large_log_quickly_and_reports_stages()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, ".redhex-root")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var script = MeasureScriptRunner.ScriptPath(dir!.FullName);
        Assert.NotNull(script);

        var logPath = Path.Combine(_root, "large.log");
        var sb = new System.Text.StringBuilder();
        var t0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 6000; i++)
        {
            var ts = t0.AddMilliseconds(i * 20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            sb.Append(ts).Append(" INFO redhex_gpu::host: 45 fps, 22.2 ms/frame, drawn 5000, dropped ")
              .Append(i % 10).AppendLine(" draws");
        }
        File.WriteAllText(logPath, sb.ToString());

        var outBase = Path.Combine(_root, "summary-large");
        var args = MeasureScriptRunner.Arguments(script!, "perf", outBase, 0, log: logPath);
        var (code, output) = await MeasureScriptRunner.RunAsync(script!, args, dir.FullName, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("[stage] log-read", output);
        Assert.Contains("[stage] log-stats", output);
        Assert.Contains("[stage] write-summary", output);
        Assert.True(File.Exists(outBase + ".md"));
        Assert.True(File.Exists(outBase + "-log.csv"));
    }
}
