using System.Globalization;
using System.IO;
using System.Xml.Linq;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The resource files: English is the default, and the pt-BR file carries the
/// same keys so a translated screen is never missing a line.
/// </summary>
public class ResourceTests
{
    private static readonly XNamespace Xml = "urn:schemas-microsoft-com:xml-msdata";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, ".redhex-root")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ResxPath(string name) =>
        Path.Combine(RepoRoot(), "tools", "launcher", "Resources", name);

    private static HashSet<string> Keys(string resxPath)
    {
        var doc = XDocument.Load(resxPath);
        return doc.Root!.Elements("data")
            .Select(e => e.Attribute("name")?.Value)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.Ordinal);
    }

    [Fact]
    public void The_english_table_exists_and_is_not_empty()
    {
        Assert.True(File.Exists(ResxPath("Strings.resx")));
        Assert.NotEmpty(Keys(ResxPath("Strings.resx")));
    }

    [Fact]
    public void Brazil_has_exactly_the_english_keys()
    {
        var english = Keys(ResxPath("Strings.resx"));
        var brazil = Keys(ResxPath("Strings.pt-BR.resx"));

        var missing = english.Except(brazil).OrderBy(k => k).ToList();
        var extra = brazil.Except(english).OrderBy(k => k).ToList();
        Assert.True(missing.Count == 0, "pt-BR is missing: " + string.Join(", ", missing));
        Assert.True(extra.Count == 0, "pt-BR has keys English does not: " + string.Join(", ", extra));
    }

    [Fact]
    public void No_translated_value_is_blank()
    {
        foreach (var culture in new[] { "Strings.resx", "Strings.pt-BR.resx" })
        {
            var doc = XDocument.Load(ResxPath(culture));
            foreach (var entry in doc.Root!.Elements("data"))
            {
                var value = entry.Element("value")?.Value ?? "";
                Assert.False(string.IsNullOrWhiteSpace(value), $"{culture}: {entry.Attribute("name")?.Value} is blank");
            }
        }
    }

    [Fact]
    public void English_is_the_default_and_a_known_key_resolves()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        Assert.Equal("Pre-flight checklist", Strings.Get("Preflight_Title"));
        Assert.Equal("All rows green. This run is valid for measurements.", Strings.Get("Preflight_AllGreen"));
    }

    [Fact]
    public void Brazil_resolves_the_same_key_from_the_satellite()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("pt-BR");
            Assert.Equal("Verificação pré-voo", Strings.Get("Preflight_Title"));
            Assert.Contains("resumo", Strings.Get("Smoke_Summary").ToLowerInvariant());
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void Language_preference_round_trips_and_handles_legacy_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "redhex-lang-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        try
        {
            var hw = new HardwareReport(
                "Windows 11", "CPU", 16, true, "Radeon RX 9070 XT", 16.0, "25.3.1",
                true, false, false, 32.0, 24.0, 4096, 4096, "off",
                "balanced", true, false, "ok", "OK", "", null, null);

            // Legacy launcher_prefs.bat without XEN_LANG defaults to auto.
            File.WriteAllText(Path.Combine(root, "launcher_prefs.bat"),
                "@echo off\r\nset \"XEN_FRAMEGEN=1\"\r\nset \"XEN_SKIP_INTRO=0\"\r\nset \"XEN_PROFILE=balanced\"\r\n");
            Assert.Equal("auto", ConfigStore.ReadLanguagePref(root));
            Assert.Equal("auto", ConfigStore.ReadPrefs(root, hw).Language);

            // Round-trip pt-BR and en.
            ConfigStore.WritePrefs(root, new LauncherPrefs("safe", false, true, "pt-BR"));
            Assert.Equal("pt-BR", ConfigStore.ReadLanguagePref(root));
            Assert.Equal("pt-BR", ConfigStore.ReadPrefs(root, hw).Language);

            ConfigStore.WritePrefs(root, new LauncherPrefs("balanced", true, false, "en"));
            Assert.Equal("en", ConfigStore.ReadLanguagePref(root));
            Assert.Equal("en", ConfigStore.ReadPrefs(root, hw).Language);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApplyLanguage_switches_ui_culture_and_restores_auto()
    {
        var prevUi = CultureInfo.CurrentUICulture;
        var prevDefault = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            Strings.ApplyLanguage("pt-BR");
            Assert.Equal("pt-BR", CultureInfo.CurrentUICulture.Name);
            Assert.Equal("Verificação pré-voo", Strings.Get("Preflight_Title"));

            Strings.ApplyLanguage("en");
            Assert.Equal("en", CultureInfo.CurrentUICulture.Name);
            Assert.Equal("Pre-flight checklist", Strings.Get("Preflight_Title"));

            Strings.ApplyLanguage("auto");
            Assert.NotNull(CultureInfo.DefaultThreadCurrentUICulture);
        }
        finally
        {
            CultureInfo.CurrentUICulture = prevUi;
            CultureInfo.DefaultThreadCurrentUICulture = prevDefault;
        }
    }

    [Fact]
    public void A_missing_key_falls_back_to_its_own_name_instead_of_throwing()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        Assert.Equal("NoSuchKey", Strings.Get("NoSuchKey"));
    }

    [Fact]
    public void A_format_argument_is_substituted_and_a_bad_one_is_survivable()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        Assert.Equal("Blocked by sample", Strings.Get("Preflight_BlockedBy", "sample"));
        Assert.Equal("{0} and {1}", Strings.Get("{0} and {1}"));
    }
}
