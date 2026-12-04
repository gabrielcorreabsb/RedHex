using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

public sealed record ShaderResetResult(bool Ok, string Message);

public sealed record UpdateCheckResult(bool HasUpdate, bool IsError, string Message, string? DownloadUrl = null);

public static class ProcessRunner
{
    public const string RepoUrl = "https://github.com/gabrielcorreabsb/RedHex";
    public const string CodebergRepo = "snaked/redhex";

    /// <summary>The warm command line, in one place so UI text never drifts from what runs.</summary>
    /// <param name="all">Every known pipeline, not only those earlier runs drew with (long).</param>
    public static string WarmArguments(bool all, int jobs) =>
        $"warm{(all ? "" : " --used")} --jobs {ClampWarmJobs(jobs)}";

    /// <summary>Default worker count; recorded beside the warmed build hash.</summary>
    public const int WarmJobs = 6;

    /// <summary>Each warm worker holds about 1.5-2 GB of RAM: at most 32, at least 1.</summary>
    public static int ClampWarmJobs(int jobs) => Math.Clamp(jobs, 1, 32);

    /// <summary>
    /// The runtime's file name in <paramref name="rootDir"/>: <c>redhex.exe</c>
    /// as <c>scripts/package-release.ps1</c> and <c>RedHex.ps1</c> ship it.
    /// </summary>
    public static string RuntimeExeName(string rootDir) => "redhex.exe";

    private static IEnumerable<string> TargetDirs(string rootDir)
    {
        yield return Path.Combine(rootDir, "target");
        var cargoTarget = Environment.GetEnvironmentVariable("CARGO_TARGET_DIR");
        if (!string.IsNullOrWhiteSpace(cargoTarget))
            yield return cargoTarget.Trim();
    }

