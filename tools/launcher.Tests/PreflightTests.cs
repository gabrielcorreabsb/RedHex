using System.Globalization;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The checklist rules. These pin the UI culture to English because the
/// launcher ships an English default and the assertions read the hint text;
/// a separate test covers the pt-BR file having the same keys.
/// </summary>
public class PreflightTests
{
    public PreflightTests() => UseEnglish();

    internal static void UseEnglish()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        CultureInfo.CurrentCulture = new CultureInfo("en");
    }

    private static PreflightFacts Facts(
        bool hasAvx2 = true,
        bool hasAmd = true,
        bool rdna1 = false,
        string driver = "32.0.21001.7005",
        ulong commit = 64UL * 1024 * 1024 * 1024,
        ulong available = 32UL * 1024 * 1024 * 1024,
        ShaderCacheState cache = ShaderCacheState.Warm,
        string[]? running = null,
        bool? gameMode = true,
        bool? hags = true,
        RuntimeFilesState files = RuntimeFilesState.Verified)
    {
        return new PreflightFacts(
            HasAvx2: hasAvx2,
            CpuName: "Sample CPU 8C/16T",
            HasAmd: hasAmd,
            HasRdna1OrOlder: rdna1,
            GpuName: "AMD Radeon RX 9070 XT",
            DriverVersion: driver,
            DriverDate: "2026-11-14",
            CommitLimitBytes: commit,
            CommitAvailableBytes: available,
            PagefileAllocatedMb: 32768,
            ShaderCache: cache,
            RuntimeSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            RunningHeavyProcesses: running ?? Array.Empty<string>(),
            GameModeEnabled: gameMode,
            HagsEnabled: hags,
            RuntimeFiles: files,
            RuntimeFilesDetail: "fixture",
            RootDir: @"X:\runtime");
    }

    private static PreflightRow Row(PreflightReport report, string id) =>
        report.Rows.Single(r => r.Id == id);

    [Fact]
    public void Every_checklist_fact_produces_exactly_one_row()
    {
        var report = Preflight.Evaluate(Facts());
        Assert.Equal(8, report.Rows.Count);
        Assert.Equal(
            new[]
            {
                Preflight.RowCpu, Preflight.RowGpu, Preflight.RowReBar, Preflight.RowMemory,
                Preflight.RowShaderCache, Preflight.RowProcesses, Preflight.RowGameMode, Preflight.RowRuntimeFiles
            },
            report.Rows.Select(r => r.Id));
    }

    [Fact]
    public void Profile_row_appears_when_specified_and_flags_customizer_as_amber_info()
    {
        var clean = Preflight.Evaluate(Facts() with { ActiveProfile = "balanced", Customized = false });
        var cleanRow = Row(clean, Preflight.RowProfile);
        Assert.Equal(PreflightSeverity.Green, cleanRow.Severity);
        Assert.True(cleanRow.Informational);
        Assert.Equal("balanced", cleanRow.Detail);

        var custom = Preflight.Evaluate(Facts() with { ActiveProfile = "balanced", Customized = true });
        var customRow = Row(custom, Preflight.RowProfile);
        Assert.Equal(PreflightSeverity.Amber, customRow.Severity);
        Assert.True(customRow.Informational);
        Assert.Equal("balanced + custom", customRow.Detail);
        Assert.False(custom.BlocksLaunch(false));
    }

    [Fact]
    public void Vram_budget_row_warns_amber_when_other_apps_hold_more_than_1_5_gb()
    {
        var clean = Preflight.Evaluate(Facts() with
        {
            DedicatedVramGb = 16.0,
            DxgiBudgetGb = 15.2,
            DxgiCurrentUsageGb = 0.0
        });
        var cleanRow = Row(clean, Preflight.RowVramBudget);
        Assert.Equal(PreflightSeverity.Green, cleanRow.Severity);

        var tightBudget = Preflight.Evaluate(Facts() with
        {
            DedicatedVramGb = 16.0,
            DxgiBudgetGb = 13.8,
            DxgiCurrentUsageGb = 0.0
        });
        var tightRow = Row(tightBudget, Preflight.RowVramBudget);
        Assert.Equal(PreflightSeverity.Amber, tightRow.Severity);
        Assert.False(tightBudget.BlocksLaunch(false));

        var highUsage = Preflight.Evaluate(Facts() with
        {
            DedicatedVramGb = 16.0,
            DxgiBudgetGb = 15.5,
            DxgiCurrentUsageGb = 2.0
        });
        Assert.Equal(PreflightSeverity.Amber, Row(highUsage, Preflight.RowVramBudget).Severity);
    }

    [Fact]
    public void Every_row_carries_a_one_line_hint()
    {
        var report = Preflight.Evaluate(Facts(hasAvx2: false, hasAmd: false, running: new[] { "redhex.exe" }));
        foreach (var row in report.Rows)
        {
            Assert.False(string.IsNullOrWhiteSpace(row.Hint), $"{row.Id} has no hint");
            Assert.DoesNotContain("\n", row.Hint);
        }
    }

    [Fact]
    public void A_clean_machine_does_not_block_and_reads_as_clean()
    {
        var report = Preflight.Evaluate(Facts());
        Assert.False(report.HasRed);
        Assert.False(report.BlocksLaunch(overrideTick: false));
        // ReBAR is always "unknown" and Game Mode only informs, so neither can
        // stop a checklist from being clean.
        Assert.True(report.IsClean);
        Assert.Equal("All rows green. This run is valid for measurements.", report.Summary(false));
    }

    [Fact]
    public void Missing_avx2_is_red_and_blocks_launch_until_the_override()
    {
        var report = Preflight.Evaluate(Facts(hasAvx2: false));
        Assert.Equal(PreflightSeverity.Red, Row(report, Preflight.RowCpu).Severity);
        Assert.True(report.HasRed);
        Assert.True(report.BlocksLaunch(overrideTick: false));
        Assert.False(report.BlocksLaunch(overrideTick: true));
        Assert.Contains(Preflight.RowCpu, report.BlockingIds);
    }

    [Fact]
    public void Non_amd_gpu_blocks_and_points_at_the_fork()
    {
        var report = Preflight.Evaluate(Facts(hasAmd: false));
        var row = Row(report, Preflight.RowGpu);
        Assert.Equal(PreflightSeverity.Red, row.Severity);
        Assert.Contains("NVIDIA fork", row.Hint);
    }

    [Fact]
    public void Rdna1_blocks_with_the_mesh_shader_reason()
    {
        var row = Row(Preflight.Evaluate(Facts(rdna1: true)), Preflight.RowGpu);
        Assert.Equal(PreflightSeverity.Red, row.Severity);
        Assert.Contains("mesh shaders", row.Hint);
    }

    [Fact]
    public void Amd_gpu_without_a_driver_version_is_amber_not_red()
    {
        var row = Row(Preflight.Evaluate(Facts(driver: "")), Preflight.RowGpu);
        Assert.Equal(PreflightSeverity.Amber, row.Severity);
        Assert.Contains("driver not reported", row.Detail);
    }

    [Fact]
    public void Resizable_bar_is_reported_unknown_never_guessed()
    {
        var row = Row(Preflight.Evaluate(Facts()), Preflight.RowReBar);
        Assert.Equal(PreflightSeverity.Amber, row.Severity);
        Assert.Equal("unknown", row.Detail);
        Assert.True(row.Informational);
        Assert.Contains("without guessing", row.Hint);
    }

    // 16 GB floor, from the spec: amber while commit limit minus committed is under 16 GB.
    [Theory]
    [InlineData(16.0, PreflightSeverity.Green)]   // exactly at the floor
    [InlineData(16.1, PreflightSeverity.Green)]
    [InlineData(15.9, PreflightSeverity.Amber)]
    [InlineData(8.0, PreflightSeverity.Amber)]
    [InlineData(0.0, PreflightSeverity.Amber)]
    public void Commit_floor_is_sixteen_gigabytes(double headroomGb, PreflightSeverity expected)
    {
        var bytes = (ulong)(headroomGb * 1024 * 1024 * 1024);
        var report = Preflight.Evaluate(Facts(commit: 64UL * 1024 * 1024 * 1024, available: bytes));
        Assert.Equal(expected, Row(report, Preflight.RowMemory).Severity);
    }

    [Fact]
    public void Commit_headroom_never_goes_negative_on_a_nonsense_limit()
    {
        var facts = Facts(commit: 4UL * 1024 * 1024 * 1024, available: 8UL * 1024 * 1024 * 1024);
        Assert.Equal(0UL, facts.CommitHeadroomBytes);
    }

    [Fact]
    public void A_low_commit_warning_does_not_block_a_launch()
    {
        var report = Preflight.Evaluate(Facts(commit: 32UL * 1024 * 1024 * 1024, available: 4UL * 1024 * 1024 * 1024));
        Assert.Equal(PreflightSeverity.Amber, Row(report, Preflight.RowMemory).Severity);
        Assert.False(report.HasRed);
        Assert.False(report.BlocksLaunch(overrideTick: false));
    }

    [Theory]
    [InlineData(ShaderCacheState.Warm, PreflightSeverity.Green)]
    [InlineData(ShaderCacheState.Stale, PreflightSeverity.Amber)]
    [InlineData(ShaderCacheState.Cold, PreflightSeverity.Amber)]
    public void Shader_cache_state_drives_the_row(ShaderCacheState state, PreflightSeverity expected)
    {
        var report = Preflight.Evaluate(Facts(cache: state));
        var row = Row(report, Preflight.RowShaderCache);
        Assert.Equal(expected, row.Severity);
        if (state == ShaderCacheState.Stale) Assert.Contains("another build", row.Detail);
    }

    [Fact]
    public void A_running_heavy_process_blocks_launch_and_is_named()
    {
        var report = Preflight.Evaluate(Facts(running: new[] { "redhex.exe", "cargo.exe" }));
        var row = Row(report, Preflight.RowProcesses);
        Assert.Equal(PreflightSeverity.Red, row.Severity);
        Assert.Contains("redhex.exe", row.Hint);
        Assert.Contains("cargo.exe", row.Hint);
        Assert.Contains("heavy.lock", row.Hint);
    }

    [Theory]
    [InlineData(RuntimeFilesState.Verified, PreflightSeverity.Green)]
    [InlineData(RuntimeFilesState.Unverified, PreflightSeverity.Amber)]
    [InlineData(RuntimeFilesState.Missing, PreflightSeverity.Red)]
    [InlineData(RuntimeFilesState.Mismatch, PreflightSeverity.Red)]
    public void Runtime_file_state_maps_to_a_severity(RuntimeFilesState state, PreflightSeverity expected)
    {
        var report = Preflight.Evaluate(Facts(files: state));
        Assert.Equal(expected, Row(report, Preflight.RowRuntimeFiles).Severity);
    }

    [Fact]
    public void Game_mode_row_is_informational_and_never_blocks()
    {
        var report = Preflight.Evaluate(Facts(gameMode: false, hags: false));
        var row = Row(report, Preflight.RowGameMode);
        Assert.Equal(PreflightSeverity.Amber, row.Severity);
        Assert.True(row.Informational);
        Assert.False(report.HasRed);
        Assert.True(report.IsClean, "an informational amber row must not make the run unclean");
    }

    [Fact]
    public void Unreadable_registry_states_read_as_unknown()
    {
        var report = Preflight.Evaluate(Facts(gameMode: null, hags: null));
        Assert.Contains("unreadable", Row(report, Preflight.RowGameMode).Detail);
    }

    [Fact]
    public void The_heavy_process_list_is_the_one_the_spec_names()
    {
        Assert.Equal(new[] { "redhex", "cargo", "rustc" }, Preflight.HeavyProcessNames);
    }
}
