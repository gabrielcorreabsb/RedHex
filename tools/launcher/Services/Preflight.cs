using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RedHexLauncher.Services;

/// <summary>How a pre-flight row reads. Only <see cref="Red"/> blocks Launch.</summary>
public enum PreflightSeverity
{
    Green,
    Amber,
    Red
}

/// <summary>One line of the pre-flight checklist: what was measured, what it means, what to do.</summary>
public sealed record PreflightRow(
    string Id,
    PreflightSeverity Severity,
    string Label,
    string Detail,
    string Hint,
    bool Informational = false)
{
    /// <summary>Short status word shown in the row's badge.</summary>
    public string StatusText => Severity switch
    {
        PreflightSeverity.Green => Strings.Get("Preflight_StatusGreen"),
        PreflightSeverity.Amber => Strings.Get("Preflight_StatusAmber"),
        _ => Strings.Get("Preflight_StatusRed")
    };
}

/// <summary>A whole checklist plus whether it lets a measured launch through.</summary>
public sealed record PreflightReport(IReadOnlyList<PreflightRow> Rows)
{
    public bool HasRed => Rows.Any(r => r.Severity == PreflightSeverity.Red);

    /// <summary>
    /// Amber rows that ask for an action. Informational rows (Resizable BAR,
    /// Game Mode) can never be green, so they never make a run unclean.
    /// </summary>
    public int AmberCount => Rows.Count(r => r.Severity == PreflightSeverity.Amber && !r.Informational);

    public bool IsClean => !HasRed && AmberCount == 0;

    /// <summary>Red rows stop Launch unless the user ticked the override.</summary>
    public bool BlocksLaunch(bool overrideTick) => HasRed && !overrideTick;

    /// <summary>Ids of the rows that block, for the status line and the run card.</summary>
    public IReadOnlyList<string> BlockingIds =>
        Rows.Where(r => r.Severity == PreflightSeverity.Red).Select(r => r.Id).ToList();

    /// <summary>The one-line summary under the checklist.</summary>
    public string Summary(bool overrideTick)
    {
        if (IsClean) return Strings.Get("Preflight_AllGreen");
        if (HasRed)
        {
            var names = string.Join(", ", Rows.Where(r => r.Severity == PreflightSeverity.Red).Select(r => r.Label));
            return overrideTick
                ? Strings.Get("Preflight_BlockedBy", names) + " — " + Strings.Get("Preflight_RunAnyway")
                : Strings.Get("Preflight_BlockedBy", names);
        }
        return Strings.Get("Preflight_Warnings", AmberCount);
    }
}

/// <summary>Shader-cache state for the runtime build on disk.</summary>
public enum ShaderCacheState
{
    /// <summary>No cache\.redhex-build, or it does not name a build.</summary>
    Cold,

    /// <summary>The recorded build is a different runtime exe.</summary>
    Stale,

    /// <summary>The recorded build is the runtime exe on disk.</summary>
    Warm
}

/// <summary>What the runtime-file check could establish.</summary>
public enum RuntimeFilesState
{
    /// <summary>No manifest and no sums file cover the runtime.</summary>
    Unverified,

    /// <summary>The manifest or sums file matched every file it names.</summary>
    Verified,

    /// <summary>A file the manifest names is absent.</summary>
    Missing,

    /// <summary>A file's SHA-256 differs from the recorded one.</summary>
    Mismatch
}

/// <summary>
/// Everything the checklist needs, gathered once so the decision itself is a
/// pure function that tests can drive with hand-written facts.
/// </summary>
public sealed record PreflightFacts(
    bool HasAvx2,
    string CpuName,
    bool HasAmd,
    bool HasRdna1OrOlder,
    string GpuName,
    string DriverVersion,
    string DriverDate,
    ulong CommitLimitBytes,
    ulong CommitAvailableBytes,
    int PagefileAllocatedMb,
    ShaderCacheState ShaderCache,
    string RuntimeSha256,
    IReadOnlyList<string> RunningHeavyProcesses,
    bool? GameModeEnabled,
    bool? HagsEnabled,
    RuntimeFilesState RuntimeFiles,
    string RuntimeFilesDetail,
    string RootDir,
    string? ActiveProfile = null,
    bool Customized = false,
    double DedicatedVramGb = 0,
    double? DxgiBudgetGb = null,
    double? DxgiCurrentUsageGb = null
)
{
    /// <summary>Commit the machine still has to hand out, in bytes.</summary>
    public ulong CommitHeadroomBytes =>
        CommitLimitBytes > CommitAvailableBytes ? CommitAvailableBytes : 0;

    public double CommitHeadroomGb => CommitHeadroomBytes / (1024.0 * 1024.0 * 1024.0);

    /// <summary>The measurement protocol's floor: below this, background apps can push a run into paging.</summary>
    public const double CommitFloorGb = 16.0;
}