    /// <summary>
    /// Resolves <c>redhex.exe</c> from:
    /// 1) <paramref name="rootDir"/>\redhex.exe (release layout),
    /// 2) explicit <c>RUNTIME_EXE</c> in <c>config.bat</c>,
    /// 3) Cargo target outputs (<c>release</c>, <c>diag</c>, <c>debug</c>) in a repository checkout.
    /// </summary>
    public static string RuntimeExePath(string rootDir)
    {
        var direct = Path.Combine(rootDir, RuntimeExeName(rootDir));
        if (File.Exists(direct))
            return direct;

        var configured = ConfigStore.ReadRuntimeExeOverride(rootDir);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return Path.GetFullPath(configured);

        if (File.Exists(Path.Combine(rootDir, ".redhex-root")))
        {
            foreach (var target in TargetDirs(rootDir))
            {
                foreach (var profile in new[] { "release", "diag", "debug" })
                {
                    var candidate = Path.Combine(target, profile, "redhex.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
        }

        return direct;
    }

    /// <summary>Locates D3D12Core.dll beside the resolved runtime executable or in <paramref name="rootDir"/>.</summary>
    public static string D3D12CorePath(string rootDir)
    {
        var runtimeDir = Path.GetDirectoryName(RuntimeExePath(rootDir));
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(runtimeDir))
            candidates.Add(Path.Combine(runtimeDir, "D3D12", "D3D12Core.dll"));
        candidates.Add(Path.Combine(rootDir, "D3D12", "D3D12Core.dll"));
        if (File.Exists(Path.Combine(rootDir, ".redhex-root")))
        {
            foreach (var target in TargetDirs(rootDir))
            {
                foreach (var profile in new[] { "release", "diag", "debug" })
                    candidates.Add(Path.Combine(target, profile, "D3D12", "D3D12Core.dll"));
            }
        }

        foreach (var c in candidates)
        {
            if (File.Exists(c))
                return c;
        }
        return candidates[0];
    }

    /// <summary>Locates the FidelityFX DLL directory in <paramref name="rootDir"/> or beside the runtime executable.</summary>
    public static string FidelityFxDir(string rootDir)
    {
        var direct = Path.Combine(rootDir, "fidelityfx");
        if (File.Exists(Path.Combine(direct, "amd_fidelityfx_upscaler_dx12.dll")))
            return direct;

        var runtimeDir = Path.GetDirectoryName(RuntimeExePath(rootDir));
        if (!string.IsNullOrWhiteSpace(runtimeDir))
        {
            var beside = Path.Combine(runtimeDir, "fidelityfx");
            if (File.Exists(Path.Combine(beside, "amd_fidelityfx_upscaler_dx12.dll")))
                return beside;
        }

        return direct;
    }

    public static bool IsRuntimeRunning()
    {
        var procs = Process.GetProcessesByName("redhex");
        try
        {
            return procs.Length > 0;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    public static bool TryKillRunningRuntime(TimeSpan timeout)
    {
        var procs = Process.GetProcessesByName("redhex");
        if (procs.Length == 0) return true;

        var deadline = DateTime.UtcNow + timeout;
        foreach (var p in procs)
        {
            try
            {
                if (!p.HasExited)
                    p.Kill(entireProcessTree: true);
            }
            catch { }
        }

        foreach (var p in procs)
        {
            try
            {
                var rem = deadline - DateTime.UtcNow;
                if (rem > TimeSpan.Zero)
                    p.WaitForExit((int)Math.Ceiling(rem.TotalMilliseconds));
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }

        return !IsRuntimeRunning();
    }

    private static void ApplyEnvironment(ProcessStartInfo psi, IReadOnlyDictionary<string, string> envBlock)
    {
        var toRemove = psi.Environment.Keys
            .Where(k => k.StartsWith("REDHEX_", StringComparison.OrdinalIgnoreCase) ||
                        k.StartsWith("MIMALLOC_", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("RUST_LOG", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in toRemove) psi.Environment.Remove(k);
        foreach (var kv in envBlock) psi.Environment[kv.Key] = kv.Value;
    }

    public static Process StartRuntime(
        string rootDir,
        string gameExe,
        Dictionary<string, string> envBlock,
        bool showConsole,
        string console = "series-s")
    {
        Directory.CreateDirectory(StoragePaths.CacheDir(rootDir));
        Directory.CreateDirectory(StoragePaths.DataDir(rootDir));
        Directory.CreateDirectory(Path.Combine(rootDir, "logs"));

        var psi = new ProcessStartInfo
        {
            FileName = RuntimeExePath(rootDir),
            WorkingDirectory = rootDir,
            UseShellExecute = false,
            CreateNoWindow = !showConsole
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--console");
        psi.ArgumentList.Add(string.IsNullOrWhiteSpace(console) ? "series-s" : console);
        psi.ArgumentList.Add(gameExe);
        psi.ArgumentList.Add("--execute");

        ApplyEnvironment(psi, envBlock);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Strings.Get("Runner_FailedStartRuntime", RuntimeExeName(rootDir)));
        return proc;
    }

    public static async Task<int> RunShaderTranslateAsync(
        string rootDir,
        string gameDir,
        string? gameExeName,
        IReadOnlyDictionary<string, string>? envBlock,
        Action<string> onLine,
        CancellationToken ct)
    {
        var inputs = new List<string>();
        var shadersRpf = Path.Combine(gameDir, "shaders.rpf");
        if (File.Exists(shadersRpf))
            inputs.Add(shadersRpf);
        if (!string.IsNullOrWhiteSpace(gameExeName))
        {
            var exePath = Path.Combine(gameDir, gameExeName);
            if (File.Exists(exePath))
                inputs.Add(exePath);
        }
        if (inputs.Count == 0)
            return 0;

        Directory.CreateDirectory(StoragePaths.CacheDir(rootDir));
        Directory.CreateDirectory(StoragePaths.DataDir(rootDir));

        var psi = new ProcessStartInfo
        {
            FileName = RuntimeExePath(rootDir),
            WorkingDirectory = rootDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("shaders");
        foreach (var input in inputs)
            psi.ArgumentList.Add(input);

        var effective = BuildWarmEnv(rootDir, gameDir, envBlock);
        ApplyEnvironment(psi, effective);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Strings.Get("Runner_FailedStartWarm"));
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        await proc.WaitForExitAsync(ct);
        return proc.ExitCode;
    }

    public static Dictionary<string, string> BuildWarmEnv(
        string rootDir,
        string gameDir,
        IReadOnlyDictionary<string, string>? envBlock)
    {
        var env = envBlock != null
            ? new Dictionary<string, string>(envBlock, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Warm spawns parallel worker processes; never inherit run log/csv paths that truncate on open.
        env.Remove("REDHEX_LOG_FILE");
        env.Remove("REDHEX_FRAME_TIMES_FILE");
        env["REDHEX_GAME_DIR"] = gameDir;
        env["REDHEX_CACHE_DIR"] = StoragePaths.CacheDir(rootDir);
        env["REDHEX_DATA_DIR"] = StoragePaths.DataDir(rootDir);
        env["REDHEX_SCALAR_SPLITS"] = "0";
        env["REDHEX_SKIP_PIPELINES"] = "240cb516c1af0bc3";
        env["REDHEX_LIBRARY"] = "1";
        return env;
    }

    public static async Task<int> RunWarmShadersAsync(
        string rootDir,
        string gameDir,
        Action<string> onLine,
        CancellationToken ct,
        bool all = false,
        int jobs = WarmJobs,
        IReadOnlyDictionary<string, string>? envBlock = null,
        string? gameExeName = null)
    {
        if (IsRuntimeRunning())
            throw new InvalidOperationException(Strings.Get("Runner_WarmWhileRunning"));

        Directory.CreateDirectory(StoragePaths.CacheDir(rootDir));
        Directory.CreateDirectory(StoragePaths.DataDir(rootDir));

        if (!string.IsNullOrWhiteSpace(gameExeName))
        {
            onLine(Strings.Get("Tools_WarmStepTranslate"));
            int translateCode = await RunShaderTranslateAsync(rootDir, gameDir, gameExeName, envBlock, onLine, ct);
            if (translateCode != 0)
                onLine(Strings.Get("Tools_WarmTranslateWarn", translateCode));
        }

        var psi = new ProcessStartInfo
        {
            FileName = RuntimeExePath(rootDir),
            Arguments = WarmArguments(all, jobs),
            WorkingDirectory = rootDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var effective = BuildWarmEnv(rootDir, gameDir, envBlock);
        ApplyEnvironment(psi, effective);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Strings.Get("Runner_FailedStartWarm"));
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        await proc.WaitForExitAsync(ct);
        return proc.ExitCode;
    }

    public static ShaderResetResult ResetShaders(string rootDir)
    {
        if (IsRuntimeRunning())
            return new ShaderResetResult(false, Strings.Get("Tools_ResetShadersRunning"));

        var cacheDir = StoragePaths.CacheDir(rootDir);
        if (!Directory.Exists(cacheDir))
            return new ShaderResetResult(false, Strings.Get("Tools_ResetShadersNoCache"));

        var trimmed = cacheDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(trimmed);
        var parent = Path.GetDirectoryName(trimmed) ?? rootDir;
        var oldPath = $"{trimmed}-old-{DateTime.Now:yyyyMMdd-HHmmss}";
        Directory.Move(trimmed, oldPath);

        try
        {
            foreach (var oldBackup in Directory.GetDirectories(parent, $"{leaf}-old-*")
                         .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                         .Skip(1))
            {
                try { Directory.Delete(oldBackup, recursive: true); } catch { }
            }
        }
        catch { }

        return new ShaderResetResult(true, Strings.Get("Tools_ResetShadersDone", Path.GetFileName(oldPath)));
    }

    public static string BackupSaves(string rootDir)
    {
        var src = StoragePaths.DataDir(rootDir);
        if (!Directory.Exists(src))
            throw new DirectoryNotFoundException(Strings.Get("Runner_BackupNoDataFolder"));

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var latest = Path.Combine(rootDir, "saves-backup", "latest");
        var snapshot = Path.Combine(rootDir, "saves-backup", $"snapshot-{stamp}");

        CopyDirectory(src, latest, overwriteMirror: true);
        CopyDirectory(src, snapshot, overwriteMirror: false);
        return snapshot;
    }

    public static void RestoreSaves(string rootDir)
    {
        var latest = Path.Combine(rootDir, "saves-backup", "latest");
        if (!Directory.Exists(latest))
            throw new DirectoryNotFoundException(Strings.Get("Runner_RestoreNoBackup"));
        CopyDirectory(latest, StoragePaths.DataDir(rootDir), overwriteMirror: true);
    }

    private static void CopyDirectory(string src, string dst, bool overwriteMirror)
    {
        if (overwriteMirror && Directory.Exists(dst))
            Directory.Delete(dst, recursive: true);
        Directory.CreateDirectory(dst);

        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    public static void RunPagefileHelperElevated(string rootDir)
    {
        var script = Path.Combine(rootDir, "pagefile_16gb_ram.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException(Strings.Get("Runner_PagefileMissing"));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"",
            WorkingDirectory = rootDir,
            UseShellExecute = true,
            Verb = "runas"
        };
        Process.Start(psi);
    }

    public static void OpenInExplorer(string path, bool selectFile = false)
    {
        if (selectFile)
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public static Version? TryParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var m = Regex.Match(tag.Trim(), @"^v?(\d+(?:\.\d+){1,3})");
        if (!m.Success) return null;
        return Version.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    public static string ReadLocalVersion(string rootDir)
    {
        var versionTxt = Path.Combine(rootDir, "version.txt");
        if (File.Exists(versionTxt))
        {
            try
            {
                var v = File.ReadAllText(versionTxt).Trim();
                if (!string.IsNullOrEmpty(v)) return v;
            }
            catch { }
        }
        var manifest = ReleaseManifest.Read();
        if (manifest.Present && !string.IsNullOrWhiteSpace(manifest.Version))
            return manifest.Version.Trim();
        return "";
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(string rootDir, WaveInfo localWave)
    {
        var localVersion = ReadLocalVersion(rootDir);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("redhex-launcher");
            using var resp = await http.GetAsync($"https://codeberg.org/api/v1/repos/{CodebergRepo}/releases/latest");
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                var fallback = await CheckForNewWaveAsync(localWave);
                return new UpdateCheckResult(false, false, fallback);
            }
            if (!resp.IsSuccessStatusCode)
            {
                var fallback = await CheckForNewWaveAsync(localWave);
                return new UpdateCheckResult(false, true, fallback);
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
            var htmlUrl = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag))
                return new UpdateCheckResult(false, false, Strings.Get("Tools_UpdateNone"));

            var latest = TryParseVersion(tag);
            var mine = TryParseVersion(localVersion);
            if (string.IsNullOrWhiteSpace(localVersion))
                return new UpdateCheckResult(true, false, Strings.Get("Tools_UpdateUnknownLocal", tag), htmlUrl);
            if (latest != null && mine != null)
            {
                if (latest > mine)
                    return new UpdateCheckResult(true, false, Strings.Get("Tools_UpdateNewer", tag, localVersion), htmlUrl);
                return new UpdateCheckResult(false, false, Strings.Get("Tools_UpdateLatest", localVersion), htmlUrl);
            }
            if (string.Equals(tag, localVersion, StringComparison.OrdinalIgnoreCase))
                return new UpdateCheckResult(false, false, Strings.Get("Tools_UpdateLatest", localVersion), htmlUrl);
            return new UpdateCheckResult(false, false, Strings.Get("Tools_UpdateDifferent", tag, localVersion), htmlUrl);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, true, Strings.Get("Tools_UpdateFailed", ex.Message));
        }
    }

    public static async Task<string> CheckForNewWaveAsync(WaveInfo localWave)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RedHex-Launcher/1.0");
            using var resp = await http.GetAsync("https://api.github.com/repos/gabrielcorreabsb/RedHex/commits/main");
            if (!resp.IsSuccessStatusCode)
                return Strings.Get("Runner_WaveCheckHttpError", (int)resp.StatusCode, RepoUrl);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var remoteSha = doc.RootElement.GetProperty("sha").GetString() ?? "";
            var shortRemote = remoteSha.Length >= 7 ? remoteSha[..7] : remoteSha;
            var msg = doc.RootElement.GetProperty("commit").GetProperty("message").GetString()?.Split('\n')[0] ?? "";
            var localLabel = localWave.WaveNumber.HasValue ? $"Wave {localWave.WaveNumber} ({localWave.Commit})" : localWave.Commit;
            return Strings.Get("Runner_WaveCheckResult", localLabel, shortRemote, msg);
        }
        catch
        {
            return Strings.Get("Runner_WaveCheckFailed", RepoUrl);
        }
    }

    public static string? LatestRunLogPath(string rootDir)
    {
        var candidates = new List<FileInfo>();
        var logsDir = Path.Combine(rootDir, "logs");
        if (Directory.Exists(logsDir))
        {
            try
            {
                foreach (var f in Directory.GetFiles(logsDir, "run-*.log"))
                    candidates.Add(new FileInfo(f));
                var lastRun = Path.Combine(logsDir, "last_run.log");
                if (File.Exists(lastRun))
                    candidates.Add(new FileInfo(lastRun));
            }
            catch { }
        }

        var runsDir = RunCardWriter.RunsDir(rootDir);
        if (Directory.Exists(runsDir))
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(runsDir))
                {
                    var runLog = Path.Combine(dir, "run.log");
                    if (File.Exists(runLog))
                        candidates.Add(new FileInfo(runLog));
                }
            }
            catch { }
        }

        return candidates
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }

    public static string TranslateExitError(int exitCode, string rootDir, string? logFilePath = null)
    {
        var logPath = (!string.IsNullOrWhiteSpace(logFilePath) && File.Exists(logFilePath))
            ? logFilePath
            : LatestRunLogPath(rootDir) ?? Path.Combine(rootDir, "logs", "last_run.log");
        string tail = "";
        if (File.Exists(logPath))
        {
            try
            {
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                tail = sr.ReadToEnd();
                if (tail.Length > 8000) tail = tail[^8000..];
            }
            catch { }
        }

        if (tail.Contains("xmem.dll", StringComparison.OrdinalIgnoreCase) ||
            tail.Contains("d3d12_xs.dll", StringComparison.OrdinalIgnoreCase))
            return Strings.Get("Runner_Exit_DirectExe");
        if (tail.Contains("amd_fidelityfx_upscaler_dx12.dll", StringComparison.OrdinalIgnoreCase))
            return Strings.Get("Runner_Exit_FidelityFx");
        if (tail.Contains("0x8007000E", StringComparison.OrdinalIgnoreCase) || tail.Contains("out of memory", StringComparison.OrdinalIgnoreCase))
            return Strings.Get("Runner_Exit_OutOfMemory");
        if (tail.Contains("AVX2", StringComparison.OrdinalIgnoreCase))
            return Strings.Get("Runner_Exit_NoAvx2");
        if (tail.Contains("D3D12Core", StringComparison.OrdinalIgnoreCase))
            return Strings.Get("Runner_Exit_AgilitySdk");
        if (string.IsNullOrWhiteSpace(tail))
            return Strings.Get("Runner_Exit_EmptyLog", exitCode);

        return Strings.Get("Runner_Exit_Generic", exitCode);
    }
}
