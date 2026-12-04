using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using RedHexLauncher.Services;

namespace RedHexLauncher;

/// <summary>
/// The A/B session: interleaved runs, a run card per run, the parser called on
/// each run folder, and the summary. The ordering and the verdict come from
/// <see cref="AbRunner"/>; this class owns the machine side (processes, folder,
/// timers) so the arithmetic stays testable.
/// </summary>
public sealed class AbSession
{
    private readonly string _rootDir;
    private readonly string _gameExe;
    private readonly Action<string> _status;
    private readonly Action<int, int, string> _countdown;
    private readonly Action<string> _log;
    private readonly HardwareReport? _hw;

    public string SessionFolder { get; }
    public IReadOnlyList<ConfigSummary> Summaries { get; private set; } = Array.Empty<ConfigSummary>();
    /// <summary>The protocol of the last <see cref="RunAsync"/>, for the report.</summary>
    public int RunsPerConfig { get; private set; } = AbRunner.DefaultRunsPerConfig;
    public int SkipSeconds { get; private set; } = AbRunner.DefaultSkipSeconds;
    public RunHardware Hardware { get; }

    public AbSession(
        string rootDir,
        string gameExe,
        RunHardware hardware,
        Action<string> status,
        Action<int, int, string> countdown,
        Action<string> log,
        HardwareReport? hwReport = null)
    {
        _rootDir = rootDir;
        _gameExe = gameExe;
        _status = status;
        _countdown = countdown;
        _log = log;
        _hw = hwReport;
        Hardware = hardware;

        // One folder per session, so a report and its run cards travel together.
        var stamp = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        SessionFolder = Path.Combine(RunCardWriter.RunsDir(rootDir), $"smoke-{stamp}");
        Directory.CreateDirectory(SessionFolder);
    }

    /// <summary>
    /// Runs the whole session. Each run waits for the runtime to exit fully
    /// before the next starts: that is the heavy.lock rule, and it also keeps
    /// one run's GPU state out of the next run's numbers.
    /// </summary>
    public async Task RunAsync(
        AbConfig configA,
        AbConfig configB,
        int runsPerConfig,
        int skipSeconds,
        int runSeconds,
        RoutePhases phases,
        bool usePresentMon,
        PreflightReport preflight,
        bool preflightOverridden,
        CancellationToken ct)
    {
        RunsPerConfig = runsPerConfig;
        SkipSeconds = Math.Max(0, skipSeconds);
        // PresentMon and the phase clock both cover the dropped lead-in and
        // the measured part, so the parser's skip leaves runSeconds of data.
        int totalSeconds = Math.Max(1, runSeconds + SkipSeconds);
        var order = AbRunner.InterleavedOrder(runsPerConfig);
        var runs = new Dictionary<RunConfiguration, List<RunMetrics>>
        {
            [RunConfiguration.A] = new(),
            [RunConfiguration.B] = new()
        };

        int total = order.Count;
        for (int i = 0; i < order.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var configuration = order[i];
            var config = configuration == RunConfiguration.A ? configA : configB;

            _status(Strings.Get("Smoke_RunStatus", i + 1, total, config.Label));

            // Every run waits here: a leftover runtime or build tool would make
            // the numbers and the GPU state meaningless.
            await WaitForHeavyProcessesAsync(ct);

            var folder = Path.Combine(SessionFolder, $"{configuration}-{i + 1:00}");
            Directory.CreateDirectory(folder);

            var logFile = Path.Combine(folder, "run.log");
            var frameTimesFile = Path.Combine(folder, "frame-times.csv");
            var presentMonCsv = Path.Combine(folder, "presentmon.csv");

            var gameDir = Path.GetDirectoryName(_gameExe) ?? "";
            string consoleMode;
            Dictionary<string, string> env;
            Dictionary<string, string> profileEnvWithoutCustom;
            if (_hw != null)
            {
                var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, config.Prefs, config.Custom, _hw, allowResolutionMod: false);
                consoleMode = plan.Console;
                env = plan.Env;
                profileEnvWithoutCustom = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, config.Prefs, null, _hw, allowResolutionMod: false).Env;
            }
            else
            {
                consoleMode = config.Prefs.Console == "series-x" ? "series-x" : "series-s";
                env = EnvCatalog.BuildLaunchEnv(_rootDir, gameDir, config.Prefs, config.Custom);
                profileEnvWithoutCustom = EnvCatalog.BuildLaunchEnv(_rootDir, gameDir, config.Prefs, null);
            }
            bool customized = config.Custom?.Customized == true;
            var customDiff = customized
                ? RunCardWriter.Diff(profileEnvWithoutCustom, env)
                : new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            env["REDHEX_LOG_FILE"] = logFile;
            env["REDHEX_FRAME_TIMES_FILE"] = frameTimesFile;