/// <summary>
/// The pre-flight checklist (green / amber / red, one fix hint each). Pure
/// evaluation over <see cref="PreflightFacts"/>; <see cref="Detect"/> fills the
/// facts from the machine.
/// </summary>
public static class Preflight
{
    public const string RowCpu = "cpu";
    public const string RowGpu = "gpu";
    public const string RowReBar = "rebar";
    public const string RowMemory = "memory";
    public const string RowShaderCache = "shader-cache";
    public const string RowProcesses = "processes";
    public const string RowGameMode = "game-mode";
    public const string RowRuntimeFiles = "runtime-files";
    public const string RowProfile = "profile";
    public const string RowVramBudget = "vram-budget";

    /// <summary>Processes that take the GPU or the build lock; Launch must wait for all of them.</summary>
    public static readonly string[] HeavyProcessNames = { "redhex", "cargo", "rustc" };

    public static PreflightReport Evaluate(PreflightFacts facts)
    {
        var rows = new List<PreflightRow>
        {
            CpuRow(facts),
            GpuRow(facts),
            ReBarRow(facts),
            MemoryRow(facts),
            ShaderCacheRow(facts),
            ProcessesRow(facts),
            GameModeRow(facts),
            RuntimeFilesRow(facts)
        };
        if (facts.DedicatedVramGb > 0 && facts.DxgiBudgetGb is double budget && budget > 0)
            rows.Add(VramBudgetRow(facts, budget));
        if (!string.IsNullOrWhiteSpace(facts.ActiveProfile))
            rows.Add(ProfileRow(facts));
        return new PreflightReport(rows);
    }

    private static PreflightRow CpuRow(PreflightFacts f) => new(
        RowCpu,
        f.HasAvx2 ? PreflightSeverity.Green : PreflightSeverity.Red,
        Strings.Get("Preflight_Label_Cpu"),
        Strings.Get("Preflight_Detail_Cpu", f.CpuName, Strings.Get(f.HasAvx2 ? "Common_YesLower" : "Common_NoLower")),
        Strings.Get(f.HasAvx2 ? "Preflight_Hint_CpuOk" : "Preflight_Hint_CpuMissing"));

    private static PreflightRow GpuRow(PreflightFacts f)
    {
        var driver = string.IsNullOrWhiteSpace(f.DriverVersion) || f.DriverVersion.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            ? ""
            : $"{f.DriverVersion}{(string.IsNullOrWhiteSpace(f.DriverDate) ? "" : $" ({f.DriverDate})")}";
        var detail = string.IsNullOrEmpty(driver)
            ? Strings.Get("Preflight_Detail_GpuNoDriver", f.GpuName)
            : $"{f.GpuName} | {driver}";

        if (!f.HasAmd) return new(RowGpu, PreflightSeverity.Red, Strings.Get("Preflight_Label_Gpu"), detail, Strings.Get("Preflight_Hint_GpuNoAmd"));
        if (f.HasRdna1OrOlder) return new(RowGpu, PreflightSeverity.Red, Strings.Get("Preflight_Label_Gpu"), detail, Strings.Get("Preflight_Hint_GpuRdna1"));
        if (string.IsNullOrEmpty(driver)) return new(RowGpu, PreflightSeverity.Amber, Strings.Get("Preflight_Label_Gpu"), detail, Strings.Get("Preflight_Hint_GpuNoDriver"));
        return new(RowGpu, PreflightSeverity.Green, Strings.Get("Preflight_Label_Gpu"), detail, Strings.Get("Preflight_Hint_GpuOk"));
    }

