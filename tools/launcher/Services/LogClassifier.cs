using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

/// <summary>How much attention a finding needs.</summary>
public enum FindingSeverity
{
    Info,
    Warn,
    Error
}

/// <summary>One rule from <c>release/log-rules.json</c>.</summary>
public sealed record LogRule(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("pattern")] string Pattern,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("severity")] FindingSeverity Severity,
    [property: JsonPropertyName("hint")] string Hint,
    [property: JsonPropertyName("hint_pt_br")] string HintPtBr,
    [property: JsonPropertyName("source")] string Source);

/// <summary>A rule that fired in a run's log.</summary>
public sealed record LogFinding(
    string RuleId,
    string Category,
    FindingSeverity Severity,
    string Hint,
    string HintPtBr,
    int Count,
    string SampleLine)
{
    public string LocalizedHint =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("pt", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(HintPtBr)
            ? HintPtBr
            : Hint;
}

/// <summary>The findings for one run, plus whether the rules table loaded.</summary>
public sealed record LogFindingSet(IReadOnlyList<LogFinding> Findings, bool RulesLoaded)
{
    /// <summary>One line per finding, worst first; empty when nothing fired.</summary>
    public IReadOnlyList<string> Lines => Findings
        .OrderByDescending(f => f.Severity)
        .Select(f => f.Count > 1 ? $"{f.Category}: {f.Hint} ({f.Count}x)" : $"{f.Category}: {f.Hint}")
        .ToList();

    /// <summary>Localized finding lines for the UI.</summary>
    public IReadOnlyList<string> LocalizedLines => Findings
        .OrderByDescending(f => f.Severity)
        .Select(f =>
        {
            var cat = Strings.GetOrFallback($"Classifier_Cat_{f.Category.Replace(" ", "")}", f.Category);
            return f.Count > 1 ? $"{cat}: {f.LocalizedHint} ({f.Count}x)" : $"{cat}: {f.LocalizedHint}";
        })
        .ToList();

    public bool HasErrors => Findings.Any(f => f.Severity == FindingSeverity.Error);
}

/// <summary>
/// Post-run failure classifier. Reads the run log against a table of patterns
/// that were checked against the strings the Rust sources actually log, so a
/// finding points at a real message rather than a guess.
/// </summary>
public static class LogClassifier
{
    /// <summary>Rules live beside the release files, not inside the binary.</summary>
    public const string RulesFileName = "log-rules.json";

    /// <remarks>A release zip has it at its root; a checkout under <c>release\</c>.</remarks>
    public static string RulesPath(string rootDir)
    {
        var beside = Path.Combine(rootDir, RulesFileName);
        return File.Exists(beside) ? beside : Path.Combine(rootDir, "release", RulesFileName);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    /// <summary>Loads the rules table; an absent or broken file yields no rules.</summary>
    public static (IReadOnlyList<LogRule> Rules, bool Loaded) LoadRules(string rootDir)
    {
        var path = RulesPath(rootDir);
        if (!File.Exists(path)) return (Array.Empty<LogRule>(), false);
        try
        {
            var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (!doc.RootElement.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
                return (Array.Empty<LogRule>(), false);

            var list = new List<LogRule>();
            foreach (var entry in rules.EnumerateArray())
            {
                var rule = entry.Deserialize<LogRule>(JsonOptions);
                if (rule == null || string.IsNullOrWhiteSpace(rule.Pattern) || rule.Pattern.Length == 0) continue;
                list.Add(rule);
            }
            return (list, list.Count > 0);
        }
        catch
        {
            return (Array.Empty<LogRule>(), false);
        }
    }

    /// <summary>
    /// Scans one log's text. Each rule reports how often it matched and one
    /// sample line, so a report can quote the message without copying the log.
    /// </summary>
    public static IReadOnlyList<LogFinding> Classify(string logText, IReadOnlyList<LogRule> rules)
    {
        if (string.IsNullOrEmpty(logText) || rules.Count == 0)
            return Array.Empty<LogFinding>();

        var lines = logText.Split('\n');
        var findings = new List<LogFinding>();

        foreach (var rule in rules)
        {
            Regex pattern;
            try
            {
                pattern = new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException)
            {
                // A malformed pattern is a bug in the table, not a finding.
                continue;
            }

            int count = 0;
            string? sample = null;
            foreach (var line in lines)
            {
                var trimmed = line.TrimEnd('\r');
                if (trimmed.Length == 0) continue;
                if (!pattern.IsMatch(trimmed)) continue;
                count++;
                sample ??= trimmed;
            }

            if (count == 0) continue;
            findings.Add(new LogFinding(
                rule.Id, rule.Category, rule.Severity,
                rule.Hint, rule.HintPtBr, count, sample ?? ""));
        }

        return findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Category, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Scans the log a run card names, falling back to the runtime's own
    /// <c>logs\last_run.log</c> when the run folder has none.
    /// </summary>
    public static LogFindingSet ClassifyRunFolder(string rootDir, string? runFolder = null)
    {
        var (rules, loaded) = LoadRules(rootDir);
        if (!loaded) return new LogFindingSet(Array.Empty<LogFinding>(), false);

        string? logPath = null;
        if (!string.IsNullOrEmpty(runFolder))
        {
            var candidate = Path.Combine(runFolder, "run.log");
            if (File.Exists(candidate)) logPath = candidate;
        }
        logPath ??= Path.Combine(rootDir, "logs", "last_run.log");
        if (!File.Exists(logPath)) return new LogFindingSet(Array.Empty<LogFinding>(), true);

        string text;
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();
        }
        catch
        {
            return new LogFindingSet(Array.Empty<LogFinding>(), true);
        }

        return new LogFindingSet(Classify(text, rules), true);
    }
}
