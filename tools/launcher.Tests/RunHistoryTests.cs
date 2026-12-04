using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

public class RunHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-history-" + Guid.NewGuid().ToString("n"));

    public RunHistoryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void SmokePresets_all_reference_valid_profiles_and_parseable_switches()
    {
        var profileKeys = EnvCatalog.BuiltinProfiles.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.NotEmpty(SmokePresets.All);

        foreach (var sc in SmokePresets.All)
        {
            Assert.Contains(sc.ProfileA, profileKeys);
            Assert.Contains(sc.ProfileB, profileKeys);

            var (_, invalidA) = EnvCatalog.ParseExtraSwitches(sc.ExtraA);
            var (_, invalidB) = EnvCatalog.ParseExtraSwitches(sc.ExtraB);
            Assert.Empty(invalidA);
            Assert.Empty(invalidB);
        }
    }

    [Fact]
    public void ShaderCacheKeysDiffer_detects_wave_range_and_helper_waves_mismatches()
    {
        Assert.False(SmokePresets.ShaderCacheKeysDiffer("", ""));
        Assert.False(SmokePresets.ShaderCacheKeysDiffer("REDHEX_WAVE_RANGE=1", ""));
        Assert.False(SmokePresets.ShaderCacheKeysDiffer("REDHEX_HELPER_WAVES=0", ""));
        Assert.False(SmokePresets.ShaderCacheKeysDiffer("REDHEX_ENHANCED_BARRIERS=0", "REDHEX_ENHANCED_BARRIERS=1"));

        Assert.True(SmokePresets.ShaderCacheKeysDiffer("REDHEX_WAVE_RANGE=0", "REDHEX_WAVE_RANGE=1"));
        Assert.True(SmokePresets.ShaderCacheKeysDiffer("REDHEX_WAVE_RANGE=0", ""));
        Assert.True(SmokePresets.ShaderCacheKeysDiffer("", "REDHEX_HELPER_WAVES=1"));
        Assert.True(SmokePresets.ShaderCacheKeysDiffer("REDHEX_HELPER_WAVES=0", "REDHEX_HELPER_WAVES=1"));
    }

    [Fact]
    public void LoadRecent_reads_normal_and_smoke_runs_newest_first_and_ignores_corrupt_json()
    {
        Assert.Empty(RunHistory.LoadRecent(_root));

        var run1Folder = RunCardWriter.CreateRunFolder(_root, "20261201-100000-aaaaaa");
        RunCardWriter.Write(MakeCard(run1Folder, "20261201-100000-aaaaaa", new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), "balanced", false));

        var smokeRunFolder = Path.Combine(RunCardWriter.RunsDir(_root), "smoke-20261204-010000", "B-02");
        Directory.CreateDirectory(smokeRunFolder);
        File.WriteAllText(Path.Combine(smokeRunFolder, "run.log"), "log");
        RunCardWriter.Write(MakeCard(smokeRunFolder, "20261204-010000-bbbbbb", new DateTimeOffset(2026, 12, 4, 1, 0, 0, TimeSpan.Zero), "wave13_fps", true));

        var corruptFolder = RunCardWriter.CreateRunFolder(_root, "20261203-120000-cccccc");
        File.WriteAllText(Path.Combine(corruptFolder, "run.json"), "{ invalid json");

        var entries = RunHistory.LoadRecent(_root, maxCount: 8);
        Assert.Equal(2, entries.Count);

        Assert.Equal("20261204-010000-bbbbbb", entries[0].Id);
        Assert.True(entries[0].IsSmoke);
        Assert.Equal("B-02", entries[0].SmokeLabel);
        Assert.True(entries[0].HasLog);
        Assert.Equal("wave13_fps", entries[0].Profile);
        Assert.True(entries[0].FrameGen);

        Assert.Equal("20261201-100000-aaaaaa", entries[1].Id);
        Assert.False(entries[1].IsSmoke);
        Assert.False(entries[1].HasLog);

        Assert.Single(RunHistory.LoadRecent(_root, maxCount: 1));
    }

    private static RunCard MakeCard(string folder, string id, DateTimeOffset createdUtc, string profile, bool fg) => new(
        Id: id,
        Folder: folder,
        CreatedUtc: createdUtc,
        RuntimeSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RuntimeVersion: "redhex 13.0.0",
        LauncherVersion: "1.0.0",
        Profile: profile,
        Tier: "12-16+ GB VRAM",
        Console: "series-s",
        FrameGen: fg,
        Configuration: RunConfiguration.B,
        EffectiveEnvDiff: new Dictionary<string, string>(),
        UserOverrides: new Dictionary<string, string>(),
        Hardware: new RunHardware("AMD Radeon RX 9070 XT", 16.0, "26.1.1", "CPU", 16, 32.0, 16384, 24.0),
        Preflight: new PreflightRecord("clean", false, Array.Empty<string>(), Array.Empty<string>()),
        LogFile: null,
        FrameTimesFile: null,
        Customized: true,
        CustomOverridesDiff: new Dictionary<string, string> { ["REDHEX_ENHANCED_BARRIERS"] = "1" });
}
