using System.Globalization;
using System.Resources;

namespace RedHexLauncher.Services;

/// <summary>
/// UI text. English is the default resource set; <c>Strings.pt-BR.resx</c>
/// carries the same keys for Brazilian Portuguese. A key that is missing in a
/// satellite culture falls back to English, so a partial translation never
/// breaks a screen.
/// </summary>
public static class Strings
{
    private static readonly ResourceManager Manager =
        new("RedHexLauncher.Resources.Strings", typeof(Strings).Assembly);

    private static readonly CultureInfo SystemUiCulture = CultureInfo.CurrentUICulture;

    /// <summary>
    /// Applies <c>auto</c>, <c>pt-BR</c>, or <c>en</c> to the UI thread defaults before MainWindow is constructed.
    /// </summary>
    public static void ApplyLanguage(string? languageCode)
    {
        var normalized = ConfigStore.NormalizeLanguage(languageCode);
        var culture = normalized switch
        {
            "pt-BR" => new CultureInfo("pt-BR"),
            "en" => new CultureInfo("en"),
            _ => SystemUiCulture
        };

        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    /// <summary>True when <paramref name="key"/> exists in the resource table.</summary>
    public static bool TryGet(string key, out string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            value = "";
            return false;
        }
        try
        {
            var found = Manager.GetString(key, CultureInfo.CurrentUICulture);
            if (found != null)
            {
                value = found;
                return true;
            }
        }
        catch (MissingManifestResourceException)
        {
        }
        value = key;
        return false;
    }

    /// <summary>Returns the localized string when <paramref name="key"/> exists, else <paramref name="fallback"/>.</summary>
    public static string GetOrFallback(string key, string fallback) =>
        TryGet(key, out var value) ? value : fallback;

    /// <summary>The text for <paramref name="key"/>, or the key itself when the table has no such entry.</summary>
    public static string Get(string key) =>
        TryGet(key, out var value) ? value : key;

    public static string Get(string key, params object[] args)
    {
        var text = Get(key);
        if (args.Length == 0) return text;
        try
        {
            return string.Format(CultureInfo.CurrentCulture, text, args);
        }
        catch (FormatException)
        {
            return text;
        }
    }
}
