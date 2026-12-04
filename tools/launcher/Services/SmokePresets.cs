namespace RedHexLauncher.Services;

public sealed record SmokeScenario(
    string Key,
    string LabelKey,
    string ProfileA,
    bool FrameGenA,
    string ExtraA,
    string ProfileB,
    bool FrameGenB,
    string ExtraB,
    bool UsesCurrentSettings = false
);

/// <summary>
/// Built-in 1-click A/B benchmark scenarios for the Smoke tab, plus shader-cache
/// key divergence detection between A and B.
/// </summary>
public static class SmokePresets
{
    public static readonly SmokeScenario[] All =
    {
        new("manual", "Smoke_Scenario_Manual", "balanced", false, "", "safe", false, ""),
        new("rdna4_pack", "Smoke_Scenario_Rdna4Pack",
            "balanced", false, "REDHEX_TIGHT_ALIGNMENT=0;REDHEX_ENHANCED_BARRIERS=0;REDHEX_CONST_RING_UPLOAD=0",
            "balanced", false, "REDHEX_TIGHT_ALIGNMENT=1;REDHEX_ENHANCED_BARRIERS=1;REDHEX_CONST_RING_UPLOAD=1"),
        new("enhanced_barriers", "Smoke_Scenario_EnhancedBarriers",
            "balanced", false, "REDHEX_ENHANCED_BARRIERS=0",
            "balanced", false, "REDHEX_ENHANCED_BARRIERS=1"),
        new("const_ring", "Smoke_Scenario_ConstRing",
            "balanced", false, "REDHEX_CONST_RING_UPLOAD=0",
            "balanced", false, "REDHEX_CONST_RING_UPLOAD=1"),
        new("tight_alignment", "Smoke_Scenario_TightAlignment",
            "balanced", false, "REDHEX_TIGHT_ALIGNMENT=0",
            "balanced", false, "REDHEX_TIGHT_ALIGNMENT=1"),
        new("waitable_swapchain", "Smoke_Scenario_WaitableSwapchain",
            "balanced", false, "",
            "balanced", false, "REDHEX_WAITABLE_SWAPCHAIN=2"),
        new("wave_range", "Smoke_Scenario_WaveRange",
            "balanced", false, "REDHEX_WAVE_RANGE=0",
            "balanced", false, "REDHEX_WAVE_RANGE=1"),
        new("helper_waves", "Smoke_Scenario_HelperWaves",
            "balanced", false, "REDHEX_HELPER_WAVES=0",
            "balanced", false, "REDHEX_HELPER_WAVES=1"),
        new("antilag2", "Smoke_Scenario_AntiLag2",
            "balanced", false, "REDHEX_ANTILAG2=0",
            "balanced", false, "REDHEX_ANTILAG2=1"),
        new("current_settings", "Smoke_Scenario_CurrentSettings",
            "balanced", false, "",
            "balanced", false, "", UsesCurrentSettings: true),
    };

    /// <summary>
    /// Returns true when A and B configure different values for switches that
    /// alter the shader_cache key (REDHEX_WAVE_RANGE default 1, REDHEX_HELPER_WAVES default 0).
    /// </summary>
    public static bool ShaderCacheKeysDiffer(string? extraA, string? extraB)
    {
        var (mapA, _) = EnvCatalog.ParseExtraSwitches(extraA);
        var (mapB, _) = EnvCatalog.ParseExtraSwitches(extraB);

        string Val(Dictionary<string, string> map, string key, string def) =>
            map.TryGetValue(key, out var v) ? v.Trim() : def;

        return !string.Equals(Val(mapA, "REDHEX_WAVE_RANGE", "1"), Val(mapB, "REDHEX_WAVE_RANGE", "1"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Val(mapA, "REDHEX_HELPER_WAVES", "0"), Val(mapB, "REDHEX_HELPER_WAVES", "0"), StringComparison.OrdinalIgnoreCase);
    }
}
