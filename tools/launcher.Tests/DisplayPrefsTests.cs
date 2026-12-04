using System;
using System.Collections.Generic;
using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

public class DisplayPrefsTests
{
    private static Dictionary<string, string> Env(LauncherPrefs prefs)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["REDHEX_FSR_PC"] = "1",
            ["REDHEX_FIDELITYFX_FRAMEGEN"] = "1",
        };
        EnvCatalog.ApplyDisplay(env, prefs);
        return env;
    }

    [Fact]
    public void AutoLeavesRuntimeDefaults()
    {
        var env = Env(new LauncherPrefs("balanced", FrameGen: true, SkipIntro: false));
        Assert.False(env.ContainsKey("REDHEX_DISPLAY_MODE"));
        Assert.False(env.ContainsKey("REDHEX_FSR_VERSION"));
        Assert.Equal("1", env["REDHEX_FSR_PC"]);
        Assert.Equal("1", env["REDHEX_FIDELITYFX_FRAMEGEN"]);
    }

    [Theory]
    [InlineData("1080p", "1920x1080")]
    [InlineData("1440p", "2560x1440")]
    [InlineData("4k", "3840x2160")]
    public void ResolutionSetsDisplayMode(string pick, string mode)
    {
        var env = Env(new LauncherPrefs("balanced", true, false, Resolution: pick));
        Assert.Equal(mode, env["REDHEX_DISPLAY_MODE"]);
    }

    [Fact]
    public void Native1440pSetsNativeFlagAndStockSdrDisplayMode()
    {
        var env = Env(new LauncherPrefs("balanced", true, false, Resolution: "1440p_native"));
        Assert.Equal("1", env["REDHEX_NATIVE_1440P"]);
        Assert.Equal("3840x2160", env["REDHEX_DISPLAY_MODE"]);
    }

    [Fact]
    public void Fsr3PinsVersionAndFsr4FgSelectsMl()
    {
        var env = Env(new LauncherPrefs("balanced", true, false, Upscaler: "fsr3", FgMode: "fsr4"));
        Assert.Equal("3", env["REDHEX_FSR_VERSION"]);
        Assert.Equal("4", env["REDHEX_FIDELITYFX_FRAMEGEN"]);
    }

    [Fact]
    public void UpscalerOffDropsFsrPcAndFrameGen()
    {
        var env = Env(new LauncherPrefs("balanced", true, false, Upscaler: "off", FgMode: "fsr4"));
        Assert.Equal("0", env["REDHEX_FSR_PC"]);
        Assert.Equal("0", env["REDHEX_FIDELITYFX_FRAMEGEN"]);
    }

    [Fact]
    public void FrameGenUncheckedStaysOff()
    {
        var env = Env(new LauncherPrefs("balanced", false, false, FgMode: "fsr4"));
        Assert.Equal("0", env["REDHEX_FIDELITYFX_FRAMEGEN"]);
    }

    [Theory]
    [InlineData(false, 4, "warm --used --jobs 4")]
    [InlineData(true, 12, "warm --jobs 12")]
    [InlineData(true, 0, "warm --jobs 1")]
    [InlineData(false, 99, "warm --used --jobs 32")]
    public void WarmArgumentsCarryTheChosenJobs(bool all, int jobs, string expected) =>
        Assert.Equal(expected, ProcessRunner.WarmArguments(all, jobs));

    [Fact]
    public void PrefsRoundTripAndRejectUnknownValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "vl-disp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            ConfigStore.WritePrefs(root, new LauncherPrefs("balanced", true, false, "en", "1440p", "fsr3", "fsr4"));
            var hw = new HardwareReport(
                "Windows 11", "CPU", 16, true, "Radeon RX 9070 XT", 16.0, "25.3.1",
                true, false, false, 32.0, 24.0, 4096, 4096, "off",
                "balanced", true, false, "ok", "OK", "", null, null);
            var back = ConfigStore.ReadPrefs(root, hw);
            Assert.Equal(("1440p", "fsr3", "fsr4"), (back.Resolution, back.Upscaler, back.FgMode));
            Assert.Equal(ProcessRunner.WarmJobs, back.WarmJobs);

            ConfigStore.WritePrefs(root, back with { WarmJobs = 10 });
            Assert.Equal(10, ConfigStore.ReadPrefs(root, hw).WarmJobs);

            File.WriteAllText(Path.Combine(root, "launcher_prefs.bat"),
                "set \"XEN_RESOLUTION=8k\"\r\nset \"XEN_UPSCALER=dlss\"\r\n");
            back = ConfigStore.ReadPrefs(root, hw);
            Assert.Equal(("auto", "auto"), (back.Resolution, back.Upscaler));
        }
        finally { Directory.Delete(root, true); }
    }
}