    /// <summary>
    /// Resizable BAR has no reliable Windows query: WMI does not expose it, the
    /// PCI config space needs a kernel driver, and the Adrenalin registry mirror
    /// changes between driver branches. It is reported as unknown, never guessed.
    /// </summary>
    private static PreflightRow ReBarRow(PreflightFacts f) => new(
        RowReBar,
        PreflightSeverity.Amber,
        Strings.Get("Preflight_Label_ReBar"),
        Strings.Get("Preflight_Detail_Unknown"),
        Strings.Get("Preflight_Hint_ReBarUnknown"),
        Informational: true);

    private static PreflightRow MemoryRow(PreflightFacts f)
    {
        var detail = Strings.Get("Preflight_Detail_Memory", f.PagefileAllocatedMb, f.CommitHeadroomGb, PreflightFacts.CommitFloorGb);
        bool low = f.CommitHeadroomGb < PreflightFacts.CommitFloorGb;
        return new(
            RowMemory,
            low ? PreflightSeverity.Amber : PreflightSeverity.Green,
            Strings.Get("Preflight_Label_Memory"),
            detail,
            Strings.Get(low ? "Preflight_Hint_MemoryLow" : "Preflight_Hint_MemoryOk"));
    }

    private static PreflightRow ShaderCacheRow(PreflightFacts f)
    {
        var sha = string.IsNullOrEmpty(f.RuntimeSha256)
            ? Strings.Get("Preflight_Detail_RuntimeMissing")
            : f.RuntimeSha256[..Math.Min(12, f.RuntimeSha256.Length)];
        var detail = f.ShaderCache switch
        {
            ShaderCacheState.Warm => Strings.Get("Preflight_Detail_CacheWarm", sha),
            ShaderCacheState.Stale => Strings.Get("Preflight_Detail_CacheStale", sha),
            _ => Strings.Get("Preflight_Detail_CacheCold")
        };
        var hintKey = f.ShaderCache switch
        {
            ShaderCacheState.Warm => "Preflight_Hint_ShaderWarm",
            ShaderCacheState.Stale => "Preflight_Hint_ShaderStale",
            _ => "Preflight_Hint_ShaderCold"
        };
        return new(
            RowShaderCache,
            f.ShaderCache == ShaderCacheState.Warm ? PreflightSeverity.Green : PreflightSeverity.Amber,
            Strings.Get("Preflight_Label_ShaderCache"),
            detail,
            Strings.Get(hintKey));
    }

    private static PreflightRow ProcessesRow(PreflightFacts f)
    {
        if (f.RunningHeavyProcesses.Count == 0)
            return new(RowProcesses, PreflightSeverity.Green, Strings.Get("Preflight_Label_Processes"), Strings.Get("Preflight_Detail_ProcClear"), Strings.Get("Preflight_Hint_ProcClear"));

        var names = string.Join(", ", f.RunningHeavyProcesses);
        return new(
            RowProcesses,
            PreflightSeverity.Red,
            Strings.Get("Preflight_Label_Processes"),
            names,
            Strings.Get("Preflight_Hint_ProcRunning", names));
    }

    private static PreflightRow GameModeRow(PreflightFacts f)
    {
        static string Word(bool? v) => v switch
        {
            true => Strings.Get("Preflight_Word_On"),
            false => Strings.Get("Preflight_Word_Off"),
            null => Strings.Get("Preflight_Word_Unreadable")
        };
        var detail = Strings.Get("Preflight_Detail_GameMode", Word(f.GameModeEnabled), Word(f.HagsEnabled));
        bool bothOn = f.GameModeEnabled == true && f.HagsEnabled == true;
        return new(
            RowGameMode,
            bothOn ? PreflightSeverity.Green : PreflightSeverity.Amber,
            Strings.Get("Preflight_Label_GameMode"),
            detail,
            Strings.Get("Preflight_Hint_GameModeInfo"),
            // Informational by the spec: it can inform, it never blocks or invalidates.
            Informational: true);
    }

