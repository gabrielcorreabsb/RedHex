using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// Prevents regression back to mixed-language screens by failing whenever a
/// user-facing XAML attribute contains a hardcoded literal instead of a
/// <c>{local:Loc ...}</c> or <c>{Binding ...}</c> expression.
/// </summary>
public class LocalizationAuditTests
{
    private static readonly HashSet<string> AuditedAttributes = new(StringComparer.Ordinal)
    {
        "Text",
        "Content",
        "Header",
        "ToolTip",
        "Title"
    };

    private static readonly HashSet<string> AllowedLiterals = new(StringComparer.Ordinal)
    {
        "—",
        "-",
        "...",
        "RedHex",
        "Red",
        "Hex",
        "Português (Brasil)",
        "English"
    };

    private static readonly Regex DigitsOnly = new(@"^\d+$", RegexOptions.Compiled);
    private static readonly Regex LocMarkupRegex = new(@"\{local:Loc\s+([A-Za-z0-9_]+)\}", RegexOptions.Compiled);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, ".redhex-root")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IEnumerable<string> LauncherXamlScreens()
    {
        var launcherDir = Path.Combine(RepoRoot(), "tools", "launcher");
        return Directory.EnumerateFiles(launcherDir, "*.xaml", SearchOption.AllDirectories)
            .Where(path =>
            {
                var rel = Path.GetRelativePath(launcherDir, path).Replace('\\', '/');
                if (rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("Themes/", StringComparison.OrdinalIgnoreCase) ||
                    rel.Equals("App.xaml", StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            })
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsAllowedLiteral(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return true;
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) return true;
        if (DigitsOnly.IsMatch(trimmed)) return true;
        return AllowedLiterals.Contains(trimmed);
    }

    [Fact]
    public void No_xaml_screen_contains_unlocalized_ui_literals()
    {
        var root = RepoRoot();
        var violations = new List<string>();

        foreach (var path in LauncherXamlScreens())
        {
            var doc = XDocument.Load(path, LoadOptions.SetLineInfo);
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');

            foreach (var element in doc.Descendants())
            {
                foreach (var attr in element.Attributes())
                {
                    bool isAuditedPlain = attr.Name.Namespace == XNamespace.None &&
                                          AuditedAttributes.Contains(attr.Name.LocalName);
                    bool isAutomationName = attr.Name.LocalName == "Name" &&
                                            attr.Name.NamespaceName.Contains("AutomationProperties", StringComparison.OrdinalIgnoreCase);

                    if (!isAuditedPlain && !isAutomationName) continue;
                    if (IsAllowedLiteral(attr.Value)) continue;

                    var line = (attr as IXmlLineInfo)?.LineNumber ?? 0;
                    violations.Add($"{rel}:{line} <{element.Name.LocalName} {attr.Name.LocalName}=\"{attr.Value}\">");
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Found unlocalized XAML attribute literals:\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Every_loc_markup_key_exists_in_default_resources()
    {
        var resxPath = Path.Combine(RepoRoot(), "tools", "launcher", "Resources", "Strings.resx");
        var keys = XDocument.Load(resxPath).Root!.Elements("data")
            .Select(e => e.Attribute("name")?.Value)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal)!;

        var missing = new List<string>();
        var root = RepoRoot();
        foreach (var path in LauncherXamlScreens())
        {
            var text = File.ReadAllText(path);
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            foreach (Match m in LocMarkupRegex.Matches(text))
            {
                var key = m.Groups[1].Value;
                if (!keys.Contains(key))
                    missing.Add($"{rel}: missing resource key '{key}'");
            }
        }

        Assert.True(missing.Count == 0, string.Join("\n", missing));
    }

    [Fact]
    public void Representative_keys_resolve_in_both_english_and_portuguese()
    {
        var keys = new[]
        {
            "Home_Title",
            "Home_Launch",
            "Nav_Settings",
            "Nav_Tools",
            "Nav_About",
            "Settings_LanguageLabel",
            "Tools_SavesTitle",
            "Smoke_RunLength",
            "About_Title",
            "Preflight_Recheck",
            "Wizard_Title",
            "BugReport_Title"
        };

        var prev = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var key in keys)
            {
                CultureInfo.CurrentUICulture = new CultureInfo("en");
                var en = Strings.Get(key);
                Assert.NotEqual(key, en);
                Assert.False(string.IsNullOrWhiteSpace(en));

                CultureInfo.CurrentUICulture = new CultureInfo("pt-BR");
                var pt = Strings.Get(key);
                Assert.NotEqual(key, pt);
                Assert.False(string.IsNullOrWhiteSpace(pt));
                Assert.NotEqual(en, pt);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = prev;
        }
    }
}
