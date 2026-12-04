using System.Globalization;
using System.IO;
using System.Text.Json;

namespace RedHexLauncher.Services;

public sealed record RecentRunEntry(
    string Id,
    DateTimeOffset CreatedUtc,
    string Folder,
    string Profile,
    bool FrameGen,
    bool Customized,
    int OverrideCount,
    string OverridesPreview,
    string? LogFile,
    bool IsSmoke,
    string? SmokeLabel)
{
    public string TimestampLocal => CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string FrameGenLabel => Strings.Get(FrameGen ? "Home_SummaryFgOn" : "Home_SummaryFgOff");
    public string HeaderText => string.IsNullOrEmpty(SmokeLabel) ? $"{TimestampLocal} · {Profile}" : $"{TimestampLocal} · [{SmokeLabel}] {Profile}";
    public string SummaryText => OverrideCount > 0
        ? $"{FrameGenLabel} · {OverrideCount} override(s): {OverridesPreview}"
        : $"{FrameGenLabel} · {Strings.Get("Settings_DiffMatchesProfile", Profile)}";
    public bool HasLog => !string.IsNullOrEmpty(LogFile) && File.Exists(LogFile);
}

/// <summary>
/// Scans <c>runs\</c> (both direct runs and <c>smoke-*\A-01\</c> runs) for
/// <c>run.json</c> cards and returns the newest entries for the Smoke history card.
/// </summary>
public static class RunHistory
{
    public static IReadOnlyList<RecentRunEntry> LoadRecent(string rootDir, int maxCount = 8)
    {
        var runsDir = RunCardWriter.RunsDir(rootDir);
        if (!Directory.Exists(runsDir) || maxCount <= 0)
            return Array.Empty<RecentRunEntry>();

        var entries = new List<RecentRunEntry>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(runsDir))
            {
                var directCard = Path.Combine(dir, "run.json");
                if (File.Exists(directCard))
                {
                    var entry = TryReadCard(directCard, dir, isSmoke: false, smokeLabel: null);
                    if (entry != null) entries.Add(entry);
                    continue;
                }

                // Depth 2: runs\smoke-*\A-01\run.json
                var parentName = Path.GetFileName(dir);
                if (!parentName.StartsWith("smoke-", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var subCard = Path.Combine(sub, "run.json");
                    if (!File.Exists(subCard)) continue;
                    var entry = TryReadCard(subCard, sub, isSmoke: true, smokeLabel: Path.GetFileName(sub));
                    if (entry != null) entries.Add(entry);
                }
            }
        }
        catch
        {
            return Array.Empty<RecentRunEntry>();
        }

        return entries
            .OrderByDescending(e => e.CreatedUtc)
            .Take(maxCount)
            .ToList();
    }

    private static RecentRunEntry? TryReadCard(string cardPath, string folder, bool isSmoke, string? smokeLabel)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(cardPath));
            var root = doc.RootElement;

            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? (idEl.GetString() ?? Path.GetFileName(folder))
                : Path.GetFileName(folder);

            DateTimeOffset createdUtc = File.GetLastWriteTimeUtc(cardPath);
            if (root.TryGetProperty("created_utc", out var dtEl) && dtEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(dtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDt))
            {
                createdUtc = parsedDt;
            }

            string profile = "balanced";
            bool fg = false;
            bool customized = false;
            var overridePairs = new List<string>();

            if (root.TryGetProperty("launch", out var launch) && launch.ValueKind == JsonValueKind.Object)
            {
                if (launch.TryGetProperty("profile", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                    profile = pEl.GetString() ?? "balanced";
                if (launch.TryGetProperty("framegen", out var fgEl) && fgEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    fg = fgEl.GetBoolean();
                if (launch.TryGetProperty("customized", out var cEl) && cEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    customized = cEl.GetBoolean();
                if (launch.TryGetProperty("custom_overrides", out var coEl) && coEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in coEl.EnumerateObject())
                        overridePairs.Add($"{prop.Name}={prop.Value.GetString()}");
                }
            }

            if (overridePairs.Count == 0 && root.TryGetProperty("user_overrides", out var uoEl) && uoEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in uoEl.EnumerateObject())
                    overridePairs.Add($"{prop.Name}={prop.Value.GetString()}");
            }

            var logPath = Path.Combine(folder, "run.log");
            var preview = overridePairs.Count == 0
                ? ""
                : string.Join("; ", overridePairs.Take(3)) + (overridePairs.Count > 3 ? $" (+{overridePairs.Count - 3})" : "");

            return new RecentRunEntry(
                Id: id,
                CreatedUtc: createdUtc,
                Folder: folder,
                Profile: profile,
                FrameGen: fg,
                Customized: customized,
                OverrideCount: overridePairs.Count,
                OverridesPreview: preview,
                LogFile: File.Exists(logPath) ? logPath : null,
                IsSmoke: isSmoke,
                SmokeLabel: smokeLabel);
        }
        catch
        {
            return null;
        }
    }
}
