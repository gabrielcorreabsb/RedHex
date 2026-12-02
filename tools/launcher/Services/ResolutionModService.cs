using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

/// <summary>
/// Manages the optional community VI-Ultrawide resolution mod (pinned and SHA-256 verified),
/// matching <c>release/RedHex.ps1</c>'s <c>Test-WideScreen</c> and <c>Get-ResolutionMod</c>.
/// </summary>
public static class ResolutionModService
{
    public const string UwUrl = "https://github.com/outcome/VI-Ultrawide/releases/download/v0.1.5/dxgi.dll";
    public const string UwSha256 = "A2FAC3F1BA58221868A5B5AAF85B8A532046F12987FD6A045A8B79D28103D2DC";

    public static string UwDir(string rootDir) => Path.Combine(rootDir, "ultrawide");

    public static string UwDllPath(string rootDir) => Path.Combine(UwDir(rootDir), "vi-ultrawide.dll");

    public static bool IsWideScreen(double width, double height) =>
        height > 0 && (width / height) > 1.85;

    public static bool IsPrimaryScreenWide()
    {
        var (w, h) = GetPrimaryScreenSize();
        return IsWideScreen(w, h);
    }

    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    /// <summary>Reads the primary display's current physical pixel resolution.</summary>
    public static (int Width, int Height) GetPrimaryScreenSize()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) &&
                dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
            {
                return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
            }
        }
        catch { }

        try
        {
            int w = GetSystemMetrics(SM_CXSCREEN);
            int h = GetSystemMetrics(SM_CYSCREEN);
            if (w > 0 && h > 0)
                return (w, h);
        }
        catch { }

        return (1920, 1080);
    }

    public static void UpdateUwOptionsIni(string uwDir, string size)
    {
        var parts = size.Split('x', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            throw new ArgumentException($"Invalid resolution size '{size}'", nameof(size));

        Directory.CreateDirectory(uwDir);
        var iniPath = Path.Combine(uwDir, "uw-options.ini");
        var text = File.Exists(iniPath) ? File.ReadAllText(iniPath, Encoding.UTF8) : "";

        foreach (var (key, val) in new[] { ("auto_res", "false"), ("res_x", parts[0]), ("res_y", parts[1]) })
        {
            var pattern = $@"(?m)^[ \t]*{Regex.Escape(key)}[ \t]*=.*$";
            if (Regex.IsMatch(text, pattern))
                text = Regex.Replace(text, pattern, $"{key} = {val}");
            else
                text += $"\r\n{key} = {val}\r\n";
        }

        File.WriteAllText(iniPath, text, new UTF8Encoding(false));
    }

    private static void AppendLauncherLog(string rootDir, string message)
    {
        try
        {
            var logsDir = Path.Combine(rootDir, "logs");
            Directory.CreateDirectory(logsDir);
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n";
            File.AppendAllText(Path.Combine(logsDir, "launcher.log"), line, new UTF8Encoding(false));
        }
        catch { }
    }

    public static async Task<bool> EnsureResolutionModAsync(string rootDir, string size, CancellationToken ct = default)
    {
        var uwDir = UwDir(rootDir);
        var uwDll = UwDllPath(rootDir);

        // Move aside or adopt a legacy dxgi.dll placed directly beside redhex.exe.
        var oldDxgi = Path.Combine(rootDir, "dxgi.dll");
        if (File.Exists(oldDxgi))
        {
            var hash = ConfigStore.ComputeSha256(oldDxgi);
            if (string.Equals(hash, UwSha256, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(uwDir);
                File.Move(oldDxgi, uwDll, overwrite: true);
            }
            else
            {
                var aside = $"{oldDxgi}.unpinned-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Move(oldDxgi, aside, overwrite: true);
                AppendLauncherLog(rootDir, $"dxgi.dll beside redhex.exe is not the pinned VI-Ultrawide build; moved aside to {Path.GetFileName(aside)}.");
            }
        }

        if (!File.Exists(uwDll))
        {
            Directory.CreateDirectory(uwDir);
            var tmp = uwDll + ".download";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("redhex-launcher");
                using var resp = await http.GetAsync(UwUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await resp.Content.CopyToAsync(fs, ct);
                }

                var downloadedSha = ConfigStore.ComputeSha256(tmp);
                if (!string.Equals(downloadedSha, UwSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("VI-Ultrawide hash mismatch");

                File.Move(tmp, uwDll, overwrite: true);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                AppendLauncherLog(rootDir, $"Resolution mod not set up ({ex.Message}); the game runs at its own size.");
                return false;
            }
        }

        UpdateUwOptionsIni(uwDir, size);
        return true;
    }
}
