using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RedHexLauncher.Services;

public sealed record ManifestFile(string Path, long Size, string Sha256);

public sealed record ReleaseManifestInfo(
    bool Present,
    string ManifestPath,
    string Version,
    string Commit,
    string BuildUtc,
    int FileCount,
    IReadOnlyList<ManifestFile> Files
);

public sealed record ReleaseVerifyResult(
    bool Ok,
    string Summary,
    string Detail,
    int Missing,
    int Mismatched
);

/// <summary>
/// Reads the release-manifest.json that scripts/package-release.ps1 writes
/// beside the release, and checks the extracted folder against it. Never
/// downloads anything: a missing or changed file means "extract the zip again".
/// </summary>
public static class ReleaseManifest
{
    public const string FileName = "release-manifest.json";

    /// <summary>The manifest beside the running launcher, else in a parent folder (runs from bin\).</summary>
    public static string? FindManifestPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, FileName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public static ReleaseManifestInfo Read()
    {
        var path = FindManifestPath();
        if (path == null)
            return new ReleaseManifestInfo(false, "", "", "", "", 0, Array.Empty<ManifestFile>());

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            var commit = root.TryGetProperty("gitCommit", out var c) ? c.GetString() ?? "" : "";
            var buildUtc = root.TryGetProperty("buildUtc", out var b) ? b.GetString() ?? "" : "";

            var files = new List<ManifestFile>();
            if (root.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var rel = item.TryGetProperty("path", out var p) ? p.GetString() : null;
                    if (string.IsNullOrEmpty(rel)) continue;
                    long size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : -1;
                    var sha = item.TryGetProperty("sha256", out var h) ? h.GetString() ?? "" : "";
                    files.Add(new ManifestFile(rel!, size, sha));
                }
            }
            return new ReleaseManifestInfo(true, path, version, commit, buildUtc, files.Count, files);
        }
        catch
        {
            // A truncated or hand-edited manifest is reported as absent: verify says so.
            return new ReleaseManifestInfo(false, path, "", "", "", 0, Array.Empty<ManifestFile>());
        }
    }

    /// <summary>
    /// Compares every manifest entry with the extracted file: presence, then size,
    /// then SHA-256. Blocking (it hashes the runtime and this launcher); call it
    /// off the UI thread.
    /// </summary>
    /// <summary>
    /// The full path of a manifest entry, or null when it is rooted or climbs
    /// out of <paramref name="root"/> (<c>..</c>): an entry never names a file
    /// outside the release folder.
    /// </summary>
    public static string? PathInside(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var rel = relative.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(rel)) return null;
        var baseFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(baseFull, rel));
        return full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    public static ReleaseVerifyResult Verify(ReleaseManifestInfo manifest)
    {
        if (!manifest.Present)
            return new ReleaseVerifyResult(false,
                Strings.Get("Verify_NoManifestTitle"),
                Strings.Get("Verify_NoManifestDetail"), 0, 0);

        // A manifest with nothing in it proves nothing: fail closed.
        if (manifest.Files.Count == 0)
            return new ReleaseVerifyResult(false,
                Strings.Get("Verify_EmptyManifestTitle"),
                Strings.Get("Verify_EmptyManifestDetail"), 0, 0);

        var root = Path.GetDirectoryName(manifest.ManifestPath) ?? AppContext.BaseDirectory;
        int missing = 0, mismatched = 0;
        var lines = new List<string>();

        foreach (var file in manifest.Files)
        {
            var full = PathInside(root, file.Path);
            if (full == null)
            {
                mismatched++;
                lines.Add(Strings.Get("Verify_RefusedLine", file.Path));
                continue;
            }
            if (!File.Exists(full))
            {
                missing++;
                lines.Add(Strings.Get("Verify_MissingLine", file.Path));
                continue;
            }
            var info = new FileInfo(full);
            if (file.Size >= 0 && info.Length != file.Size)
            {
                mismatched++;
                lines.Add(Strings.Get("Verify_ChangedSizeLine", file.Path, info.Length, file.Size));
                continue;
            }
            var sha = ComputeSha256(full);
            if (!string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                mismatched++;
                lines.Add(Strings.Get("Verify_ChangedShaLine", file.Path));
            }
        }

        if (missing == 0 && mismatched == 0)
        {
            return new ReleaseVerifyResult(true,
                Strings.Get("Verify_IntactSummary", manifest.Version, manifest.FileCount),
                Strings.Get("Verify_IntactDetail", manifest.Version, manifest.Commit, manifest.BuildUtc),
                0, 0);
        }

        var detail = new StringBuilder();
        detail.AppendLine(Strings.Get("Verify_ProblemsHeader", missing, mismatched, manifest.FileCount));
        detail.AppendLine();
        detail.AppendLine(Strings.Get("Verify_ProblemsNote", manifest.Version));
        detail.AppendLine();
        foreach (var line in lines.Take(60))
            detail.AppendLine(line);
        if (lines.Count > 60)
            detail.AppendLine(Strings.Get("Verify_MoreLines", lines.Count - 60));

        return new ReleaseVerifyResult(false,
            Strings.Get("Verify_ProblemsSummary", missing + mismatched, manifest.FileCount),
            detail.ToString(), missing, mismatched);
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}
