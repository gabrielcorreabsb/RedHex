using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RedHexLauncher.Services;

public sealed record HardwareReport(
    string OsCaption,
    string CpuName,
    int LogicalCores,
    bool HasAvx2,
    string PrimaryGpu,
    double VramGb,
    string GpuDriver,
    bool HasAmd,
    bool HasNvidiaOnly,
    bool HasRdna1OrOlder,
    double RamGb,
    double FreeVirtualGb,
    int PagefileAllocatedMb,
    int PagefilePeakMb,
    string SmartAppControlState,
    string SuggestedProfile,
    bool SuggestedFrameGen,
    bool LaunchBlocked,
    string BannerSeverity,
    string BannerHeadline,
    string BannerDetail,
    string? ExternalLinkUrl,
    string? ExternalLinkLabel,
    double? DxgiBudgetGb = null,
    double? DxgiCurrentUsageGb = null
)
{
    /// <summary>AMD GPU architecture generation (RDNA4, RDNA3, RDNA2, or Unknown).</summary>
    public string GpuGen => HardwareDetector.DetectGpuGen(PrimaryGpu);
}

public static class HardwareDetector
{
    public const string NvidiaForkUrl = "https://github.com/tyr0nsur/Darner";

    public static string DetectGpuGen(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return "Unknown";
        if (Regex.IsMatch(gpuName, @"RX\s*9\d{3}", RegexOptions.IgnoreCase)) return "RDNA4";
        if (Regex.IsMatch(gpuName, @"RX\s*7\d{3}", RegexOptions.IgnoreCase)) return "RDNA3";
        if (Regex.IsMatch(gpuName, @"RX\s*6\d{3}", RegexOptions.IgnoreCase)) return "RDNA2";
        return "Unknown";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiQueryVideoMemoryInfo
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr self, uint adapter, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr self, out DxgiAdapterDesc1 pDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryVideoMemoryInfoDelegate(
        IntPtr self, uint nodeIndex, uint memorySegmentGroup, out DxgiQueryVideoMemoryInfo pVideoMemoryInfo);

    /// <summary>
    /// The VRAM tier the launch lands in, in the same bands the preset choice
    /// uses. A card below 5.5 GB is blocked before a launch, so it reads as
    /// "unsupported" rather than being silently called 8 GB.
    /// </summary>
    public static string VramTier(double vramGb) => vramGb switch
    {
        <= 0 => "vram unknown",
        < 5.5 => "unsupported VRAM",
        <= 6.5 => "6 GB VRAM (experimental)",
        <= 8.5 => "8-12 GB VRAM",
        _ => "12-16+ GB VRAM"
    };

    public static HardwareReport Detect()
    {
        var osCaption = ReadOsCaption();
        var cpuName = ReadCpuName();
        var logicalCores = Environment.ProcessorCount;
        var hasAvx2 = Avx2.IsSupported;

        var (primaryGpu, vramGb, driver, hasAmd, hasNvidia, hasRdna1OrOlder) = ReadGpus();
        var (dxgiBudgetGb, dxgiUsageGb) = ReadDxgiVramBudget();
        var (ramGb, freeVirtualGb, pagefileAllocMb, pagefilePeakMb) = ReadMemory();
        var sacState = ReadSmartAppControl();

        bool hasNvidiaOnly = !hasAmd && hasNvidia;
        bool isVeryLowVram = vramGb > 0 && vramGb < 5.5;
        bool is6GbVram = vramGb >= 5.5 && vramGb <= 6.5;
        bool is8GbVram = vramGb > 6.5 && vramGb <= 8.5;

        string suggestedProfile = (is8GbVram || is6GbVram || isVeryLowVram)
            ? "safe"
            : (ramGb > 0 && ramGb <= 16.5 && freeVirtualGb < 14.0 ? "low_commit" : "balanced");
        bool suggestedFg = !(is8GbVram || is6GbVram || isVeryLowVram);

        bool blocked = false;
        string severity = "ok";
        var profileLabel = Strings.GetOrFallback($"Profile_{suggestedProfile}_Title", suggestedProfile);
        string headline = Strings.Get("Hw_ReadyHeadline", primaryGpu, vramGb, ramGb);
        string detail = Strings.Get("Hw_ReadyDetail", freeVirtualGb, profileLabel);
        string? extUrl = null;
        string? extLabel = null;

        if (!hasAvx2)
        {
            blocked = true;
            severity = "error";
            headline = Strings.Get("Hw_NoAvx2Headline");
            detail = Strings.Get("Hw_NoAvx2Detail");
        }
        else if (hasNvidiaOnly)
        {
            blocked = true;
            severity = "error";
            headline = Strings.Get("Hw_NvidiaHeadline", primaryGpu);
            detail = Strings.Get("Hw_NvidiaDetail");
            extUrl = NvidiaForkUrl;
            extLabel = Strings.Get("Hw_OpenNvidiaFork");
        }
        else if (!hasAmd && !string.IsNullOrWhiteSpace(primaryGpu))
        {
            blocked = true;
            severity = "error";
            headline = Strings.Get("Hw_UnsupportedGpuHeadline", primaryGpu);
            detail = Strings.Get("Hw_UnsupportedGpuDetail");
        }
        else if (hasRdna1OrOlder)
        {
            blocked = true;
            severity = "error";
            headline = Strings.Get("Hw_Rdna1Headline", primaryGpu);
            detail = Strings.Get("Hw_Rdna1Detail");
        }
        else if (isVeryLowVram)
        {
            blocked = true;
            severity = "error";
            headline = Strings.Get("Hw_LowVramHeadline", vramGb);
            detail = Strings.Get("Hw_LowVramDetail");
        }
        else if (is6GbVram)
        {
            severity = "warn";
            headline = Strings.Get("Hw_6GbVramHeadline", primaryGpu);
            detail = Strings.Get("Hw_6GbVramDetail");
        }
        else if (is8GbVram)
        {
            severity = "info";
            headline = Strings.Get("Hw_8GbVramHeadline", primaryGpu);
            detail = Strings.Get("Hw_8GbVramDetail");
        }
        else if (sacState == "enforced")
        {
            severity = "warn";
            headline = Strings.Get("Hw_SacEnforcedHeadline");
            detail = Strings.Get("Hw_SacEnforcedDetail");
        }
        else if (ramGb > 0 && ramGb <= 16.5 && freeVirtualGb < 14.0)
        {
            severity = "warn";
            headline = Strings.Get("Hw_LowCommitHeadline", freeVirtualGb);
            detail = Strings.Get("Hw_LowCommitDetail");
        }

        return new HardwareReport(
            OsCaption: osCaption,
            CpuName: cpuName,
            LogicalCores: logicalCores,
            HasAvx2: hasAvx2,
            PrimaryGpu: primaryGpu,
            VramGb: vramGb,
            GpuDriver: driver,
            HasAmd: hasAmd,
            HasNvidiaOnly: hasNvidiaOnly,
            HasRdna1OrOlder: hasRdna1OrOlder,
            RamGb: ramGb,
            FreeVirtualGb: freeVirtualGb,
            PagefileAllocatedMb: pagefileAllocMb,
            PagefilePeakMb: pagefilePeakMb,
            SmartAppControlState: sacState,
            SuggestedProfile: suggestedProfile,
            SuggestedFrameGen: suggestedFg,
            LaunchBlocked: blocked,
            BannerSeverity: severity,
            BannerHeadline: headline,
            BannerDetail: detail,
            ExternalLinkUrl: extUrl,
            ExternalLinkLabel: extLabel,
            DxgiBudgetGb: dxgiBudgetGb,
            DxgiCurrentUsageGb: dxgiUsageGb
        );
    }

    /// <summary>
    /// Queries <c>IDXGIAdapter3::QueryVideoMemoryInfo</c> for local VRAM budget on the
    /// primary AMD (or largest hardware) adapter. Returns nulls cleanly on failure.
    /// </summary>
    private static (double? BudgetGb, double? CurrentUsageGb) ReadDxgiVramBudget()
    {
        try
        {
            var iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            var iidAdapter3 = new Guid("645967a4-1392-4310-a798-8053ce3e93fd");
            if (CreateDXGIFactory1(ref iidFactory1, out var factoryPtr) < 0 || factoryPtr == IntPtr.Zero)
                return (null, null);

            try
            {
                var factoryVtbl = Marshal.ReadIntPtr(factoryPtr);
                var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                    Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size));

                bool pickedAmd = false;
                ulong pickedDedicated = 0;
                double? bestBudgetGb = null;
                double? bestUsageGb = null;

                for (uint i = 0; i < 16; i++)
                {
                    if (enumAdapters1(factoryPtr, i, out var adapter1Ptr) < 0 || adapter1Ptr == IntPtr.Zero)
                        break;

                    try
                    {
                        var adapter1Vtbl = Marshal.ReadIntPtr(adapter1Ptr);
                        var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                            Marshal.ReadIntPtr(adapter1Vtbl, 10 * IntPtr.Size));
                        if (getDesc1(adapter1Ptr, out var desc) < 0)
                            continue;
                        if ((desc.Flags & 2u) != 0) // DXGI_ADAPTER_FLAG_SOFTWARE
                            continue;

                        ulong dedicated = desc.DedicatedVideoMemory.ToUInt64();
                        if (dedicated == 0)
                            continue;

                        bool isAmd = desc.VendorId == 0x1002u;
                        if (Marshal.QueryInterface(adapter1Ptr, in iidAdapter3, out var adapter3Ptr) < 0 ||
                            adapter3Ptr == IntPtr.Zero)
                            continue;

                        try
                        {
                            var adapter3Vtbl = Marshal.ReadIntPtr(adapter3Ptr);
                            var queryMem = Marshal.GetDelegateForFunctionPointer<QueryVideoMemoryInfoDelegate>(
                                Marshal.ReadIntPtr(adapter3Vtbl, 14 * IntPtr.Size));
                            if (queryMem(adapter3Ptr, 0, 0, out var info) < 0 || info.Budget == 0)
                                continue;

                            bool better = (!pickedAmd && isAmd) ||
                                          (pickedAmd == isAmd && dedicated > pickedDedicated);
                            if (better)
                            {
                                pickedAmd = isAmd;
                                pickedDedicated = dedicated;
                                bestBudgetGb = info.Budget / (1024.0 * 1024.0 * 1024.0);
                                bestUsageGb = info.CurrentUsage / (1024.0 * 1024.0 * 1024.0);
                            }
                        }
                        finally
                        {
                            Marshal.Release(adapter3Ptr);
                        }
                    }
                    finally
                    {
                        Marshal.Release(adapter1Ptr);
                    }
                }

                return (bestBudgetGb, bestUsageGb);
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }
        catch
        {
            return (null, null);
        }
    }

    private static string ReadOsCaption()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = key?.GetValue("ProductName")?.ToString() ?? "Windows";
            var build = key?.GetValue("CurrentBuildNumber")?.ToString() ?? "";
            var ubr = key?.GetValue("UBR")?.ToString() ?? "";
            if (int.TryParse(build, out int b) && b >= 22000 && product.Contains("Windows 10"))
                product = product.Replace("Windows 10", "Windows 11");
            return string.IsNullOrEmpty(build) ? product : $"{product} (Build {build}{(string.IsNullOrEmpty(ubr) ? "" : "." + ubr)})";
        }
        catch
        {
            return RuntimeInformation.OSDescription;
        }
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = key?.GetValue("ProcessorNameString")?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
                return Regex.Replace(name, @"\s+", " ");
        }
        catch { }
        return "Unknown CPU";
    }

    private static (string Name, double VramGb, string Driver, bool HasAmd, bool HasNvidia, bool HasRdna1OrOlder) ReadGpus()
    {
        string bestName = "Unknown GPU";
        string bestDriver = "Unknown";
        ulong bestVram = 0;
        bool hasAmd = false;
        bool hasNvidia = false;
        bool hasRdna1OrOlder = false;
        bool hasRdna2OrNewer = false;

        try
        {
            const string currentClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            const string fallbackClassPath = @"SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var root = Registry.LocalMachine.OpenSubKey(currentClassPath)
                             ?? Registry.LocalMachine.OpenSubKey(fallbackClassPath);
            if (root != null)
            {
                bool bestIsDiscreteAmd = false;
                foreach (var sub in root.GetSubKeyNames())
                {
                    if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
                    using var adapter = root.OpenSubKey(sub);
                    if (adapter == null) continue;
                    var desc = adapter.GetValue("DriverDesc")?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(desc)) continue;
                    if (desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)) continue;

                    ulong vram = ReadVramBytes(adapter);
                    var driver = adapter.GetValue("DriverVersion")?.ToString()?.Trim() ?? "Unknown";

                    bool isAmd = desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                                 desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
                    bool isIntegratedGraphics = desc.EndsWith("Graphics", StringComparison.OrdinalIgnoreCase);
                    bool isDiscreteAmd = isAmd && !isIntegratedGraphics;
                    bool isNvidia = desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                                    desc.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                                    desc.Contains("RTX ", StringComparison.OrdinalIgnoreCase) ||
                                    desc.Contains("GTX ", StringComparison.OrdinalIgnoreCase);

                    if (isAmd)
                    {
                        hasAmd = true;
                        bool old = Regex.IsMatch(desc, @"RX\s*5[0-9]{3}|RX\s*[45][0-9]{2}|Vega|R9\s|R7\s", RegexOptions.IgnoreCase);
                        if (old) hasRdna1OrOlder = true;
                        else hasRdna2OrNewer = true;
                    }
                    if (isNvidia) hasNvidia = true;

                    // Prefer discrete AMD adapter over integrated "AMD Radeon(TM) Graphics", then largest VRAM.
                    bool prefer = bestName == "Unknown GPU"
                        || (isDiscreteAmd && !bestIsDiscreteAmd)
                        || (isDiscreteAmd == bestIsDiscreteAmd && vram > bestVram)
                        || (isAmd && !bestIsDiscreteAmd && vram == bestVram && !bestName.Contains("Radeon", StringComparison.OrdinalIgnoreCase));
                    if (prefer)
                    {
                        bestName = desc;
                        bestVram = vram;
                        bestDriver = driver;
                        bestIsDiscreteAmd = isDiscreteAmd;
                    }
                }
            }
        }
        catch { }

        if (hasRdna2OrNewer) hasRdna1OrOlder = false;
        double vramGb = bestVram > 0 ? Math.Round(bestVram / (1024.0 * 1024.0 * 1024.0), 1) : 0.0;
        return (bestName, vramGb, bestDriver, hasAmd, hasNvidia, hasRdna1OrOlder);
    }

    private static ulong ReadVramBytes(RegistryKey adapter)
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

    private static (double RamGb, double FreeVirtualGb, int PagefileAllocMb, int PagefilePeakMb) ReadMemory()
    {
        var st = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref st))
            return (0, 0, 0, 0);

        double ramGb = Math.Round(st.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
        double freeVirtGb = Math.Round(st.ullAvailPageFile / (1024.0 * 1024.0 * 1024.0), 1);
        int pfAllocMb = (int)Math.Max(0, (st.ullTotalPageFile - st.ullTotalPhys) / (1024 * 1024));
        int pfUsedMb = (int)Math.Max(0, (st.ullTotalPageFile - st.ullAvailPageFile) / (1024 * 1024));
        return (ramGb, freeVirtGb, pfAllocMb, pfUsedMb);
    }

    private static string ReadSmartAppControl()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CI\Policy");
            var val = key?.GetValue("VerifiedAndReputablePolicyState");
            if (val is int i)
            {
                return i switch
                {
                    0 => "off",
                    1 => "enforced",
                    2 => "evaluation",
                    _ => $"unknown({i})"
                };
            }
        }
        catch { }
        return "not-present";
    }
}
