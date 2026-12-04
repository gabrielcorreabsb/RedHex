using System.IO;
using System.Text;
using System.Text.Json;

namespace RedHexLauncher.Services;

public sealed record SettingMeta(
    string Key,
    string Label,
    string Category,
    string Summary,
    string Impact,
    string DefaultValue,
    string[] AllowedValues
);

public sealed class CustomOverrides
{
    public bool VSync { get; set; }
    public bool AllowTearing { get; set; } = true;
    public bool HudlessFg { get; set; } = true;
    public bool OverlayEnabled { get; set; } = true;
    public string OverlayCorner { get; set; } = "top-right";
    public string FilePhysical { get; set; } = "auto";
    public bool ExperimentalCbv { get; set; }
    public int PipelineWorkers { get; set; } = 4;
    public int SubmitFrames { get; set; } = 2;
    public int JoinParts { get; set; } = 16;
    public bool HelperPriority { get; set; } = true;
    public bool PortDescriptors { get; set; } = true;
    public int ThinThreads { get; set; } = 4;
    public bool HeapRecheck { get; set; } = true;
    public int? PipelineWaitMs { get; set; }
    public bool LaneCore { get; set; }
    public string? LodScale { get; set; }
    public bool AntiLag2 { get; set; }
    public int? WaitableSwapchain { get; set; }
    public int? TextureKeepFreeMb { get; set; }
    public bool TightAlignment { get; set; }
    public bool EnhancedBarriers { get; set; }
    public bool ConstRingUpload { get; set; }
    public bool RootConstantsFirst { get; set; } = true;
    public bool WaveRange { get; set; } = true;
    public bool HelperWaves { get; set; }
    public int? TestVramBudgetMb { get; set; }
    public bool Customized { get; set; }
    /// <summary>
    /// Optional explicit field names edited by the user. When non-null,
    /// <see cref="EnvCatalog.ApplyCustom"/> only overrides switches for fields
    /// in this set so untouched profile and hardware-tier values stay intact.
    /// </summary>
    public HashSet<string>? SetFields { get; set; }
}

public sealed record LaunchPlan(
    Dictionary<string, string> Env,
    string Console,
    string Summary,
    bool NeedsResolutionMod,
    string? ResolutionModSize,
    IReadOnlyList<string> InvalidExtraTokens
);

public static class EnvCatalog
{
    public static readonly (string Key, string Title, string Blurb)[] BuiltinProfiles =
    {
        ("balanced", "Balanced (Default, 12-16+ GB VRAM)", "Official 16 GB RAM / Auto-VRAM profile. Full safety shields, 4 pipeline workers, 4 thin threads."),
        ("low_commit", "Low-Commit NVMe (16 GB RAM / Small Pagefile)", "Forces REDHEX_FILE_PHYSICAL=1 to keep commit low. Recommended on NVMe SSDs only."),
        ("cbv_exp", "Max FPS Experimental (PORT_CBV)", "Enables experimental constant-buffer port (PORT_CBV=1, PLACE=1, SHADOW=2). Revert if graphical glitches occur."),
        ("safe", "Safe Mode (8-12 GB VRAM / Live-Budget Fit)", "Verified 8 GB VRAM budgets (65% texture room, 2048 MB targets, 768 MB buffers). Pair with FG OFF when troubleshooting."),
        ("wave13_fps", "Wave 13 FPS Experimental (Opt-In)", "Balanced plus PIPELINE_WAIT_MS=16, LANE_CORE=1. Run Warm Shaders first so pipelines are ready.")
    };