    private static PreflightRow RuntimeFilesRow(PreflightFacts f)
    {
        var (severity, hintKey) = f.RuntimeFiles switch
        {
            RuntimeFilesState.Verified => (PreflightSeverity.Green, "Preflight_Hint_FilesVerified"),
            RuntimeFilesState.Unverified => (PreflightSeverity.Amber, "Preflight_Hint_FilesUnverified"),
            RuntimeFilesState.Missing => (PreflightSeverity.Red, "Preflight_Hint_FilesMissing"),
            _ => (PreflightSeverity.Red, "Preflight_Hint_FilesMismatch")
        };
        return new(RowRuntimeFiles, severity, Strings.Get("Preflight_Label_RuntimeFiles"), f.RuntimeFilesDetail, Strings.Get(hintKey));
    }

    private static PreflightRow VramBudgetRow(PreflightFacts f, double budgetGb)
    {
        double deficitGb = Math.Max(0.0, f.DedicatedVramGb - budgetGb);
        double otherUsageGb = Math.Max(deficitGb, f.DxgiCurrentUsageGb ?? 0.0);
        bool tight = otherUsageGb > 1.5;
        var detail = Strings.Get("Preflight_Detail_VramBudget", budgetGb, f.DedicatedVramGb, deficitGb);
        return new(
            RowVramBudget,
            tight ? PreflightSeverity.Amber : PreflightSeverity.Green,
            Strings.Get("Preflight_Label_VramBudget"),
            detail,
            Strings.Get(tight ? "Preflight_Hint_VramBudgetTight" : "Preflight_Hint_VramBudgetOk"));
    }

    private static PreflightRow ProfileRow(PreflightFacts f)
    {
        var profile = f.ActiveProfile!;
        if (f.Customized)
        {
            return new(
                RowProfile,
                PreflightSeverity.Amber,
                Strings.Get("Preflight_Label_Profile"),
                Strings.Get("Preflight_Detail_ProfileCustom", profile),
                Strings.Get("Preflight_Hint_ProfileCustom"),
                Informational: true);
        }
        return new(
            RowProfile,
            PreflightSeverity.Green,
            Strings.Get("Preflight_Label_Profile"),
            profile,
            Strings.Get("Preflight_Hint_ProfileDefault"),
            Informational: true);
    }

    // ---- detection -------------------------------------------------------

    /// <summary>
    /// Reads the machine. Anything that cannot be read becomes a fact that
    /// reads as unknown rather than a crash, so the checklist always renders.
    /// </summary>
    public static PreflightFacts Detect(
        string rootDir,
        HardwareReport hw,
        ShaderCache cache,
        string runtimeSha256,
        string? activeProfile = null,
        bool customized = false)
    {
        var (driverVersion, driverDate, amdName) = ReadDriverFromDisplayClass();
        var (commitLimit, commitAvailable) = ReadCommit();
        var files = VerifyRuntimeFiles(rootDir, runtimeSha256);

        return new PreflightFacts(
            HasAvx2: hw.HasAvx2,
            CpuName: hw.CpuName,
            HasAmd: hw.HasAmd,
            HasRdna1OrOlder: hw.HasRdna1OrOlder,
            GpuName: string.IsNullOrWhiteSpace(amdName) ? hw.PrimaryGpu : amdName,
            DriverVersion: string.IsNullOrWhiteSpace(driverVersion) ? hw.GpuDriver : driverVersion,
            DriverDate: driverDate,
            CommitLimitBytes: commitLimit,
            CommitAvailableBytes: commitAvailable,
            PagefileAllocatedMb: hw.PagefileAllocatedMb,
            ShaderCache: cache.StateFor(runtimeSha256),
            RuntimeSha256: runtimeSha256,
            RunningHeavyProcesses: RunningHeavyProcesses(),
            GameModeEnabled: ReadGameMode(),
            HagsEnabled: ReadHags(),
            RuntimeFiles: files.State,
            RuntimeFilesDetail: files.Detail,
            RootDir: rootDir,
            ActiveProfile: activeProfile,
            Customized: customized,
            DedicatedVramGb: hw.VramGb,
            DxgiBudgetGb: hw.DxgiBudgetGb,
            DxgiCurrentUsageGb: hw.DxgiCurrentUsageGb);
    }

