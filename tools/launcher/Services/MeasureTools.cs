using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace RedHexLauncher.Services;

/// <summary>The route phases the user drives, with a configurable length each.</summary>
public sealed record RoutePhases(int IdleSeconds, int OnFootSeconds, int DrivingSeconds)
{
    public static RoutePhases Default => new(10, 25, 25);

    public int TotalSeconds => Math.Max(0, IdleSeconds) + Math.Max(0, OnFootSeconds) + Math.Max(0, DrivingSeconds);

    /// <summary>
    /// The phase at <paramref name="elapsed"/>, counting from the moment the
    /// route starts. After the last phase the route is done; the run continues
    /// to its own length so the tail is not dropped.
    /// </summary>
    public string PhaseAt(TimeSpan elapsed)
    {
        var s = elapsed.TotalSeconds;
        if (s < 0) return Strings.Get("Smoke_PhaseIdle");
        if (s < IdleSeconds) return Strings.Get("Smoke_PhaseIdle");
        if (s < IdleSeconds + OnFootSeconds) return Strings.Get("Smoke_PhaseOnFoot");
        if (s < TotalSeconds) return Strings.Get("Smoke_PhaseDriving");
        return Strings.Get("Smoke_PhaseDone");
    }

    /// <summary>Seconds left in the current phase, or 0 once the route is done.</summary>
    public int RemainingInPhase(TimeSpan elapsed)
    {
        var s = elapsed.TotalSeconds;
        if (s < IdleSeconds) return (int)Math.Ceiling(IdleSeconds - s);
        if (s < IdleSeconds + OnFootSeconds) return (int)Math.Ceiling(IdleSeconds + OnFootSeconds - s);
        if (s < TotalSeconds) return (int)Math.Ceiling(TotalSeconds - s);
        return 0;
    }
}

/// <summary>
/// Locates the optional PresentMon build and composes the command line. The
/// tools folder is git-ignored and fetched by <c>scripts\setup-refs.ps1</c>, so
/// an absent tool is a normal state, not an error.
/// </summary>
public static class PresentMonTool
{
    /// <summary>Where <c>setup-refs.ps1 -DownloadTools</c> puts it.</summary>
    public static string ToolsDir(string rootDir) => Path.Combine(rootDir, ".refs", "tools", "presentmon");

    /// <summary>
    /// The newest <c>PresentMon-*.exe</c> in the tools folder, or null. Newest
    /// by name, because the versions sort in the file name.
    /// </summary>
    public static string? Find(string rootDir)
    {
        var dir = ToolsDir(rootDir);
        if (!Directory.Exists(dir)) return null;
        try
        {
            return Directory.GetFiles(dir, "PresentMon-*.exe")
                .Where(f => !Path.GetFileName(f).Contains("PresentMon-x86", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The documented capture line from docs/measurement.md, with the run's own
    /// output file and a timer one second past the run so the exit is clean.
    /// The launcher passes the runtime it starts (<see cref="ProcessRunner.RuntimeExeName"/>).
    /// </summary>
    public static string Arguments(string outputCsv, int seconds, string processName = "redhex.exe")
    {
        // One second past the run so the last presented frame is in the capture.
        var s = Math.Max(0, seconds) + 1;
        return $"--process_name {processName} --output_file \"{outputCsv}\" --timed {s} --terminate_after_timed";
    }

    /// <summary>
    /// Starts PresentMon elevated. Elevation is a UAC prompt the user sees; the
    /// launcher never starts it silently. Returns the process, or throws when
    /// the user declines.
    /// </summary>
    public static Process StartElevated(string exePath, string arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Minimized
        };
        return Process.Start(psi) ?? throw new InvalidOperationException("PresentMon did not start.");
    }
}

/// <summary>
/// Runs <c>scripts\measure-parse.ps1</c> over one run folder and reads the
/// numbers back. The script is the documented summariser, so the launcher calls
/// it rather than re-implementing its arithmetic.
/// </summary>
public static class MeasureScriptRunner
{
    public const string ScriptRelativePath = @"scripts\measure-parse.ps1";

    public static string? ScriptPath(string rootDir)
    {
        var path = Path.Combine(rootDir, ScriptRelativePath);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// The argument list for one run. Every input is optional to the script, so
    /// only the files that exist are passed and the rest are left out.
    /// </summary>
    public static IReadOnlyList<string> Arguments(
        string scriptPath,
        string label,
        string outBase,
        int skipSeconds,
        string? presentMonCsv = null,
        string? frameTimesCsv = null,
        string? log = null)
    {
        var args = new List<string>
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
            "-Label", label,
            "-SkipSeconds", skipSeconds.ToString(CultureInfo.InvariantCulture),
            "-Out", outBase
        };
        if (!string.IsNullOrEmpty(presentMonCsv)) { args.Add("-PresentMon"); args.Add(presentMonCsv); }
        if (!string.IsNullOrEmpty(frameTimesCsv)) { args.Add("-FrameTimes"); args.Add(frameTimesCsv); }
        if (!string.IsNullOrEmpty(log)) { args.Add("-Log"); args.Add(log); }
        return args;
    }

    /// <summary>Runs the script and returns its exit code and combined output.</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(
        string scriptPath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe did not start.");
        var output = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return (-1, output.ToString() + "\r\n[measure-parse.ps1 timed out]");
        }

        return (proc.ExitCode, output.ToString());
    }
}