    public static readonly SettingMeta[] BuiltinMetadata =
    {
        new("REDHEX_FIDELITYFX_FRAMEGEN", "AMD FidelityFX Frame Generation", "Display",
            "Interpolates one displayed frame between each native frame. Doubles displayed FPS while native FPS stays unchanged.",
            "Smoother motion; adds ~1 frame latency and ~300-400 MB VRAM. Turn OFF for pure native benchmarking or 8 GB VRAM troubleshooting.",
            "1", new[] { "0", "1" }),
        new("REDHEX_SKIP_INTRO", "Skip startup intro videos", "Startup",
            "Fast-forwards pre-roll Bink boot clips right to their last frame before 3D world rendering begins.",
            "Faster startup without touching game files. Automatically disables itself once the 3D world loads, leaving in-game videos untouched.",
            "0", new[] { "0", "1" }),
        new("REDHEX_VSYNC", "VSync", "Display",
            "Synchronizes presentation to monitor refresh rate.",
            "Reduces screen tearing at the cost of extra input latency; Safe Mode defaults VSync ON.",
            "0", new[] { "0", "1" }),
        new("REDHEX_ALLOW_TEARING", "Allow Tearing", "Display",
            "Permits DXGI_PRESENT_ALLOW_TEARING when VSync is off (lowest latency, VRR/FreeSync friendly).",
            "Minimal latency on FreeSync/VRR monitors.",
            "1", new[] { "0", "1" }),
        new("REDHEX_FRAMEGEN_HUDLESS", "HUD-less Frame Generation", "Display",
            "Passes the HUD-less backbuffer to FidelityFX Frame Generation to prevent UI ghosting.",
            "Sharper minimap and HUD text when Frame Generation is ON.",
            "1", new[] { "0", "1" }),
        new("REDHEX_PANEL", "F3 Performance Overlay", "Overlay",
            "Shows the built-in RedHex telemetry HUD (native/FG FPS, frame-time graph, GPU/VRAM/RAM/CPU). Toggle anytime with F3.",
            "Negligible overhead. The automatic shader-compilation banner appears whenever shaders compile even if F3 is hidden.",
            "1", new[] { "0", "1" }),
        new("REDHEX_PANEL_POS", "Overlay Corner", "Overlay",
            "Selects which screen corner holds the F3 overlay.",
            "Defaults to top-right so top-left quest text stays clear.",
            "top-right", new[] { "top-right", "top-left", "bottom-right", "bottom-left" }),
        new("REDHEX_FILE_PHYSICAL", "File-backed Physical Memory", "Memory",
            "Controls whether console physical memory backs onto a disk file instead of RAM commit (auto, 1=on, 0=off).",
            "Setting 1 (Low-Commit NVMe) cuts Windows commit usage dramatically on 16 GB RAM PCs. Avoid 1 on slow SATA/HDD drives.",
            "auto", new[] { "auto", "1", "0" }),
        new("REDHEX_PIPELINE_WORKERS", "Shader Pipeline Workers", "CPU",
            "Number of background worker threads compiling host D3D12 pipelines.",
            "4 is balanced on 6-core CPUs. Lowering to 2 slows shader compilation noticeably; pre-warm with Warm Shaders instead.",
            "4", new[] { "2", "4", "6" }),
        new("REDHEX_THIN_THREADS", "Command-List Translation Threads", "CPU",
            "Worker threads translating console draw lists in parallel.",
            "4 is default on 6-core CPUs; 6 may raise native FPS on 6C/12T or 8C+ CPUs.",
            "4", new[] { "4", "6", "8" }),
        new("REDHEX_JOIN_PARTS", "Joined List Parts", "CPU",
            "Controls how command list translation splits work across threads.",
            "16 is default; 12 is used in Safe Mode.",
            "16", new[] { "8", "12", "16" }),
        new("REDHEX_SUBMIT_FRAMES", "Max In-Flight Submit Frames", "CPU",
            "How many frames may be submitted ahead of the GPU.",
            "2 gives higher throughput; 1 reduces VRAM/latency in Safe Mode.",
            "2", new[] { "1", "2" }),
        new("REDHEX_HELPER_PRIORITY", "Below-Normal Helper Priority", "CPU",
            "Runs background workers at below-normal OS priority so main render threads stay responsive.",
            "Recommended ON on 6-core CPUs.",
            "1", new[] { "0", "1" }),
        new("REDHEX_PORT_DESCRIPTORS", "Descriptor Write Hooks (Port #2)", "CPU",
            "Intercepts console descriptor stores directly to avoid scanning full heaps.",
            "Major CPU win in dense city scenes. Disabled only in Safe Mode troubleshooting.",
            "1", new[] { "0", "1" }),
        new("REDHEX_HEAP_RECHECK", "Heap Recheck", "Experimental",
            "Looks again at the memory of textures picked by index after their upload, and uploads them again when the game changed them without notice. OFF (0) saves a little CPU but leaves such textures stale (stains, pop-in) for the rest of the session.",
            "Keep ON. Turn OFF only to test whether rechecks cost CPU.",
            "1", new[] { "1", "0" }),
        new("REDHEX_PIPELINE_WAIT_MS", "Per-Frame Pipeline Wait Budget (ms)", "Experimental",
            "How long a frame waits for an uncompiled pipeline before skipping the draw. Leave blank for default (500 ms), or 16 in Wave 13 FPS after warming shaders.",
            "Always run Warm Shaders first when using 16 ms so lighting shaders are already cached. Does NOT lower REDHEX_COMPUTE_WAIT_MS (stays 5000).",
            "", new[] { "", "16", "24", "100" }),
        new("REDHEX_LANE_CORE", "Pin Presenting Lane Core", "Experimental",
            "Pins the presenting/submitting lane thread to its own CPU core.",
            "Part of Wave 13 FPS experimental profile.",
            "0", new[] { "0", "1" }),
        new("REDHEX_PORT_CBV", "Experimental CBV Port", "Experimental",
            "Enables REDHEX_PORT_CBV=1, REDHEX_PORT_CBV_PLACE=1, REDHEX_PORT_CBV_SHADOW=2.",
            "Can increase FPS on some scenes; disable if you see missing geometry or crashes.",
            "0", new[] { "0", "1" }),
        new("REDHEX_LOD_SCALE", "Base LOD Scale", "Experimental",
            "Overrides the title's base world LOD scale (valid range: >0 to 2.0; 1.0 = stock, empty = off). Lower values draw less distant detail.",
            "Applied only on the verified retail build after validating the initial float. Leave blank for stock LOD.",
            "", new[] { "", "0.5", "0.75", "1.0" }),
        new("REDHEX_ANTILAG2", "AMD Radeon Anti-Lag 2", "Display",
            "Integrates AMD Radeon Anti-Lag 2 frame-pacing markers to minimize input-to-display latency on RDNA GPUs.",
            "Automatically ignored by the runtime while FidelityFX Frame Generation is enabled. Best tested with Frame Generation OFF.",
            "0", new[] { "0", "1" }),
        new("REDHEX_WAITABLE_SWAPCHAIN", "Waitable Swapchain Latency", "Display",
            "Creates a DXGI frame-latency waitable object on the runtime's swap chain and limits queued frames (1, 2, or 3).",
            "Lower values tighten pacing; waits appear on the F3 debug page's RHI row. Does not apply to the Frame Generation swap chain.",
            "", new[] { "", "1", "2", "3" }),
        new("REDHEX_TEXTURE_KEEP_FREE_MB", "VRAM Headroom Margin (MiB)", "Memory",
            "Reserves an absolute VRAM safety margin (budget minus max(margin, 2%)) before evicting textures. 0 disables the absolute margin; blank uses the built-in 512 MiB floor.",
            "Higher margins help avoid DXGI budget overcommit on 8-12 GB cards at the cost of earlier mip eviction.",
            "", new[] { "", "0", "256", "512", "1024", "2048" }),
        new("REDHEX_TIGHT_ALIGNMENT", "D3D12 Tight Alignment", "RDNA4",
            "Uses D3D12 tight alignment (4 KiB instead of 64 KiB) for pooled textures and committed buffers when the GPU/driver reports Tier 1 support.",
            "Reduces VRAM fragmentation and padding waste on RDNA 4 / Agility SDK 1.615+.",
            "0", new[] { "0", "1" }),
        new("REDHEX_ENHANCED_BARRIERS", "D3D12 Enhanced Barriers", "RDNA4",
            "Switches buffer and copy-list synchronization to ID3D12GraphicsCommandList7::Barrier where supported by the GPU and list.",
            "Modernizes GPU barrier batching on RDNA 4; falls back cleanly to legacy barriers if unsupported.",
            "0", new[] { "0", "1" }),
        new("REDHEX_CONST_RING_UPLOAD", "VRAM Constant Ring Upload", "RDNA4",
            "Allocates per-draw constants from an 8 MiB GPU_UPLOAD ring in VRAM (ReBAR) instead of system-RAM command-list scratch.",
            "Reduces PCIe constant-upload overhead on ReBAR-enabled RDNA GPUs.",
            "0", new[] { "0", "1" }),
        new("REDHEX_ROOT_CONSTANTS_FIRST", "Root Constants First", "RDNA4",
            "Places each shader stage's root constants first in host root signatures and denies unused shader stages.",
            "On by default (1) for faster descriptor/root binding on RDNA 4; set 0 to restore the previous layout.",
            "1", new[] { "1", "0" }),
        new("REDHEX_WAVE_RANGE", "SM 6.8 Wave Size Range", "Shaders",
            "Lets compute shaders without a fixed WaveSize declare WaveSize(32, 64, 32) on Shader Model 6.8 hosts; 0 keeps SM 6.6.",
            "On by default (1). Changing this alters the shader cache key — warm shaders for each state before A/B benchmarking.",
            "1", new[] { "1", "0" }),
        new("REDHEX_HELPER_WAVES", "SM 6.7 Pixel Helper Lanes", "Shaders",
            "Enables WaveOpsIncludeHelperLanes on pixel shaders with wave operations on Shader Model 6.7+ hosts.",
            "Off by default (0). Changing this alters the shader cache key — warm shaders for each state before A/B benchmarking.",
            "0", new[] { "0", "1" }),
        new("REDHEX_TEST_VRAM_BUDGET_MB", "QA Simulated VRAM Budget (MiB)", "QA",
            "Clamps the DXGI local VRAM budget and tier detection reported to the runtime (e.g. 7600 for 8 GB, 11264 for 12 GB). Leave blank for real hardware.",
            "For QA testing only! Artificially caps VRAM budget on high-VRAM GPUs; leave blank during normal play.",
            "", new[] { "", "7600", "11264", "15360" })
    };

    public static Dictionary<string, string> BuildLaunchEnv(
        string rootDir,
        string gameDir,
        LauncherPrefs prefs,
        CustomOverrides? custom)
    {
        var env = BaseEnv(rootDir, gameDir, prefs);
        ApplyProfile(env, prefs);
        ApplyCustom(env, custom);
        ReassertInvariants(env);
        ApplyDisplay(env, prefs);
        ApplyExtraSwitches(env, prefs.ExtraSwitches);
        return env;
    }

