using System.IO;
using System.IO.Compression;
using System.Text;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

public class LauncherParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-parity-" + Guid.NewGuid().ToString("n"));

    public LauncherParityTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, StoragePaths.FileName), "CacheDir=cache\nDataDir=data\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static HardwareReport MakeHw(
        string gpu = "AMD Radeon RX 9070 XT",
        double vramGb = 16.0,
        double ramGb = 32.0,
        int threads = 16) =>
        new("Windows 11", "AMD Ryzen 7 7800X3D", threads, true, gpu, vramGb, "25.3.1",
            true, false, false, ramGb, 24.0, 4096, 4096, "off",
            "balanced", true, false, "ok", "OK", "", null, null);

    [Fact]
    public void FindRootDir_resolves_checkout_from_nested_bin_and_release_folder()
    {
        File.WriteAllText(Path.Combine(_root, ".redhex-root"), "root");
        var nestedBin = Path.Combine(_root, "tools", "launcher", "bin", "Release", "net8.0-windows", "win-x64");
        Directory.CreateDirectory(nestedBin);
        Assert.Equal(_root, ConfigStore.FindRootDir(nestedBin));

        var releaseDir = Path.Combine(_root, "release");
        Directory.CreateDirectory(releaseDir);
        File.WriteAllText(Path.Combine(releaseDir, "RedHex Launcher.cmd"), "@echo off");
        Assert.Equal(_root, ConfigStore.FindRootDir(releaseDir));
    }

    [Fact]
    public void RuntimeExePath_prefers_direct_then_override_then_cargo_target()
    {
        File.WriteAllText(Path.Combine(_root, ".redhex-root"), "root");
        var targetRelease = Path.Combine(_root, "target", "release");
        Directory.CreateDirectory(targetRelease);
        var cargoExe = Path.Combine(targetRelease, "redhex.exe");
        File.WriteAllText(cargoExe, "mz");

        Assert.Equal(cargoExe, ProcessRunner.RuntimeExePath(_root));

        var customDir = Path.Combine(_root, "custom-bin");
        Directory.CreateDirectory(customDir);
        var overrideExe = Path.Combine(customDir, "redhex.exe");
        File.WriteAllText(overrideExe, "mz");
        ConfigStore.WriteRuntimeExeOverride(_root, overrideExe);
        Assert.Equal(overrideExe, ProcessRunner.RuntimeExePath(_root));

        var directExe = Path.Combine(_root, "redhex.exe");
        File.WriteAllText(directExe, "mz");
        Assert.Equal(directExe, ProcessRunner.RuntimeExePath(_root));
    }

    [Fact]
    public void D3D12CorePath_and_FidelityFxDir_resolve_in_checkout_layout()
    {
        File.WriteAllText(Path.Combine(_root, ".redhex-root"), "root");
        var targetRelease = Path.Combine(_root, "target", "release");
        Directory.CreateDirectory(Path.Combine(targetRelease, "D3D12"));
        File.WriteAllText(Path.Combine(targetRelease, "redhex.exe"), "mz");
        var d3d = Path.Combine(targetRelease, "D3D12", "D3D12Core.dll");
        File.WriteAllText(d3d, "dll");

        var ffxDir = Path.Combine(_root, "fidelityfx");
        Directory.CreateDirectory(ffxDir);
        File.WriteAllText(Path.Combine(ffxDir, "amd_fidelityfx_upscaler_dx12.dll"), "dll");

        Assert.Equal(d3d, ProcessRunner.D3D12CorePath(_root));
        Assert.Equal(ffxDir, ProcessRunner.FidelityFxDir(_root));
        Assert.True(ConfigStore.ValidateRuntimeFolder(_root).Ok);
    }

    [Fact]
    public void ReadTitleInfo_and_AutoDetectGameExe_read_MicrosoftGameConfig_and_redhex_ini()
    {
        var gameDir = Path.Combine(_root, "MyGame");
        Directory.CreateDirectory(gameDir);
        var gameExe = Path.Combine(gameDir, "TitleApp.exe");
        File.WriteAllText(gameExe, "exe");
        File.WriteAllText(Path.Combine(gameDir, "MicrosoftGame.Config"),
            """
            <Game>
              <TitleId>41A2B3C4</TitleId>
              <ExecutableList>
                <Executable Name="TitleApp.exe" />
              </ExecutableList>
            </Game>
            """);

        var info = ConfigStore.ReadTitleInfo(gameDir);
        Assert.NotNull(info);
        Assert.Equal("TitleApp.exe", info!.ExeName);
        Assert.Equal("41A2B3C4", info.TitleId);
        Assert.Equal(gameExe, info.ExeFullPath);

        File.WriteAllText(Path.Combine(_root, "redhex.ini"), $"GameDir={gameDir}\r\n");
        Assert.Equal(gameExe, ConfigStore.AutoDetectGameExe(_root));
        Assert.Equal(gameExe, ConfigStore.ResolveGameExeInput(gameDir));
    }

    [Fact]
    public void ReadRedHexIniPrefs_imports_settings_and_legacy_framegen()
    {
        File.WriteAllText(Path.Combine(_root, "redhex.ini"),
            """
            Quality=Medium
            Resolution=1440p
            Console=Series X (heavier)
            FrameRate=Locked 30 + Frame Gen
            RayTracing=Software
            Window=Windowed
            Overlay=On
            Mouse=Off
            Performance=On
            Upscaler=FSR 3
            UpscaleQuality=Quality
            FrameGen=Off
            Precompile=Off
            Ultrawide=Off
            Extra=REDHEX_LOG=debug;MIMALLOC_VERBOSE=1
            """);

        var prefs = ConfigStore.ReadPrefs(_root, MakeHw());
        Assert.Equal("medium", prefs.Quality);
        Assert.Equal("1440p", prefs.Resolution);
        Assert.Equal("series-x", prefs.Console);
        Assert.Equal("locked30", prefs.FrameRate);
        Assert.True(prefs.FrameGen);
        Assert.Equal("software", prefs.RayTracing);
        Assert.Equal("windowed", prefs.WindowMode);
        Assert.True(prefs.OverlayAtStart);
        Assert.False(prefs.MouseKeyboard);
        Assert.True(prefs.PerformanceMode);
        Assert.Equal("fsr3", prefs.Upscaler);
        Assert.Equal("quality", prefs.UpscaleQuality);
        Assert.False(prefs.PrecompileBeforeLaunch);
        Assert.Equal("off", prefs.Ultrawide);
        Assert.Equal("REDHEX_LOG=debug;MIMALLOC_VERBOSE=1", prefs.ExtraSwitches);
    }

    [Fact]
    public void CustomOverrides_round_trip_to_disk()
    {
        var custom = new CustomOverrides
        {
            Customized = true,
            VSync = true,
            AllowTearing = false,
            OverlayCorner = "bottom-left",
            ThinThreads = 8,
            PipelineWaitMs = 24,
            ExperimentalCbv = true
        };
        ConfigStore.WriteCustomOverrides(_root, custom);
        var loaded = ConfigStore.ReadCustomOverrides(_root);

        Assert.True(loaded.Customized);
        Assert.True(loaded.VSync);
        Assert.False(loaded.AllowTearing);
        Assert.Equal("bottom-left", loaded.OverlayCorner);
        Assert.Equal(8, loaded.ThinThreads);
        Assert.Equal(24, loaded.PipelineWaitMs);
        Assert.True(loaded.ExperimentalCbv);
    }

    [Fact]
    public void Partial_custom_overrides_only_change_modified_fields_and_round_trip()
    {
        var prefs = new LauncherPrefs("balanced", FrameGen: true, SkipIntro: true);
        var hw = new HardwareReport(
            OsCaption: "Windows 11", CpuName: "Test CPU", LogicalCores: 16, HasAvx2: true,
            PrimaryGpu: "AMD Radeon RX 9070 XT", VramGb: 16.0, GpuDriver: "26.1.1",
            HasAmd: true, HasNvidiaOnly: false, HasRdna1OrOlder: false,
            RamGb: 32.0, FreeVirtualGb: 28.0, PagefileAllocatedMb: 16384, PagefilePeakMb: 0,
            SmartAppControlState: "off", SuggestedProfile: "balanced", SuggestedFrameGen: true,
            LaunchBlocked: false, BannerSeverity: "ok", BannerHeadline: "ok", BannerDetail: "",
            ExternalLinkUrl: null, ExternalLinkLabel: null);

        var baseline = EnvCatalog.ResolveLaunchPlan(_root, _root, prefs, custom: null, hw).Env;

        var custom = new CustomOverrides
        {
            Customized = true,
            OverlayCorner = "bottom-right",
            SetFields = new HashSet<string>(StringComparer.Ordinal) { nameof(CustomOverrides.OverlayCorner) }
        };
        ConfigStore.WriteCustomOverrides(_root, custom);
        var loaded = ConfigStore.ReadCustomOverrides(_root);

        Assert.NotNull(loaded.SetFields);
        Assert.Single(loaded.SetFields!);
        Assert.Contains(nameof(CustomOverrides.OverlayCorner), loaded.SetFields!);

        var patched = EnvCatalog.ResolveLaunchPlan(_root, _root, prefs, loaded, hw).Env;
        Assert.Equal("bottom-right", patched["REDHEX_PANEL_POS"]);
        Assert.Equal(baseline["REDHEX_THIN_THREADS"], patched["REDHEX_THIN_THREADS"]);
        Assert.Equal(baseline["REDHEX_FILE_PHYSICAL"], patched["REDHEX_FILE_PHYSICAL"]);
        Assert.Equal(baseline.GetValueOrDefault("REDHEX_PORT_CBV"), patched.GetValueOrDefault("REDHEX_PORT_CBV"));
        Assert.Equal(baseline.GetValueOrDefault("REDHEX_LANE_CORE"), patched.GetValueOrDefault("REDHEX_LANE_CORE"));
        Assert.Equal(baseline.GetValueOrDefault("REDHEX_HEAP_RECHECK"), patched.GetValueOrDefault("REDHEX_HEAP_RECHECK"));
    }

    [Fact]
    public void ExtraSwitches_parse_and_override_with_highest_precedence()
    {
        var prefs = new LauncherPrefs(
            "balanced",
            FrameGen: true,
            SkipIntro: false,
            ExtraSwitches: "REDHEX_COMPUTE_WAIT_MS=7777;MIMALLOC_PURGE_DELAY=5;BAD_TOKEN=1");

        var plan = EnvCatalog.ResolveLaunchPlan(_root, @"G:\game", prefs, null, MakeHw(), allowResolutionMod: false);
        Assert.Equal("7777", plan.Env["REDHEX_COMPUTE_WAIT_MS"]);
        Assert.Equal("5", plan.Env["MIMALLOC_PURGE_DELAY"]);
        Assert.False(plan.Env.ContainsKey("BAD_TOKEN"));
        Assert.Single(plan.InvalidExtraTokens);
        Assert.Equal("BAD_TOKEN=1", plan.InvalidExtraTokens[0]);
    }

    [Fact]
    public void ResolveLaunchPlan_applies_hardware_tiers_switches_and_performance_mode()
    {
        var hwHigh = MakeHw("AMD Radeon RX 9070 XT", vramGb: 16.0, ramGb: 32.0, threads: 16);
        var prefsHigh = new LauncherPrefs(
            "balanced", FrameGen: true, SkipIntro: false,
            Console: "auto", FrameRate: "uncapped", RayTracing: "software",
            WindowMode: "windowed", MouseKeyboard: false, OverlayAtStart: false);

        var planHigh = EnvCatalog.ResolveLaunchPlan(
            _root, @"G:\game", prefsHigh, null, hwHigh, allowResolutionMod: true, screenSize: (1920, 1080));

        Assert.Equal("series-s", planHigh.Console);
        Assert.Equal("0", planHigh.Env["REDHEX_FSR_4K"]);
        Assert.Equal("4", planHigh.Env["REDHEX_FIDELITYFX_FRAMEGEN"]);
        Assert.Equal("16.667", planHigh.Env["REDHEX_FRAME_INTERVAL_MS"]);
        Assert.Equal("1", planHigh.Env["REDHEX_BVH_BUILDER"]);
        Assert.Equal("windowed", planHigh.Env["REDHEX_WINDOW_MODE"]);
        Assert.Equal("0", planHigh.Env["REDHEX_KBM_PC"]);
        Assert.Equal("0", planHigh.Env["REDHEX_PANEL"]);
        Assert.Equal("8", planHigh.Env["REDHEX_THIN_THREADS"]);
        Assert.Equal("0", planHigh.Env["REDHEX_FILE_PHYSICAL"]);
        Assert.False(planHigh.NeedsResolutionMod);

        // Series X + Performance Mode disables FSR 4K & FrameGen on Series X.
        var prefsSeriesXPerf = new LauncherPrefs(
            "balanced", FrameGen: true, SkipIntro: false,
            Console: "series-x", UpscaleQuality: "quality", PerformanceMode: true);
        var planPerf = EnvCatalog.ResolveLaunchPlan(
            _root, @"G:\game", prefsSeriesXPerf, null, hwHigh, allowResolutionMod: true, screenSize: (1920, 1080));

        Assert.Equal("series-x", planPerf.Console);
        Assert.Equal("0", planPerf.Env["REDHEX_FSR_4K"]);
        Assert.Equal("0", planPerf.Env["REDHEX_FIDELITYFX_FRAMEGEN"]);
        Assert.Equal("512", planPerf.Env["REDHEX_TEXTURE_MAX"]);

        // Ultrawide screen triggers VI-Ultrawide mod and disables PC FG.
        var planUw = EnvCatalog.ResolveLaunchPlan(
            _root, @"G:\game", new LauncherPrefs("balanced", true, false), null, hwHigh,
            allowResolutionMod: true, screenSize: (3440, 1440));
        Assert.True(planUw.NeedsResolutionMod);
        Assert.Equal("3440x1440", planUw.ResolutionModSize);
        Assert.Equal("3440x1440", planUw.Env["REDHEX_DISPLAY_MODE"]);
        Assert.Equal(ResolutionModService.UwDllPath(_root), planUw.Env["REDHEX_ULTRAWIDE_DLL"]);
        Assert.Equal("0", planUw.Env["REDHEX_FIDELITYFX_FRAMEGEN"]);

        // Low-RAM host gets file-backed physical memory and lean pools.
        var hwLow = MakeHw("AMD Radeon RX 7600", vramGb: 8.0, ramGb: 16.0, threads: 12);
        var planLow = EnvCatalog.ResolveLaunchPlan(
            _root, @"G:\game", new LauncherPrefs("balanced", false, false), null, hwLow, allowResolutionMod: false);
        Assert.Equal("1", planLow.Env["REDHEX_FILE_PHYSICAL"]);
        Assert.Equal("512", planLow.Env["REDHEX_TEXTURE_MAX"]);
        Assert.Equal("33.333", planLow.Env["REDHEX_FRAME_INTERVAL_MS"]);
    }

    [Fact]
    public void ResolutionModService_widescreen_and_uw_options_ini_preserve_other_settings()
    {
        Assert.True(ResolutionModService.IsWideScreen(3440, 1440));
        Assert.False(ResolutionModService.IsWideScreen(2560, 1440));

        var uwDir = ResolutionModService.UwDir(_root);
        Directory.CreateDirectory(uwDir);
        File.WriteAllText(Path.Combine(uwDir, "uw-options.ini"),
            "fov_scale = 1.15\r\nauto_res = true\r\nres_x = 1920\r\n");

        ResolutionModService.UpdateUwOptionsIni(uwDir, "3440x1440");
        var text = File.ReadAllText(Path.Combine(uwDir, "uw-options.ini"));
        Assert.Contains("fov_scale = 1.15", text);
        Assert.Contains("auto_res = false", text);
        Assert.Contains("res_x = 3440", text);
        Assert.Contains("res_y = 1440", text);
    }

    [Fact]
    public void ResetShaders_moves_cache_and_keeps_only_newest_backup()
    {
        var cacheDir = StoragePaths.CacheDir(_root);
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "shader.bin"), "data");

        var old1 = Path.Combine(_root, "cache-old-20260101-010101");
        var old2 = Path.Combine(_root, "cache-old-20260201-010101");
        Directory.CreateDirectory(old1);
        Directory.CreateDirectory(old2);

        var res = ProcessRunner.ResetShaders(_root);
        Assert.True(res.Ok, res.Message);
        Assert.False(Directory.Exists(cacheDir));
        var backups = Directory.GetDirectories(_root, "cache-old-*");
        Assert.Single(backups);
        Assert.False(Directory.Exists(old1));
        Assert.False(Directory.Exists(old2));
    }

    [Fact]
    public void ImportSaveZip_extracts_slots_and_storage_and_backs_up_existing()
    {
        const string titleId = "41A2B3C4";
        var dataDir = StoragePaths.DataDir(_root);
        var slot = SaveImportService.SaveSlotPath(dataDir, titleId);
        Directory.CreateDirectory(Path.Combine(slot, "SARC0000~old"));
        File.WriteAllText(Path.Combine(slot, "SARC0000~old", "old.sav"), "old");

        var srcTree = Path.Combine(_root, "zip-src");
        Directory.CreateDirectory(Path.Combine(srcTree, "SARC0001~new"));
        File.WriteAllText(Path.Combine(srcTree, "SARC0001~new", "slot.sav"), "new");
        Directory.CreateDirectory(Path.Combine(srcTree, "storage"));
        File.WriteAllText(Path.Combine(srcTree, "storage", "profile.dat"), "prof");

        var zipPath = Path.Combine(_root, "save.zip");
        ZipFile.CreateFromDirectory(srcTree, zipPath);

        var res = SaveImportService.ImportSaveZip(_root, titleId, zipPath);
        Assert.True(res.Ok);
        Assert.Equal(1, res.SlotFoldersImported);
        Assert.True(res.ImportedStorage);
        Assert.NotNull(res.BackupFolder);
        Assert.True(Directory.Exists(Path.Combine(res.BackupFolder!, "slot", "SARC0000~old")));
        Assert.False(Directory.Exists(Path.Combine(slot, "SARC0000~old")));
        Assert.True(File.Exists(Path.Combine(slot, "SARC0001~new", "slot.sav")));
        Assert.True(File.Exists(Path.Combine(dataDir, titleId, "storage", "profile.dat")));
    }

    [Fact]
    public void ExportAsBat_includes_console_and_mimalloc_cleanup()
    {
        var env = EnvCatalog.BuildLaunchEnv(_root, @"G:\game", new LauncherPrefs("balanced", true, false), null);
        var bat = EnvCatalog.ExportAsBat(env, "series-x");
        Assert.Contains("set MIMALLOC_", bat);
        Assert.Contains("run --console series-x \"%GAME_EXE%\" --execute", bat);
    }

    [Fact]
    public void TestVariables_round_trip_and_respect_enabled_toggle_and_precedence()
    {
        var vars = new List<TestVariable>
        {
            new() { Enabled = true, Key = "REDHEX_LOG", Value = "debug" },
            new() { Enabled = true, Key = "RUST_LOG", Value = "redhex_gpu=trace" },
            new() { Enabled = false, Key = "REDHEX_AMBIENT", Value = "0.1" },
            new() { Enabled = true, Key = "REDHEX_COMPUTE_WAIT_MS", Value = "9999" }
        };

        ConfigStore.WriteTestVariables(_root, vars);
        var loaded = ConfigStore.ReadTestVariables(_root);
        Assert.Equal(4, loaded.Count);
        Assert.False(loaded[2].Enabled);

        var prefs = new LauncherPrefs("balanced", true, false, ExtraSwitches: "REDHEX_COMPUTE_WAIT_MS=1111");
        var plan = EnvCatalog.ResolveLaunchPlan(_root, @"G:\game", prefs, null, MakeHw(), allowResolutionMod: false, testVariables: loaded);
        Assert.Equal("debug", plan.Env["REDHEX_LOG"]);
        Assert.Equal("redhex_gpu=trace", plan.Env["RUST_LOG"]);
        Assert.Equal("0.75", plan.Env["REDHEX_AMBIENT"]); // disabled test var does not apply
        Assert.Equal("9999", plan.Env["REDHEX_COMPUTE_WAIT_MS"]); // enabled test var wins over ExtraSwitches
    }

    [Fact]
    public void BuildWarmEnv_strips_log_and_frame_times_files()
    {
        var source = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["REDHEX_LOG_FILE"] = @"C:\logs\run.log",
            ["REDHEX_FRAME_TIMES_FILE"] = @"C:\logs\frames.csv",
            ["REDHEX_LOG"] = "info"
        };

        var warmEnv = ProcessRunner.BuildWarmEnv(_root, @"G:\game", source);
        Assert.False(warmEnv.ContainsKey("REDHEX_LOG_FILE"));
        Assert.False(warmEnv.ContainsKey("REDHEX_FRAME_TIMES_FILE"));
        Assert.Equal("1", warmEnv["REDHEX_LIBRARY"]);
        Assert.Equal("info", warmEnv["REDHEX_LOG"]);
    }

    [Fact]
    public void WarmProgressTracker_parses_shader_translate_lines_before_warm_header()
    {
        var tracker = new WarmProgressTracker();
        var s1 = tracker.ParseLine("1000 shaders in the cache, 3 s");
        Assert.Equal(1000, s1.TranslatedShaders);
        Assert.Equal(3.0, s1.TranslateSeconds);
        Assert.True(s1.IsIndeterminate);

        var s2 = tracker.ParseLine("2500 shaders in the cache, 12 do not translate, 8 s");
        Assert.Equal(2500, s2.TranslatedShaders);
        Assert.Equal(12, s2.TranslateFailed);
        Assert.Equal(8.0, s2.TranslateSeconds);

        var s3 = tracker.ParseLine("500 pipelines known, 100 made before (abc123), 0 bad; 400 to make, 4 processes");
        Assert.Equal(2500, s3.TranslatedShaders);
        Assert.Equal(400, s3.ToMake);
        Assert.Equal("abc123", s3.Fingerprint);
        Assert.False(s3.IsIndeterminate);
    }

    [Fact]
    public void New_rdna4_and_qa_custom_overrides_round_trip_and_apply()
    {
        var custom = new CustomOverrides
        {
            Customized = true,
            AntiLag2 = true,
            WaitableSwapchain = 2,
            TextureKeepFreeMb = 1024,
            TightAlignment = true,
            EnhancedBarriers = true,
            ConstRingUpload = true,
            RootConstantsFirst = false,
            WaveRange = false,
            HelperWaves = true,
            TestVramBudgetMb = 7600,
            SetFields = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(CustomOverrides.AntiLag2),
                nameof(CustomOverrides.WaitableSwapchain),
                nameof(CustomOverrides.TextureKeepFreeMb),
                nameof(CustomOverrides.TightAlignment),
                nameof(CustomOverrides.EnhancedBarriers),
                nameof(CustomOverrides.ConstRingUpload),
                nameof(CustomOverrides.RootConstantsFirst),
                nameof(CustomOverrides.WaveRange),
                nameof(CustomOverrides.HelperWaves),
                nameof(CustomOverrides.TestVramBudgetMb),
            }
        };

        ConfigStore.WriteCustomOverrides(_root, custom);
        var loaded = ConfigStore.ReadCustomOverrides(_root);

        var env = EnvCatalog.ResolveLaunchPlan(
            _root, @"G:\game", new LauncherPrefs("balanced", false, false), loaded, MakeHw(), allowResolutionMod: false).Env;

        Assert.Equal("1", env["REDHEX_ANTILAG2"]);
        Assert.Equal("2", env["REDHEX_WAITABLE_SWAPCHAIN"]);
        Assert.Equal("1024", env["REDHEX_TEXTURE_KEEP_FREE_MB"]);
        Assert.Equal("1", env["REDHEX_TIGHT_ALIGNMENT"]);
        Assert.Equal("1", env["REDHEX_ENHANCED_BARRIERS"]);
        Assert.Equal("1", env["REDHEX_CONST_RING_UPLOAD"]);
        Assert.Equal("0", env["REDHEX_ROOT_CONSTANTS_FIRST"]);
        Assert.Equal("0", env["REDHEX_WAVE_RANGE"]);
        Assert.Equal("1", env["REDHEX_HELPER_WAVES"]);
        Assert.Equal("7600", env["REDHEX_TEST_VRAM_BUDGET_MB"]);

        // Clearing nullable fields removes them cleanly.
        loaded.WaitableSwapchain = null;
        loaded.TextureKeepFreeMb = null;
        loaded.TestVramBudgetMb = null;
        var cleared = EnvCatalog.ResolveLaunchPlan(
            _root, @"G:\game", new LauncherPrefs("balanced", false, false), loaded, MakeHw(), allowResolutionMod: false).Env;
        Assert.False(cleared.ContainsKey("REDHEX_WAITABLE_SWAPCHAIN"));
        Assert.False(cleared.ContainsKey("REDHEX_TEXTURE_KEEP_FREE_MB"));
        Assert.False(cleared.ContainsKey("REDHEX_TEST_VRAM_BUDGET_MB"));
    }

    [Fact]
    public void ExperimentalCbv_false_keeps_balanced_base_port_cbv_and_true_adds_place_and_shadow()
    {
        var prefs = new LauncherPrefs("balanced", false, false);
        var offCustom = new CustomOverrides
        {
            Customized = true,
            ExperimentalCbv = false,
            SetFields = new HashSet<string>(StringComparer.Ordinal) { nameof(CustomOverrides.ExperimentalCbv) }
        };
        var envOff = EnvCatalog.ResolveLaunchPlan(_root, @"G:\game", prefs, offCustom, MakeHw(), allowResolutionMod: false).Env;
        Assert.Equal("1", envOff["REDHEX_PORT_CBV"]);
        Assert.False(envOff.ContainsKey("REDHEX_PORT_CBV_PLACE"));
        Assert.False(envOff.ContainsKey("REDHEX_PORT_CBV_SHADOW"));

        var onCustom = new CustomOverrides
        {
            Customized = true,
            ExperimentalCbv = true,
            SetFields = new HashSet<string>(StringComparer.Ordinal) { nameof(CustomOverrides.ExperimentalCbv) }
        };
        var envOn = EnvCatalog.ResolveLaunchPlan(_root, @"G:\game", prefs, onCustom, MakeHw(), allowResolutionMod: false).Env;
        Assert.Equal("1", envOn["REDHEX_PORT_CBV"]);
        Assert.Equal("1", envOn["REDHEX_PORT_CBV_PLACE"]);
        Assert.Equal("2", envOn["REDHEX_PORT_CBV_SHADOW"]);
    }

    [Fact]
    public void ResolveProfileBaseline_ignores_extra_switches_and_test_variables()
    {
        var prefs = new LauncherPrefs("balanced", true, false, ExtraSwitches: "REDHEX_VSYNC=1");
        var baseline = EnvCatalog.ResolveProfileBaseline(_root, @"G:\game", prefs, MakeHw(), allowResolutionMod: false);
        Assert.Equal("0", baseline["REDHEX_VSYNC"]);
    }

    [Fact]
    public void User_presets_save_list_load_and_delete()
    {
        Assert.Empty(ConfigStore.ListUserPresets(_root));
        var custom = new CustomOverrides
        {
            Customized = true,
            TightAlignment = true,
            EnhancedBarriers = true,
            SetFields = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(CustomOverrides.TightAlignment),
                nameof(CustomOverrides.EnhancedBarriers)
            }
        };

        Assert.True(ConfigStore.SaveUserPreset(_root, "RDNA4: Test*", custom));
        var list = ConfigStore.ListUserPresets(_root);
        Assert.Single(list);
        Assert.Equal("RDNA4 Test", list[0]);

        var loaded = ConfigStore.LoadUserPreset(_root, list[0]);
        Assert.NotNull(loaded);
        Assert.True(loaded!.TightAlignment);
        Assert.True(loaded.EnhancedBarriers);

        Assert.True(ConfigStore.DeleteUserPreset(_root, list[0]));
        Assert.Empty(ConfigStore.ListUserPresets(_root));
    }
}


