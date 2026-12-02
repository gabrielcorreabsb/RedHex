using System.IO;
using System.Text;

namespace RedHexLauncher.Services;

/// <summary>
/// The warmed-build marker: <c>cache\.redhex-build</c> holds the SHA-256 of the
/// runtime exe that last finished a successful <c>warm --used</c>. If the exe
/// on disk hashes differently, the cache belongs to another build and the
/// pre-flight row turns amber with a "warm now" action.
///
/// The file is a few lines of UTF-8 (no BOM) so a person can read it:
/// <code>
/// sha256=0123...cdef
/// path=redhex.exe
/// warmed_utc=2026-12-01T09:41:07Z
/// jobs=6
/// </code>
/// </summary>
public sealed record ShaderCache(string? WarmedSha256, string? WarmedPath, DateTimeOffset? WarmedUtc, int? Jobs)
{
    /// <summary>File name inside the shader cache folder (<see cref="StoragePaths.CacheDir"/>).</summary>
    public const string MarkerName = ".redhex-build";

    public static string MarkerPath(string rootDir) => Path.Combine(StoragePaths.CacheDir(rootDir), MarkerName);

    /// <summary>Reads the marker; a missing or malformed file is simply a cold cache.</summary>
    public static ShaderCache Read(string rootDir)
    {
        var path = MarkerPath(rootDir);
        if (!File.Exists(path)) return new ShaderCache(null, null, null, null);

        try
        {
            string? sha = null, exePath = null;
            DateTimeOffset? warmed = null;
            int? jobs = null;
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var at = line.IndexOf('=');
                if (at <= 0) continue;
                var key = line[..at].Trim();
                var value = line[(at + 1)..].Trim();
                switch (key)
                {
                    case "sha256": sha = value.ToLowerInvariant(); break;
                    case "path": exePath = value; break;
                    case "warmed_utc":
                        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed)) warmed = parsed;
                        break;
                    case "jobs":
                        if (int.TryParse(value, out var j)) jobs = j;
                        break;
                }
            }
            return new ShaderCache(string.IsNullOrWhiteSpace(sha) ? null : sha, exePath, warmed, jobs);
        }
        catch
        {
            return new ShaderCache(null, null, null, null);
        }
    }

    /// <summary>
    /// The state of this cache against the exe on disk. An empty
    /// <paramref name="runtimeSha256"/> (no exe) reads as cold.
    /// </summary>
    public ShaderCacheState StateFor(string runtimeSha256)
    {
        if (string.IsNullOrWhiteSpace(runtimeSha256) || string.IsNullOrWhiteSpace(WarmedSha256))
            return ShaderCacheState.Cold;

        return string.Equals(WarmedSha256, runtimeSha256, StringComparison.OrdinalIgnoreCase)
            ? ShaderCacheState.Warm
            : ShaderCacheState.Stale;
    }

    /// <summary>Records that <paramref name="runtimeSha256"/> warmed cleanly.</summary>
    public static ShaderCache Record(string rootDir, string runtimeSha256, int jobs)
    {
        var cacheDir = StoragePaths.CacheDir(rootDir);
        Directory.CreateDirectory(cacheDir);
        var now = DateTimeOffset.UtcNow;
        var content =
            $"sha256={runtimeSha256.ToLowerInvariant()}\n" +
            $"path={ProcessRunner.RuntimeExeName(rootDir)}\n" +
            $"warmed_utc={now:yyyy-MM-ddTHH:mm:ssZ}\n" +
            $"jobs={jobs}\n";

        // Temp-then-move: an interrupted warm must not leave a marker that claims the build is warm.
        var path = MarkerPath(rootDir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
        return new ShaderCache(runtimeSha256.ToLowerInvariant(), ProcessRunner.RuntimeExeName(rootDir), now, jobs);
    }

    /// <summary>Drops the marker when the runtime exe changes under a stale cache.</summary>
    public static void Forget(string rootDir)
    {
        try
        {
            var path = MarkerPath(rootDir);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // A marker left behind only costs one extra amber row; never fail the caller.
        }
    }

    /// <summary>
    /// Reads the marker against the exe on disk and drops it when it names
    /// another build, so "stale" cannot linger once the user has moved on.
    /// </summary>
    public static ShaderCacheState Reconcile(string rootDir, string runtimeSha256)
    {
        var state = Read(rootDir).StateFor(runtimeSha256);
        if (state == ShaderCacheState.Stale) Forget(rootDir);
        return state;
    }
}
