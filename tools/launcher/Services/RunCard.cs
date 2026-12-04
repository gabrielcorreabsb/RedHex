using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace RedHexLauncher.Services;

/// <summary>Which configuration a run belongs to.</summary>
public enum RunConfiguration
{
    A,
    B
}

/// <summary>What the pre-flight said, folded into one word for the run card.</summary>
public sealed record PreflightRecord(
    string Result,
    bool Overridden,
    IReadOnlyList<string> RedRows,
    IReadOnlyList<string> AmberRows)
{
    public const string Clean = "clean";
    public const string Overridden_ = "overridden";
    public const string Blocked = "blocked";
}

/// <summary>Hardware as it was at launch time, not as it is now.</summary>
public sealed record RunHardware(
    string Gpu,
    double VramGb,
    string Driver,
    string Cpu,
    int Threads,
    double RamGb,
    int PagefileAllocatedMb,
    double CommitHeadroomGb);

/// <summary>
/// One measured run's identity and conditions. Written to
/// <c>runs\&lt;yyyyMMdd-HHmmss&gt;-&lt;shortid&gt;\run.json</c> before the runtime
/// starts, so a crashed run still has a card.
/// </summary>
public sealed record RunCard(
    string Id,
    string Folder,
    DateTimeOffset CreatedUtc,
    string RuntimeSha256,
    string RuntimeVersion,
    string LauncherVersion,
    string Profile,
    string Tier,
    string Console,
    bool FrameGen,
    RunConfiguration Configuration,
    IReadOnlyDictionary<string, string> EffectiveEnvDiff,
    IReadOnlyDictionary<string, string> UserOverrides,
    RunHardware Hardware,
    PreflightRecord Preflight,
    string? LogFile,
    string? FrameTimesFile,
    bool Customized = false,
    IReadOnlyDictionary<string, string>? CustomOverridesDiff = null)
{
    /// <summary>
    /// The run's folder name: sortable to the second, plus a short random tail
    /// so two runs started in the same second never collide.
    /// </summary>
    public static string NewId(DateTimeOffset now, Func<string>? shortId = null)
    {
        var tail = shortId?.Invoke() ?? Guid.NewGuid().ToString("n")[..6];
        return $"{now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{tail}";
    }
}

/// <summary>
/// Builds and writes run cards. Every text value passes
/// <see cref="Sanitizer.Clean"/> before it reaches disk, so a card never carries
/// a user name or a machine name off this PC.
/// </summary>
public static class RunCardWriter
{
    /// <summary>The console the Windows bats pass; kept in one place for the card.</summary>
    public const string ConsoleMode = "series-s";

    /// <summary>Runs live under the runtime folder, next to cache/ and logs/.</summary>
    public static string RunsDir(string rootDir) => Path.Combine(rootDir, "runs");

