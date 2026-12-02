using System.IO;
using System.Text;

namespace RedHexLauncher.Services;

/// <summary>
/// Where the shader cache and the game data (saves, storage) live. Chosen by
/// the user in Tools and kept in <c>storage.ini</c> beside the runtime, which
/// <c>RedHex.ps1</c> reads too, so both launchers always agree:
/// <code>
/// CacheDir=D:\RedHexCache
/// DataDir=C:\Users\me\AppData\Local\redhex\data
/// </code>
/// A missing or empty entry means the runtime's own default,
/// <c>%LOCALAPPDATA%\redhex\cache</c> and <c>%LOCALAPPDATA%\redhex\data</c>,
/// which survives unpacking a new release into a new folder.
/// </summary>
public static class StoragePaths
{
    public const string FileName = "storage.ini";
    public const string CacheKey = "CacheDir";
    public const string DataKey = "DataDir";

    public static string FilePath(string rootDir) => Path.Combine(rootDir, FileName);

    /// <summary><c>%LOCALAPPDATA%\redhex\&lt;name&gt;</c>, as <c>redhex-core</c>'s config defaults.</summary>
    public static string DefaultDir(string name)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "redhex", name);
    }

    public static string CacheDir(string rootDir) => Read(rootDir, CacheKey) ?? DefaultDir("cache");

    public static string DataDir(string rootDir) => Read(rootDir, DataKey) ?? DefaultDir("data");

    /// <summary>
    /// Saves both folders. A value equal to the default (or blank) is written
    /// empty, so the default can move with the user profile.
    /// </summary>
    public static void Save(string rootDir, string? cacheDir, string? dataDir)
    {
        static string Norm(string? dir, string name)
        {
            if (string.IsNullOrWhiteSpace(dir)) return "";
            var full = Path.GetFullPath(dir.Trim().Trim('"')).TrimEnd('\\', '/');
            return full.Equals(DefaultDir(name), StringComparison.OrdinalIgnoreCase) ? "" : full;
        }

        var cache = Norm(cacheDir, "cache");
        var data = Norm(dataDir, "data");
        if (cache.Length > 0 && cache.Equals(data, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(Strings.Get("Storage_SameFolderError"));

        var content =
            "; RedHex storage folders (shared by RedHex Launcher and RedHex.ps1).\r\n" +
            "; Empty means %LOCALAPPDATA%\\redhex\\cache and %LOCALAPPDATA%\\redhex\\data.\r\n" +
            $"{CacheKey}={cache}\r\n" +
            $"{DataKey}={data}\r\n";
        File.WriteAllText(FilePath(rootDir), content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string? Read(string rootDir, string key)
    {
        var path = FilePath(rootDir);
        if (!File.Exists(path)) return null;
        try
        {
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var at = line.IndexOf('=');
                if (at <= 0 || line.TrimStart().StartsWith(';')) continue;
                if (!line[..at].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                var value = line[(at + 1)..].Trim().Trim('"');
                if (value.Length == 0) return null;
                // A relative entry is relative to the runtime folder (a portable install).
                return Path.GetFullPath(Path.Combine(rootDir, value));
            }
        }
        catch
        {
            // An unreadable file falls back to the default rather than blocking a launch.
        }
        return null;
    }
}