    /// <summary>Names of the heavy processes that are running right now.</summary>
    public static IReadOnlyList<string> RunningHeavyProcesses()
    {
        var found = new List<string>();
        foreach (var name in HeavyProcessNames)
        {
            try
            {
                if (Process.GetProcessesByName(name).Length > 0) found.Add(name + ".exe");
            }
            catch
            {
                // A process list that cannot be read is not evidence of contention.
            }
        }
        return found;
    }

    /// <summary>
    /// Driver version and date. WMI's <c>Win32_VideoController.DriverVersion</c>
    /// and <c>DriverDate</c> are these two values out of the display class key,
    /// read here directly so the launcher needs no WMI dependency.
    /// </summary>
    private static (string Version, string Date, string Name) ReadDriverFromDisplayClass()
    {
        const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(classPath);
            if (root == null) return ("", "", "");

            string bestName = "", bestVersion = "", bestDate = "";
            ulong bestVram = 0;
            foreach (var sub in root.GetSubKeyNames())
            {
                if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
                using var adapter = root.OpenSubKey(sub);
                if (adapter == null) continue;
                var desc = adapter.GetValue("DriverDesc")?.ToString()?.Trim() ?? "";
                if (desc.Length == 0) continue;
                if (desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)) continue;
                if (!(desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase))) continue;

