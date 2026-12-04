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

public sealed record TitleInfo(string GameDir, string ExeName, string ExeFullPath, string TitleId);

public sealed class TestVariable
{
    public bool Enabled { get; set; } = true;
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed record LauncherPrefs(
    string Profile,
    bool FrameGen,
    bool SkipIntro,
    string Language = "auto",
    string Resolution = "auto",
    string Upscaler = "auto",
    string FgMode = "auto",
    int WarmJobs = ProcessRunner.WarmJobs,
    string Quality = "auto",
    string Console = "auto",
    string FrameRate = "locked30",
    string UpscaleQuality = "performance",
    string RayTracing = "off",
    string WindowMode = "borderless",
    string Ultrawide = "auto",
    bool OverlayAtStart = true,
    bool MouseKeyboard = true,
    bool PerformanceMode = false,
    bool PrecompileBeforeLaunch = true,
    string ExtraSwitches = ""
);

public static class ConfigStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    public const string CustomOverridesFileName = "custom_overrides.json";
    public const string TestVariablesFileName = "test_variables.json";

    public static string FindRootDir(string? startDir = null)
    {
        var dir = (startDir ?? AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (File.Exists(Path.Combine(dir, "redhex.exe")))
            return dir;

        var cur = new DirectoryInfo(dir);
        for (int i = 0; i < 10 && cur != null; i++, cur = cur.Parent)
        {
            if (File.Exists(Path.Combine(cur.FullName, "redhex.exe")))
                return cur.FullName;
            if (File.Exists(Path.Combine(cur.FullName, ".redhex-root")))
                return cur.FullName;
            if (File.Exists(Path.Combine(cur.FullName, "RedHex Launcher.cmd")))
            {
                if (cur.Parent != null && File.Exists(Path.Combine(cur.Parent.FullName, ".redhex-root")))
                    return cur.Parent.FullName;
                return cur.FullName;
            }
        }
        return dir;
    }

    public static TitleInfo? ReadTitleInfo(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        string fullDir;
        try { fullDir = Path.GetFullPath(dir.Trim().Trim('"')); }
        catch { return null; }
        if (!Directory.Exists(fullDir)) return null;

        var cfg = Path.Combine(fullDir, "MicrosoftGame.Config");
        if (!File.Exists(cfg))
        {
            cfg = Path.Combine(fullDir, "MicrosoftGame.config");
            if (!File.Exists(cfg)) return null;
        }

        try
        {
            var text = File.ReadAllText(cfg, Encoding.UTF8);
            var exe = Regex.Match(text, @"<Executable\s+Name=""([^""]+)""").Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(exe)) return null;
            var id = Regex.Match(text, @"<TitleId>\s*([0-9A-Fa-f]+)\s*</TitleId>").Groups[1].Value.Trim().ToUpperInvariant();
            return new TitleInfo(fullDir, exe, Path.Combine(fullDir, exe), id);
        }
        catch
        {
            return null;
        }
    }

