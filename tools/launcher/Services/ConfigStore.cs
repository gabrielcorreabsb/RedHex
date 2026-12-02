using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

public sealed record WaveInfo(
    int? WaveNumber,
    string Channel,
    string Commit,
    string Date,
    string RuntimeSha256,
    bool? ShaMatchesSums,
    bool WaveJsonPresent
);

public sealed record ValidationResult(bool Ok, string Title, string Detail);

public sealed record LauncherPrefs(
    string Profile,
    bool FrameGen,
    bool SkipIntro,
    string Language = "auto",
    string Resolution = "auto",
    string Upscaler = "auto",
    string FgMode = "auto",
    int WarmJobs = ProcessRunner.WarmJobs
);

public static class ConfigStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string FindRootDir()
    {
        var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (File.Exists(ProcessRunner.RuntimeExePath(dir)))
            return dir;
        // Also support running from tools/launcher/bin during development.
        var cur = new DirectoryInfo(dir);
        for (int i = 0; i < 6 && cur != null; i++, cur = cur.Parent)
        {
            if (File.Exists(ProcessRunner.RuntimeExePath(cur.FullName)) ||
                File.Exists(Path.Combine(cur.FullName, "RedHex Launcher.cmd")))
                return cur.FullName;
        }
        return dir;
    }

    public static ValidationResult ValidateRuntimeFolder(string rootDir)
    {
        var missing = new List<string>();
        if (!File.Exists(ProcessRunner.RuntimeExePath(rootDir)))
            missing.Add(Strings.Get("Validation_MissingRuntimeExe"));
        if (!File.Exists(Path.Combine(rootDir, "D3D12", "D3D12Core.dll")))
            missing.Add(Strings.Get("Validation_MissingAgilitySdk"));
        if (!File.Exists(Path.Combine(rootDir, "fidelityfx", "amd_fidelityfx_upscaler_dx12.dll")))
            missing.Add(@"fidelityfx\amd_fidelityfx_upscaler_dx12.dll");

        if (missing.Count > 0)
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_RuntimeIncompleteTitle"),
                Strings.Get("Validation_RuntimeIncompleteDetail", string.Join("\n- ", missing))
            );
        }
        return new ValidationResult(true, Strings.Get("Validation_RuntimeValidTitle"), rootDir);
    }

    public static ValidationResult ValidateGameExe(string gameExePath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(gameExePath))
            return new ValidationResult(false, Strings.Get("Validation_NoExeTitle"), Strings.Get("Validation_NoExeDetail"));

        var full = Path.GetFullPath(gameExePath.Trim().Trim('"'));
        var fileName = Path.GetFileName(full);

        if (fileName.Equals("RedHex Launcher.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("RedHex Launcher.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("redhex.exe", StringComparison.OrdinalIgnoreCase))
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_RuntimeSelectedTitle"),
                Strings.Get("Validation_RuntimeSelectedDetail")
            );
        }

        if (!File.Exists(full))
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_ExeNotFoundTitle"),
                Strings.Get("Validation_ExeNotFoundDetail", full)
            );
        }

        var dir = Path.GetDirectoryName(full) ?? "";
        if (dir.Equals(Path.GetFullPath(rootDir), StringComparison.OrdinalIgnoreCase))
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_WrongFolderTitle"),
                Strings.Get("Validation_WrongFolderDetail")
            );
        }

        if (!File.Exists(Path.Combine(dir, "MicrosoftGame.config")))
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_MissingGameConfigTitle"),
                Strings.Get("Validation_MissingGameConfigDetail")
            );
        }

        return new ValidationResult(true, Strings.Get("Validation_TitleValidTitle"), full);
    }

    public static (string GameDir, string GameExe) ReadConfigBat(string rootDir)
    {
        var path = Path.Combine(rootDir, "config.bat");
        if (!File.Exists(path)) return ("", "");

        string gameDir = "";
        string gameExe = "";
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
        {
            var mDir = Regex.Match(line, @"^\s*set\s+""GAME_DIR=([^""]*)""", RegexOptions.IgnoreCase);
            if (mDir.Success) gameDir = mDir.Groups[1].Value;
            var mExe = Regex.Match(line, @"^\s*set\s+""GAME_EXE=([^""]*)""", RegexOptions.IgnoreCase);
            if (mExe.Success) gameExe = mExe.Groups[1].Value;
        }
        if (!string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(gameExe))
            gameExe = gameExe.Replace("%GAME_DIR%", gameDir, StringComparison.OrdinalIgnoreCase);

        return (gameDir, gameExe);
    }

    public static void WriteConfigBat(string rootDir, string gameExeFullPath)
    {
        var full = Path.GetFullPath(gameExeFullPath.Trim().Trim('"'));
        var dir = Path.GetDirectoryName(full) ?? "";
        var exeName = Path.GetFileName(full);
        var content =
            "@echo off\r\n" +
            "REM Saved automatically by RedHex Launcher (UTF-8 no BOM)\r\n" +
            $"set \"GAME_DIR={dir}\"\r\n" +
            $"set \"GAME_EXE=%GAME_DIR%\\{exeName}\"\r\n";
        File.WriteAllText(Path.Combine(rootDir, "config.bat"), content, Utf8NoBom);
    }

    public static string NormalizeLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "auto";
        var trimmed = value.Trim();
        if (trimmed.Equals("pt-BR", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("pt", StringComparison.OrdinalIgnoreCase))
            return "pt-BR";
        if (trimmed.Equals("en", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
            return "en";
        return "auto";
    }

    /// <summary>Reads only XEN_LANG from launcher_prefs.bat so App startup avoids hardware detection.</summary>
    public static string ReadLanguagePref(string rootDir)
    {
        var path = Path.Combine(rootDir, "launcher_prefs.bat");
        if (!File.Exists(path)) return "auto";
        try
        {
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var m = Regex.Match(line, @"set\s+""XEN_LANG=([^""]+)""", RegexOptions.IgnoreCase);
                if (m.Success) return NormalizeLanguage(m.Groups[1].Value);
            }
        }
        catch { }
        return "auto";
    }

    public static LauncherPrefs ReadPrefs(string rootDir, HardwareReport hw)
    {
        var path = Path.Combine(rootDir, "launcher_prefs.bat");
        string profile = hw.SuggestedProfile;
        bool fg = hw.SuggestedFrameGen;
        bool skipIntro = false;
        string language = "auto";
        string resolution = "auto", upscaler = "auto", fgMode = "auto";
        int warmJobs = ProcessRunner.WarmJobs;

        if (File.Exists(path))
        {
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var mFg = Regex.Match(line, @"set\s+""XEN_FRAMEGEN=([01])""", RegexOptions.IgnoreCase);
                if (mFg.Success) fg = mFg.Groups[1].Value == "1";
                var mSi = Regex.Match(line, @"set\s+""XEN_SKIP_INTRO=([01])""", RegexOptions.IgnoreCase);
                if (mSi.Success) skipIntro = mSi.Groups[1].Value == "1";
                var mPr = Regex.Match(line, @"set\s+""XEN_PROFILE=([^""]+)""", RegexOptions.IgnoreCase);
                if (mPr.Success) profile = mPr.Groups[1].Value.Trim().ToLowerInvariant();
                var mLang = Regex.Match(line, @"set\s+""XEN_LANG=([^""]+)""", RegexOptions.IgnoreCase);
                if (mLang.Success) language = NormalizeLanguage(mLang.Groups[1].Value);
                var mRes = Regex.Match(line, @"set\s+""XEN_RESOLUTION=([^""]+)""", RegexOptions.IgnoreCase);
                if (mRes.Success) resolution = DisplayChoice(mRes.Groups[1].Value, EnvCatalog.Resolutions);
                var mUp = Regex.Match(line, @"set\s+""XEN_UPSCALER=([^""]+)""", RegexOptions.IgnoreCase);
                if (mUp.Success) upscaler = DisplayChoice(mUp.Groups[1].Value, EnvCatalog.Upscalers);
                var mFgm = Regex.Match(line, @"set\s+""XEN_FG_MODE=([^""]+)""", RegexOptions.IgnoreCase);
                if (mFgm.Success) fgMode = DisplayChoice(mFgm.Groups[1].Value, EnvCatalog.FrameGenModes);
                var mWj = Regex.Match(line, @"set\s+""XEN_WARM_JOBS=(\d{1,3})""", RegexOptions.IgnoreCase);
                if (mWj.Success) warmJobs = ProcessRunner.ClampWarmJobs(int.Parse(mWj.Groups[1].Value));
            }
        }
        return new LauncherPrefs(profile, fg, skipIntro, language, resolution, upscaler, fgMode, warmJobs);
    }

    private static string DisplayChoice(string value, string[] allowed)
    {
        var v = value.Trim().ToLowerInvariant();
        return Array.IndexOf(allowed, v) >= 0 ? v : "auto";
    }

    public static void WritePrefs(string rootDir, LauncherPrefs prefs)
    {
        var lang = NormalizeLanguage(prefs.Language);
        var content =
            "@echo off\r\n" +
            $"set \"XEN_FRAMEGEN={(prefs.FrameGen ? "1" : "0")}\"\r\n" +
            $"set \"XEN_SKIP_INTRO={(prefs.SkipIntro ? "1" : "0")}\"\r\n" +
            $"set \"XEN_PROFILE={prefs.Profile}\"\r\n" +
            $"set \"XEN_LANG={lang}\"\r\n" +
            $"set \"XEN_RESOLUTION={prefs.Resolution}\"\r\n" +
            $"set \"XEN_UPSCALER={prefs.Upscaler}\"\r\n" +
            $"set \"XEN_FG_MODE={prefs.FgMode}\"\r\n" +
            $"set \"XEN_WARM_JOBS={ProcessRunner.ClampWarmJobs(prefs.WarmJobs)}\"\r\n";
        File.WriteAllText(Path.Combine(rootDir, "launcher_prefs.bat"), content, Utf8NoBom);
    }

    public static WaveInfo ReadWaveInfo(string rootDir)
    {
        int? waveNum = null;
        string channel = "unknown";
        string commit = "unknown";
        string date = "";
        bool waveJsonPresent = false;

        var waveJsonPath = Path.Combine(rootDir, "WAVE.json");
        if (File.Exists(waveJsonPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(waveJsonPath, Encoding.UTF8));
                var root = doc.RootElement;
                if (root.TryGetProperty("wave", out var w) && w.TryGetInt32(out int wn)) waveNum = wn;
                if (root.TryGetProperty("channel", out var ch)) channel = ch.GetString() ?? "unknown";
                if (root.TryGetProperty("commit", out var cm)) commit = cm.GetString() ?? "unknown";
                if (root.TryGetProperty("date", out var dt)) date = dt.GetString() ?? "";
                waveJsonPresent = true;
            }
            catch { }
        }

        string sha = ComputeSha256(ProcessRunner.RuntimeExePath(rootDir));
        bool? matches = null;
        var sumsPath = Path.Combine(rootDir, "SHA256SUMS.txt");
        if (!string.IsNullOrEmpty(sha) && File.Exists(sumsPath))
        {
            foreach (var line in File.ReadAllLines(sumsPath, Encoding.UTF8))
            {
                if (line.Contains(ProcessRunner.RuntimeExeName(rootDir), StringComparison.OrdinalIgnoreCase))
                {
                    var token = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (!string.IsNullOrEmpty(token))
                        matches = token.Equals(sha, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return new WaveInfo(waveNum, channel, commit, date, sha, matches, waveJsonPresent);
    }

    public static string ComputeSha256(string filePath)
    {
        if (!File.Exists(filePath)) return "";
        try
        {
            using var fs = File.OpenRead(filePath);
            var hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }
}