    public static LaunchPlan ResolveLaunchPlan(
        string rootDir,
        string gameDir,
        LauncherPrefs prefs,
        CustomOverrides? custom,
        HardwareReport? hw,
        bool allowResolutionMod = true,
        (int Width, int Height)? screenSize = null,
        IReadOnlyList<TestVariable>? testVariables = null)
    {
        var env = BaseEnv(rootDir, gameDir, prefs);
        ApplyProfile(env, prefs);

        var profileKey = (prefs.Profile ?? "balanced").Trim().ToLowerInvariant();
        if (hw != null)
        {
            ApplyHardwareTier(env, hw, prefs, profileKey);
        }

        string cp = prefs.Console == "series-x" ? "Series X" : "Series S";
        string console = cp == "Series X" ? "series-x" : "series-s";
        if (console == "series-s")
            env["REDHEX_FSR_4K"] = "0";

        string natural = console == "series-x" ? "4k" : "1080p";
        string naturalLabel = console == "series-x" ? "4K" : "1080p";
        string pick = prefs.Resolution;
        string? modSize = null;
        if (allowResolutionMod)
        {
            var (sw, sh) = screenSize ?? ResolutionModService.GetPrimaryScreenSize();
            if (prefs.Ultrawide != "off" && ResolutionModService.IsWideScreen(sw, sh))
                modSize = $"{sw}x{sh}";
            else if (pick is "1080p" or "1440p" or "4k" && pick != natural)
                modSize = ResolutionDimensions(pick);
        }

        bool needsMod = !string.IsNullOrEmpty(modSize);
        string resSummary;
        if (needsMod)
        {
            env["REDHEX_DISPLAY_MODE"] = modSize!;
            env["REDHEX_ULTRAWIDE_DLL"] = ResolutionModService.UwDllPath(rootDir);
            env["REDHEX_FSR_4K"] = "0";
            resSummary = $"{modSize} {cp}";
        }
        else if (pick == "1440p_native")
        {
            env.Remove("REDHEX_ULTRAWIDE_DLL");
            env["REDHEX_NATIVE_1440P"] = "1";
            env["REDHEX_DISPLAY_MODE"] = "3840x2160";
            resSummary = $"1440p Native {cp}";
        }
        else
        {
            env.Remove("REDHEX_ULTRAWIDE_DLL");
            env.Remove("REDHEX_NATIVE_1440P");
            string dm = pick == "auto"
                ? ((hw?.VramGb ?? 0) >= 15.5 ? "1440p" : "1080p")
                : pick;
            env["REDHEX_DISPLAY_MODE"] = ResolutionDimensions(dm);
            resSummary = $"{naturalLabel} {cp}";
        }

        string gen = hw?.GpuGen ?? "Unknown";
        bool isRdna2Plus = gen is "RDNA4" or "RDNA3" or "RDNA2";
        string up = prefs.Upscaler == "auto"
            ? (isRdna2Plus ? "fsr4" : "fsr3")
            : prefs.Upscaler;
        if (up == "fsr4" && !isRdna2Plus) up = "fsr3";

        if (up == "off")
        {
            env["REDHEX_FSR_4K"] = "0";
            env["REDHEX_FSR_PC"] = "0";
            env.Remove("REDHEX_FSR_VERSION");
        }
        else
        {
            if (up == "fsr3") env["REDHEX_FSR_VERSION"] = "3";
            else env.Remove("REDHEX_FSR_VERSION");

            if (env.TryGetValue("REDHEX_FSR_4K", out var fsr4k) && fsr4k != "0")
                env["REDHEX_FSR_4K"] = prefs.UpscaleQuality;
        }

        string fg = !prefs.FrameGen
            ? "off"
            : (prefs.FgMode == "auto" ? (isRdna2Plus ? "fsr4" : "fsr3") : prefs.FgMode);
        if (fg == "fsr4" && !isRdna2Plus) fg = "fsr3";
        if (up == "off") fg = "off";

        string upLabel = up switch
        {
            "fsr4" => "FSR 4",
            "fsr3" => "FSR 3",
            _ => "Off"
        };
        if (needsMod)
        {
            fg = "off";
            env["REDHEX_FIDELITYFX_FRAMEGEN"] = "0";
            upLabel = $"game's own upscaler (PC FSR only at {naturalLabel})";
        }
        else
        {
            env["REDHEX_FIDELITYFX_FRAMEGEN"] = fg switch
            {
                "fsr3" => "1",
                "fsr4" => "4",
                _ => "0"
            };
        }

        resSummary = $"{resSummary}, {upLabel}";
        if (fg != "off")
            resSummary = $"{resSummary} + {(fg == "fsr4" ? "FSR 4 FG" : "FSR 3 FG")}";

        env["REDHEX_FRAME_INTERVAL_MS"] = prefs.FrameRate == "uncapped" ? "16.667" : "33.333";
        if (profileKey != "safe")
        {
            env["REDHEX_VSYNC"] = "0";
            env["REDHEX_ALLOW_TEARING"] = "1";
        }

        if (prefs.RayTracing == "software")
            env["REDHEX_BVH_BUILDER"] = "1";
        else
            env.Remove("REDHEX_BVH_BUILDER");

        env["REDHEX_WINDOW_MODE"] = prefs.WindowMode == "windowed" ? "windowed" : "borderless";
        env["REDHEX_KBM_PC"] = prefs.MouseKeyboard ? "1" : "0";
        env["REDHEX_PANEL"] = prefs.OverlayAtStart ? "1" : "0";

        if (prefs.PerformanceMode)
        {
            env["REDHEX_TEXTURE_MAX"] = "512";
            env["REDHEX_FSR_4K"] = "0";
            env["REDHEX_STAGING_MAX_MB"] = "96";
            env["REDHEX_READ_KEEP_MB"] = "8";
            env["REDHEX_LIST_IDLE_MOST"] = "128";
            if (console == "series-x" && up != "off")
            {
                env["REDHEX_FIDELITYFX_FRAMEGEN"] = "0";
                resSummary = $"{cp}, native (performance mode turns FSR and frame gen off on Series X)";
            }
            resSummary = $"{resSummary}, performance mode";
        }

        ApplyCustom(env, custom);
        ReassertInvariants(env);
        if (up == "off")
            env["REDHEX_FSR_PC"] = "0";

        var (_, invalid) = ApplyExtraSwitches(env, prefs.ExtraSwitches);
        ApplyTestVariables(env, testVariables, invalid);

        var effQuality = EffectiveQualityLabel(prefs.Quality, hw);
        var fpsLabel = prefs.FrameRate == "uncapped" ? "Uncapped" : "Locked 30";
        var summary = $"{effQuality} quality, {resSummary}, {fpsLabel}";

        return new LaunchPlan(env, console, summary, needsMod, modSize, invalid);
    }

    private static string EffectiveQualityLabel(string quality, HardwareReport? hw)
    {
        var q = quality == "auto"
            ? ((hw?.VramGb ?? 0) >= 15.5 ? "high" : (hw?.VramGb ?? 0) >= 11.5 ? "medium" : "low")
            : quality;
        return q switch
        {
            "high" => "High",
            "medium" => "Medium",
            _ => "Low"
        };
    }

    private static string ResolutionDimensions(string pick) => pick switch
    {
        "4k" => "3840x2160",
        "1440p" => "2560x1440",
        _ => "1920x1080"
    };