    public static string ResolveGameExeInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var trimmed = input.Trim().Trim('"');
        if (Directory.Exists(trimmed))
        {
            var info = ReadTitleInfo(trimmed);
            if (info != null) return info.ExeFullPath;
        }
        return trimmed;
    }

    public static string AutoDetectGameExe(string rootDir)
    {
        var (_, gameExe) = ReadConfigBat(rootDir);
        if (!string.IsNullOrWhiteSpace(gameExe) && File.Exists(gameExe))
            return gameExe;

        var iniPath = Path.Combine(rootDir, "redhex.ini");
        if (!File.Exists(iniPath))
            iniPath = Path.Combine(rootDir, "release", "redhex.ini");
        if (File.Exists(iniPath))
        {
            try
            {
                foreach (var line in File.ReadAllLines(iniPath, Encoding.UTF8))
                {
                    var m = Regex.Match(line, @"^\s*GameDir\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var info = ReadTitleInfo(m.Groups[1].Value.Trim());
                        if (info != null && File.Exists(info.ExeFullPath))
                            return info.ExeFullPath;
                    }
                }
            }
            catch { }
        }

        var parent = Path.GetDirectoryName(rootDir);
        foreach (var candidate in new[] { parent, rootDir })
        {
            var info = ReadTitleInfo(candidate);
            if (info != null && File.Exists(info.ExeFullPath))
                return info.ExeFullPath;
        }

        return gameExe;
    }

    public static ValidationResult ValidateRuntimeFolder(string rootDir)
    {
        var missing = new List<string>();
        var runtimeExe = ProcessRunner.RuntimeExePath(rootDir);
        if (!File.Exists(runtimeExe))
            missing.Add(Strings.Get("Validation_MissingRuntimeExe"));
        var d3d12 = ProcessRunner.D3D12CorePath(rootDir);
        if (!File.Exists(d3d12))
            missing.Add(Strings.Get("Validation_MissingAgilitySdk"));
        var ffxDir = ProcessRunner.FidelityFxDir(rootDir);
        if (!File.Exists(Path.Combine(ffxDir, "amd_fidelityfx_upscaler_dx12.dll")))
            missing.Add(@"fidelityfx\amd_fidelityfx_upscaler_dx12.dll");

        if (missing.Count > 0)
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_RuntimeIncompleteTitle"),
                Strings.Get("Validation_RuntimeIncompleteDetail", string.Join("\n- ", missing))
            );
        }
        return new ValidationResult(true, Strings.Get("Validation_RuntimeValidTitle"), Path.GetDirectoryName(runtimeExe) ?? rootDir);
    }

    public static ValidationResult ValidateGameExe(string gameExePath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(gameExePath))
            return new ValidationResult(false, Strings.Get("Validation_NoExeTitle"), Strings.Get("Validation_NoExeDetail"));

        var resolved = ResolveGameExeInput(gameExePath);
        string full;
        try { full = Path.GetFullPath(resolved); }
        catch { return new ValidationResult(false, Strings.Get("Validation_ExeNotFoundTitle"), Strings.Get("Validation_ExeNotFoundDetail", gameExePath)); }
        var fileName = Path.GetFileName(full);

        if (fileName.Equals("RedHex Launcher.exe", StringComparison.OrdinalIgnoreCase) ||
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
        var runtimeDir = Path.GetDirectoryName(ProcessRunner.RuntimeExePath(rootDir)) ?? rootDir;
        if (dir.Equals(Path.GetFullPath(rootDir), StringComparison.OrdinalIgnoreCase) ||
            dir.Equals(Path.GetFullPath(runtimeDir), StringComparison.OrdinalIgnoreCase))
        {
            return new ValidationResult(
                false,
                Strings.Get("Validation_WrongFolderTitle"),
                Strings.Get("Validation_WrongFolderDetail")
            );
        }

        if (!File.Exists(Path.Combine(dir, "MicrosoftGame.config")) &&
            !File.Exists(Path.Combine(dir, "MicrosoftGame.Config")))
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

    public static string? ReadRuntimeExeOverride(string rootDir)
    {
        var path = Path.Combine(rootDir, "config.bat");
        if (!File.Exists(path)) return null;
        try
        {
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                var m = Regex.Match(line, @"^\s*set\s+""RUNTIME_EXE=([^""]*)""", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    var val = m.Groups[1].Value.Trim();
                    return string.IsNullOrEmpty(val) ? null : val;
                }
            }
        }
        catch { }
        return null;
    }

    public static void WriteConfigBat(string rootDir, string gameExeFullPath)
    {
        var existingRuntime = ReadRuntimeExeOverride(rootDir);
        WriteConfigBat(rootDir, gameExeFullPath, existingRuntime);
    }

    public static void WriteConfigBat(string rootDir, string gameExeFullPath, string? runtimeExeOverride)
    {
        string dir = "";
        string exeName = "";
        if (!string.IsNullOrWhiteSpace(gameExeFullPath))
        {
            var full = Path.GetFullPath(ResolveGameExeInput(gameExeFullPath));
            dir = Path.GetDirectoryName(full) ?? "";
            exeName = Path.GetFileName(full);
        }

        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append("REM Saved automatically by RedHex Launcher (UTF-8 no BOM)\r\n");
        sb.Append($"set \"GAME_DIR={dir}\"\r\n");
        sb.Append(string.IsNullOrEmpty(exeName)
            ? "set \"GAME_EXE=\"\r\n"
            : $"set \"GAME_EXE=%GAME_DIR%\\{exeName}\"\r\n");
        if (!string.IsNullOrWhiteSpace(runtimeExeOverride))
            sb.Append($"set \"RUNTIME_EXE={Path.GetFullPath(runtimeExeOverride.Trim().Trim('"'))}\"\r\n");
        File.WriteAllText(Path.Combine(rootDir, "config.bat"), sb.ToString(), Utf8NoBom);
    }

    public static void WriteRuntimeExeOverride(string rootDir, string? runtimeExePath)
    {
        var (_, gameExe) = ReadConfigBat(rootDir);
        WriteConfigBat(rootDir, gameExe, string.IsNullOrWhiteSpace(runtimeExePath) ? null : runtimeExePath);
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
        string quality = "auto";
        string console = "auto";
        string frameRate = "locked30";
        string upscaleQuality = "performance";
        string rayTracing = "off";
        string windowMode = "borderless";
        string ultrawide = "auto";
        bool overlayAtStart = true;
        bool mouseKeyboard = true;
        bool performanceMode = false;
        bool precompile = true;
        string extra = "";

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

                var mQual = Regex.Match(line, @"set\s+""REDHEX_PREF_QUALITY=([^""]+)""", RegexOptions.IgnoreCase);
                if (mQual.Success) quality = DisplayChoice(mQual.Groups[1].Value, EnvCatalog.Qualities);
                var mCon = Regex.Match(line, @"set\s+""REDHEX_PREF_CONSOLE=([^""]+)""", RegexOptions.IgnoreCase);
                if (mCon.Success) console = DisplayChoice(mCon.Groups[1].Value, EnvCatalog.Consoles);
                var mFr = Regex.Match(line, @"set\s+""REDHEX_PREF_FRAMERATE=([^""]+)""", RegexOptions.IgnoreCase);
                if (mFr.Success) frameRate = ChoiceOr(mFr.Groups[1].Value, EnvCatalog.FrameRates, "locked30");
                var mUq = Regex.Match(line, @"set\s+""REDHEX_PREF_UPSCALE_QUALITY=([^""]+)""", RegexOptions.IgnoreCase);
                if (mUq.Success) upscaleQuality = ChoiceOr(mUq.Groups[1].Value, EnvCatalog.UpscaleQualities, "performance");
                var mRt = Regex.Match(line, @"set\s+""REDHEX_PREF_RT=([^""]+)""", RegexOptions.IgnoreCase);
                if (mRt.Success) rayTracing = ChoiceOr(mRt.Groups[1].Value, EnvCatalog.RayTracingModes, "off");
                var mWin = Regex.Match(line, @"set\s+""REDHEX_PREF_WINDOW=([^""]+)""", RegexOptions.IgnoreCase);
                if (mWin.Success) windowMode = ChoiceOr(mWin.Groups[1].Value, EnvCatalog.WindowModes, "borderless");
                var mUw = Regex.Match(line, @"set\s+""REDHEX_PREF_ULTRAWIDE=([^""]+)""", RegexOptions.IgnoreCase);
                if (mUw.Success) ultrawide = DisplayChoice(mUw.Groups[1].Value, EnvCatalog.UltrawideModes);
                var mOv = Regex.Match(line, @"set\s+""REDHEX_PREF_OVERLAY=([01])""", RegexOptions.IgnoreCase);
                if (mOv.Success) overlayAtStart = mOv.Groups[1].Value == "1";
                var mKbm = Regex.Match(line, @"set\s+""REDHEX_PREF_KBM=([01])""", RegexOptions.IgnoreCase);
                if (mKbm.Success) mouseKeyboard = mKbm.Groups[1].Value == "1";
                var mPerf = Regex.Match(line, @"set\s+""REDHEX_PREF_PERFORMANCE=([01])""", RegexOptions.IgnoreCase);
                if (mPerf.Success) performanceMode = mPerf.Groups[1].Value == "1";
                var mPre = Regex.Match(line, @"set\s+""REDHEX_PREF_PRECOMPILE=([01])""", RegexOptions.IgnoreCase);
                if (mPre.Success) precompile = mPre.Groups[1].Value == "1";
                var mEx = Regex.Match(line, @"set\s+""REDHEX_PREF_EXTRA=([^""]*)""", RegexOptions.IgnoreCase);
                if (mEx.Success) extra = mEx.Groups[1].Value.Trim();
            }
        }
        else
        {
            var iniPrefs = ReadRedHexIniPrefs(rootDir, profile, fg);
            if (iniPrefs != null)
                return iniPrefs;
        }

        return new LauncherPrefs(
            profile, fg, skipIntro, language, resolution, upscaler, fgMode, warmJobs,
            quality, console, frameRate, upscaleQuality, rayTracing, windowMode, ultrawide,
            overlayAtStart, mouseKeyboard, performanceMode, precompile, extra);
    }

    public static LauncherPrefs? ReadRedHexIniPrefs(string rootDir, string defaultProfile, bool defaultFg)
    {
        var iniPath = Path.Combine(rootDir, "redhex.ini");
        if (!File.Exists(iniPath)) return null;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var line in File.ReadAllLines(iniPath, Encoding.UTF8))
            {
                var m = Regex.Match(line, @"^(\w+)=(.*)$");
                if (m.Success) map[m.Groups[1].Value] = m.Groups[2].Value.Trim();
            }
        }
        catch
        {
            return null;
        }

        if (map.Count == 0) return null;

        string Get(string k, string def) => map.TryGetValue(k, out var v) ? v : def;
        string quality = ChoiceOr(Get("Quality", "Auto"), EnvCatalog.Qualities, "auto");
        string resolution = DisplayChoice(Get("Resolution", "Auto"), EnvCatalog.Resolutions);
        string rawConsole = Get("Console", "Auto");
        string console = rawConsole.StartsWith("Series X", StringComparison.OrdinalIgnoreCase) ? "series-x"
            : rawConsole.StartsWith("Series S", StringComparison.OrdinalIgnoreCase) ? "series-s" : "auto";
        string rawFr = Get("FrameRate", "Locked 30");
        string frameRate = rawFr.StartsWith("Uncapped", StringComparison.OrdinalIgnoreCase) ? "uncapped" : "locked30";
        string rt = Get("RayTracing", "Off").Equals("Software", StringComparison.OrdinalIgnoreCase) ? "software" : "off";
        string win = Get("Window", "Borderless").Equals("Windowed", StringComparison.OrdinalIgnoreCase) ? "windowed" : "borderless";
        bool overlay = Get("Overlay", "Off").Equals("On", StringComparison.OrdinalIgnoreCase);
        bool kbm = !Get("Mouse", "On").Equals("Off", StringComparison.OrdinalIgnoreCase);
        bool perf = Get("Performance", "Off").Equals("On", StringComparison.OrdinalIgnoreCase);
        string rawUp = Get("Upscaler", "Auto");
        string upscaler = rawUp.StartsWith("FSR 4", StringComparison.OrdinalIgnoreCase) ? "fsr4"
            : rawUp.StartsWith("FSR 3", StringComparison.OrdinalIgnoreCase) ? "fsr3"
            : rawUp.Equals("Off", StringComparison.OrdinalIgnoreCase) ? "off" : "auto";
        string upQuality = ChoiceOr(Get("UpscaleQuality", "Performance"), EnvCatalog.UpscaleQualities, "performance");
        string rawFg = Get("FrameGen", "Off");
        bool fg = defaultFg;
        string fgMode = "auto";
        if (map.ContainsKey("FrameGen"))
        {
            if (rawFg.Equals("Off", StringComparison.OrdinalIgnoreCase))
            {
                fg = false;
            }
            else
            {
                fg = true;
                fgMode = rawFg.StartsWith("FSR 4", StringComparison.OrdinalIgnoreCase) ? "fsr4"
                    : rawFg.StartsWith("FSR 3", StringComparison.OrdinalIgnoreCase) ? "fsr3" : "auto";
            }
        }
        if (rawFr.Equals("Locked 30 + Frame Gen", StringComparison.OrdinalIgnoreCase) && !fg)
        {
            fg = true;
            fgMode = "auto";
        }
        bool precompile = !Get("Precompile", "On").Equals("Off", StringComparison.OrdinalIgnoreCase);
        string uw = Get("Ultrawide", "Auto").Equals("Off", StringComparison.OrdinalIgnoreCase) ? "off" : "auto";
        string extra = Get("Extra", "");

        return new LauncherPrefs(
            defaultProfile, fg, false, "auto", resolution, upscaler, fgMode, ProcessRunner.WarmJobs,
            quality, console, frameRate, upQuality, rt, win, uw, overlay, kbm, perf, precompile, extra);
    }

    private static string DisplayChoice(string value, string[] allowed) =>
        ChoiceOr(value, allowed, "auto");

    private static string ChoiceOr(string value, string[] allowed, string fallback)
    {
        var v = value.Trim().ToLowerInvariant();
        return Array.IndexOf(allowed, v) >= 0 ? v : fallback;
    }

    public static void WritePrefs(string rootDir, LauncherPrefs prefs)
    {
        var lang = NormalizeLanguage(prefs.Language);
        var extraSafe = (prefs.ExtraSwitches ?? "")
            .Replace("\r", " ")
            .Replace("\n", ";")
            .Replace("\"", "")
            .Trim();
        var content =
            "@echo off\r\n" +
            $"set \"XEN_FRAMEGEN={(prefs.FrameGen ? "1" : "0")}\"\r\n" +
            $"set \"XEN_SKIP_INTRO={(prefs.SkipIntro ? "1" : "0")}\"\r\n" +
            $"set \"XEN_PROFILE={prefs.Profile}\"\r\n" +
            $"set \"XEN_LANG={lang}\"\r\n" +
            $"set \"XEN_RESOLUTION={prefs.Resolution}\"\r\n" +
            $"set \"XEN_UPSCALER={prefs.Upscaler}\"\r\n" +
            $"set \"XEN_FG_MODE={prefs.FgMode}\"\r\n" +
            $"set \"XEN_WARM_JOBS={ProcessRunner.ClampWarmJobs(prefs.WarmJobs)}\"\r\n" +
            $"set \"REDHEX_PREF_QUALITY={ChoiceOr(prefs.Quality, EnvCatalog.Qualities, "auto")}\"\r\n" +
            $"set \"REDHEX_PREF_CONSOLE={ChoiceOr(prefs.Console, EnvCatalog.Consoles, "auto")}\"\r\n" +
            $"set \"REDHEX_PREF_FRAMERATE={ChoiceOr(prefs.FrameRate, EnvCatalog.FrameRates, "locked30")}\"\r\n" +
            $"set \"REDHEX_PREF_UPSCALE_QUALITY={ChoiceOr(prefs.UpscaleQuality, EnvCatalog.UpscaleQualities, "performance")}\"\r\n" +
            $"set \"REDHEX_PREF_RT={ChoiceOr(prefs.RayTracing, EnvCatalog.RayTracingModes, "off")}\"\r\n" +
            $"set \"REDHEX_PREF_WINDOW={ChoiceOr(prefs.WindowMode, EnvCatalog.WindowModes, "borderless")}\"\r\n" +
            $"set \"REDHEX_PREF_ULTRAWIDE={ChoiceOr(prefs.Ultrawide, EnvCatalog.UltrawideModes, "auto")}\"\r\n" +
            $"set \"REDHEX_PREF_OVERLAY={(prefs.OverlayAtStart ? "1" : "0")}\"\r\n" +
            $"set \"REDHEX_PREF_KBM={(prefs.MouseKeyboard ? "1" : "0")}\"\r\n" +
            $"set \"REDHEX_PREF_PERFORMANCE={(prefs.PerformanceMode ? "1" : "0")}\"\r\n" +
            $"set \"REDHEX_PREF_PRECOMPILE={(prefs.PrecompileBeforeLaunch ? "1" : "0")}\"\r\n" +
            $"set \"REDHEX_PREF_EXTRA={extraSafe}\"\r\n";
        File.WriteAllText(Path.Combine(rootDir, "launcher_prefs.bat"), content, Utf8NoBom);
    }

    public static CustomOverrides ReadCustomOverrides(string rootDir)
    {
        var path = Path.Combine(rootDir, CustomOverridesFileName);
        if (!File.Exists(path)) return new CustomOverrides();
        try
        {
            var loaded = JsonSerializer.Deserialize<CustomOverrides>(File.ReadAllText(path, Encoding.UTF8));
            return loaded ?? new CustomOverrides();
        }
        catch
        {
            return new CustomOverrides();
        }
    }

    public static void WriteCustomOverrides(string rootDir, CustomOverrides custom)
    {
        var path = Path.Combine(rootDir, CustomOverridesFileName);
        var json = JsonSerializer.Serialize(custom, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, Utf8NoBom);
    }

    public static List<TestVariable> ReadTestVariables(string rootDir)
    {
        var path = Path.Combine(rootDir, TestVariablesFileName);
        if (!File.Exists(path)) return new List<TestVariable>();
        try
        {
            var loaded = JsonSerializer.Deserialize<List<TestVariable>>(File.ReadAllText(path, Encoding.UTF8));
            return loaded ?? new List<TestVariable>();
        }
        catch
        {
            return new List<TestVariable>();
        }
    }

    public static void WriteTestVariables(string rootDir, IEnumerable<TestVariable> variables)
    {
        var path = Path.Combine(rootDir, TestVariablesFileName);
        var json = JsonSerializer.Serialize(variables, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, Utf8NoBom);
    }

    public static string PresetsDir(string rootDir) => Path.Combine(rootDir, "presets");

    public static string SanitizePresetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Where(c => !invalid.Contains(c)).ToArray()).Trim('.', ' ');
        if (cleaned.Length > 48) cleaned = cleaned[..48].Trim();
        return cleaned;
    }

    public static IReadOnlyList<string> ListUserPresets(string rootDir)
    {
        var dir = PresetsDir(rootDir);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        try
        {
            return Directory.EnumerateFiles(dir, "*.json")
                .Select(p => Path.GetFileNameWithoutExtension(p) ?? "")
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static bool SaveUserPreset(string rootDir, string name, CustomOverrides custom)
    {
        var safe = SanitizePresetName(name);
        if (string.IsNullOrEmpty(safe)) return false;
        var dir = PresetsDir(rootDir);
        Directory.CreateDirectory(dir);
        EnvCatalog.SaveCustomJson(Path.Combine(dir, safe + ".json"), custom);
        return true;
    }

    public static CustomOverrides? LoadUserPreset(string rootDir, string name)
    {
        var safe = SanitizePresetName(name);
        if (string.IsNullOrEmpty(safe)) return null;
        var path = Path.Combine(PresetsDir(rootDir), safe + ".json");
        if (!File.Exists(path)) return null;
        try { return EnvCatalog.LoadCustomJson(path); }
        catch { return null; }
    }

    public static bool DeleteUserPreset(string rootDir, string name)
    {
        var safe = SanitizePresetName(name);
        if (string.IsNullOrEmpty(safe)) return false;
        var path = Path.Combine(PresetsDir(rootDir), safe + ".json");
        if (!File.Exists(path)) return false;
        try { File.Delete(path); return true; }
        catch { return false; }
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
