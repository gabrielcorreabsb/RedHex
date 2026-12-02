using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using RedHexLauncher;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// Loads the real windows and panels on an STA thread and lays them out. This
/// is what catches a XAML typo, a missing resource key or a renamed handler
/// that compiles but throws the moment the user opens the tab.
///
/// It never shows a window and never starts the runtime.
/// </summary>
public class WindowLoadTests
{
    public WindowLoadTests()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        CultureInfo.CurrentCulture = new CultureInfo("en");
    }

    /// <summary>Runs the action on an STA thread with WPF's application resources loaded.</summary>
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // The window's styles live in Themes/DarkGraphite.xaml, merged by
                // App.xaml. Loading that dictionary into the application's own
                // resources is what a real run does, and what every
                // StaticResource in the windows resolves against.
                if (Application.Current == null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri(
                            "pack://application:,,,/RedHex Launcher;component/Themes/DarkGraphite.xaml",
                            UriKind.Absolute)
                    });
                    action();
                    app.Shutdown();
                    return;
                }

                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri(
                        "pack://application:,,,/RedHex Launcher;component/Themes/DarkGraphite.xaml",
                        UriKind.Absolute)
                });
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the STA thread did not finish");
        if (failure != null) throw new XamlLoadException(failure);
    }

    private sealed class XamlLoadException(Exception inner) : Exception(inner.Message, inner);

    [Fact]
    public void The_main_window_loads_with_every_tab()
    {
        OnSta(() =>
        {
            var window = new MainWindow();
            try
            {
                // Forces the templates and handlers to bind.
                window.Measure(new Size(1200, 900));
                window.Arrange(new Rect(0, 0, 1200, 900));

                var names = new[] { "ViewHome", "ViewSettings", "ViewTools", "ViewSmoke", "ViewAbout", "PanelPreflight" };
                foreach (var name in names)
                    Assert.NotNull(window.FindName(name));
                Assert.NotNull(window.Icon);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Brand_svg_mark_and_window_icons_are_present()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, ".redhex-root")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var svgPath = Path.Combine(dir!.FullName, "docs", "brand", "mark.svg");
        Assert.True(File.Exists(svgPath), "docs/brand/mark.svg must exist");
        var svg = File.ReadAllText(svgPath);
        Assert.Contains("viewBox=\"0 0 320 320\"", svg);

        OnSta(() =>
        {
            Assert.NotNull(Application.Current?.TryFindResource("RedHexMarkImage"));
        });
    }

    [Fact]
    public void The_smoke_tab_has_every_control_the_runner_reads()
    {
        OnSta(() =>
        {
            var window = new MainWindow();
            try
            {
                window.Measure(new Size(1200, 900));
                window.Arrange(new Rect(0, 0, 1200, 900));

                foreach (var name in new[]
                         {
                             "NavSmoke", "CmbSmokeProfileA", "CmbSmokeProfileB",
                             "ChkSmokeFrameGenA", "ChkSmokeFrameGenB", "TxtSmokeFgNotice",
                             "TxtSmokeRuns", "TxtSmokeSkip", "TxtSmokeRunLength", "ChkSmokePresentMon",
                             "TxtSmokePhaseIdle", "TxtSmokePhaseFoot", "TxtSmokePhaseDrive",
                             "TxtSmokeStatus", "TxtSmokePhase", "TxtSmokeCountdown",
                             "BtnSmokeStart", "BtnSmokeStop", "BtnSmokeExport",
                             "TxtSmokeVerdict", "TxtSmokeSummary", "TxtSmokeLog"
                         })
                    Assert.NotNull(window.FindName(name));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void The_preflight_panel_loads_and_paints_a_report()
    {
        OnSta(() =>
        {
            var window = new MainWindow();
            try
            {
                window.Measure(new Size(1200, 900));
                window.Arrange(new Rect(0, 0, 1200, 900));

                var panel = (PreflightPanel)window.FindName("PanelPreflight");
                var facts = new Services.PreflightFacts(
                    HasAvx2: true, CpuName: "Sample CPU", HasAmd: false, HasRdna1OrOlder: false,
                    GpuName: "Sample GPU", DriverVersion: "", DriverDate: "",
                    CommitLimitBytes: 0, CommitAvailableBytes: 0, PagefileAllocatedMb: 0,
                    ShaderCache: Services.ShaderCacheState.Cold, RuntimeSha256: "",
                    RunningHeavyProcesses: Array.Empty<string>(),
                    GameModeEnabled: null, HagsEnabled: null,
                    RuntimeFiles: Services.RuntimeFilesState.Unverified, RuntimeFilesDetail: "fixture",
                    RootDir: AppContext.BaseDirectory);

                panel.Show(Services.Preflight.Evaluate(facts));

                // A red row must stop Launch and offer the override; the override
                // then unblocks it.
                Assert.True(panel.BlocksLaunch);
                Assert.True(panel.OverrideTicked == false);
                Assert.NotNull(panel.Report);
                Assert.Equal(8, panel.Report!.Rows.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void The_bug_report_window_still_loads()
    {
        OnSta(() =>
        {
            var hw = Services.HardwareDetector.Detect();
            var wave = new Services.WaveInfo(null, "unknown", "unknown", "", "", null, false);
            var prefs = new Services.LauncherPrefs("balanced", false, false);
            var env = Services.EnvCatalog.BuildLaunchEnv(AppContext.BaseDirectory, AppContext.BaseDirectory, prefs, null);

            var window = new BugReportWindow(AppContext.BaseDirectory, hw, wave, prefs, env);
            try
            {
                window.Measure(new Size(1000, 800));
                window.Arrange(new Rect(0, 0, 1000, 800));
            }
            finally
            {
                window.Close();
            }
        });
    }
}