                ulong vram = ReadVram(adapter);
                if (vram < bestVram) continue;
                bestVram = vram;
                bestName = desc;
                bestVersion = adapter.GetValue("DriverVersion")?.ToString()?.Trim() ?? "";
                bestDate = FormatDriverDate(adapter.GetValue("DriverDate"));
            }
            return (bestVersion, bestDate, bestName);
        }
        catch
        {
            return ("", "", "");
        }
    }

    private static string FormatDriverDate(object? raw)
    {
        // The display class stores an 8-digit yyyyMMdd string on most branches.
        var text = raw?.ToString()?.Trim() ?? "";
        if (text.Length == 8 && text.All(char.IsDigit))
            return $"{text[..4]}-{text[4..6]}-{text[6..]}";
        return text;
    }

    private static ulong ReadVram(RegistryKey adapter)
    {
        var raw = adapter.GetValue("HardwareInformation.qwMemorySize")
                  ?? adapter.GetValue("HardwareInformation.MemorySize");
        return raw switch
        {
            long l when l > 0 => (ulong)l,
            ulong u => u,
            int i when i > 0 => (ulong)i,
            uint u32 => u32,
            byte[] b when b.Length >= 8 => BitConverter.ToUInt64(b, 0),
            byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
            _ => 0
        };
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    /// <summary>Commit limit and commit still available, both from <c>GlobalMemoryStatusEx</c>.</summary>
    public static (ulong Limit, ulong Available) ReadCommit()
    {
        var status = new MemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) return (0, 0);
        return (status.TotalPageFile, status.AvailPageFile);
    }

    /// <summary>Game Mode: <c>AllowAutoGameMode</c> (1 = on) under GameDVR.</summary>
    public static bool? ReadGameMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\GameBar");
            var raw = key?.GetValue("AllowAutoGameMode");
            if (raw is int i) return i != 0;
            if (raw is string s && int.TryParse(s, out var parsed)) return parsed != 0;
        }
        catch { }
        return null;
    }

    /// <summary>Hardware-accelerated GPU scheduling: <c>HwSchMode</c> (2 = on) under GraphicsDrivers.</summary>
    public static bool? ReadHags()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            var raw = key?.GetValue("HwSchMode");
            if (raw is int i) return i == 2;
            if (raw is string s && int.TryParse(s, out var parsed)) return parsed == 2;
        }
        catch { }
        return null;
    }

    // ---- runtime file verification --------------------------------------

    /// <summary>
    /// Checks the runtime files against <c>release-manifest.json</c> when it is
    /// there, else <c>SHA256SUMS.txt</c>, else reports unverified. Ownership of
    /// the files stays with the release zip; this only compares hashes.
    /// </summary>
    public static (RuntimeFilesState State, string Detail) VerifyRuntimeFiles(string rootDir, string runtimeSha256)
    {
        var manifestPath = Path.Combine(rootDir, "release-manifest.json");
        if (File.Exists(manifestPath))
            return VerifyAgainstManifest(rootDir, manifestPath, runtimeSha256);

        var sumsPath = Path.Combine(rootDir, "SHA256SUMS.txt");
        if (File.Exists(sumsPath))
            return VerifyAgainstSums(rootDir, sumsPath, runtimeSha256);

        var exe = ProcessRunner.RuntimeExePath(rootDir);
        return File.Exists(exe)
            ? (RuntimeFilesState.Unverified, Strings.Get("Preflight_Files_NoManifestOrSums"))
            : (RuntimeFilesState.Missing, Strings.Get("Preflight_Files_NoRuntimeExe"));
    }

    private static (RuntimeFilesState, string) VerifyAgainstManifest(string rootDir, string manifestPath, string runtimeSha256)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                return (RuntimeFilesState.Unverified, Strings.Get("Preflight_Files_ManifestNoFiles"));

            int checkedFiles = 0;
            var missing = new List<string>();
            var mismatched = new List<string>();
            foreach (var entry in files.EnumerateArray())
            {
                if (!entry.TryGetProperty("path", out var p)) continue;
                var rel = p.GetString() ?? "";
                if (rel.Length == 0) continue;
                var expected = entry.TryGetProperty("sha256", out var s) ? (s.GetString() ?? "").Trim().ToLowerInvariant() : "";
                var full = ReleaseManifest.PathInside(rootDir, rel);
                if (full == null) { mismatched.Add(Strings.Get("Preflight_Files_OutsideFolder", rel)); continue; }
                if (!File.Exists(full)) { missing.Add(rel); continue; }
                if (expected.Length != 64) continue; // nothing recorded to compare against
                checkedFiles++;
                if (!Sha256File(full).Equals(expected, StringComparison.OrdinalIgnoreCase)) mismatched.Add(rel);
            }

            if (missing.Count > 0) return (RuntimeFilesState.Missing, Strings.Get("Preflight_Files_MissingList", string.Join(", ", missing)));
            if (mismatched.Count > 0) return (RuntimeFilesState.Mismatch, Strings.Get("Preflight_Files_MismatchList", string.Join(", ", mismatched)));
            if (checkedFiles == 0) return (RuntimeFilesState.Unverified, Strings.Get("Preflight_Files_ManifestNoHashes"));
            return (RuntimeFilesState.Verified, Strings.Get("Preflight_Files_ManifestMatch", checkedFiles));
        }
        catch (Exception ex)
        {
            return (RuntimeFilesState.Unverified, Strings.Get("Preflight_Files_ManifestUnreadable", ex.Message));
        }
    }

    private static (RuntimeFilesState, string) VerifyAgainstSums(string rootDir, string sumsPath, string runtimeSha256)
    {
        try
        {
            int checkedFiles = 0;
            var mismatched = new List<string>();
            var missing = new List<string>();
            foreach (var line in File.ReadAllLines(sumsPath, Encoding.UTF8))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                var parts = trimmed.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2) continue;
                var expected = parts[0].Trim().ToLowerInvariant();
                var rel = parts[1].Trim().TrimStart('*');
                if (expected.Length != 64) continue;
                var full = ReleaseManifest.PathInside(rootDir, rel);
                if (full == null) { mismatched.Add(Strings.Get("Preflight_Files_OutsideFolder", rel)); continue; }
                if (!File.Exists(full)) { missing.Add(rel); continue; }
                checkedFiles++;
                if (!Sha256File(full).Equals(expected, StringComparison.OrdinalIgnoreCase)) mismatched.Add(rel);
            }

            if (missing.Count > 0) return (RuntimeFilesState.Missing, Strings.Get("Preflight_Files_MissingList", string.Join(", ", missing)));
            if (mismatched.Count > 0) return (RuntimeFilesState.Mismatch, Strings.Get("Preflight_Files_MismatchList", string.Join(", ", mismatched)));
            if (checkedFiles == 0)
                return (RuntimeFilesState.Unverified, Strings.Get("Preflight_Files_SumsEmpty"));
            return (RuntimeFilesState.Verified, Strings.Get("Preflight_Files_SumsMatch", checkedFiles));
        }
        catch (Exception ex)
        {
            return (RuntimeFilesState.Unverified, Strings.Get("Preflight_Files_SumsUnreadable", ex.Message));
        }
    }

    public static string Sha256File(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }
}
