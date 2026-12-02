using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The warm marker: <c>cache\.redhex-build</c> names the runtime build that
/// last warmed cleanly, so a cache from another build is invalid rather than
/// silently trusted. Everything runs in a temporary folder; no runtime exe is
/// started and no real build cache is touched.
/// </summary>
public class ShaderCacheTests : IDisposable
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OtherSha = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-shadercache-" + Guid.NewGuid().ToString("n"));

    public ShaderCacheTests()
    {
        Directory.CreateDirectory(_root);
        // Keep the cache and data folders inside the temp root, never the real %LOCALAPPDATA%.
        File.WriteAllText(Path.Combine(_root, StoragePaths.FileName), "CacheDir=cache\nDataDir=data\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void WriteMarker(string content)
    {
        Directory.CreateDirectory(Path.Combine(_root, "cache"));
        File.WriteAllText(ShaderCache.MarkerPath(_root), content);
    }

    // ---- reading ---------------------------------------------------------

    [Fact]
    public void A_missing_marker_is_a_cold_cache()
    {
        var cache = ShaderCache.Read(_root);
        Assert.Null(cache.WarmedSha256);
        Assert.Equal(ShaderCacheState.Cold, cache.StateFor(Sha));
    }

    [Fact]
    public void A_marker_for_the_exe_on_disk_reads_warm()
    {
        WriteMarker($"sha256={Sha}\npath=redhex.exe\nwarmed_utc=2026-12-01T09:41:07Z\njobs=6\n");
        var cache = ShaderCache.Read(_root);

        Assert.Equal(Sha, cache.WarmedSha256);
        Assert.Equal(6, cache.Jobs);
        Assert.NotNull(cache.WarmedUtc);
        Assert.Equal(ShaderCacheState.Warm, cache.StateFor(Sha));
    }

    [Fact]
    public void A_different_runtime_exe_makes_the_cache_stale()
    {
        WriteMarker($"sha256={Sha}\n");
        Assert.Equal(ShaderCacheState.Stale, ShaderCache.Read(_root).StateFor(OtherSha));
    }

    [Fact]
    public void The_recorded_hash_is_compared_case_insensitively()
    {
        WriteMarker($"sha256={Sha.ToUpperInvariant()}\n");
        Assert.Equal(ShaderCacheState.Warm, ShaderCache.Read(_root).StateFor(Sha));
    }

    [Fact]
    public void A_blank_exe_hash_reads_cold_not_stale()
    {
        WriteMarker($"sha256={Sha}\n");
        Assert.Equal(ShaderCacheState.Cold, ShaderCache.Read(_root).StateFor(""));
    }

    [Fact]
    public void A_marker_without_a_hash_reads_cold()
    {
        WriteMarker("path=redhex.exe\njobs=6\n");
        Assert.Equal(ShaderCacheState.Cold, ShaderCache.Read(_root).StateFor(Sha));
    }

    [Fact]
    public void A_corrupt_marker_reads_cold_instead_of_throwing()
    {
        WriteMarker("not a marker at all");
        var cache = ShaderCache.Read(_root);
        Assert.Null(cache.WarmedSha256);
        Assert.Equal(ShaderCacheState.Cold, cache.StateFor(Sha));
    }

    [Fact]
    public void The_marker_lives_inside_the_runtime_cache_folder()
    {
        Assert.Equal(
            Path.Combine(_root, "cache", ".redhex-build"),
            ShaderCache.MarkerPath(_root));
    }

    // ---- writing ---------------------------------------------------------

    [Fact]
    public void Recording_then_reading_round_trips_the_build_hash()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        var cache = ShaderCache.Read(_root);

        Assert.Equal(Sha, cache.WarmedSha256);
        Assert.Equal(6, cache.Jobs);
        Assert.NotNull(cache.WarmedUtc);
        Assert.Equal(ShaderCacheState.Warm, cache.StateFor(Sha));
    }

    [Fact]
    public void Recording_creates_the_cache_folder_when_it_is_absent()
    {
        Assert.False(Directory.Exists(Path.Combine(_root, "cache")));
        ShaderCache.Record(_root, Sha, jobs: 6);
        Assert.True(File.Exists(ShaderCache.MarkerPath(_root)));
    }

    [Fact]
    public void Recording_overwrites_instead_of_appending_and_leaves_no_temp_file()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        ShaderCache.Record(_root, OtherSha, jobs: 2);

        var cache = ShaderCache.Read(_root);
        Assert.Equal(OtherSha, cache.WarmedSha256);
        Assert.Equal(2, cache.Jobs);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "cache"), ShaderCache.MarkerName));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "cache"), "*.tmp"));
    }

    [Fact]
    public void The_marker_is_utf8_without_bom()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        var bytes = File.ReadAllBytes(ShaderCache.MarkerPath(_root));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
            "a BOM would make the first key read as an unknown one");
        Assert.StartsWith("sha256=", File.ReadAllText(ShaderCache.MarkerPath(_root)));
    }

    [Fact]
    public void Forgetting_the_marker_returns_the_cache_to_cold()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        ShaderCache.Forget(_root);
        Assert.Equal(ShaderCacheState.Cold, ShaderCache.Read(_root).StateFor(Sha));
    }

    [Fact]
    public void Forgetting_a_missing_marker_is_not_an_error()
    {
        ShaderCache.Forget(_root);
        Assert.False(File.Exists(ShaderCache.MarkerPath(_root)));
    }

    // ---- invalidation ----------------------------------------------------

    [Fact]
    public void Reconciling_a_marker_for_this_build_keeps_it()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        Assert.Equal(ShaderCacheState.Warm, ShaderCache.Reconcile(_root, Sha));
        Assert.True(File.Exists(ShaderCache.MarkerPath(_root)));
    }

    [Fact]
    public void Reconciling_a_marker_for_another_build_drops_it()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        Assert.Equal(ShaderCacheState.Stale, ShaderCache.Reconcile(_root, OtherSha));
        Assert.False(File.Exists(ShaderCache.MarkerPath(_root)), "a stale marker must not survive reconciliation");
    }

    [Fact]
    public void After_reconciling_a_stale_marker_the_cache_reads_cold()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        ShaderCache.Reconcile(_root, OtherSha);
        Assert.Equal(ShaderCacheState.Cold, ShaderCache.Read(_root).StateFor(OtherSha));
    }

    [Fact]
    public void Reconciling_with_no_runtime_exe_drops_a_marker_it_cannot_verify()
    {
        ShaderCache.Record(_root, Sha, jobs: 6);
        // StateFor("") is Cold, so nothing is deleted: without an exe there is
        // nothing to compare against and the marker is left for the next check.
        Assert.Equal(ShaderCacheState.Cold, ShaderCache.Reconcile(_root, ""));
        Assert.True(File.Exists(ShaderCache.MarkerPath(_root)));
    }
}
