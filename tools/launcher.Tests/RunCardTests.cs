using System.IO;
using System.Text.Json;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The run card: identity, conditions, and the environment diff. Every case
/// writes into a temporary folder, so no real run folder is touched.
/// </summary>
public class RunCardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-runcard-" + Guid.NewGuid().ToString("n"));

    public RunCardTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Dictionary<string, string> BaseEnv() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["REDHEX_VSYNC"] = "0",
        ["REDHEX_ALLOW_TEARING"] = "1",
        ["REDHEX_FILE_PHYSICAL"] = "auto",
        ["REDHEX_SCALAR_SPLITS"] = "0",
        ["REDHEX_FIDELITYFX_FRAMEGEN"] = "0"
    };

    private static RunCard SampleCard(string folder) => new(
        Id: "20261201-094107-a1b2c3",
        Folder: folder,
        CreatedUtc: new DateTimeOffset(2026, 12, 1, 9, 41, 7, TimeSpan.Zero),
        RuntimeSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RuntimeVersion: "redhex 13.0.0",
        LauncherVersion: "1.0.0",
        Profile: "safe",
        Tier: "8-12 GB VRAM",
        Console: "series-s",
        FrameGen: false,
        Configuration: RunConfiguration.A,
        EffectiveEnvDiff: new Dictionary<string, string> { ["REDHEX_VSYNC"] = "1" },
        UserOverrides: new Dictionary<string, string> { ["REDHEX_PIPELINE_WORKERS"] = "2" },
        Hardware: new RunHardware("AMD Radeon RX 9070 XT", 16.0, "32.0.21001.7005", "Sample CPU", 16, 32.0, 32768, 24.5),
        Preflight: new PreflightRecord("clean", false, Array.Empty<string>(), Array.Empty<string>()),
        LogFile: null,
        FrameTimesFile: null);

    // ---- run ids ---------------------------------------------------------

    [Fact]
    public void The_run_id_is_sortable_to_the_second_plus_a_short_tail()
    {
        var id = RunCard.NewId(new DateTimeOffset(2026, 12, 1, 9, 41, 7, TimeSpan.Zero), () => "a1b2c3");
        Assert.Equal("20261201-094107-a1b2c3", id);
    }

    [Fact]
    public void Two_ids_in_the_same_second_differ()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 41, 7, TimeSpan.Zero);
        Assert.NotEqual(RunCard.NewId(now), RunCard.NewId(now));
    }

    [Fact]
    public void The_run_folder_lives_under_runs_in_the_runtime_folder()
    {
        Assert.Equal(Path.Combine(_root, "runs", "id-1"), RunCardWriter.CreateRunFolder(_root, "id-1"));
        Assert.True(Directory.Exists(Path.Combine(_root, "runs", "id-1")));
    }

    // ---- environment diff ------------------------------------------------

    [Fact]
    public void An_identical_environment_produces_an_empty_diff()
    {
        var env = BaseEnv();
        Assert.Empty(RunCardWriter.Diff(env, new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Only_the_changed_keys_appear_in_the_diff()
    {
        var effective = new Dictionary<string, string>(BaseEnv(), StringComparer.OrdinalIgnoreCase)
        {
            ["REDHEX_VSYNC"] = "1",
            ["REDHEX_ALLOW_TEARING"] = "0"
        };

        var diff = RunCardWriter.Diff(BaseEnv(), effective);
        Assert.Equal(new[] { "REDHEX_ALLOW_TEARING", "REDHEX_VSYNC" }, diff.Keys);
        Assert.Equal("1", diff["REDHEX_VSYNC"]);
    }

    [Fact]
    public void An_added_key_appears_with_its_value()
    {
        var effective = new Dictionary<string, string>(BaseEnv(), StringComparer.OrdinalIgnoreCase)
        {
            ["REDHEX_PORT_CBV"] = "1"
        };

        var diff = RunCardWriter.Diff(BaseEnv(), effective);
        Assert.Equal("1", diff["REDHEX_PORT_CBV"]);
    }

    [Fact]
    public void A_dropped_key_appears_as_unset_because_unsetting_can_change_behaviour()
    {
        var effective = new Dictionary<string, string>(BaseEnv(), StringComparer.OrdinalIgnoreCase);
        effective.Remove("REDHEX_ALLOW_TEARING");

        var diff = RunCardWriter.Diff(BaseEnv(), effective);
        Assert.Equal("(unset)", diff["REDHEX_ALLOW_TEARING"]);
    }

    [Fact]
    public void The_diff_is_case_insensitive_on_key_names()
    {
        var effective = new Dictionary<string, string>(BaseEnv(), StringComparer.OrdinalIgnoreCase);
        effective.Remove("REDHEX_VSYNC");
        effective["redhex_vsync"] = "1";

        var diff = RunCardWriter.Diff(BaseEnv(), effective);
        Assert.Single(diff);
        Assert.Equal("1", diff["REDHEX_VSYNC"]);
    }

    [Fact]
    public void The_diff_is_sorted_so_two_cards_compare_by_eye()
    {
        var effective = new Dictionary<string, string>(BaseEnv(), StringComparer.OrdinalIgnoreCase)
        {
            ["REDHEX_ZZZ_LAST"] = "1",
            ["REDHEX_AAA_FIRST"] = "1"
        };
        var keys = RunCardWriter.Diff(BaseEnv(), effective).Keys.ToList();
        Assert.True(keys.SequenceEqual(keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)));
    }

    // ---- the file --------------------------------------------------------

    [Fact]
    public void The_card_is_written_as_utf8_without_bom()
    {
        var folder = RunCardWriter.CreateRunFolder(_root, "id-1");
        var path = RunCardWriter.Write(SampleCard(folder));

        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal(Path.Combine(folder, "run.json"), path);
    }

    [Fact]
    public void The_card_carries_every_field_the_report_needs()
    {
        var folder = RunCardWriter.CreateRunFolder(_root, "id-2");
        var path = RunCardWriter.Write(SampleCard(folder));

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;

        Assert.Equal("redhex-run-card", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("format_version").GetInt32());
        Assert.Equal("2026-12-01T09:41:07Z", root.GetProperty("created_utc").GetString());
        Assert.Equal("A", root.GetProperty("launch").GetProperty("configuration").GetString());
        Assert.Equal("safe", root.GetProperty("launch").GetProperty("profile").GetString());
        Assert.Equal("series-s", root.GetProperty("launch").GetProperty("console").GetString());
        Assert.False(root.GetProperty("launch").GetProperty("framegen").GetBoolean());
        Assert.Equal("1", root.GetProperty("env_diff").GetProperty("REDHEX_VSYNC").GetString());
        Assert.Equal("2", root.GetProperty("user_overrides").GetProperty("REDHEX_PIPELINE_WORKERS").GetString());
        Assert.Equal(16.0, root.GetProperty("hardware").GetProperty("vram_gb").GetDouble());
        Assert.Equal("clean", root.GetProperty("preflight").GetProperty("result").GetString());
        Assert.Equal(64, root.GetProperty("runtime").GetProperty("sha256").GetString()!.Length);
    }

    [Fact]
    public void The_card_strips_a_user_path_from_a_value_it_carries()
    {
        var card = SampleCard(RunCardWriter.CreateRunFolder(_root, "id-3")) with
        {
            EffectiveEnvDiff = new Dictionary<string, string>
            {
                ["REDHEX_GAME_DIR"] = @"C:\Users\RealPerson\Games\Sample"
            }
        };

        var path = RunCardWriter.Write(card);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("RealPerson", text);

        using var doc = JsonDocument.Parse(text);
        Assert.Equal(
            @"C:\Users\<USER>\Games\Sample",
            doc.RootElement.GetProperty("env_diff").GetProperty("REDHEX_GAME_DIR").GetString());
    }

    [Fact]
    public void The_card_records_whether_a_red_row_was_overridden()
    {
        var report = Preflight.Evaluate(new PreflightFacts(
            HasAvx2: false, CpuName: "c", HasAmd: true, HasRdna1OrOlder: false,
            GpuName: "g", DriverVersion: "d", DriverDate: "",
            CommitLimitBytes: 64UL << 30, CommitAvailableBytes: 32UL << 30, PagefileAllocatedMb: 1,
            ShaderCache: ShaderCacheState.Warm, RuntimeSha256: "h",
            RunningHeavyProcesses: Array.Empty<string>(),
            GameModeEnabled: true, HagsEnabled: true,
            RuntimeFiles: RuntimeFilesState.Verified, RuntimeFilesDetail: "ok", RootDir: _root));

        var overridden = RunCardWriter.RecordPreflight(report, overridden: true);
        Assert.Equal("overridden", overridden.Result);
        Assert.True(overridden.Overridden);
        Assert.Contains(Preflight.RowCpu, overridden.RedRows);
    }

    [Fact]
    public void A_clean_report_is_recorded_as_clean_and_not_overridden()
    {
        var report = Preflight.Evaluate(new PreflightFacts(
            HasAvx2: true, CpuName: "c", HasAmd: true, HasRdna1OrOlder: false,
            GpuName: "g", DriverVersion: "d", DriverDate: "",
            CommitLimitBytes: 64UL << 30, CommitAvailableBytes: 32UL << 30, PagefileAllocatedMb: 1,
            ShaderCache: ShaderCacheState.Warm, RuntimeSha256: "h",
            RunningHeavyProcesses: Array.Empty<string>(),
            GameModeEnabled: true, HagsEnabled: true,
            RuntimeFiles: RuntimeFilesState.Verified, RuntimeFilesDetail: "ok", RootDir: _root));

        var record = RunCardWriter.RecordPreflight(report, overridden: true);
        Assert.Equal("clean", record.Result);
        Assert.False(record.Overridden, "an override tick on a clean checklist means nothing");
    }

    [Fact]
    public void A_missing_runtime_exe_reports_an_unreported_version_instead_of_starting_it()
    {
        Assert.Equal("unreported", RunCardWriter.RuntimeVersion(_root));
    }

    [Fact]
    public void The_card_records_customizer_flag_and_overrides_diff()
    {
        var folder = RunCardWriter.CreateRunFolder(_root, "id-custom");
        var card = SampleCard(folder) with
        {
            Customized = true,
            CustomOverridesDiff = new Dictionary<string, string>
            {
                ["REDHEX_THIN_THREADS"] = "2",
                ["REDHEX_GAME_DIR"] = @"C:\Users\RealPerson\Games\Sample"
            }
        };

        var path = RunCardWriter.Write(card);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var launch = doc.RootElement.GetProperty("launch");
        Assert.True(launch.GetProperty("customized").GetBoolean());
        var overrides = launch.GetProperty("custom_overrides");
        Assert.Equal("2", overrides.GetProperty("REDHEX_THIN_THREADS").GetString());
        Assert.Equal(@"C:\Users\<USER>\Games\Sample", overrides.GetProperty("REDHEX_GAME_DIR").GetString());
    }

    [Fact]
    public void The_launcher_version_is_not_blank()
    {
        Assert.False(string.IsNullOrWhiteSpace(RunCardWriter.LauncherVersion()));
    }
}