            var baseEnv = EnvCatalog.BaseEnv(_rootDir, gameDir, config.Prefs);
            EnvCatalog.ApplyProfile(baseEnv, config.Prefs);
            EnvCatalog.ReassertInvariants(baseEnv);

            var runtimeSha = ConfigStore.ComputeSha256(ProcessRunner.RuntimeExePath(_rootDir));
            var card = new RunCard(
                Id: Path.GetFileName(folder),
                Folder: folder,
                CreatedUtc: DateTimeOffset.UtcNow,
                RuntimeSha256: runtimeSha,
                RuntimeVersion: RunCardWriter.RuntimeVersion(_rootDir),
                LauncherVersion: RunCardWriter.LauncherVersion(),
                Profile: config.Prefs.Profile,
                Tier: config.Label,
                Console: consoleMode,
                FrameGen: config.FrameGen,
                Configuration: configuration,
                EffectiveEnvDiff: RunCardWriter.Diff(baseEnv, env),
                UserOverrides: config.Custom?.Customized == true
                    ? RunCardWriter.Diff(baseEnv, env)
                    : new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Hardware: Hardware,
                Preflight: RunCardWriter.RecordPreflight(preflight, preflightOverridden),
                LogFile: logFile,
                FrameTimesFile: frameTimesFile,
                Customized: customized,
                CustomOverridesDiff: customDiff);
            RunCardWriter.Write(card);

            var started = DateTime.UtcNow;
            Process? runtime = null;
            Process? presentMon = null;
            bool presentMonAttempted = false;
            int? presentMonExitCode = null;
            using var sampler = new RunPeakSampler();
            try
            {
                runtime = ProcessRunner.StartRuntime(_rootDir, _gameExe, env, showConsole: true, consoleMode);

                if (usePresentMon)
                {
                    var exe = PresentMonTool.Find(_rootDir);
                    if (exe == null)
                    {
                        _log(Strings.Get("Smoke_Log_PresentMonMissingTool"));
                    }
                    else
                    {
                        presentMonAttempted = true;
                        try
                        {
                            presentMon = PresentMonTool.StartElevated(
                                exe,
                                PresentMonTool.Arguments(presentMonCsv, totalSeconds, ProcessRunner.RuntimeExeName(_rootDir)),
                                _rootDir);
                            _log(Strings.Get("Smoke_Log_PresentMonStartedPath", presentMonCsv));
                            await Task.Delay(250, ct);
                            if (presentMon.HasExited)
                            {
                                presentMonExitCode = presentMon.ExitCode;
                                _log(Strings.Get("Smoke_Log_PresentMonExited", presentMonExitCode.Value, presentMonCsv));
                            }
                        }
                        catch (Exception ex)
                        {
                            _log(Strings.Get("Smoke_Log_PresentMonFailed", ex.Message));
                        }
                    }
                }

                await DriveRouteAsync(started, totalSeconds, phases, ct);

                await WaitForExitAsync(runtime, TimeSpan.FromSeconds(20), ct);
                if (!runtime.HasExited)
                {
                    try { runtime.Kill(entireProcessTree: true); } catch { }
                    _log(Strings.Get("Smoke_Log_RuntimeKilled"));
                    // Kill only asks: until the process is gone it holds run.log,
                    // and the summary below read it too early (QA F9).
                    await WaitForExitAsync(runtime, TimeSpan.FromSeconds(10), ct);
                }
            }
            finally
            {
                runtime?.Dispose();
                if (presentMon != null)
                {
                    await WaitForExitAsync(presentMon, TimeSpan.FromSeconds(15), CancellationToken.None);
                    if (!presentMon.HasExited)
                    {
                        try { presentMon.Kill(entireProcessTree: true); } catch { }
                        await WaitForExitAsync(presentMon, TimeSpan.FromSeconds(5), CancellationToken.None);
                    }
                    if (presentMon.HasExited && presentMonExitCode == null)
                    {
                        presentMonExitCode = presentMon.ExitCode;
                        _log(Strings.Get("Smoke_Log_PresentMonExited", presentMonExitCode.Value, presentMonCsv));
                    }
                    presentMon.Dispose();
                }
            }