    private static void ApplyHardwareTier(
        Dictionary<string, string> env,
        HardwareReport hw,
        LauncherPrefs prefs,
        string profileKey)
    {
        if (profileKey != "safe" || prefs.Quality != "auto")
        {
            var q = prefs.Quality == "auto"
                ? (hw.VramGb >= 15.5 ? "high" : hw.VramGb >= 11.5 ? "medium" : "low")
                : prefs.Quality;
            switch (q)
            {
                case "high":
                    env["REDHEX_TEXTURE_MAX"] = "auto";
                    env["REDHEX_CARD_BUFFERS_MB"] = "auto";
                    break;
                case "medium":
                    env["REDHEX_TEXTURE_MAX"] = "1024";
                    env["REDHEX_TEXTURE_ROOM_PERCENT"] = "75";
                    env["REDHEX_TEXTURE_KEEP_PERCENT"] = "60";
                    env["REDHEX_CARD_BUFFERS_MB"] = "1024";
                    env["REDHEX_CARD_WINDOWS_MB"] = "768";
                    env["REDHEX_CARD_WINDOWS_PERCENT"] = "70";
                    env["REDHEX_CARD_ROOM_FOR_TARGETS_MB"] = "2560";
                    break;
                case "low":
                    env["REDHEX_TEXTURE_MAX"] = "512";
                    env["REDHEX_TEXTURE_KEEP_PERCENT"] = "40";
                    env["REDHEX_TEXTURE_ROOM_PERCENT"] = "65";
                    env["REDHEX_TEXTURE_STAGE_MB"] = "64";
                    env["REDHEX_CARD_BUFFERS_MIN_KB"] = "128";
                    env["REDHEX_CARD_BUFFERS_MB"] = "768";
                    env["REDHEX_CARD_ROOM_FOR_TARGETS_MB"] = "2048";
                    env["REDHEX_SEGMENT_TIGHT"] = "85";
                    env["REDHEX_WINDOW_BUDGET_MB"] = "96";
                    env["REDHEX_CARD_WINDOWS_MB"] = "384";
                    env["REDHEX_CARD_WINDOWS_PERCENT"] = "65";
                    break;
            }
        }

        if (hw.RamGb >= 30.0)
        {
            env["REDHEX_FILE_PHYSICAL"] = "0";
            env["REDHEX_PRESSURE_PHYSICAL"] = "1";
            env["REDHEX_LIST_IDLE_MOST"] = "512";
            env["REDHEX_LIST_IDLE_TRIM_S"] = "45";
            env["REDHEX_LATE_WAIT_LISTS"] = "160";
            env["REDHEX_SNAPSHOT_POOL"] = "32";
            env["REDHEX_STAGING_MAX_MB"] = "256";
            env["REDHEX_STAGING_IDLE_MS"] = "2000";
            env["REDHEX_WINDOW_IDLE_MS"] = "3500";
            env["REDHEX_CARD_WINDOW_IDLE_MS"] = "30000";
            env["REDHEX_READ_KEEP_MB"] = "32";
            env["REDHEX_SEND_SPARE_MB"] = "128";
            env["REDHEX_SCRATCH_SPARE_MB"] = "128";
        }
        else if (hw.RamGb > 0)
        {
            env["REDHEX_FILE_PHYSICAL"] = hw.RamGb < 24.0 ? "1" : "0";
            env["REDHEX_LIST_IDLE_MOST"] = "128";
            env["REDHEX_LIST_IDLE_TRIM_S"] = "30";
            env["REDHEX_LATE_WAIT_LISTS"] = "128";
            env["REDHEX_SNAPSHOT_POOL"] = "24";
            env["REDHEX_STAGING_MAX_MB"] = "96";
            env["REDHEX_STAGING_IDLE_MS"] = "1000";
            env["REDHEX_WINDOW_IDLE_MS"] = "2000";
            env["REDHEX_CARD_WINDOW_IDLE_MS"] = "30000";
            env["REDHEX_READ_KEEP_MB"] = "8";
            env["REDHEX_SEND_SPARE_MB"] = "128";
            env["REDHEX_SCRATCH_SPARE_MB"] = "128";
        }

        int t = hw.LogicalCores;
        env["REDHEX_PIPELINE_WORKERS"] = Math.Clamp(t / 4, 2, 6).ToString();
        if (t >= 16)
        {
            env["REDHEX_THIN_THREADS"] = "8";
            env["REDHEX_LAND_THREADS"] = "4";
        }
        else if (t >= 12)
        {
            env["REDHEX_THIN_THREADS"] = "6";
        }
        if (t < 12)
        {
            env["REDHEX_THIN_THREADS"] = "4";
            env["REDHEX_LAND_THREADS"] = "2";
            env["REDHEX_JOIN_PARTS"] = "12";
        }
        if (t <= 12)
        {
            env["REDHEX_HELPER_PRIORITY"] = "0";
            env["REDHEX_SUBMIT_FRAMES"] = "1";
        }

        // Re-apply explicit profile intent over auto hardware tiering where the profile specifically picks it.
        if (profileKey == "low_commit")
            env["REDHEX_FILE_PHYSICAL"] = "1";
        else if (profileKey == "wave13_fps")
        {
            env["REDHEX_PIPELINE_WAIT_MS"] = "16";
            env["REDHEX_LANE_CORE"] = "1";
            env["REDHEX_THIN_THREADS"] = "6";
            env["REDHEX_WC_KEEP_STORES"] = "1";
        }
        else if (profileKey == "safe")
        {
            env["REDHEX_FILE_PHYSICAL"] = "1";
            env["REDHEX_PIPELINE_WORKERS"] = "2";
            env["REDHEX_SUBMIT_FRAMES"] = "1";
            env["REDHEX_HELPER_PRIORITY"] = "0";
            env["REDHEX_JOIN_PARTS"] = "12";
        }
    }

    public static bool IsValidTestVariableKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(
            key.Trim(),
            @"^(?:(?:REDHEX|MIMALLOC)_[A-Za-z0-9_]+|RUST_LOG)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    public static (Dictionary<string, string> Valid, List<string> Invalid) ParseExtraSwitches(string? raw)
    {
        var valid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return (valid, invalid);

        foreach (var part in raw.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0) continue;
            var m = System.Text.RegularExpressions.Regex.Match(
                trimmed,
                @"^([A-Za-z0-9_]+)=(.*)$");
            if (m.Success && IsValidTestVariableKey(m.Groups[1].Value))
                valid[m.Groups[1].Value] = m.Groups[2].Value.Trim();
            else
                invalid.Add(trimmed);
        }
        return (valid, invalid);
    }

    private static void ApplyTestVariables(
        Dictionary<string, string> env,
        IReadOnlyList<TestVariable>? testVariables,
        List<string> invalid)
    {
        if (testVariables == null || testVariables.Count == 0) return;
        foreach (var item in testVariables)
        {
            if (!item.Enabled) continue;
            var key = (item.Key ?? "").Trim();
            if (!IsValidTestVariableKey(key))
            {
                if (!string.IsNullOrEmpty(key))
                    invalid.Add($"{key}={item.Value}");
                continue;
            }
            env[key] = (item.Value ?? "").Trim();
        }
    }

    private static (Dictionary<string, string> Valid, List<string> Invalid) ApplyExtraSwitches(
        Dictionary<string, string> env,
        string? raw)
    {
        var parsed = ParseExtraSwitches(raw);
        foreach (var kv in parsed.Valid)
            env[kv.Key] = kv.Value;
        return parsed;
    }

    /// <summary>Display choices offered on Home (same keys as RedHex.ps1's pickers).</summary>
    public static readonly string[] Resolutions = { "auto", "1080p", "1440p", "1440p_native", "4k" };
    public static readonly string[] Upscalers = { "auto", "fsr4", "fsr3", "off" };
    public static readonly string[] FrameGenModes = { "auto", "fsr3", "fsr4" };
    public static readonly string[] Qualities = { "auto", "high", "medium", "low" };
    public static readonly string[] Consoles = { "auto", "series-s", "series-x" };
    public static readonly string[] FrameRates = { "locked30", "uncapped" };
    public static readonly string[] UpscaleQualities = { "performance", "balanced", "quality" };
    public static readonly string[] RayTracingModes = { "off", "software" };
    public static readonly string[] WindowModes = { "borderless", "windowed" };
    public static readonly string[] UltrawideModes = { "auto", "off" };