[Collection("EnvCatalogData")]
public class TargetDirIsolationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-target-" + Guid.NewGuid().ToString("n"));
    private readonly string _ambient = Path.Combine(Path.GetTempPath(), "redhex-ambient-" + Guid.NewGuid().ToString("n"));

    public TargetDirIsolationTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_ambient);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        try { Directory.Delete(_ambient, recursive: true); } catch { }
    }

    [Fact]
    public void Checkout_target_takes_precedence_over_ambient_CARGO_TARGET_DIR()
    {
        File.WriteAllText(Path.Combine(_root, ".redhex-root"), "root");
        var localRelease = Path.Combine(_root, "target", "release");
        Directory.CreateDirectory(Path.Combine(localRelease, "D3D12"));
        var localExe = Path.Combine(localRelease, "redhex.exe");
        var localD3d = Path.Combine(localRelease, "D3D12", "D3D12Core.dll");
        File.WriteAllText(localExe, "mz");
        File.WriteAllText(localD3d, "dll");

        var ambientRelease = Path.Combine(_ambient, "release");
        Directory.CreateDirectory(Path.Combine(ambientRelease, "D3D12"));
        File.WriteAllText(Path.Combine(ambientRelease, "redhex.exe"), "mz");
        File.WriteAllText(Path.Combine(ambientRelease, "D3D12", "D3D12Core.dll"), "dll");

        var prev = Environment.GetEnvironmentVariable("CARGO_TARGET_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CARGO_TARGET_DIR", _ambient);
            Assert.Equal(localExe, ProcessRunner.RuntimeExePath(_root));
            Assert.Equal(localD3d, ProcessRunner.D3D12CorePath(_root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CARGO_TARGET_DIR", prev);
        }
    }
}