            if (presentMonAttempted)
            {
                bool csvReady = File.Exists(presentMonCsv) && new FileInfo(presentMonCsv).Length > 0;
                if (!csvReady)
                {
                    string exitText = presentMonExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
                    _log(Strings.Get("Smoke_Log_PresentMonNoCsv", presentMonCsv, exitText));
                }
            }

            // Stop sampling before the summary so peaks.txt is complete.
            sampler.Dispose();
            sampler.Write(folder);

            var metrics = await SummariseRunAsync(folder, configuration, skipSeconds, ct);
            if (metrics == null)
            {
                _log(Strings.Get("Smoke_NoMetrics"));
            }
            else
            {
                runs[configuration].Add(metrics);
            }
        }

        Summaries = new[]
        {
            new ConfigSummary(configA, runs[RunConfiguration.A]),
            new ConfigSummary(configB, runs[RunConfiguration.B])
        };
    }

    /// <summary>The phase clock: a countdown the user reads while driving the route.</summary>
    private async Task DriveRouteAsync(DateTime start, int totalSeconds, RoutePhases phases, CancellationToken ct)
    {
        int length = Math.Max(1, totalSeconds);
        for (int elapsed = 0; elapsed <= length; elapsed++)
        {
            ct.ThrowIfCancellationRequested();
            var span = TimeSpan.FromSeconds(elapsed);
            _countdown(length - elapsed, phases.RemainingInPhase(span), phases.PhaseAt(span));
            if (elapsed == length) break;
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>Calls measure-parse.ps1 on the run folder and reads the numbers back.</summary>
    private async Task<RunMetrics?> SummariseRunAsync(
        string folder, RunConfiguration configuration, int skipSeconds, CancellationToken ct)
    {
        var script = MeasureScriptRunner.ScriptPath(_rootDir);
        if (script == null)
        {
            _log(Strings.Get("Smoke_Log_MeasureScriptMissing", _rootDir));
            return null;
        }

        var outBase = Path.Combine(folder, $"summary-{configuration}");
        var presentMon = Path.Combine(folder, "presentmon.csv");
        var frameTimes = Path.Combine(folder, "frame-times.csv");
        var log = Path.Combine(folder, "run.log");

        var args = MeasureScriptRunner.Arguments(
            script,
            $"{configuration} run",
            outBase,
            skipSeconds,
            File.Exists(presentMon) ? presentMon : null,
            File.Exists(frameTimes) ? frameTimes : null,
            File.Exists(log) ? log : null);

        var (code, output) = await MeasureScriptRunner.RunAsync(
            script, args, _rootDir, TimeSpan.FromMinutes(5), ct);
        if (code == -1 && !ct.IsCancellationRequested)
        {
            _log(Strings.Get("Smoke_Log_MeasureScriptExited", code, output.Trim()));
            (code, output) = await MeasureScriptRunner.RunAsync(
                script, args, _rootDir, TimeSpan.FromMinutes(5), ct);
        }
        if (code != 0)
        {
            _log(Strings.Get("Smoke_Log_MeasureScriptExited", code, output.Trim()));
            return null;
        }

        var metrics = MeasureParser.Parse(outBase + ".md");
        return MeasureParser.WithPeaks(metrics, folder);
    }

    /// <summary>Waits until no runtime and no build tool is running.</summary>
    private async Task WaitForHeavyProcessesAsync(CancellationToken ct)
    {
        for (int attempt = 0; attempt < 120; attempt++)
        {
            var running = Preflight.RunningHeavyProcesses();
            if (running.Count == 0) return;
            _status($"{Strings.Get("Preflight_Label_Processes")}: {string.Join(", ", running)}");
            await Task.Delay(1000, ct);
        }
        throw new TimeoutException(Strings.Get("Smoke_Error_HeavyProcessTimeout"));
    }

    private static async Task WaitForExitAsync(Process process, TimeSpan within, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(within);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The caller decides whether to stop the process.
        }
    }
}
