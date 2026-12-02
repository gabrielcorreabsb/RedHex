using System.IO;
using System.Text.Json;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// release\profiles.json and release\switches.json are generated from
/// EnvCatalog. These tests fail when the shipped files drift from the code.
/// To regenerate: set LAUNCHER_REGEN_DATA=1 and run this class.
/// </summary>
[CollectionDefinition("EnvCatalogData", DisableParallelization = true)]
public sealed class EnvCatalogDataCollection { }

[Collection("EnvCatalogData")]
public class ReleaseDataTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-data-" + Guid.NewGuid().ToString("n"));

    public ReleaseDataTests()
    {
        Directory.CreateDirectory(_root);
        // Keep the cache and data folders inside the temp root, never the real %LOCALAPPDATA%.
        File.WriteAllText(Path.Combine(_root, StoragePaths.FileName), "CacheDir=cache\nDataDir=data\n");
    }

    public void Dispose()
    {
        EnvCatalog.ResetReleaseData();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Dictionary<string, string> Launch(string root, string profile) =>
        EnvCatalog.BuildLaunchEnv(root, @"G:\game", new LauncherPrefs(profile, FrameGen: false, SkipIntro: false), null);

    private static string RepoRelease([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "release"));

    private static void Check(string name, string expected)
    {
        var path = Path.Combine(RepoRelease(), name);
        if (Environment.GetEnvironmentVariable("LAUNCHER_REGEN_DATA") == "1")
            File.WriteAllText(path, expected, new System.Text.UTF8Encoding(false));
        Assert.True(File.Exists(path), path + " is missing");
        Assert.Equal(expected, File.ReadAllText(path).Replace("\r\n", "\n"));
    }

    [Fact]
    public void Shipped_profiles_json_matches_the_catalog() => Check("profiles.json", EnvCatalog.ProfilesJson());

    [Fact]
    public void Shipped_switches_json_matches_the_catalog() => Check("switches.json", EnvCatalog.SwitchesJson());

    [Fact]
    public void Profiles_json_lists_every_profile_and_keeps_the_invariants()
    {
        using var doc = JsonDocument.Parse(EnvCatalog.ProfilesJson());
        var keys = doc.RootElement.GetProperty("profiles").EnumerateArray()
            .Select(p => p.GetProperty("key").GetString()).ToArray();
        Assert.Equal(EnvCatalog.BuiltinProfiles.Select(p => p.Key), keys);
        var inv = doc.RootElement.GetProperty("invariants");
        Assert.Equal("0", inv.GetProperty("REDHEX_SCALAR_SPLITS").GetString());
        Assert.Equal("5000", inv.GetProperty("REDHEX_COMPUTE_WAIT_MS").GetString());
        var safe = doc.RootElement.GetProperty("profiles").EnumerateArray().First(p => p.GetProperty("key").GetString() == "safe");
        Assert.Equal("1", safe.GetProperty("overrides").GetProperty("REDHEX_VSYNC").GetString());
    }

    [Fact]
    public void The_shipped_files_give_the_same_launch_environment_as_the_built_in_catalog()
    {
        File.WriteAllText(Path.Combine(_root, "profiles.json"), EnvCatalog.ProfilesJson());
        File.WriteAllText(Path.Combine(_root, "switches.json"), EnvCatalog.SwitchesJson());
        foreach (var p in EnvCatalog.BuiltinProfiles)
        {
            EnvCatalog.ResetReleaseData();
            var builtIn = Launch(_root, p.Key);
            EnvCatalog.LoadReleaseData(_root);
            Assert.Equal(builtIn.OrderBy(k => k.Key), Launch(_root, p.Key).OrderBy(k => k.Key));
        }
        Assert.Contains("profiles: profiles.json", EnvCatalog.DataSource);
        Assert.Contains("switches: switches.json", EnvCatalog.DataSource);
        Assert.DoesNotContain(_root, EnvCatalog.DataSource);
        Assert.Equal(EnvCatalog.BuiltinMetadata.Length, EnvCatalog.Metadata.Length);
    }

    [Fact]
    public void A_profile_edited_in_the_file_is_used_but_the_invariants_are_not()
    {
        var json = EnvCatalog.ProfilesJson().Replace(
            "\"REDHEX_FILE_PHYSICAL\": \"1\"\n      }",
            "\"REDHEX_FILE_PHYSICAL\": \"1\",\n        \"REDHEX_COMPUTE_WAIT_MS\": \"50\",\n        \"REDHEX_THIN_THREADS\": \"8\"\n      }");
        Directory.CreateDirectory(Path.Combine(_root, "release"));
        File.WriteAllText(Path.Combine(_root, "release", "profiles.json"), json);
        EnvCatalog.LoadReleaseData(_root);
        var env = Launch(_root, "low_commit");
        Assert.Equal("8", env["REDHEX_THIN_THREADS"]);
        Assert.Equal("5000", env["REDHEX_COMPUTE_WAIT_MS"]);
        Assert.Equal(Path.Combine(_root, "cache"), env["REDHEX_CACHE_DIR"]);
        Assert.Contains("profiles: " + Path.Combine("release", "profiles.json"), EnvCatalog.DataSource);
        Assert.Contains("switches: built-in", EnvCatalog.DataSource);
        Assert.DoesNotContain(_root, EnvCatalog.DataSource);
    }

    [Fact]
    public void Bug_report_records_relative_catalog_source_without_root_path()
    {
        Directory.CreateDirectory(Path.Combine(_root, "release"));
        File.WriteAllText(Path.Combine(_root, "release", "profiles.json"), EnvCatalog.ProfilesJson());
        File.WriteAllText(Path.Combine(_root, "release", "switches.json"), EnvCatalog.SwitchesJson());
        EnvCatalog.LoadReleaseData(_root);

        var hw = new HardwareReport(
            "Windows 11", "CPU", 16, true, "Radeon RX 9070 XT", 16.0, "25.3.1",
            true, false, false, 32.0, 24.0, 4096, 4096, "Off",
            "balanced", true, false, "ok", "OK", "", null, null);
        var wave = new WaveInfo(13, "dev", "bdfc0e4d", "2026-12-01", "deadbeef", null, false);
        var prefs = new LauncherPrefs("balanced", FrameGen: true, SkipIntro: false);
        var env = Launch(_root, "balanced");
        var input = new BugReportInput("test", "scene", "repro", null, null, true, null);

        var bundle = LocalZipReportSink.BuildPreview(_root, hw, wave, prefs, env, input);
        using var doc = JsonDocument.Parse(bundle.ReportJson);
        var source = doc.RootElement.GetProperty("launch").GetProperty("catalog_source").GetString();

        Assert.NotNull(source);
        Assert.Contains("profiles: " + Path.Combine("release", "profiles.json"), source);
        Assert.Contains("switches: " + Path.Combine("release", "switches.json"), source);
        Assert.DoesNotContain(_root, source);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"schema\": 2, \"base\": {}, \"profiles\": []}")]
    [InlineData("{\"schema\": 1, \"base\": {\"PATH\": \"x\"}, \"profiles\": [{\"key\": \"a\", \"title\": \"a\", \"blurb\": \"\", \"overrides\": {}}]}")]
    [InlineData("{\"schema\": 1, \"base\": {\"REDHEX_LOG\": \"info\"}, \"profiles\": []}")]
    public void A_bad_profiles_file_keeps_the_built_in_catalog(string json)
    {
        File.WriteAllText(Path.Combine(_root, "profiles.json"), json);
        EnvCatalog.LoadReleaseData(_root);
        Assert.Same(EnvCatalog.BuiltinProfiles, EnvCatalog.Profiles);
        Assert.Contains("rejected", EnvCatalog.DataSource);
        Assert.Equal("1", Launch(_root, "balanced")["REDHEX_FSR_PC"]);
    }
}
