using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

public class StoragePathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-storage-" + Guid.NewGuid().ToString("n"));

    public StoragePathsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Without_storage_ini_the_runtime_defaults_apply()
    {
        Assert.Equal(StoragePaths.DefaultDir("cache"), StoragePaths.CacheDir(_root));
        Assert.Equal(StoragePaths.DefaultDir("data"), StoragePaths.DataDir(_root));
        Assert.EndsWith(Path.Combine("redhex", "cache"), StoragePaths.DefaultDir("cache"));
    }

    [Fact]
    public void Chosen_folders_round_trip_and_defaults_are_stored_empty()
    {
        var cache = Path.Combine(_root, "elsewhere", "cache");
        StoragePaths.Save(_root, cache, StoragePaths.DefaultDir("data"));

        Assert.Equal(cache, StoragePaths.CacheDir(_root));
        Assert.Equal(StoragePaths.DefaultDir("data"), StoragePaths.DataDir(_root));
        Assert.Contains("DataDir=\r\n", File.ReadAllText(StoragePaths.FilePath(_root)));
    }

    [Fact]
    public void Relative_entries_resolve_against_the_runtime_folder()
    {
        File.WriteAllText(StoragePaths.FilePath(_root), "; comment\nCacheDir=cache\nDataDir=\"data\"\n");
        Assert.Equal(Path.Combine(_root, "cache"), StoragePaths.CacheDir(_root));
        Assert.Equal(Path.Combine(_root, "data"), StoragePaths.DataDir(_root));
    }

    [Fact]
    public void Cache_and_data_cannot_share_a_folder()
    {
        var same = Path.Combine(_root, "same");
        Assert.Throws<ArgumentException>(() => StoragePaths.Save(_root, same, same));
        Assert.False(File.Exists(StoragePaths.FilePath(_root)));
    }

    [Fact]
    public void Launch_env_and_exported_bat_use_the_chosen_folders()
    {
        var cache = Path.Combine(_root, "my cache");
        var data = Path.Combine(_root, "my data");
        StoragePaths.Save(_root, cache, data);

        var env = EnvCatalog.BuildLaunchEnv(_root, @"G:\game", new LauncherPrefs("balanced", false, false), null);
        Assert.Equal(cache, env["REDHEX_CACHE_DIR"]);
        Assert.Equal(data, env["REDHEX_DATA_DIR"]);

        var bat = EnvCatalog.ExportAsBat(env);
        Assert.Contains($"set \"REDHEX_CACHE_DIR={cache}\"", bat);
        Assert.Contains($"set \"REDHEX_DATA_DIR={data}\"", bat);
    }
}