    /// <summary>
    /// Applies the Home display choices after the invariants, mirroring RedHex.ps1:
    /// a resolution pick sets the swapchain size, FSR 3 pins the SDK version, and
    /// "off" is the only path that drops the PC upscaler (and frame generation with it).
    /// "auto" leaves the runtime defaults untouched.
    /// </summary>
    public static void ApplyDisplay(Dictionary<string, string> env, LauncherPrefs prefs)
    {
        switch (prefs.Resolution)
        {
            case "1080p": env["REDHEX_DISPLAY_MODE"] = "1920x1080"; break;
            case "1440p": env["REDHEX_DISPLAY_MODE"] = "2560x1440"; break;
            case "1440p_native":
                env["REDHEX_NATIVE_1440P"] = "1";
                env["REDHEX_DISPLAY_MODE"] = "3840x2160";
                break;
            case "4k": env["REDHEX_DISPLAY_MODE"] = "3840x2160"; break;
        }
        if (prefs.Upscaler == "off")
        {
            env["REDHEX_FSR_PC"] = "0";
            env["REDHEX_FIDELITYFX_FRAMEGEN"] = "0";
            env.Remove("REDHEX_FSR_VERSION");
            return;
        }
        if (prefs.Upscaler == "fsr3") env["REDHEX_FSR_VERSION"] = "3";
        else if (prefs.Upscaler == "fsr4") env.Remove("REDHEX_FSR_VERSION");
        if (prefs.FrameGen)
            env["REDHEX_FIDELITYFX_FRAMEGEN"] = prefs.FgMode == "fsr4" ? "4" : "1";
        else
            env["REDHEX_FIDELITYFX_FRAMEGEN"] = "0";
    }

