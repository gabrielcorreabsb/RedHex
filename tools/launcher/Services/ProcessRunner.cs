using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace RedHexLauncher.Services;

public static class ProcessRunner
{
    public const string RepoUrl = "https://github.com/gabrielcorreabsb/RedHex";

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

    /// <summary>Full path of <see cref="RuntimeExeName"/>.</summary>
    public static string RuntimeExePath(string rootDir) => Path.Combine(rootDir, RuntimeExeName(rootDir));

    public static bool IsRuntimeRunning() =>
        Process.GetProcessesByName("redhex").Length > 0;

    public static Process StartRuntime(
        string rootDir,
        string gameExe,
        Dictionary<string, string> envBlock,
        bool showConsole)
    {
        Directory.CreateDirectory(StoragePaths.CacheDir(rootDir));
        Directory.CreateDirectory(StoragePaths.DataDir(rootDir));
        Directory.CreateDirectory(Path.Combine(rootDir, "logs"));

        var psi = new ProcessStartInfo
        {
            FileName = RuntimeExePath(rootDir),
            Arguments = $"run --console series-s \"{gameExe}\" --execute",
            WorkingDirectory = rootDir,
            UseShellExecute = false,
            CreateNoWindow = !showConsole
        };

        // Clear any inherited REDHEX_* environment variables before applying catalog.
        var toRemove = psi.Environment.Keys
            .Where(k => k.StartsWith("REDHEX_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in toRemove) psi.Environment.Remove(k);
        foreach (var kv in envBlock) psi.Environment[kv.Key] = kv.Value;

        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Strings.Get("Runner_FailedStartRuntime", RuntimeExeName(rootDir)));
        return proc;
    }

    public static async Task<int> RunWarmShadersAsync(
        string rootDir,
        string gameDir,
        Action<string> onLine,
        CancellationToken ct,
        bool all = false,
        int jobs = WarmJobs)
    {
        if (IsRuntimeRunning())
            throw new InvalidOperationException(Strings.Get("Runner_WarmWhileRunning"));

        Directory.CreateDirectory(StoragePaths.CacheDir(rootDir));
        Directory.CreateDirectory(StoragePaths.DataDir(rootDir));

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
        var toRemove = psi.Environment.Keys
            .Where(k => k.StartsWith("REDHEX_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in toRemove) psi.Environment.Remove(k);

        psi.Environment["REDHEX_GAME_DIR"] = gameDir;
        psi.Environment["REDHEX_CACHE_DIR"] = StoragePaths.CacheDir(rootDir);
        psi.Environment["REDHEX_DATA_DIR"] = StoragePaths.DataDir(rootDir);
        psi.Environment["REDHEX_SCALAR_SPLITS"] = "0";
        psi.Environment["REDHEX_SKIP_PIPELINES"] = "240cb516c1af0bc3";
        psi.Environment["REDHEX_LIBRARY"] = "1";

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

    public static string TranslateExitError(int exitCode, string rootDir)
    {
        var logPath = Path.Combine(rootDir, "logs", "last_run.log");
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