    public static string CreateRunFolder(string rootDir, string id)
    {
        var folder = Path.Combine(RunsDir(rootDir), id);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// Only what differs from the base block: the profile's official values
    /// minus the base, plus anything the user overrode. A full environment dump
    /// is noise and goes stale; the diff is what actually changed the run.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Diff(
        IReadOnlyDictionary<string, string> baseEnv,
        IReadOnlyDictionary<string, string> effectiveEnv)
    {
        var diff = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in effectiveEnv)
        {
            if (baseEnv.TryGetValue(key, out var baseValue) &&
                string.Equals(baseValue, value, StringComparison.Ordinal))
                continue;
            diff[key] = value;
        }
        // A key the base had and the profile dropped is also a change, and it
        // matters: an unset REDHEX_* can switch a behaviour back on.
        foreach (var (key, _) in baseEnv)
        {
            if (!effectiveEnv.ContainsKey(key))
                diff[key] = "(unset)";
        }
        return diff;
    }

    /// <summary>
    /// Writes run.json. Returns the path. The file is UTF-8 without BOM and
    /// indented, so a person can read it beside the captures.
    /// </summary>
    public static string Write(RunCard card, RedactionStats? stats = null)
    {
        Directory.CreateDirectory(card.Folder);
        var clean = new RedactionStats();
        var path = Path.Combine(card.Folder, "run.json");

        var json = new
        {
            format = "redhex-run-card",
            format_version = 1,
            id = Sanitizer.Clean(card.Id, clean),
            created_utc = card.CreatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            runtime = new
            {
                sha256 = card.RuntimeSha256,
                version = Sanitizer.Clean(card.RuntimeVersion, clean)
            },
            launcher = new
            {
                version = Sanitizer.Clean(card.LauncherVersion, clean)
            },
            launch = new
            {
                configuration = card.Configuration.ToString(),
                profile = Sanitizer.Clean(card.Profile, clean),
                tier = Sanitizer.Clean(card.Tier, clean),
                console = Sanitizer.Clean(card.Console, clean),
                framegen = card.FrameGen,
                customized = card.Customized,
                custom_overrides = (card.CustomOverridesDiff ?? new Dictionary<string, string>()).ToDictionary(
                    kv => kv.Key,
                    kv => Sanitizer.Clean(kv.Value, clean))
            },
            env_diff = card.EffectiveEnvDiff.ToDictionary(
                kv => kv.Key,
                kv => Sanitizer.Clean(kv.Value, clean)),
            user_overrides = card.UserOverrides.ToDictionary(
                kv => kv.Key,
                kv => Sanitizer.Clean(kv.Value, clean)),
            hardware = new
            {
                gpu = Sanitizer.Clean(card.Hardware.Gpu, clean),
                vram_gb = card.Hardware.VramGb,
                driver = Sanitizer.Clean(card.Hardware.Driver, clean),
                cpu = Sanitizer.Clean(card.Hardware.Cpu, clean),
                threads = card.Hardware.Threads,
                ram_gb = card.Hardware.RamGb,
                pagefile_mb = card.Hardware.PagefileAllocatedMb,
                commit_headroom_gb = Math.Round(card.Hardware.CommitHeadroomGb, 1)
            },
            preflight = new
            {
                result = card.Preflight.Result,
                overridden = card.Preflight.Overridden,
                red_rows = card.Preflight.RedRows,
                amber_rows = card.Preflight.AmberRows
            },
            files = new
            {
                log = Sanitizer.Clean(card.LogFile ?? "", clean),
                frame_times = Sanitizer.Clean(card.FrameTimesFile ?? "", clean)
            },
            redaction = new
            {
                policy = "redhex-sanitize-1",
                counts = new
                {
                    user_paths = clean.UserPaths + (stats?.UserPaths ?? 0),
                    username = clean.UserName + (stats?.UserName ?? 0),
                    computer_name = clean.ComputerName + (stats?.ComputerName ?? 0),
                    tokens = clean.Tokens + (stats?.Tokens ?? 0)
                }
            }
        };

        File.WriteAllText(
            path,
            JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return path;
    }

    /// <summary>The launcher's own version, from the assembly.</summary>
    public static string LauncherVersion()
    {
        try
        {
            var v = typeof(RunCardWriter).Assembly.GetName().Version;
            return v == null ? "unknown" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>
    /// <c>redhex.exe --version</c> when it answers, otherwise "unreported".
    /// This is the CLI's version line only: no device, no title, no GPU work.
    /// </summary>
    public static string RuntimeVersion(string rootDir, TimeSpan? timeout = null)
    {
        var exe = ProcessRunner.RuntimeExePath(rootDir);
        if (!File.Exists(exe)) return "unreported";

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--version",
                WorkingDirectory = rootDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (proc == null) return "unreported";

            var output = proc.StandardOutput.ReadToEnd().Trim();
            if (!proc.WaitForExit((int)(timeout ?? TimeSpan.FromSeconds(5)).TotalMilliseconds))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return "unreported";
            }
            if (proc.ExitCode != 0 || output.Length == 0) return "unreported";
            return output.Split('\n')[0].Trim();
        }
        catch
        {
            return "unreported";
        }
    }

    /// <summary>
    /// The pre-flight outcome as the card stores it. A red row that the user
    /// overrode is recorded as overridden, not hidden: a report built from such
    /// a run must be able to say the run was not measurement-valid.
    /// </summary>
    public static PreflightRecord RecordPreflight(PreflightReport report, bool overridden) => new(
        Result: report.HasRed
            ? (overridden ? PreflightRecord.Overridden_ : PreflightRecord.Blocked)
            : report.IsClean ? PreflightRecord.Clean : "warnings",
        Overridden: overridden && report.HasRed,
        RedRows: report.Rows.Where(r => r.Severity == PreflightSeverity.Red).Select(r => r.Id).ToList(),
        AmberRows: report.Rows.Where(r => r.Severity == PreflightSeverity.Amber).Select(r => r.Id).ToList());
}