    /// <summary>
    /// The base block every official profile starts from, with no profile
    /// override and no customizer applied. The run card diffs the effective
    /// environment against this, so the card shows what actually changed.
    /// </summary>
    public static Dictionary<string, string> BaseEnv(
        string rootDir,
        string gameDir,
        LauncherPrefs prefs)
    {
        var data = _data;
        var cacheDir = StoragePaths.CacheDir(rootDir);
        var dataDir = StoragePaths.DataDir(rootDir);
        if (data?.Base == null) return BuiltinBaseEnv(rootDir, gameDir, cacheDir, dataDir, prefs);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in data.Base)
            env[kv.Key] = kv.Value.Replace(RootToken, rootDir).Replace(GameToken, gameDir)
                .Replace(CacheToken, cacheDir).Replace(DataToken, dataDir);
        // The folders chosen in storage.ini win over an older profiles.json's {root}\cache and {root}\data.
        env["REDHEX_CACHE_DIR"] = cacheDir;
        env["REDHEX_DATA_DIR"] = dataDir;
        if (rootDir != RootToken)
            env["REDHEX_FIDELITYFX_DIR"] = ProcessRunner.FidelityFxDir(rootDir);
        env["REDHEX_FIDELITYFX_FRAMEGEN"] = prefs.FrameGen ? "1" : "0";
        return env;
    }

    private static Dictionary<string, string> BuiltinBaseEnv(
        string rootDir,
        string gameDir,
        string cacheDir,
        string dataDir,
        LauncherPrefs prefs)
    {
        var ffxDir = rootDir == RootToken ? Path.Combine(rootDir, "fidelityfx") : ProcessRunner.FidelityFxDir(rootDir);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["REDHEX_GAME_DIR"] = gameDir,
            ["REDHEX_CACHE_DIR"] = cacheDir,
            ["REDHEX_DATA_DIR"] = dataDir,
            ["REDHEX_FIDELITYFX_DIR"] = ffxDir,
            ["REDHEX_LOG"] = "info",
            ["REDHEX_LOG_FILE"] = Path.Combine(rootDir, "logs", "last_run.log"),

            // Solved invariants — never quietly broken
            ["REDHEX_FSR_PC"] = "1",
            ["REDHEX_AMBIENT"] = "0.75",
            ["REDHEX_AMBIENT_AIR"] = "1.5",
            ["REDHEX_AMBIENT_REFLECT"] = "1.0",
            ["REDHEX_SCALAR_SPLITS"] = "0",
            ["REDHEX_COMPUTE_WAIT_MS"] = "5000",
            ["REDHEX_COMPUTE_LATE_WAIT_MS"] = "400",
            ["REDHEX_PIPELINE_WAIT_MS"] = "16",
            ["REDHEX_SKIP_PIPELINES"] = "240cb516c1af0bc3",

            // Frame Generation (independent checkbox)
            ["REDHEX_FIDELITYFX_FRAMEGEN"] = prefs.FrameGen ? "1" : "0",
            ["REDHEX_FRAMEGEN_AHEAD"] = "1",
            ["REDHEX_FRAMEGEN_HUDLESS"] = "1",
            ["REDHEX_ALLOW_TEARING"] = "1",
            ["REDHEX_VSYNC"] = "0",
            ["REDHEX_FRAME_INTERVAL_MS"] = "16.667",

            // Official Balanced block (parity with RedHex.ps1 $Base)
            ["REDHEX_HELPER_PRIORITY"] = "1",
            ["REDHEX_SUBMIT_FRAMES"] = "2",
            ["REDHEX_CARD_STEPS"] = "2",
            ["REDHEX_PLACED_ORDER"] = "1",
            ["REDHEX_FETCH_CHECK"] = "1",
            ["REDHEX_TEXTURE_NO_WAIT"] = "1",
            ["REDHEX_TEXTURE_LOOK_MS"] = "350",
            ["REDHEX_RELAY"] = "2",
            ["REDHEX_WIDE_BACK"] = "1",
            ["REDHEX_WIDE_SPIN"] = "100",
            ["REDHEX_CARD_REHASH_RUNS"] = "1",
            ["REDHEX_JOIN_COPIES"] = "1",
            ["REDHEX_JOIN_BARRIERS"] = "1",
            ["REDHEX_UP_QUEUE"] = "1",
            ["REDHEX_INDIRECT_WINDOW"] = "0",
            ["REDHEX_RELAY_COPY"] = "1",
            ["REDHEX_INDIRECT_BATCH"] = "1",
            ["REDHEX_MAP_THREADS"] = "1",
            ["REDHEX_CARD_AWAKE"] = "1",
            ["REDHEX_SHOW_AFTER"] = "1",
            ["REDHEX_KEEP_SHOWN"] = "2",
            ["REDHEX_TEXTURE_AWAY_MS"] = "10000",
            ["REDHEX_THIN"] = "1",
            ["REDHEX_THIN_THREADS"] = "4",
            ["REDHEX_LAND_THREADS"] = "3",
            ["REDHEX_LAND_SKIP"] = "1",
            ["REDHEX_JOIN_PARTS"] = "16",
            ["REDHEX_UPLOAD_AHEAD"] = "1",
            ["REDHEX_HOLES_ONCE"] = "30",
            ["REDHEX_FILE_CACHE"] = "1",
            ["REDHEX_WC_NO_BACK"] = "1",
            ["REDHEX_WC_KEEP_STORES"] = "1",
            ["REDHEX_CLOSED_PLAN"] = "1",
            ["REDHEX_PORT_JOURNAL"] = "1",
            ["REDHEX_PORT_GUARD"] = "1",
            ["REDHEX_PORT_DESCRIPTORS"] = "1",
            ["REDHEX_SWEEP_ASYNC"] = "1",
            ["REDHEX_LIBRARY"] = "1",
            ["REDHEX_LIBRARY_STORE_LATER"] = "1",
            ["REDHEX_LIBRARY_SAVE_S"] = "60",
            ["REDHEX_PIPELINE_BOOK"] = "1",
            ["REDHEX_PIPELINE_WORKERS"] = "4",
            ["REDHEX_RESIDENCY"] = "1",
            ["REDHEX_SEGMENT_TIGHT"] = "92",
            ["REDHEX_STAGING_IDLE_MS"] = "1500",
            ["REDHEX_WINDOW_IDLE_MS"] = "2500",
            ["REDHEX_SCRATCH_SPARE_MB"] = "128",
            ["REDHEX_READ_KEEP_MB"] = "16",
            ["REDHEX_WAIT_RESIDENT"] = "textures",
            ["REDHEX_KEEP_FREED"] = "0",
            ["REDHEX_LIST_IDLE_MOST"] = "1024",
            ["REDHEX_LIST_IDLE_TRIM_S"] = "60",
            ["REDHEX_LATE_WAIT_LISTS"] = "160",
            ["REDHEX_BURY_LAG"] = "4",
            ["REDHEX_SNAPSHOT_POOL"] = "32",
            ["REDHEX_MEMORY_MAP"] = "0",
            ["REDHEX_FILE_PHYSICAL"] = "auto",
            ["REDHEX_STAGING_BAR"] = "0",
            ["REDHEX_SEND_BAR"] = "0",
            ["REDHEX_VIEW_HEAP_BITS"] = "22",
            ["REDHEX_KBM_PC"] = "1",
            ["REDHEX_PANEL"] = "1",
            ["REDHEX_PANEL_POS"] = "top-right",
            ["REDHEX_PORT_CONSTANTS"] = "1",
            ["REDHEX_PORT_ALL"] = "1",
            ["REDHEX_CARD_BUFFERS_MIN_MB"] = "1",
            ["REDHEX_WINDOW_KB"] = "512",
            ["REDHEX_PORT_CBV"] = "1",
            ["REDHEX_FSR_4K"] = "performance",
            ["REDHEX_FILL_TITLE"] = "2",
            ["REDHEX_WINDOWS_BAR_MB"] = "1024",
            ["REDHEX_CARD_WINDOWS_MB"] = "2560",
            ["MIMALLOC_PURGE_DELAY"] = "0",
            ["MIMALLOC_ARENA_EAGER_COMMIT"] = "0"
        };
    }

    /// <summary>Applies the official profile's overrides on top of the base block.</summary>
    public static void ApplyProfile(Dictionary<string, string> env, LauncherPrefs prefs)
    {
        if (_data?.Overrides != null &&
            _data.Overrides.TryGetValue(prefs.Profile, out var overrides))
        {
            foreach (var kv in overrides) env[kv.Key] = kv.Value;
        }
        else
        {
            BuiltinApplyProfile(env, prefs.Profile);
        }

        if (prefs.SkipIntro)
            env["REDHEX_SKIP_INTRO"] = "1";
    }

    private static void BuiltinApplyProfile(Dictionary<string, string> env, string profile)
    {
        switch (profile.ToLowerInvariant())
        {
            case "low_commit":
                env["REDHEX_FILE_PHYSICAL"] = "1";
                break;
            case "cbv_exp":
                env["REDHEX_PORT_CBV"] = "1";
                env["REDHEX_PORT_CBV_PLACE"] = "1";
                env["REDHEX_PORT_CBV_SHADOW"] = "2";
                break;
            case "safe":
                env["REDHEX_ALLOW_TEARING"] = "0";
                env["REDHEX_VSYNC"] = "1";
                env["REDHEX_HELPER_PRIORITY"] = "0";
                env["REDHEX_SUBMIT_FRAMES"] = "1";
                env["REDHEX_JOIN_PARTS"] = "12";
                env["REDHEX_PORT_DESCRIPTORS"] = "0";
                env["REDHEX_PIPELINE_WORKERS"] = "2";
                env["REDHEX_SEGMENT_TIGHT"] = "85";
                env["REDHEX_TEXTURE_KEEP_PERCENT"] = "40";
                env["REDHEX_TEXTURE_ROOM_PERCENT"] = "65";
                env["REDHEX_TEXTURE_STAGE_MB"] = "64";
                env["REDHEX_STAGING_MAX_MB"] = "96";
                env["REDHEX_STAGING_IDLE_MS"] = "1000";
                env["REDHEX_WINDOW_BUDGET_MB"] = "96";
                env["REDHEX_WINDOW_IDLE_MS"] = "2000";
                env["REDHEX_SEND_SPARE_MB"] = "24";
                env["REDHEX_CARD_BUFFERS_MIN_KB"] = "128";
                env["REDHEX_CARD_BUFFERS_MB"] = "768";
                env["REDHEX_CARD_ROOM_FOR_TARGETS_MB"] = "2048";
                env["REDHEX_LIST_IDLE_MOST"] = "128";
                env["REDHEX_LIST_IDLE_TRIM_S"] = "30";
                env["REDHEX_LATE_WAIT_LISTS"] = "128";
                env["REDHEX_SNAPSHOT_POOL"] = "24";
                env["REDHEX_FILE_PHYSICAL"] = "1";
                break;
            case "wave13_fps":
                env["REDHEX_PIPELINE_WAIT_MS"] = "16";
                env["REDHEX_LANE_CORE"] = "1";
                env["REDHEX_THIN_THREADS"] = "6";
                env["REDHEX_WC_KEEP_STORES"] = "1";
                break;
        }
    }

    /// <summary>Applies the customizer's overrides, if it is switched on.</summary>
    public static void ApplyCustom(Dictionary<string, string> env, CustomOverrides? custom)
    {
        if (custom == null || !custom.Customized) return;
        bool Has(string field) => custom.SetFields == null || custom.SetFields.Contains(field);

        if (Has(nameof(CustomOverrides.VSync)))
            env["REDHEX_VSYNC"] = custom.VSync ? "1" : "0";
        if (Has(nameof(CustomOverrides.AllowTearing)))
            env["REDHEX_ALLOW_TEARING"] = custom.AllowTearing ? "1" : "0";
        if (Has(nameof(CustomOverrides.HudlessFg)))
            env["REDHEX_FRAMEGEN_HUDLESS"] = custom.HudlessFg ? "1" : "0";
        if (Has(nameof(CustomOverrides.OverlayEnabled)))
            env["REDHEX_PANEL"] = custom.OverlayEnabled ? "1" : "0";
        if (Has(nameof(CustomOverrides.OverlayCorner)))
            env["REDHEX_PANEL_POS"] = custom.OverlayCorner;
        if (Has(nameof(CustomOverrides.FilePhysical)) &&
            !(custom.SetFields != null && string.Equals(custom.FilePhysical, "auto", StringComparison.OrdinalIgnoreCase)))
            env["REDHEX_FILE_PHYSICAL"] = custom.FilePhysical;
        if (Has(nameof(CustomOverrides.PipelineWorkers)))
            env["REDHEX_PIPELINE_WORKERS"] = custom.PipelineWorkers.ToString();
        if (Has(nameof(CustomOverrides.SubmitFrames)))
            env["REDHEX_SUBMIT_FRAMES"] = custom.SubmitFrames.ToString();
        if (Has(nameof(CustomOverrides.JoinParts)))
            env["REDHEX_JOIN_PARTS"] = custom.JoinParts.ToString();
        if (Has(nameof(CustomOverrides.HelperPriority)))
            env["REDHEX_HELPER_PRIORITY"] = custom.HelperPriority ? "1" : "0";
        if (Has(nameof(CustomOverrides.PortDescriptors)))
            env["REDHEX_PORT_DESCRIPTORS"] = custom.PortDescriptors ? "1" : "0";
        if (Has(nameof(CustomOverrides.ThinThreads)))
            env["REDHEX_THIN_THREADS"] = custom.ThinThreads.ToString();
        if (Has(nameof(CustomOverrides.HeapRecheck)))
            env["REDHEX_HEAP_RECHECK"] = custom.HeapRecheck ? "1" : "0";
        if (Has(nameof(CustomOverrides.PipelineWaitMs)))
        {
            if (custom.PipelineWaitMs.HasValue)
                env["REDHEX_PIPELINE_WAIT_MS"] = custom.PipelineWaitMs.Value.ToString();
            else
                env.Remove("REDHEX_PIPELINE_WAIT_MS");
        }
        if (Has(nameof(CustomOverrides.LaneCore)))
            env["REDHEX_LANE_CORE"] = custom.LaneCore ? "1" : "0";

        if (Has(nameof(CustomOverrides.ExperimentalCbv)))
        {
            if (custom.ExperimentalCbv)
            {
                env["REDHEX_PORT_CBV"] = "1";
                env["REDHEX_PORT_CBV_PLACE"] = "1";
                env["REDHEX_PORT_CBV_SHADOW"] = "2";
            }
            else
            {
                env.Remove("REDHEX_PORT_CBV_PLACE");
                env.Remove("REDHEX_PORT_CBV_SHADOW");
            }
        }

        if (Has(nameof(CustomOverrides.LodScale)))
        {
            if (!string.IsNullOrWhiteSpace(custom.LodScale))
                env["REDHEX_LOD_SCALE"] = custom.LodScale.Trim();
            else
                env.Remove("REDHEX_LOD_SCALE");
        }

        if (Has(nameof(CustomOverrides.AntiLag2)))
            env["REDHEX_ANTILAG2"] = custom.AntiLag2 ? "1" : "0";

        if (Has(nameof(CustomOverrides.WaitableSwapchain)))
        {
            if (custom.WaitableSwapchain is >= 1 and <= 3)
                env["REDHEX_WAITABLE_SWAPCHAIN"] = custom.WaitableSwapchain.Value.ToString();
            else
                env.Remove("REDHEX_WAITABLE_SWAPCHAIN");
        }

        if (Has(nameof(CustomOverrides.TextureKeepFreeMb)))
        {
            if (custom.TextureKeepFreeMb is >= 0)
                env["REDHEX_TEXTURE_KEEP_FREE_MB"] = custom.TextureKeepFreeMb.Value.ToString();
            else
                env.Remove("REDHEX_TEXTURE_KEEP_FREE_MB");
        }

        if (Has(nameof(CustomOverrides.TightAlignment)))
            env["REDHEX_TIGHT_ALIGNMENT"] = custom.TightAlignment ? "1" : "0";
        if (Has(nameof(CustomOverrides.EnhancedBarriers)))
            env["REDHEX_ENHANCED_BARRIERS"] = custom.EnhancedBarriers ? "1" : "0";
        if (Has(nameof(CustomOverrides.ConstRingUpload)))
            env["REDHEX_CONST_RING_UPLOAD"] = custom.ConstRingUpload ? "1" : "0";
        if (Has(nameof(CustomOverrides.RootConstantsFirst)))
            env["REDHEX_ROOT_CONSTANTS_FIRST"] = custom.RootConstantsFirst ? "1" : "0";
        if (Has(nameof(CustomOverrides.WaveRange)))
            env["REDHEX_WAVE_RANGE"] = custom.WaveRange ? "1" : "0";
        if (Has(nameof(CustomOverrides.HelperWaves)))
            env["REDHEX_HELPER_WAVES"] = custom.HelperWaves ? "1" : "0";

        if (Has(nameof(CustomOverrides.TestVramBudgetMb)))
        {
            if (custom.TestVramBudgetMb is > 0)
                env["REDHEX_TEST_VRAM_BUDGET_MB"] = custom.TestVramBudgetMb.Value.ToString();
            else
                env.Remove("REDHEX_TEST_VRAM_BUDGET_MB");
        }
    }

    /// <summary>
    /// Resolves the clean profile + hardware-tier environment without ExtraSwitches,
    /// TestVariables, or CustomOverrides, so Settings diff indicators stay accurate.
    /// </summary>
    public static Dictionary<string, string> ResolveProfileBaseline(
        string rootDir,
        string gameDir,
        LauncherPrefs prefs,
        HardwareReport? hw,
        bool allowResolutionMod = true)
    {
        return ResolveLaunchPlan(
            rootDir,
            gameDir,
            prefs with { ExtraSwitches = "" },
            custom: null,
            hw,
            allowResolutionMod: allowResolutionMod,
            testVariables: null).Env;
    }

    public static bool IsShaderCacheSwitch(string? key) =>
        string.Equals(key, "REDHEX_WAVE_RANGE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "REDHEX_HELPER_WAVES", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Puts the solved invariants back after any profile or customizer pass, so
    /// no combination can quietly break them.
    /// </summary>
    public static void ReassertInvariants(Dictionary<string, string> env)
    {
        env["REDHEX_SCALAR_SPLITS"] = "0";
        env["REDHEX_SKIP_PIPELINES"] = "240cb516c1af0bc3";
        env["REDHEX_COMPUTE_WAIT_MS"] = "5000";
        env["REDHEX_FSR_PC"] = "1";
    }

    /// <summary>Profiles the launcher offers: from profiles.json when loaded, else built in.</summary>
    public static (string Key, string Title, string Blurb)[] Profiles => _data?.Profiles ?? BuiltinProfiles;

    /// <summary>Customizer metadata: from switches.json when loaded, else built in.</summary>
    public static SettingMeta[] Metadata => _data?.Metadata ?? BuiltinMetadata;

    private sealed record ReleaseData(
        (string Key, string Title, string Blurb)[]? Profiles,
        Dictionary<string, string>? Base,
        Dictionary<string, Dictionary<string, string>>? Overrides,
        SettingMeta[]? Metadata);

    private static ReleaseData? _data;

    /// <summary>Where the active catalog came from, for the status line and bug reports.</summary>
    public static string DataSource { get; private set; } = "built-in";

    /// <summary>Drops loaded data and goes back to the built-in catalog.</summary>
    public static void ResetReleaseData()
    {
        _data = null;
        DataSource = "built-in";
    }

    private static string? FindData(string rootDir, string name)
    {
        foreach (var dir in new[] { rootDir, Path.Combine(rootDir, "release") })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// Loads profiles.json and switches.json from the release root (or its
    /// release\ folder). Each file is all-or-nothing: a missing, unreadable or
    /// invalid file keeps the built-in catalog for that part, and the reason is
    /// in <see cref="DataSource"/>. The invariants are always reasserted from
    /// code after any profile, so a file can never break them.
    /// </summary>
    public static void LoadReleaseData(string rootDir)
    {
        ResetReleaseData();
        var notes = new List<string>();
        (string, string, string)[]? profiles = null;
        Dictionary<string, string>? baseEnv = null;
        Dictionary<string, Dictionary<string, string>>? overrides = null;
        SettingMeta[]? meta = null;

        var pPath = FindData(rootDir, "profiles.json");
        if (pPath == null) notes.Add("profiles: built-in");
        else
        {
            try
            {
                (profiles, baseEnv, overrides) = ParseProfiles(File.ReadAllText(pPath, Encoding.UTF8));
                notes.Add("profiles: " + Path.GetRelativePath(rootDir, pPath));
            }
            catch (Exception ex) { notes.Add("profiles: built-in (" + Path.GetFileName(pPath) + " rejected: " + ex.Message + ")"); }
        }

        var sPath = FindData(rootDir, "switches.json");
        if (sPath == null) notes.Add("switches: built-in");
        else
        {
            try
            {
                meta = ParseSwitches(File.ReadAllText(sPath, Encoding.UTF8));
                notes.Add("switches: " + Path.GetRelativePath(rootDir, sPath));
            }
            catch (Exception ex) { notes.Add("switches: built-in (" + Path.GetFileName(sPath) + " rejected: " + ex.Message + ")"); }
        }

        if (profiles != null || meta != null)
            _data = new ReleaseData(profiles, baseEnv, overrides, meta);
        DataSource = string.Join("; ", notes);
    }

    private static string RequireSwitch(string key)
    {
        if (!key.StartsWith("REDHEX_", StringComparison.Ordinal) &&
            !key.StartsWith("MIMALLOC_", StringComparison.Ordinal))
            throw new InvalidDataException($"'{key}' is not a REDHEX_ or MIMALLOC_ switch");
        return key;
    }

    private static Dictionary<string, string> ReadMap(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException("expected an object of switches");
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.EnumerateObject())
            map[RequireSwitch(p.Name)] = p.Value.GetString() ?? throw new InvalidDataException(p.Name + " is not a string");
        return map;
    }

    internal static ((string, string, string)[], Dictionary<string, string>, Dictionary<string, Dictionary<string, string>>)
        ParseProfiles(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException("unsupported schema");
        var baseEnv = ReadMap(root.GetProperty("base"));
        if (baseEnv.Count == 0) throw new InvalidDataException("empty base block");
        var list = new List<(string, string, string)>();
        var overrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in root.GetProperty("profiles").EnumerateArray())
        {
            var key = p.GetProperty("key").GetString();
            if (string.IsNullOrWhiteSpace(key) || overrides.ContainsKey(key))
                throw new InvalidDataException("profile without a unique key");
            list.Add((key, p.GetProperty("title").GetString() ?? key, p.GetProperty("blurb").GetString() ?? ""));
            overrides[key] = ReadMap(p.GetProperty("overrides"));
        }
        if (list.Count == 0) throw new InvalidDataException("no profiles");
        return (list.ToArray(), baseEnv, overrides);
    }

    internal static SettingMeta[] ParseSwitches(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException("unsupported schema");
        var list = new List<SettingMeta>();
        foreach (var m in root.GetProperty("switches").EnumerateArray())
        {
            list.Add(new SettingMeta(
                RequireSwitch(m.GetProperty("key").GetString() ?? ""),
                m.GetProperty("label").GetString() ?? "",
                m.GetProperty("category").GetString() ?? "",
                m.GetProperty("summary").GetString() ?? "",
                m.GetProperty("impact").GetString() ?? "",
                m.GetProperty("default").GetString() ?? "",
                m.GetProperty("allowed").EnumerateArray().Select(a => a.GetString() ?? "").ToArray()));
        }
        if (list.Count == 0) throw new InvalidDataException("no switches");
        return list.ToArray();
    }

    /// <summary>Placeholders the release data files use for per-install paths.</summary>
    public const string RootToken = "{root}";
    public const string GameToken = "{game}";
    /// <summary>The shader cache and data folders (<see cref="StoragePaths"/>).</summary>
    public const string CacheToken = "{cache}";
    public const string DataToken = "{data}";

    /// <summary>
    /// <c>profiles.json</c>: the base block (paths as <see cref="RootToken"/>,
    /// <see cref="GameToken"/>, <see cref="CacheToken"/> and <see cref="DataToken"/>,
    /// Frame Generation on), each official profile as
    /// the keys it changes, and the invariants every launch reasserts. Built
    /// from this catalog, so the shipped file cannot drift from the code.
    /// </summary>
    public static string ProfilesJson()
    {
        var basePrefs = new LauncherPrefs("balanced", FrameGen: true, SkipIntro: false);
        var baseEnv = BuiltinBaseEnv(RootToken, GameToken, CacheToken, DataToken, basePrefs);
        var invariants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ReassertInvariants(invariants);

        var profiles = BuiltinProfiles.Select(p =>
        {
            var env = BuiltinBaseEnv(RootToken, GameToken, CacheToken, DataToken, basePrefs);
            BuiltinApplyProfile(env, p.Key);
            var overrides = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in env)
                if (!baseEnv.TryGetValue(kv.Key, out var v) || v != kv.Value)
                    overrides[kv.Key] = kv.Value;
            return new { key = p.Key, title = p.Title, blurb = p.Blurb, overrides };
        }).ToArray();

        var doc = new
        {
            schema = 1,
            generatedFrom = "tools/launcher/Services/EnvCatalog.cs",
            pathTokens = new { root = RootToken, game = GameToken, cache = CacheToken, data = DataToken },
            @base = new SortedDictionary<string, string>(baseEnv, StringComparer.Ordinal),
            invariants = new SortedDictionary<string, string>(invariants, StringComparer.Ordinal),
            profiles
        };
        return Serialize(doc);
    }

    /// <summary><c>switches.json</c>: the customizer's switch metadata.</summary>
    public static string SwitchesJson()
    {
        var doc = new
        {
            schema = 1,
            generatedFrom = "tools/launcher/Services/EnvCatalog.cs",
            switches = BuiltinMetadata.Select(m => new
            {
                key = m.Key,
                label = m.Label,
                category = m.Category,
                summary = m.Summary,
                impact = m.Impact,
                @default = m.DefaultValue,
                allowed = m.AllowedValues
            }).ToArray()
        };
        return Serialize(doc);
    }

    private static string Serialize(object doc) =>
        JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }).Replace("\r\n", "\n") + "\n";

    public static string ExportAsBat(Dictionary<string, string> env, string console = "series-s")
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal");
        sb.AppendLine("REM Exported by RedHex Launcher (UTF-8 no BOM)");
        sb.AppendLine("set \"ROOT=%~dp0\"");
        sb.AppendLine("if \"%ROOT:~-1%\"==\"\\\" set \"ROOT=%ROOT:~0,-1%\"");
        sb.AppendLine("call \"%ROOT%\\config.bat\"");
        sb.AppendLine("for /f \"delims==\" %%V in ('set REDHEX_ 2^>nul') do set \"%%V=\"");
        sb.AppendLine("for /f \"delims==\" %%V in ('set MIMALLOC_ 2^>nul') do set \"%%V=\"");
        foreach (var kv in env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Key.Equals("REDHEX_GAME_DIR", StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("set \"REDHEX_GAME_DIR=%GAME_DIR%\"");
            else if (kv.Key.Equals("REDHEX_FIDELITYFX_DIR", StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("set \"REDHEX_FIDELITYFX_DIR=%ROOT%\\fidelityfx\"");
            else if (kv.Key.Equals("REDHEX_LOG_FILE", StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("set \"REDHEX_LOG_FILE=%ROOT%\\logs\\last_run.log\"");
            else
                sb.AppendLine($"set \"{kv.Key}={kv.Value}\"");
        }
        sb.AppendLine("pushd \"%ROOT%\"");
        sb.AppendLine("set \"RUNTIME=%ROOT%\\redhex.exe\"");
        sb.AppendLine($"start \"\" /WAIT /B \"%RUNTIME%\" run --console {(string.IsNullOrWhiteSpace(console) ? "series-s" : console)} \"%GAME_EXE%\" --execute");
        sb.AppendLine("popd");
        sb.AppendLine("pause");
        return sb.ToString();
    }

    public static void SaveCustomJson(string path, CustomOverrides custom)
    {
        var json = JsonSerializer.Serialize(custom, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    public static CustomOverrides? LoadCustomJson(string path)
    {
        var json = File.ReadAllText(path, Encoding.UTF8);
        var loaded = JsonSerializer.Deserialize<CustomOverrides>(json);
        if (loaded != null) loaded.Customized = true;
        return loaded;
    }
}
