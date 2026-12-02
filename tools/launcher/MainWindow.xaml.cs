using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using RedHexLauncher.Services;

namespace RedHexLauncher;

public partial class MainWindow : Window
{
    private readonly string _rootDir;
    private readonly HardwareReport _hw;
    private readonly WaveInfo _wave;
    private readonly ReleaseManifestInfo _manifest;
    private CustomOverrides _custom = new();
    private readonly ObservableCollection<TestVariable> _testVars = new();
    private CancellationTokenSource? _warmCts;
    private CancellationTokenSource? _launchPrepCts;
    private string _initialLanguage = "auto";
    private string? _hoveredSettingKey;
    private bool _loadingUi = true;

    public MainWindow()
    {
        InitializeComponent();
        _rootDir = ConfigStore.FindRootDir();
        // profiles.json / switches.json beside the release, else the built-in catalog.
        EnvCatalog.LoadReleaseData(_rootDir);
        _hw = HardwareDetector.Detect();
        _wave = ConfigStore.ReadWaveInfo(_rootDir);
        _manifest = ReleaseManifest.Read();

        PopulateStaticUi();
        LoadSavedState();
        _loadingUi = false;

        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Release information is read at startup; the hash check stays on demand.
        if (_manifest.Present)
        {
            TxtVerifyStatus.Text = Strings.Get("Tools_VerifyManifestReady",
                _manifest.Version, _manifest.FileCount, _manifest.BuildUtc);
            TxtVerifyStatus.Foreground = (Brush)FindResource("TextMuted");
        }
        else
        {
            TxtVerifyStatus.Text = Strings.Get("Tools_VerifyNoManifest");
            TxtVerifyStatus.Foreground = (Brush)FindResource("TextMuted");
        }

        PanelPreflight.Changed += (_, _) => ValidateHomeState();
        PanelPreflight.ActionRequested += (_, rowId) => HandlePreflightAction(rowId);

        // Trigger First-Run Wizard automatically if config.bat is missing or invalid.
        var exeCheck = ConfigStore.ValidateGameExe(TxtHomeGameExe.Text, _rootDir);
        if (!exeCheck.Ok)
            OpenWizard();
    }

    private async void BtnVerifyRelease_Click(object sender, RoutedEventArgs e)
    {
        BtnVerifyRelease.IsEnabled = false;
        TxtVerifyStatus.Text = Strings.Get("Tools_VerifyHashing");
        TxtVerifyStatus.Foreground = (Brush)FindResource("TextMuted");
        TxtVerifyReport.Visibility = Visibility.Collapsed;

        // Hashing the runtime and a self-contained launcher takes seconds; keep the window responsive.
        var manifest = _manifest;
        var result = await Task.Run(() => ReleaseManifest.Verify(manifest));

        TxtVerifyStatus.Text = result.Summary;
        TxtVerifyStatus.Foreground = (Brush)FindResource(result.Ok ? "StatusOk" : "StatusError");
        TxtVerifyReport.Text = result.Detail;
        TxtVerifyReport.Visibility = Visibility.Visible;
        BtnVerifyRelease.IsEnabled = true;
    }

    private void PopulateStaticUi()
    {
        // Wave badge
        TxtWaveBadge.Text = _wave.WaveNumber.HasValue
            ? Strings.Get("Wave_Title", _wave.WaveNumber.Value)
            : Strings.Get("Wave_Unknown");
        string shaShort = _wave.RuntimeSha256.Length >= 8 ? _wave.RuntimeSha256[..8] : Strings.Get("Wave_Missing");
        string matchTxt = _wave.ShaMatchesSums switch
        {
            true => Strings.Get("Wave_ShaVerified"),
            false => Strings.Get("Wave_ShaMismatch"),
            null => Strings.Get("Wave_ShaShort", shaShort)
        };
        TxtWaveSub.Text = $"{_wave.Channel} | {matchTxt}";

        // Hardware banner
        TxtHwBannerHead.Text = _hw.BannerHeadline;
        TxtHwBannerDetail.Text = _hw.BannerDetail;
        TxtHwBannerHead.Foreground = (Brush)FindResource(_hw.BannerSeverity switch
        {
            "error" => "StatusError",
            "warn" => "StatusWarn",
            _ => "StatusOk"
        });
        if (!string.IsNullOrEmpty(_hw.ExternalLinkUrl))
        {
            BtnHwExternal.Content = _hw.ExternalLinkLabel ?? Strings.Get("Common_OpenLink");
            BtnHwExternal.Visibility = Visibility.Visible;
        }

        // Profiles combo
        CmbProfile.Items.Clear();
        foreach (var p in EnvCatalog.Profiles)
            CmbProfile.Items.Add(Strings.GetOrFallback($"Profile_{p.Key}_Title", p.Title));

        // Smoke tab: two configurations, same profile list
        foreach (var box in new[] { CmbSmokeProfileA, CmbSmokeProfileB })
        {
            box.Items.Clear();
            foreach (var p in EnvCatalog.Profiles)
                box.Items.Add(Strings.GetOrFallback($"Profile_{p.Key}_Title", p.Title));
        }
        CmbSmokeProfileA.SelectedIndex = 0;
        CmbSmokeProfileB.SelectedIndex = Math.Min(3, EnvCatalog.Profiles.Length - 1);
        InitStorageCard();
        InitWarmProgress();
        TxtSmokeIntro.Text = Strings.Get("Smoke_Intro", AbRunner.DefaultSkipSeconds);
        TxtSmokeConfigA.Text = Strings.Get("Smoke_ConfigA");
        TxtSmokeConfigB.Text = Strings.Get("Smoke_ConfigB");
        TxtSmokeRunsLabel.Text = Strings.Get("Smoke_RunsPerConfig");
        TxtSmokeSkipLabel.Text = Strings.Get("Smoke_SkipSeconds");
        TxtSmokeRunLengthLabel.Text = Strings.Get("Smoke_RunLength");
        TxtSmokePhasesLabel.Text = Strings.Get("Smoke_PhasesTitle");
        BtnSmokeStart.Content = Strings.Get("Smoke_Start");
        BtnSmokeStop.Content = Strings.Get("Smoke_Stop");
        BtnSmokeExport.Content = Strings.Get("Smoke_ExportReport");
        TxtSmokeSummaryTitle.Text = Strings.Get("Smoke_Summary");
        TxtSmokeStatus.Text = Strings.Get("Smoke_IdleStatus");
        TxtSmokeFgNotice.Text = Strings.Get("Smoke_MixedNotice");

        // About panel
        var waveValue = _wave.WaveNumber?.ToString() ?? Strings.Get("Wave_UnknownValue");
        var waveJsonStatus = Strings.Get(_wave.WaveJsonPresent ? "About_Present" : "About_Missing");
        var runtimeSha = string.IsNullOrEmpty(_wave.RuntimeSha256)
            ? Strings.Get("About_RuntimeNotFound", ProcessRunner.RuntimeExeName(_rootDir))
            : _wave.RuntimeSha256;
        var sumsStatus = _wave.ShaMatchesSums.HasValue
            ? Strings.Get(_wave.ShaMatchesSums.Value ? "About_ShaMatch" : "About_ShaMismatch")
            : Strings.Get("About_ShaNotChecked");

        TxtAboutWave.Text = Strings.Get("About_WaveDetails",
            _rootDir, waveValue, _wave.Channel, _wave.Commit, _wave.Date,
            waveJsonStatus, EnvCatalog.DataSource, runtimeSha, sumsStatus);

        TxtAboutHw.Text = Strings.Get("About_HwDetails",
            _hw.OsCaption, _hw.CpuName, _hw.LogicalCores, _hw.HasAvx2,
            _hw.PrimaryGpu, _hw.VramGb, _hw.GpuDriver,
            _hw.RamGb, _hw.FreeVirtualGb, _hw.PagefileAllocatedMb, _hw.SmartAppControlState);

        SelectNav("Home");
    }

    private void LoadSavedState()
    {
        TxtHomeGameExe.Text = ConfigStore.AutoDetectGameExe(_rootDir);
        TxtRuntimeExePath.Text = ProcessRunner.RuntimeExePath(_rootDir);

        var prefs = ConfigStore.ReadPrefs(_rootDir, _hw);
        int idx = Array.FindIndex(EnvCatalog.Profiles, p => p.Key.Equals(prefs.Profile, StringComparison.OrdinalIgnoreCase));
        CmbProfile.SelectedIndex = idx >= 0 ? idx : 0;
        SelectComboByTag(CmbQuality, prefs.Quality);
        SelectComboByTag(CmbConsole, prefs.Console);
        SelectComboByTag(CmbResolution, prefs.Resolution);
        SelectComboByTag(CmbUltrawide, prefs.Ultrawide);
        SelectComboByTag(CmbUpscaler, prefs.Upscaler);
        SelectComboByTag(CmbUpscaleQuality, prefs.UpscaleQuality);
        SelectComboByTag(CmbFgMode, prefs.FgMode);
        SelectComboByTag(CmbFrameRate, prefs.FrameRate);
        SelectComboByTag(CmbRayTracing, prefs.RayTracing);
        SelectComboByTag(CmbWindowMode, prefs.WindowMode);
        ChkFrameGen.IsChecked = prefs.FrameGen;
        ChkOverlayStart.IsChecked = prefs.OverlayAtStart;
        ChkMouseKeyboard.IsChecked = prefs.MouseKeyboard;
        ChkPerformanceMode.IsChecked = prefs.PerformanceMode;
        ChkPrecompile.IsChecked = prefs.PrecompileBeforeLaunch;
        ChkSkipIntro.IsChecked = prefs.SkipIntro;
        TxtExtraSwitches.Text = prefs.ExtraSwitches;
        FillWarmJobs(prefs.WarmJobs);
        _initialLanguage = ConfigStore.NormalizeLanguage(prefs.Language);
        SelectComboByTag(CmbLanguage, _initialLanguage);
        PanelLanguageRestart.Visibility = Visibility.Collapsed;

        _custom = ConfigStore.ReadCustomOverrides(_rootDir);
        if (_custom.Customized)
            ApplyCustomToControls(_custom, customized: true);
        else
            SyncCustomControlsToProfile(prefs, customized: false);

        _testVars.Clear();
        foreach (var tv in ConfigStore.ReadTestVariables(_rootDir))
            _testVars.Add(tv);
        ListTestVars.ItemsSource = _testVars;

        UpdateProfileBlurb();
        ValidateHomeState();
        RefreshCustomDiffIndicators();
        RefreshEffectiveEnvPreview();
    }

    private LauncherPrefs CurrentPrefs()
    {
        int idx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var lang = (CmbLanguage.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        return new LauncherPrefs(
            Profile: EnvCatalog.Profiles[idx].Key,
            FrameGen: ChkFrameGen.IsChecked == true,
            SkipIntro: ChkSkipIntro.IsChecked == true,
            Language: ConfigStore.NormalizeLanguage(lang),
            Resolution: ComboValue(CmbResolution, "auto"),
            Upscaler: ComboValue(CmbUpscaler, "auto"),
            FgMode: ComboValue(CmbFgMode, "auto"),
            WarmJobs: SelectedWarmJobs(),
            Quality: ComboValue(CmbQuality, "auto"),
            Console: ComboValue(CmbConsole, "auto"),
            FrameRate: ComboValue(CmbFrameRate, "locked30"),
            UpscaleQuality: ComboValue(CmbUpscaleQuality, "performance"),
            RayTracing: ComboValue(CmbRayTracing, "off"),
            WindowMode: ComboValue(CmbWindowMode, "borderless"),
            Ultrawide: ComboValue(CmbUltrawide, "auto"),
            OverlayAtStart: ChkOverlayStart.IsChecked == true,
            MouseKeyboard: ChkMouseKeyboard.IsChecked == true,
            PerformanceMode: ChkPerformanceMode.IsChecked == true,
            PrecompileBeforeLaunch: ChkPrecompile.IsChecked == true,
            ExtraSwitches: TxtExtraSwitches.Text.Trim()
        );
    }

    private static string ComboValue(ComboBox box, string fallback)
    {
        if (box.SelectedItem is ComboBoxItem item)
            return item.Tag?.ToString() ?? item.Content?.ToString() ?? fallback;
        return fallback;
    }

    private CustomOverrides CurrentCustom()
    {
        _custom.Customized = ChkCustomEnable.IsChecked == true;
        _custom.VSync = ChkCustVsync.IsChecked == true;
        _custom.AllowTearing = ChkCustTearing.IsChecked == true;
        _custom.HudlessFg = ChkCustHudless.IsChecked == true;
        _custom.OverlayEnabled = ChkCustOverlay.IsChecked == true;
        _custom.OverlayCorner = ComboValue(CmbCustCorner, "top-right");
        _custom.FilePhysical = ComboValue(CmbCustFilePhys, "auto");
        _custom.PipelineWorkers = int.TryParse(ComboValue(CmbCustPipeWorkers, "4"), out var pw) ? pw : 4;
        _custom.ThinThreads = int.TryParse(ComboValue(CmbCustThinThreads, "4"), out var tt) ? tt : 4;
        _custom.JoinParts = int.TryParse(ComboValue(CmbCustJoinParts, "16"), out var jp) ? jp : 16;
        _custom.SubmitFrames = int.TryParse(ComboValue(CmbCustSubmit, "2"), out var sf) ? sf : 2;
        _custom.HelperPriority = ChkCustHelperPrio.IsChecked == true;
        _custom.PortDescriptors = ChkCustPortDesc.IsChecked == true;
        _custom.HeapRecheck = ChkCustHeapRecheck.IsChecked == true;
        _custom.LaneCore = ChkCustLaneCore.IsChecked == true;
        var waitStr = ComboValue(CmbCustPipeWait, "");
        _custom.PipelineWaitMs = int.TryParse(waitStr, out var wm) ? wm : null;
        _custom.ExperimentalCbv = ChkCustCbv.IsChecked == true;
        return _custom;
    }

    private void SavePrefsQuietly()
    {
        if (_loadingUi) return;
        try { ConfigStore.WritePrefs(_rootDir, CurrentPrefs()); } catch { }
    }

    private void ValidateHomeState()
    {
        TxtRuntimeExePath.Text = ProcessRunner.RuntimeExePath(_rootDir);
        var rt = ConfigStore.ValidateRuntimeFolder(_rootDir);
        var resolvedGameExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var exe = ConfigStore.ValidateGameExe(resolvedGameExe, _rootDir);

        if (!rt.Ok)
        {
            TxtHomeExeStatus.Text = $"{rt.Title}: {rt.Detail}";
            TxtHomeExeStatus.Foreground = (Brush)FindResource("StatusError");
            BtnLaunch.IsEnabled = false;
        }
        else if (!exe.Ok)
        {
            TxtHomeExeStatus.Text = $"{exe.Title} — {exe.Detail}";
            TxtHomeExeStatus.Foreground = (Brush)FindResource("StatusError");
            BtnLaunch.IsEnabled = false;
        }
        else if (_hw.LaunchBlocked)
        {
            TxtHomeExeStatus.Text = Strings.Get("Home_BlockedPrefix", _hw.BannerHeadline);
            TxtHomeExeStatus.Foreground = (Brush)FindResource("StatusError");
            BtnLaunch.IsEnabled = false;
        }
        else if (PanelPreflight.BlocksLaunch)
        {
            var report = PanelPreflight.Report;
            var names = report == null
                ? Strings.Get("Home_BlockedChecklistFallback")
                : string.Join(", ", report.Rows.Where(r => r.Severity == PreflightSeverity.Red).Select(r => r.Label));
            TxtHomeExeStatus.Text = Strings.Get("Home_BlockedByPreflight", names, Strings.Get("Preflight_RunAnyway"));
            TxtHomeExeStatus.Foreground = (Brush)FindResource("StatusError");
            BtnLaunch.IsEnabled = false;
        }
        else
        {
            TxtHomeExeStatus.Text = Strings.Get("Home_VerifiedReady");
            TxtHomeExeStatus.Foreground = (Brush)FindResource("StatusOk");
            BtnLaunch.IsEnabled = true;
        }
        UpdateHomeSummary();
    }

    private void UpdateHomeSummary()
    {
        int idx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var profile = EnvCatalog.Profiles[idx];
        TxtSummaryProfile.Text = Strings.GetOrFallback($"Profile_{profile.Key}_Title", profile.Title);

        bool fg = ChkFrameGen.IsChecked == true;
        TxtSummaryFg.Text = Strings.Get(fg ? "Home_SummaryFgOn" : "Home_SummaryFgOff");
        TxtSummaryFg.Foreground = (Brush)FindResource(fg ? "StatusOk" : "TextMuted");
        ChipSummaryFg.Background = (Brush)FindResource(fg ? "StatusOkBg" : "BgControl");
        ChipSummaryFg.BorderBrush = (Brush)FindResource(fg ? "StatusOkBorder" : "BorderBrush");

        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, CurrentPrefs(), CurrentCustom(), _hw, testVariables: _testVars);
        TxtTierSummary.Text = Strings.Get("Home_TierPrefix", plan.Summary);
        RefreshEffectiveEnvPreview();

        var report = PanelPreflight.Report;
        if (report == null)
        {
            TxtSummaryPreflight.Text = Strings.Get("Home_SummaryPreflightPending");
            TxtSummaryPreflight.Foreground = (Brush)FindResource("TextMuted");
            ChipSummaryPreflight.Background = (Brush)FindResource("BgControl");
            ChipSummaryPreflight.BorderBrush = (Brush)FindResource("BorderBrush");
            PanelPreflightAttention.Visibility = Visibility.Collapsed;
            return;
        }

        if (PanelPreflight.BlocksLaunch)
        {
            TxtSummaryPreflight.Text = Strings.Get("Home_SummaryPreflightBlocked");
            TxtSummaryPreflight.Foreground = (Brush)FindResource("StatusError");
            ChipSummaryPreflight.Background = (Brush)FindResource("StatusErrorBg");
            ChipSummaryPreflight.BorderBrush = (Brush)FindResource("StatusErrorBorder");
        }
        else if (report.HasRed || report.AmberCount > 0)
        {
            int count = report.Rows.Count(r => r.Severity == PreflightSeverity.Red || (r.Severity == PreflightSeverity.Amber && !r.Informational));
            TxtSummaryPreflight.Text = Strings.Get("Home_SummaryPreflightWarn", Math.Max(1, count));
            TxtSummaryPreflight.Foreground = (Brush)FindResource("StatusWarn");
            ChipSummaryPreflight.Background = (Brush)FindResource("StatusWarnBg");
            ChipSummaryPreflight.BorderBrush = (Brush)FindResource("StatusWarnBorder");
        }
        else
        {
            TxtSummaryPreflight.Text = Strings.Get("Home_SummaryPreflightOk");
            TxtSummaryPreflight.Foreground = (Brush)FindResource("StatusOk");
            ChipSummaryPreflight.Background = (Brush)FindResource("StatusOkBg");
            ChipSummaryPreflight.BorderBrush = (Brush)FindResource("StatusOkBorder");
        }

        var attentionRows = report.Rows
            .Where(r => r.Severity == PreflightSeverity.Red || (r.Severity == PreflightSeverity.Amber && !r.Informational))
            .Select(r =>
            {
                var action = PreflightPanel.ActionLabelFor(r);
                bool isRed = r.Severity == PreflightSeverity.Red;
                return new AttentionRowView(
                    RowId: r.Id,
                    StatusText: r.StatusText,
                    BadgeBackground: (Brush)FindResource(isRed ? "StatusErrorBg" : "StatusWarnBg"),
                    BadgeBorder: (Brush)FindResource(isRed ? "StatusErrorBorder" : "StatusWarnBorder"),
                    BadgeForeground: (Brush)FindResource(isRed ? "StatusError" : "StatusWarn"),
                    Label: r.Label,
                    Hint: r.Hint,
                    ActionText: action ?? "",
                    ActionVisibility: string.IsNullOrEmpty(action) ? Visibility.Collapsed : Visibility.Visible);
            })
            .ToList();

        ListPreflightAttention.ItemsSource = attentionRows;
        PanelPreflightAttention.Visibility = attentionRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelPreflightAttention.BorderBrush = (Brush)FindResource(report.HasRed ? "StatusErrorBorder" : "StatusWarnBorder");
    }

    private void BtnPreflightAttentionAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string rowId)
            HandlePreflightAction(rowId);
    }

    private void HandlePreflightAction(string rowId)
    {
        switch (rowId)
        {
            case Preflight.RowShaderCache:
                SelectNav("Tools");
                _ = WarmShadersAsync();
                break;
            case Preflight.RowMemory:
                SelectNav("Tools");
                CardPagefile?.BringIntoView();
                break;
            case Preflight.RowRuntimeFiles:
                SelectNav("Tools");
                CardVerifyRelease?.BringIntoView();
                BtnVerifyRelease_Click(this, new RoutedEventArgs());
                break;
            case Preflight.RowProcesses:
                PanelPreflight.Refresh(_rootDir, _hw);
                break;
            case Preflight.RowGpu:
                if (!string.IsNullOrEmpty(_hw.ExternalLinkUrl))
                    ProcessRunner.OpenUrl(_hw.ExternalLinkUrl);
                break;
        }
    }

    private sealed record AttentionRowView(
        string RowId,
        string StatusText,
        Brush BadgeBackground,
        Brush BadgeBorder,
        Brush BadgeForeground,
        string Label,
        string Hint,
        string ActionText,
        Visibility ActionVisibility);

    private void SelectNav(string tag)
    {
        ViewHome.Visibility = tag == "Home" ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        ViewTools.Visibility = tag == "Tools" ? Visibility.Visible : Visibility.Collapsed;
        ViewSmoke.Visibility = tag == "Smoke" ? Visibility.Visible : Visibility.Collapsed;
        ViewAbout.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;

        foreach (var btn in new[] { NavHome, NavSettings, NavTools, NavSmoke, NavAbout })
        {
            bool active = (btn.Tag?.ToString() == tag);
            btn.Background = active ? (Brush)FindResource("BgControl") : Brushes.Transparent;
            btn.BorderBrush = active ? (Brush)FindResource("BrandRed") : Brushes.Transparent;
            btn.Foreground = (Brush)FindResource(active ? "TextPrimary" : "TextMuted");
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag) SelectNav(tag);
    }

    private void OpenWizard()
    {
        var wiz = new WizardWindow(_rootDir, _hw, TxtHomeGameExe.Text) { Owner = this };
        if (wiz.ShowDialog() == true)
        {
            TxtHomeGameExe.Text = wiz.SelectedGameExe;
            ConfigStore.WritePrefs(_rootDir, CurrentPrefs());
            ValidateHomeState();
        }
    }

    private void BtnOpenWizard_Click(object sender, RoutedEventArgs e) => OpenWizard();

    private void BtnHomeBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Strings.Get("Common_SelectGameExeTitle"),
            Filter = Strings.Get("Common_ExeFileFilter")
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtHomeGameExe.Text = dlg.FileName;
            var res = ConfigStore.ValidateGameExe(dlg.FileName, _rootDir);
            if (res.Ok) ConfigStore.WriteConfigBat(_rootDir, dlg.FileName);
            ValidateHomeState();
        }
    }

    private void BtnHomeBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = Strings.Get("Home_SelectGameFolderTitle")
        };
        if (dlg.ShowDialog(this) != true) return;
        var info = ConfigStore.ReadTitleInfo(dlg.FolderName);
        if (info != null && File.Exists(info.ExeFullPath))
        {
            TxtHomeGameExe.Text = info.ExeFullPath;
            var res = ConfigStore.ValidateGameExe(info.ExeFullPath, _rootDir);
            if (res.Ok) ConfigStore.WriteConfigBat(_rootDir, info.ExeFullPath);
            ValidateHomeState();
        }
        else
        {
            MessageBox.Show(this, Strings.Get("Home_GameFolderInvalid"), "RedHex",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnBrowseRuntimeExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Strings.Get("Home_SelectRuntimeExeTitle"),
            Filter = Strings.Get("Home_RuntimeExeFilter"),
            InitialDirectory = Directory.Exists(_rootDir) ? _rootDir : ""
        };
        if (dlg.ShowDialog(this) != true) return;
        ConfigStore.WriteRuntimeExeOverride(_rootDir, dlg.FileName);
        TxtRuntimeExePath.Text = ProcessRunner.RuntimeExePath(_rootDir);
        PanelPreflight.Refresh(_rootDir, _hw);
        ValidateHomeState();
    }

    private void TxtHomeGameExe_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingUi) ValidateHomeState();
    }

    private void CmbProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateProfileBlurb();
        if (!_loadingUi && _custom.Customized == false)
            SyncCustomControlsToProfile(CurrentPrefs(), customized: false);
        UpdateHomeSummary();
        SavePrefsQuietly();
        if (!_loadingUi)
        {
            RefreshCustomDiffIndicators();
            if (!string.IsNullOrEmpty(_hoveredSettingKey))
                ShowSettingDetails(_hoveredSettingKey);
        }
    }

    private void UpdateProfileBlurb()
    {
        int idx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var p = EnvCatalog.Profiles[idx];
        TxtProfileBlurb.Text = Strings.GetOrFallback($"Profile_{p.Key}_Blurb", p.Blurb);
    }

    /// <summary>1..threads (at most 32) warm workers; the saved count is kept even above this machine's threads.</summary>
    private void FillWarmJobs(int selected)
    {
        int max = Math.Clamp(_hw.LogicalCores, 1, 32);
        selected = ProcessRunner.ClampWarmJobs(selected);
        CmbWarmJobs.Items.Clear();
        for (int n = 1; n <= Math.Max(max, selected); n++)
        {
            var label = n == ProcessRunner.WarmJobs ? Strings.Get("Tools_WarmJobsDefault", n) : n.ToString();
            CmbWarmJobs.Items.Add(new ComboBoxItem { Content = label, Tag = n.ToString() });
        }
        SelectComboByTag(CmbWarmJobs, selected.ToString());
    }

    private int SelectedWarmJobs() =>
        int.TryParse(ComboValue(CmbWarmJobs, ""), out var n) ? ProcessRunner.ClampWarmJobs(n) : ProcessRunner.WarmJobs;

    private void DisplayCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi || !IsLoaded) return;
        UpdateHomeSummary();
        SavePrefsQuietly();
    }

    private void PrefsControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        UpdateHomeSummary();
        SavePrefsQuietly();
    }

    private void CustomEnable_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        RefreshEffectiveEnvPreview();
    }

    private void Custom_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        if (ChkCustomEnable.IsChecked != true)
        {
            _loadingUi = true;
            try { ChkCustomEnable.IsChecked = true; }
            finally { _loadingUi = false; }
        }
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        RefreshEffectiveEnvPreview();
    }

    private void Custom_ComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        if (ChkCustomEnable.IsChecked != true)
        {
            _loadingUi = true;
            try { ChkCustomEnable.IsChecked = true; }
            finally { _loadingUi = false; }
        }
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        RefreshEffectiveEnvPreview();
    }

    private void ExtraSwitches_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingUi) return;
        SavePrefsQuietly();
        RefreshEffectiveEnvPreview();
    }

    private void SaveCustomQuietly()
    {
        if (_loadingUi) return;
        try { ConfigStore.WriteCustomOverrides(_rootDir, CurrentCustom()); } catch { }
    }

    private void SaveTestVarsQuietly()
    {
        if (_loadingUi) return;
        try { ConfigStore.WriteTestVariables(_rootDir, _testVars); } catch { }
    }

    private void BtnAddTestVar_Click(object sender, RoutedEventArgs e)
    {
        var key = TxtNewTestVarKey.Text.Trim();
        var value = TxtNewTestVarValue.Text.Trim();
        if (!EnvCatalog.IsValidTestVariableKey(key))
        {
            TxtTestVarError.Text = Strings.Get("Settings_TestVarInvalidKey");
            TxtTestVarError.Visibility = Visibility.Visible;
            return;
        }
        TxtTestVarError.Visibility = Visibility.Collapsed;

        var existing = _testVars.FirstOrDefault(v => string.Equals(v.Key, key, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Value = value;
            existing.Enabled = true;
            ListTestVars.Items.Refresh();
        }
        else
        {
            _testVars.Add(new TestVariable { Enabled = true, Key = key, Value = value });
        }

        TxtNewTestVarKey.Text = "";
        TxtNewTestVarValue.Text = "";
        SaveTestVarsQuietly();
        UpdateHomeSummary();
    }

    private void TestVar_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        SaveTestVarsQuietly();
        UpdateHomeSummary();
    }

    private void BtnRemoveTestVar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is TestVariable tv)
        {
            _testVars.Remove(tv);
            SaveTestVarsQuietly();
            UpdateHomeSummary();
        }
    }

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        SavePrefsQuietly();
        var selected = ConfigStore.NormalizeLanguage((CmbLanguage.SelectedItem as ComboBoxItem)?.Tag?.ToString());
        PanelLanguageRestart.Visibility = !string.Equals(selected, _initialLanguage, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BtnRestartLauncher_Click(object sender, RoutedEventArgs e)
    {
        SavePrefsQuietly();
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = _rootDir,
                UseShellExecute = true
            });
            Application.Current.Shutdown();
        }
    }

    private static void SelectComboByTag(ComboBox box, string tag)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
    }

    private void BtnHwExternal_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_hw.ExternalLinkUrl))
            ProcessRunner.OpenUrl(_hw.ExternalLinkUrl);
    }

    private async void BtnLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessRunner.IsRuntimeRunning())
        {
            var killAsk = MessageBox.Show(
                this,
                Strings.Get("Home_AlreadyRunningAsk"),
                "RedHex",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (killAsk != MessageBoxResult.Yes) return;

            if (!ProcessRunner.TryKillRunningRuntime(TimeSpan.FromSeconds(10)))
            {
                MessageBox.Show(this, Strings.Get("Home_AlreadyRunningFailed"), "RedHex",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        var rt = ConfigStore.ValidateRuntimeFolder(_rootDir);
        var resolvedGameExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var exe = ConfigStore.ValidateGameExe(resolvedGameExe, _rootDir);

        // A launch is a measurement: re-read the machine rather than trust the last paint.
        PanelPreflight.Refresh(_rootDir, _hw);

        if (!rt.Ok || !exe.Ok || _hw.LaunchBlocked || PanelPreflight.BlocksLaunch)
        {
            ValidateHomeState();
            return;
        }

        var gameExe = Path.GetFullPath(resolvedGameExe);
        var gameDir = Path.GetDirectoryName(gameExe) ?? "";
        var gameExeName = Path.GetFileName(gameExe);
        var prefs = CurrentPrefs();

        ConfigStore.WriteConfigBat(_rootDir, gameExe);
        ConfigStore.WritePrefs(_rootDir, prefs);
        var custom = CurrentCustom();
        ConfigStore.WriteCustomOverrides(_rootDir, custom);

        var titleInfo = ConfigStore.ReadTitleInfo(gameDir);
        if (titleInfo != null && !string.IsNullOrEmpty(titleInfo.TitleId))
        {
            var oldSavesRoot = SaveImportService.FindOldSavesSource(_rootDir, titleInfo.TitleId);
            if (oldSavesRoot != null)
            {
                var copyAsk = MessageBox.Show(
                    this,
                    Strings.Get("Home_CopyOldSavesAsk", StoragePaths.DataDir(_rootDir), oldSavesRoot),
                    "RedHex",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (copyAsk == MessageBoxResult.Yes)
                    SaveImportService.CopyOldSaves(oldSavesRoot, _rootDir, titleInfo.TitleId);
            }
        }

        BtnLaunch.IsEnabled = false;
        var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, prefs, custom, _hw, testVariables: _testVars);
        if (plan.NeedsResolutionMod && !string.IsNullOrEmpty(plan.ResolutionModSize))
        {
            bool modOk = await ResolutionModService.EnsureResolutionModAsync(_rootDir, plan.ResolutionModSize);
            if (!modOk)
            {
                plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, prefs, custom, _hw, allowResolutionMod: false, testVariables: _testVars);
                TxtLaunchStatus.Text = Strings.Get("Home_UwFallback");
                TxtLaunchStatus.Foreground = (Brush)FindResource("StatusWarn");
            }
        }

        var env = plan.Env;
        if (prefs.PrecompileBeforeLaunch)
        {
            TxtLaunchStatus.Text = Strings.Get("Home_PrepRunning");
            TxtLaunchStatus.Foreground = (Brush)FindResource("Accent");
            _launchPrepCts = new CancellationTokenSource();
            BtnSkipPrecompile.Visibility = Visibility.Visible;
            var prepTracker = new WarmProgressTracker();
            int warmJobs = SelectedWarmJobs();
            try
            {
                int prepCode = await ProcessRunner.RunWarmShadersAsync(
                    _rootDir,
                    gameDir,
                    line =>
                    {
                        var st = prepTracker.ParseLine(line);
                        Dispatcher.Invoke(() =>
                        {
                            if (!string.IsNullOrEmpty(st.Fingerprint) && st.ToMake > 0)
                                TxtLaunchStatus.Text = Strings.Get("Home_PrepWarming", st.ProcessedThisRun, st.ToMake, st.Percent);
                            else if (st.TranslatedShaders > 0)
                                TxtLaunchStatus.Text = Strings.Get("Home_PrepTranslating", st.TranslatedShaders, st.TranslateSeconds);
                        });
                    },
                    _launchPrepCts.Token,
                    all: false,
                    jobs: warmJobs,
                    envBlock: env,
                    gameExeName: gameExeName);

                if (prepCode == 0)
                {
                    var sha = ConfigStore.ComputeSha256(ProcessRunner.RuntimeExePath(_rootDir));
                    if (sha.Length == 64)
                    {
                        ShaderCache.Record(_rootDir, sha, warmJobs);
                        InitWarmProgress();
                        PanelPreflight.Refresh(_rootDir, _hw);
                    }
                }
                else
                {
                    TxtLaunchStatus.Text = Strings.Get("Home_PrepWarnContinuing", prepCode);
                    TxtLaunchStatus.Foreground = (Brush)FindResource("StatusWarn");
                }
            }
            catch (OperationCanceledException)
            {
                TxtLaunchStatus.Text = Strings.Get("Home_PrepSkipped");
                TxtLaunchStatus.Foreground = (Brush)FindResource("StatusWarn");
            }
            catch (Exception ex)
            {
                TxtLaunchStatus.Text = Strings.Get("Home_PrepWarnContinuing", ex.Message);
                TxtLaunchStatus.Foreground = (Brush)FindResource("StatusWarn");
            }
            finally
            {
                BtnSkipPrecompile.Visibility = Visibility.Collapsed;
                _launchPrepCts?.Dispose();
                _launchPrepCts = null;
            }
        }

        TxtLaunchStatus.Text = Strings.Get("Home_Launching", ProcessRunner.RuntimeExeName(_rootDir));
        TxtLaunchStatus.Foreground = (Brush)FindResource("Accent");

        // The run card is written before the runtime starts, so a crashed run
        // still has a record of its build, profile and pre-flight result.
        var report = PanelPreflight.Report!;
        var runId = RunCard.NewId(DateTimeOffset.UtcNow);
        var runFolder = RunCardWriter.CreateRunFolder(_rootDir, runId);
        var logFile = Path.Combine(runFolder, "run.log");
        var frameTimesFile = Path.Combine(runFolder, "frame-times.csv");

        // The card's own captures are where the per-run measurements land.
        env["REDHEX_LOG_FILE"] = logFile;
        env["REDHEX_FRAME_TIMES_FILE"] = frameTimesFile;
        WriteSettingsDump(_rootDir, _hw, plan);

        var baseEnv = EnvCatalog.BaseEnv(_rootDir, gameDir, prefs);
        EnvCatalog.ApplyProfile(baseEnv, prefs);
        EnvCatalog.ReassertInvariants(baseEnv);

        var userOverrides = (custom.Customized || !string.IsNullOrWhiteSpace(prefs.ExtraSwitches) || _testVars.Any(v => v.Enabled))
            ? RunCardWriter.Diff(baseEnv, env)
            : new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var card = new RunCard(
            Id: runId,
            Folder: runFolder,
            CreatedUtc: DateTimeOffset.UtcNow,
            RuntimeSha256: _wave.RuntimeSha256,
            RuntimeVersion: RunCardWriter.RuntimeVersion(_rootDir),
            LauncherVersion: RunCardWriter.LauncherVersion(),
            Profile: prefs.Profile,
            Tier: HardwareDetector.VramTier(_hw.VramGb),
            Console: plan.Console,
            FrameGen: prefs.FrameGen,
            Configuration: RunConfiguration.A,
            EffectiveEnvDiff: RunCardWriter.Diff(baseEnv, env),
            UserOverrides: userOverrides,
            Hardware: new RunHardware(
                Gpu: _hw.PrimaryGpu,
                VramGb: _hw.VramGb,
                Driver: _hw.GpuDriver,
                Cpu: _hw.CpuName,
                Threads: _hw.LogicalCores,
                RamGb: _hw.RamGb,
                PagefileAllocatedMb: _hw.PagefileAllocatedMb,
                CommitHeadroomGb: Preflight.ReadCommit().Available / (1024.0 * 1024.0 * 1024.0)),
            Preflight: RunCardWriter.RecordPreflight(report, PanelPreflight.OverrideTicked),
            LogFile: logFile,
            FrameTimesFile: frameTimesFile);

        try
        {
            RunCardWriter.Write(card);
        }
        catch (Exception ex)
        {
            TxtLaunchStatus.Text = Strings.Get("Home_RunCardError", ex.Message);
            TxtLaunchStatus.Foreground = (Brush)FindResource("StatusError");
            ValidateHomeState();
            return;
        }

        try
        {
            var proc = ProcessRunner.StartRuntime(_rootDir, gameExe, env, ChkShowConsole.IsChecked == true, plan.Console);
            TxtLaunchStatus.Text = Strings.Get("Home_RunningStatus", proc.Id, runId);
            TxtLaunchStatus.Foreground = (Brush)FindResource("StatusOk");

            var started = DateTime.UtcNow;
            await proc.WaitForExitAsync();
            var elapsed = DateTime.UtcNow - started;
            int code = proc.ExitCode;

            var findings = LogClassifier.ClassifyRunFolder(_rootDir, runFolder);
            ShowFindings(findings);
            var note = findings.LocalizedLines.Count > 0
                ? $" {findings.LocalizedLines[0]}"
                : "";

            if (code == 0)
            {
                TxtLaunchStatus.Text = Strings.Get("Home_ExitedClean", elapsed.TotalMinutes, note);
                TxtLaunchStatus.Foreground = (Brush)FindResource("TextMuted");
            }
            else
            {
                var human = ProcessRunner.TranslateExitError(code, _rootDir, logFile);
                TxtLaunchStatus.Text = human + note;
                TxtLaunchStatus.Foreground = (Brush)FindResource("StatusError");
            }
        }
        catch (Exception ex)
        {
            TxtLaunchStatus.Text = Strings.Get("Home_LaunchFailed", ex.Message);
            TxtLaunchStatus.Foreground = (Brush)FindResource("StatusError");
        }
        finally
        {
            ValidateHomeState();
        }
    }

    private static void WriteSettingsDump(string rootDir, HardwareReport hw, LaunchPlan plan)
    {
        try
        {
            var logsDir = Path.Combine(rootDir, "logs");
            Directory.CreateDirectory(logsDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var lines = new List<string>
            {
                $"{hw.CpuName} | {hw.LogicalCores} threads | {hw.RamGb:0.#} GB RAM | {hw.PrimaryGpu} {hw.GpuGen} {hw.VramGb:0.#} GB | driver {hw.GpuDriver}",
                plan.Summary,
                $"console={plan.Console}"
            };
            foreach (var kv in plan.Env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                lines.Add($"{kv.Key}={kv.Value}");
            File.WriteAllLines(Path.Combine(logsDir, $"settings-{stamp}.txt"), lines, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    private void BtnSkipPrecompile_Click(object sender, RoutedEventArgs e) => _launchPrepCts?.Cancel();

    private void BtnQuickWarm_Click(object sender, RoutedEventArgs e)
    {
        SelectNav("Tools");
        _ = WarmShadersAsync();
    }

    /// <summary>Shows the classifier's findings for the run that just ended.</summary>
    private void ShowFindings(LogFindingSet findings)
    {
        TxtFindingsTitle.Text = Strings.Get("Classifier_Title");
        if (!findings.RulesLoaded)
        {
            TxtFindings.Text = Strings.Get("Classifier_RulesMissing");
            TxtFindings.Foreground = (Brush)FindResource("StatusWarn");
            return;
        }
        if (findings.LocalizedLines.Count == 0)
        {
            TxtFindings.Text = Strings.Get("Classifier_None");
            TxtFindings.Foreground = (Brush)FindResource("StatusOk");
            return;
        }

        TxtFindings.Text = string.Join("\r\n", findings.LocalizedLines.Select(l => "- " + l));
        TxtFindings.Foreground = (Brush)FindResource(findings.HasErrors ? "StatusError" : "StatusWarn");
    }

    private async void BtnWarmStart_Click(object sender, RoutedEventArgs e) => await WarmShadersAsync();

    private async void BtnWarmAll_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, Strings.Get("Tools_WarmAllConfirm"), "RedHex",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        await WarmShadersAsync(all: true);
    }

    /// <summary>
    /// Runs the warm command. On a clean exit the runtime exe's SHA-256 goes to
    /// <c>cache\.redhex-build</c>; that marker is what the pre-flight row and
    /// the "warm now" action read back, and what makes a cache from another
    /// build invalid instead of silently trusted.
    /// </summary>
    private async Task WarmShadersAsync(bool all = false)
    {
        var rt = ConfigStore.ValidateRuntimeFolder(_rootDir);
        var exe = ConfigStore.ValidateGameExe(TxtHomeGameExe.Text, _rootDir);
        if (!rt.Ok || !exe.Ok)
        {
            MessageBox.Show(this, Strings.Get("Tools_WarmNeedConfig"), "RedHex",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (ProcessRunner.IsRuntimeRunning())
        {
            MessageBox.Show(this, Strings.Get("Runner_WarmWhileRunning"), "RedHex",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectNav("Tools");
        int jobs = SelectedWarmJobs();
        _warmCts = new CancellationTokenSource();
        BtnWarmStart.IsEnabled = false;
        BtnWarmAll.IsEnabled = false;
        CmbWarmJobs.IsEnabled = false;
        BtnWarmCancel.IsEnabled = true;
        BarWarmProgress.IsIndeterminate = true;
        BarWarmProgress.Value = 0;
        TxtWarmPercent.Text = "0%";
        TxtWarmPercent.Foreground = (Brush)FindResource("Accent");
        TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmPreparing");
        TxtWarmProgressDetail.Foreground = (Brush)FindResource("TextMuted");
        TxtWarmOutput.Text = Strings.Get("Tools_WarmStarting", ProcessRunner.RuntimeExeName(_rootDir), ProcessRunner.WarmArguments(all, jobs)) + "\r\n";

        var startedUtc = DateTimeOffset.UtcNow;
        var tracker = new WarmProgressTracker();
        var cacheDir = StoragePaths.CacheDir(_rootDir);
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(_warmCts.Token);
        var pollTask = Task.Run(async () =>
        {
            while (!pollCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(400, pollCts.Token);
                    var state = tracker.PollDoneFile(cacheDir, startedUtc);
                    Dispatcher.Invoke(() => UpdateWarmProgressUi(state));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });

        try
        {
            var resolvedGameExe = Path.GetFullPath(ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text));
            var gameDir = Path.GetDirectoryName(resolvedGameExe) ?? "";
            var gameExeName = Path.GetFileName(resolvedGameExe);
            var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, CurrentPrefs(), CurrentCustom(), _hw, testVariables: _testVars);
            int code = await ProcessRunner.RunWarmShadersAsync(_rootDir, gameDir, line =>
            {
                var state = tracker.ParseLine(line);
                Dispatcher.Invoke(() =>
                {
                    TxtWarmOutput.AppendText(line + "\r\n");
                    TxtWarmOutput.ScrollToEnd();
                    UpdateWarmProgressUi(state);
                });
            }, _warmCts.Token, all, jobs, plan.Env, gameExeName);

            pollCts.Cancel();
            try { await pollTask; } catch { }

            var finalState = tracker.MarkCompleted(code == 0, startedUtc);
            UpdateWarmProgressUi(finalState);

            if (code == 0)
            {
                var sha = ConfigStore.ComputeSha256(ProcessRunner.RuntimeExePath(_rootDir));
                if (sha.Length == 64)
                {
                    ShaderCache.Record(_rootDir, sha, jobs);
                    TxtWarmOutput.AppendText($"\r\n[OK] {Strings.Get("Cache_WarmDone")}");
                }
                else
                {
                    TxtWarmOutput.AppendText($"\r\n[OK] {Strings.Get("Tools_WarmSuccessNoHash")}");
                }
                if (finalState.NoPipelinesRecorded)
                {
                    TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmNoPipelines");
                    TxtWarmProgressDetail.Foreground = (Brush)FindResource("StatusWarn");
                    TxtWarmPercent.Text = "—";
                    TxtWarmPercent.Foreground = (Brush)FindResource("StatusWarn");
                }
                else
                {
                    TxtWarmPercent.Text = "100%";
                    TxtWarmPercent.Foreground = (Brush)FindResource("StatusOk");
                    BarWarmProgress.IsIndeterminate = false;
                    BarWarmProgress.Value = 100;
                    TxtWarmProgressDetail.Text = finalState.ToMake == 0 && finalState.Known > 0
                        ? Strings.Get("Tools_WarmAlreadyCached", finalState.Known)
                        : Strings.Get("Tools_WarmDoneSummary", finalState.ProcessedThisRun, Math.Max(1, (int)Math.Round(finalState.ElapsedSeconds)));
                    TxtWarmProgressDetail.Foreground = (Brush)FindResource("StatusOk");
                }
                PanelPreflight.Refresh(_rootDir, _hw);
            }
            else
            {
                BarWarmProgress.IsIndeterminate = false;
                TxtWarmProgressDetail.Text = Strings.Get("Cache_WarmFailed", code);
                TxtWarmProgressDetail.Foreground = (Brush)FindResource("StatusError");
                TxtWarmPercent.Foreground = (Brush)FindResource("StatusError");
                ExpWarmLog.IsExpanded = true;
                TxtWarmOutput.AppendText($"\r\n[WARN] {Strings.Get("Cache_WarmFailed", code)}");
            }
        }
        catch (OperationCanceledException)
        {
            pollCts.Cancel();
            BarWarmProgress.IsIndeterminate = false;
            TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmCancelledStatus");
            TxtWarmProgressDetail.Foreground = (Brush)FindResource("StatusWarn");
            TxtWarmPercent.Foreground = (Brush)FindResource("StatusWarn");
            TxtWarmOutput.AppendText($"\r\n{Strings.Get("Tools_WarmCancelled")}");
        }
        catch (Exception ex)
        {
            pollCts.Cancel();
            BarWarmProgress.IsIndeterminate = false;
            TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmError", ex.Message);
            TxtWarmProgressDetail.Foreground = (Brush)FindResource("StatusError");
            TxtWarmPercent.Foreground = (Brush)FindResource("StatusError");
            ExpWarmLog.IsExpanded = true;
            TxtWarmOutput.AppendText($"\r\n{Strings.Get("Tools_WarmError", ex.Message)}");
        }
        finally
        {
            pollCts.Cancel();
            BtnWarmStart.IsEnabled = true;
            BtnWarmAll.IsEnabled = true;
            CmbWarmJobs.IsEnabled = true;
            BtnWarmCancel.IsEnabled = false;
            _warmCts?.Dispose();
            _warmCts = null;
        }
    }

    private void InitWarmProgress()
    {
        var sha = ConfigStore.ComputeSha256(ProcessRunner.RuntimeExePath(_rootDir));
        var state = ShaderCache.Read(_rootDir).StateFor(sha);
        if (state == ShaderCacheState.Warm)
        {
            BarWarmProgress.IsIndeterminate = false;
            BarWarmProgress.Value = 100;
            TxtWarmPercent.Text = "100%";
            TxtWarmPercent.Foreground = (Brush)FindResource("StatusOk");
            TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmIdleWarmed");
            TxtWarmProgressDetail.Foreground = (Brush)FindResource("StatusOk");
        }
        else
        {
            BarWarmProgress.IsIndeterminate = false;
            BarWarmProgress.Value = 0;
            TxtWarmPercent.Text = "0%";
            TxtWarmPercent.Foreground = (Brush)FindResource("TextMuted");
            TxtWarmProgressDetail.Text = Strings.Get(state == ShaderCacheState.Stale
                ? "Tools_WarmIdleStale"
                : "Tools_WarmIdleStatus");
            TxtWarmProgressDetail.Foreground = (Brush)FindResource("TextMuted");
        }
    }

    private void UpdateWarmProgressUi(WarmProgressState state)
    {
        if (state.NoPipelinesRecorded)
        {
            BarWarmProgress.IsIndeterminate = false;
            BarWarmProgress.Value = 0;
            TxtWarmPercent.Text = "—";
            TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmNoPipelines");
            return;
        }

        if (state.IsIndeterminate)
        {
            BarWarmProgress.IsIndeterminate = true;
            TxtWarmPercent.Text = "0%";
            TxtWarmProgressDetail.Text = state.TranslatedShaders > 0
                ? Strings.Get("Tools_WarmTranslating", state.TranslatedShaders, state.TranslateSeconds)
                : Strings.Get("Tools_WarmPreparing");
            return;
        }

        BarWarmProgress.IsIndeterminate = false;
        double pct = state.Percent;
        BarWarmProgress.Value = pct;
        TxtWarmPercent.Text = $"{Math.Round(pct):0}%";

        if (state.ToMake == 0 && state.Known > 0)
        {
            TxtWarmProgressDetail.Text = Strings.Get("Tools_WarmAlreadyCached", state.Known);
            return;
        }

        var eta = state.EstimatedRemainingSeconds;
        TxtWarmProgressDetail.Text = eta.HasValue
            ? Strings.Get("Tools_WarmRunningEta",
                state.ProcessedThisRun, state.ToMake,
                Math.Max(0, (int)Math.Round(state.ElapsedSeconds)),
                Math.Max(1, (int)Math.Round(eta.Value)))
            : Strings.Get("Tools_WarmRunning",
                state.ProcessedThisRun, state.ToMake,
                Math.Max(0, (int)Math.Round(state.ElapsedSeconds)));
    }

    private void BtnWarmCancel_Click(object sender, RoutedEventArgs e) => _warmCts?.Cancel();

    private void Setting_Hover(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string key)
            ShowSettingDetails(key);
    }

    private void ShowSettingDetails(string key)
    {
        var meta = EnvCatalog.Metadata.FirstOrDefault(m => m.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (meta == null) return;

        _hoveredSettingKey = key;
        var label = Strings.GetOrFallback($"Switch_{meta.Key}_Label", meta.Label);
        var cat = Strings.GetOrFallback($"Settings_Cat_{meta.Category}", meta.Category);
        var summary = Strings.GetOrFallback($"Switch_{meta.Key}_Summary", meta.Summary);
        var impact = Strings.GetOrFallback($"Switch_{meta.Key}_Impact", meta.Impact);
        var unset = Strings.Get("Settings_UnsetValue");

        PanelDescBadges.Visibility = Visibility.Visible;
        TxtDescCategory.Text = cat;
        var (impactKey, bgRes, borderRes, fgRes) = ImpactBadgeResources(meta.Key);
        TxtDescImpactBadge.Text = Strings.Get(impactKey);
        TxtDescImpactBadge.Foreground = (Brush)FindResource(fgRes);
        BadgeDescImpact.Background = (Brush)FindResource(bgRes);
        BadgeDescImpact.BorderBrush = (Brush)FindResource(borderRes);

        TxtDescTitle.Text = label;
        TxtDescKey.Text = meta.Key;
        TxtDescSummary.Text = summary;
        TxtDescImpact.Text = impact;

        var prefs = CurrentPrefs();
        int pIdx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var profileTitle = Strings.GetOrFallback($"Profile_{EnvCatalog.Profiles[pIdx].Key}_Title", EnvCatalog.Profiles[pIdx].Title);
        var profileEnv = ComputeSelectedProfileEnv(prefs);
        var profileVal = profileEnv.TryGetValue(meta.Key, out var pv) ? (string.IsNullOrEmpty(pv) ? unset : pv) : unset;

        TxtDescDefault.Text = Strings.Get(
            "Settings_DetailsProfileValue",
            profileTitle,
            profileVal,
            string.IsNullOrEmpty(meta.DefaultValue) ? unset : meta.DefaultValue,
            string.Join(", ", meta.AllowedValues.Select(v => string.IsNullOrEmpty(v) ? unset : v)));
    }

    private static (string ImpactTextKey, string BgRes, string BorderRes, string FgRes) ImpactBadgeResources(string key) =>
        key.ToUpperInvariant() switch
        {
            "REDHEX_HEAP_RECHECK" or "REDHEX_PIPELINE_WAIT_MS" or "REDHEX_LANE_CORE" or "REDHEX_PORT_CBV"
                => ("Settings_Impact_Experimental", "StatusErrorBg", "StatusErrorBorder", "StatusError"),
            "REDHEX_FILE_PHYSICAL" or "REDHEX_PORT_DESCRIPTORS" or "REDHEX_PIPELINE_WORKERS"
                => ("Settings_Impact_High", "StatusWarnBg", "StatusWarnBorder", "StatusWarn"),
            "REDHEX_FRAMEGEN_HUDLESS" or "REDHEX_PANEL" or "REDHEX_PANEL_POS" or "REDHEX_SKIP_INTRO"
                => ("Settings_Impact_Low", "StatusOkBg", "StatusOkBorder", "StatusOk"),
            _ => ("Settings_Impact_Medium", "StatusInfoBg", "StatusInfoBorder", "StatusInfo")
        };

    private Dictionary<string, string> ComputeSelectedProfileEnv(LauncherPrefs prefs)
    {
        var gameDir = File.Exists(TxtHomeGameExe.Text) ? (Path.GetDirectoryName(TxtHomeGameExe.Text) ?? "") : "";
        var env = EnvCatalog.BaseEnv(_rootDir, gameDir, prefs);
        EnvCatalog.ApplyProfile(env, prefs);
        EnvCatalog.ReassertInvariants(env);
        return env;
    }

    private void RefreshCustomDiffIndicators()
    {
        var prefs = CurrentPrefs();
        int pIdx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var profileTitle = Strings.GetOrFallback($"Profile_{EnvCatalog.Profiles[pIdx].Key}_Title", EnvCatalog.Profiles[pIdx].Title);
        var baseEnv = ComputeSelectedProfileEnv(prefs);

        static string EnvVal(Dictionary<string, string> env, string key, string fallback) =>
            env.TryGetValue(key, out var val) ? val : fallback;

        var checks = new (bool Differs, Border Badge)[]
        {
            ((ChkCustVsync.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_VSYNC", "0") == "1"), ModVsync),
            ((ChkCustTearing.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_ALLOW_TEARING", "1") == "1"), ModTearing),
            ((ChkCustHudless.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_FRAMEGEN_HUDLESS", "1") == "1"), ModHudless),
            ((ChkCustOverlay.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_PANEL", "1") == "1"), ModOverlay),
            (!string.Equals(ComboValue(CmbCustCorner, "top-right"), EnvVal(baseEnv, "REDHEX_PANEL_POS", "top-right"), StringComparison.OrdinalIgnoreCase), ModCorner),
            (!string.Equals(ComboValue(CmbCustFilePhys, "auto"), EnvVal(baseEnv, "REDHEX_FILE_PHYSICAL", "auto"), StringComparison.OrdinalIgnoreCase), ModFilePhys),
            (!string.Equals(ComboValue(CmbCustPipeWorkers, "4"), EnvVal(baseEnv, "REDHEX_PIPELINE_WORKERS", "4"), StringComparison.OrdinalIgnoreCase), ModPipeWorkers),
            (!string.Equals(ComboValue(CmbCustThinThreads, "4"), EnvVal(baseEnv, "REDHEX_THIN_THREADS", "4"), StringComparison.OrdinalIgnoreCase), ModThinThreads),
            (!string.Equals(ComboValue(CmbCustJoinParts, "16"), EnvVal(baseEnv, "REDHEX_JOIN_PARTS", "16"), StringComparison.OrdinalIgnoreCase), ModJoinParts),
            (!string.Equals(ComboValue(CmbCustSubmit, "2"), EnvVal(baseEnv, "REDHEX_SUBMIT_FRAMES", "2"), StringComparison.OrdinalIgnoreCase), ModSubmit),
            ((ChkCustHelperPrio.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_HELPER_PRIORITY", "1") == "1"), ModHelperPrio),
            ((ChkCustPortDesc.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_PORT_DESCRIPTORS", "1") == "1"), ModPortDesc),
            ((ChkCustHeapRecheck.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_HEAP_RECHECK", "1") != "0"), ModHeapRecheck),
            (!string.Equals(ComboValue(CmbCustPipeWait, ""), EnvVal(baseEnv, "REDHEX_PIPELINE_WAIT_MS", ""), StringComparison.OrdinalIgnoreCase), ModPipeWait),
            ((ChkCustLaneCore.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_LANE_CORE", "0") == "1"), ModLaneCore),
            ((ChkCustCbv.IsChecked == true) != (EnvVal(baseEnv, "REDHEX_PORT_CBV", "0") == "1"), ModCbv),
        };

        int diffCount = 0;
        foreach (var (differs, badge) in checks)
        {
            if (differs) diffCount++;
            badge.Visibility = differs ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ChkCustomEnable.IsChecked != true)
        {
            TxtProfileDiff.Text = Strings.Get("Settings_DiffInactive", profileTitle);
            TxtProfileDiff.Foreground = (Brush)FindResource("TextMuted");
            ChipProfileDiff.Background = (Brush)FindResource("BgControl");
            ChipProfileDiff.BorderBrush = (Brush)FindResource("BorderBrush");
        }
        else if (diffCount == 0)
        {
            TxtProfileDiff.Text = Strings.Get("Settings_DiffMatchesProfile", profileTitle);
            TxtProfileDiff.Foreground = (Brush)FindResource("StatusOk");
            ChipProfileDiff.Background = (Brush)FindResource("StatusOkBg");
            ChipProfileDiff.BorderBrush = (Brush)FindResource("StatusOkBorder");
        }
        else
        {
            TxtProfileDiff.Text = Strings.Get("Settings_DiffOverridesCount", diffCount, profileTitle);
            TxtProfileDiff.Foreground = (Brush)FindResource("StatusWarn");
            ChipProfileDiff.Background = (Brush)FindResource("StatusWarnBg");
            ChipProfileDiff.BorderBrush = (Brush)FindResource("StatusWarnBorder");
        }
    }

    private void BtnSaveJson_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = Strings.Get("Settings_JsonFilter"), FileName = "custom-preset.json", InitialDirectory = _rootDir };
        if (dlg.ShowDialog(this) == true)
        {
            EnvCatalog.SaveCustomJson(dlg.FileName, CurrentCustom());
            MessageBox.Show(this, Strings.Get("Settings_SavedPresetMsg", dlg.FileName), "RedHex", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ApplyCustomToControls(CustomOverrides loaded, bool customized)
    {
        _loadingUi = true;
        try
        {
            ChkCustomEnable.IsChecked = customized;
            ChkCustVsync.IsChecked = loaded.VSync;
            ChkCustTearing.IsChecked = loaded.AllowTearing;
            ChkCustHudless.IsChecked = loaded.HudlessFg;
            ChkCustOverlay.IsChecked = loaded.OverlayEnabled;
            SelectComboValue(CmbCustCorner, loaded.OverlayCorner);
            SelectComboValue(CmbCustFilePhys, loaded.FilePhysical);
            SelectComboValue(CmbCustPipeWorkers, loaded.PipelineWorkers.ToString());
            SelectComboValue(CmbCustThinThreads, loaded.ThinThreads.ToString());
            SelectComboValue(CmbCustJoinParts, loaded.JoinParts.ToString());
            SelectComboValue(CmbCustSubmit, loaded.SubmitFrames.ToString());
            ChkCustHelperPrio.IsChecked = loaded.HelperPriority;
            ChkCustPortDesc.IsChecked = loaded.PortDescriptors;
            ChkCustHeapRecheck.IsChecked = loaded.HeapRecheck;
            ChkCustLaneCore.IsChecked = loaded.LaneCore;
            SelectComboValue(CmbCustPipeWait, loaded.PipelineWaitMs?.ToString() ?? "");
            ChkCustCbv.IsChecked = loaded.ExperimentalCbv;
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void SyncCustomControlsToProfile(LauncherPrefs prefs, bool customized)
    {
        var env = ComputeSelectedProfileEnv(prefs);
        static string GetEnv(Dictionary<string, string> e, string k, string def) => e.TryGetValue(k, out var v) ? v : def;

        _loadingUi = true;
        try
        {
            ChkCustomEnable.IsChecked = customized;
            ChkCustVsync.IsChecked = GetEnv(env, "REDHEX_VSYNC", "0") == "1";
            ChkCustTearing.IsChecked = GetEnv(env, "REDHEX_ALLOW_TEARING", "1") == "1";
            ChkCustHudless.IsChecked = GetEnv(env, "REDHEX_FRAMEGEN_HUDLESS", "1") == "1";
            ChkCustOverlay.IsChecked = GetEnv(env, "REDHEX_PANEL", "1") == "1";
            SelectComboValue(CmbCustCorner, GetEnv(env, "REDHEX_PANEL_POS", "top-right"));
            SelectComboValue(CmbCustFilePhys, GetEnv(env, "REDHEX_FILE_PHYSICAL", "auto"));
            SelectComboValue(CmbCustPipeWorkers, GetEnv(env, "REDHEX_PIPELINE_WORKERS", "4"));
            SelectComboValue(CmbCustThinThreads, GetEnv(env, "REDHEX_THIN_THREADS", "4"));
            SelectComboValue(CmbCustJoinParts, GetEnv(env, "REDHEX_JOIN_PARTS", "16"));
            SelectComboValue(CmbCustSubmit, GetEnv(env, "REDHEX_SUBMIT_FRAMES", "2"));
            ChkCustHelperPrio.IsChecked = GetEnv(env, "REDHEX_HELPER_PRIORITY", "1") == "1";
            ChkCustPortDesc.IsChecked = GetEnv(env, "REDHEX_PORT_DESCRIPTORS", "1") == "1";
            ChkCustHeapRecheck.IsChecked = GetEnv(env, "REDHEX_HEAP_RECHECK", "1") != "0";
            ChkCustLaneCore.IsChecked = GetEnv(env, "REDHEX_LANE_CORE", "0") == "1";
            SelectComboValue(CmbCustPipeWait, GetEnv(env, "REDHEX_PIPELINE_WAIT_MS", ""));
            ChkCustCbv.IsChecked = GetEnv(env, "REDHEX_PORT_CBV", "0") == "1";
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void RefreshEffectiveEnvPreview()
    {
        if (TxtEnvPreview == null || TxtExtraSwitchesWarning == null) return;
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, CurrentPrefs(), CurrentCustom(), _hw, testVariables: _testVars);

        if (plan.InvalidExtraTokens.Count > 0)
        {
            TxtExtraSwitchesWarning.Text = Strings.Get("Settings_ExtraSwitchesInvalid", string.Join(", ", plan.InvalidExtraTokens));
            TxtExtraSwitchesWarning.Visibility = Visibility.Visible;
        }
        else
        {
            TxtExtraSwitchesWarning.Visibility = Visibility.Collapsed;
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"\"{ProcessRunner.RuntimeExePath(_rootDir)}\" run --console {plan.Console} \"{resolvedExe}\" --execute");
        sb.AppendLine();
        foreach (var kv in plan.Env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine($"{kv.Key}={kv.Value}");
        TxtEnvPreview.Text = sb.ToString();
    }

    private void BtnLoadJson_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = Strings.Get("Settings_JsonFilter"), InitialDirectory = _rootDir };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var loaded = EnvCatalog.LoadCustomJson(dlg.FileName);
            if (loaded == null) return;
            ApplyCustomToControls(loaded, customized: true);
            SaveCustomQuietly();
            RefreshCustomDiffIndicators();
            RefreshEffectiveEnvPreview();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Strings.Get("Settings_LoadFailedMsg", ex.Message), "RedHex", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void SelectComboValue(ComboBox box, string value)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item)
            {
                var candidate = item.Tag?.ToString() ?? item.Content?.ToString();
                if (string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase))
                {
                    box.SelectedIndex = i;
                    return;
                }
            }
        }
    }

    private void BtnExportBat_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = Strings.Get("Settings_BatFilter"), FileName = "Custom_Preset.bat", InitialDirectory = _rootDir };
        if (dlg.ShowDialog(this) != true) return;
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, CurrentPrefs(), CurrentCustom(), _hw, testVariables: _testVars);
        File.WriteAllText(dlg.FileName, EnvCatalog.ExportAsBat(plan.Env, plan.Console), new System.Text.UTF8Encoding(false));
        MessageBox.Show(this, Strings.Get("Settings_ExportedBatMsg", dlg.FileName), "RedHex", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnResetCustom_Click(object sender, RoutedEventArgs e)
    {
        SyncCustomControlsToProfile(CurrentPrefs(), customized: false);
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        RefreshEffectiveEnvPreview();
    }

    private void InitStorageCard()
    {
        TxtStorageTitle.Text = Strings.Get("Storage_Title");
        TxtStorageIntro.Text = Strings.Get("Storage_Intro");
        LblCacheDir.Text = Strings.Get("Storage_CacheLabel");
        LblDataDir.Text = Strings.Get("Storage_DataLabel");
        BtnCacheBrowse.Content = BtnDataBrowse.Content = Strings.Get("Storage_Browse");
        BtnCacheOpen.Content = BtnDataOpen.Content = Strings.Get("Storage_Open");
        BtnStorageDefaults.Content = Strings.Get("Storage_Defaults");
        ShowStoragePaths();
    }

    private void ShowStoragePaths()
    {
        TxtCacheDir.Text = StoragePaths.CacheDir(_rootDir);
        TxtDataDir.Text = StoragePaths.DataDir(_rootDir);
    }

    private void SetStorageStatus(string text, bool ok)
    {
        TxtStorageStatus.Text = text;
        TxtStorageStatus.Foreground = (Brush)FindResource(ok ? "StatusOk" : "StatusError");
    }

    /// <summary>Writes storage.ini; refused while the runtime runs, as it would split a session across folders.</summary>
    private void ApplyStorage(string cacheDir, string dataDir)
    {
        if (ProcessRunner.IsRuntimeRunning())
        {
            SetStorageStatus(Strings.Get("Storage_CloseGame"), ok: false);
            return;
        }
        try
        {
            StoragePaths.Save(_rootDir, cacheDir, dataDir);
            ShowStoragePaths();
            SetStorageStatus(Strings.Get("Storage_Saved"), ok: true);
            PanelPreflight.Refresh(_rootDir, _hw);
            ValidateHomeState();
        }
        catch (Exception ex)
        {
            SetStorageStatus(ex.Message, ok: false);
        }
    }

    private void BtnStorageBrowse_Click(object sender, RoutedEventArgs e)
    {
        var isCache = (string)((FrameworkElement)sender).Tag == "cache";
        var current = isCache ? StoragePaths.CacheDir(_rootDir) : StoragePaths.DataDir(_rootDir);
        var dialog = new OpenFolderDialog
        {
            Title = Strings.Get(isCache ? "Storage_CacheLabel" : "Storage_DataLabel"),
            InitialDirectory = Directory.Exists(current) ? current : ""
        };
        if (dialog.ShowDialog(this) != true) return;
        if (isCache) ApplyStorage(dialog.FolderName, StoragePaths.DataDir(_rootDir));
        else ApplyStorage(StoragePaths.CacheDir(_rootDir), dialog.FolderName);
    }

    private void BtnStorageOpen_Click(object sender, RoutedEventArgs e)
    {
        var dir = (string)((FrameworkElement)sender).Tag == "cache"
            ? StoragePaths.CacheDir(_rootDir)
            : StoragePaths.DataDir(_rootDir);
        Directory.CreateDirectory(dir);
        ProcessRunner.OpenInExplorer(dir);
    }

    private void BtnStorageDefaults_Click(object sender, RoutedEventArgs e) => ApplyStorage("", "");

    private void BtnResetShaders_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            Strings.Get("Tools_ResetShadersConfirm"),
            "RedHex",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var res = ProcessRunner.ResetShaders(_rootDir);
        TxtWarmProgressDetail.Text = res.Message;
        TxtWarmProgressDetail.Foreground = (Brush)FindResource(res.Ok ? "StatusOk" : "StatusWarn");
        if (res.Ok)
        {
            InitWarmProgress();
            PanelPreflight.Refresh(_rootDir, _hw);
        }
        MessageBox.Show(this, res.Message, "RedHex",
            MessageBoxButton.OK, res.Ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnImportSave_Click(object sender, RoutedEventArgs e)
    {
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var titleInfo = ConfigStore.ReadTitleInfo(gameDir);
        if (titleInfo == null || string.IsNullOrEmpty(titleInfo.TitleId))
        {
            MessageBox.Show(this, Strings.Get("Tools_ImportSaveNeedGame"), "RedHex",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = Strings.Get("Tools_ImportSaveDialogTitle"),
            Filter = Strings.Get("Tools_ImportSaveFilter")
        };
        if (dlg.ShowDialog(this) != true) return;

        var result = SaveImportService.ImportSaveZip(_rootDir, titleInfo.TitleId, dlg.FileName);
        TxtSavesStatus.Text = result.Message;
        TxtSavesStatus.Foreground = (Brush)FindResource(result.Ok ? "StatusOk" : "StatusError");
        MessageBox.Show(this, result.Message, "RedHex",
            MessageBoxButton.OK, result.Ok ? MessageBoxImage.Information : MessageBoxImage.Error);
    }

    private void BtnBackupSaves_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var snap = ProcessRunner.BackupSaves(_rootDir);
            TxtSavesStatus.Text = Strings.Get("Tools_BackupCreated", snap);
            TxtSavesStatus.Foreground = (Brush)FindResource("StatusOk");
        }
        catch (Exception ex)
        {
            TxtSavesStatus.Text = ex.Message;
            TxtSavesStatus.Foreground = (Brush)FindResource("StatusError");
        }
    }

    private void BtnRestoreSaves_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            Strings.Get("Tools_RestoreConfirm"),
            Strings.Get("Tools_RestoreTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning
        );
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            ProcessRunner.RestoreSaves(_rootDir);
            TxtSavesStatus.Text = Strings.Get("Tools_RestoreDone");
            TxtSavesStatus.Foreground = (Brush)FindResource("StatusOk");
        }
        catch (Exception ex)
        {
            TxtSavesStatus.Text = ex.Message;
            TxtSavesStatus.Foreground = (Brush)FindResource("StatusError");
        }
    }

    private void BtnPagefile_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            Strings.Get("Tools_PagefileConfirm"),
            Strings.Get("Tools_PagefileTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question
        );
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            ProcessRunner.RunPagefileHelperElevated(_rootDir);
            MessageBox.Show(this, Strings.Get("Tools_PagefileStarted"),
                "RedHex", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Strings.Get("Tools_PagefileError", ex.Message), "RedHex", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnOpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var logs = Path.Combine(_rootDir, "logs");
        Directory.CreateDirectory(logs);
        ProcessRunner.OpenInExplorer(logs);
    }

    private async void BtnCheckWave_Click(object sender, RoutedEventArgs e)
    {
        BtnCheckWave.IsEnabled = false;
        TxtWaveCheckStatus.Text = Strings.Get("Tools_CheckingGitHub");
        var res = await ProcessRunner.CheckForUpdatesAsync(_rootDir, _wave);
        TxtWaveCheckStatus.Text = res.Message;
        BtnCheckWave.IsEnabled = true;

        if (res.HasUpdate && !string.IsNullOrEmpty(res.DownloadUrl))
        {
            if (MessageBox.Show(this, res.Message, "RedHex",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                ProcessRunner.OpenUrl(res.DownloadUrl);
            }
        }
    }

    private void BtnOpenRepo_Click(object sender, RoutedEventArgs e) => ProcessRunner.OpenUrl(ProcessRunner.RepoUrl);

    private void BtnReportBug_Click(object sender, RoutedEventArgs e)
    {
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var prefs = CurrentPrefs();
        var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, prefs, CurrentCustom(), _hw, testVariables: _testVars);
        var win = new BugReportWindow(_rootDir, _hw, _wave, prefs, plan.Env) { Owner = this };
        win.ShowDialog();
    }

    // ---- Smoke tab: A/B runner ------------------------------------------

    private AbSession? _abSession;
    private CancellationTokenSource? _abCts;

    private AbConfig SmokeConfig(ComboBox profileBox, CheckBox frameGen, TextBox extraBox)
    {
        int idx = Math.Clamp(profileBox.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var prefs = CurrentPrefs() with
        {
            Profile = EnvCatalog.Profiles[idx].Key,
            FrameGen = frameGen.IsChecked == true,
            ExtraSwitches = extraBox.Text.Trim()
        };
        return new AbConfig(EnvCatalog.Profiles[idx].Title, prefs, null);
    }

    private void SmokeConfig_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        var a = SmokeConfig(CmbSmokeProfileA, ChkSmokeFrameGenA, TxtSmokeExtraA);
        var b = SmokeConfig(CmbSmokeProfileB, ChkSmokeFrameGenB, TxtSmokeExtraB);
        TxtSmokeFgNotice.Visibility = AbRunner.FrameGenDiffers(a, b) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static int ReadInt(TextBox box, int fallback, int min, int max) =>
        int.TryParse(box.Text.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;

    private async void BtnSmokeStart_Click(object sender, RoutedEventArgs e)
    {
        if (CmbSmokeProfileA.SelectedIndex < 0 || CmbSmokeProfileB.SelectedIndex < 0)
        {
            MessageBox.Show(this, Strings.Get("Smoke_NeedConfig"), "RedHex", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var gameExe = TxtHomeGameExe.Text.Trim().Trim('"');
        var exeCheck = ConfigStore.ValidateGameExe(gameExe, _rootDir);
        if (!exeCheck.Ok)
        {
            MessageBox.Show(this, $"{exeCheck.Title}\n\n{exeCheck.Detail}", "RedHex", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // The checklist gates a measurement harder than a plain launch: a red
        // row has to be acknowledged, and the card records that it was.
        PanelPreflight.Refresh(_rootDir, _hw);
        if (PanelPreflight.BlocksLaunch)
        {
            TxtSmokeStatus.Text = PanelPreflight.Report?.Summary(false) ?? Strings.Get("Smoke_IdleStatus");
            TxtSmokeStatus.Foreground = (Brush)FindResource("StatusError");
            return;
        }

        bool usePresentMon = ChkSmokePresentMon.IsChecked == true;
        if (usePresentMon)
        {
            var exe = PresentMonTool.Find(_rootDir);
            if (exe == null)
            {
                MessageBox.Show(this,
                    Strings.Get("Tools_PresentMonMissing"),
                    "RedHex", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var ask = MessageBox.Show(this, Strings.Get("Smoke_PresentMonAsk", exe), "RedHex",
                MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (ask != MessageBoxResult.OK) return;
        }

        var phases = new RoutePhases(
            ReadInt(TxtSmokePhaseIdle, 10, 0, 3600),
            ReadInt(TxtSmokePhaseFoot, 25, 0, 3600),
            ReadInt(TxtSmokePhaseDrive, 25, 0, 3600));

        var report = PanelPreflight.Report!;
        var session = new AbSession(
            _rootDir,
            Path.GetFullPath(gameExe),
            new RunHardware(_hw.PrimaryGpu, _hw.VramGb, _hw.GpuDriver, _hw.CpuName, _hw.LogicalCores,
                _hw.RamGb, _hw.PagefileAllocatedMb,
                Preflight.ReadCommit().Available / (1024.0 * 1024.0 * 1024.0)),
            status => Dispatcher.Invoke(() =>
            {
                TxtSmokeStatus.Text = status;
                TxtSmokeStatus.Foreground = (Brush)FindResource("TextPrimary");
            }),
            (remaining, phaseRemaining, phase) => Dispatcher.Invoke(() =>
            {
                TxtSmokeCountdown.Text = remaining.ToString();
                TxtSmokePhase.Text = Strings.Get("Smoke_PhaseRemaining", phase, phaseRemaining);
            }),
            line => Dispatcher.Invoke(() =>
            {
                TxtSmokeLog.Text = (TxtSmokeLog.Text + "\r\n" + line).TrimStart();
            }),
            _hw);

        _abSession = session;
        _abCts = new CancellationTokenSource();
        BtnSmokeStart.IsEnabled = false;
        BtnSmokeStop.IsEnabled = true;
        BtnSmokeExport.IsEnabled = false;
        TxtSmokeSummary.Text = "";
        TxtSmokeVerdict.Text = "";

        try
        {
            await session.RunAsync(
                SmokeConfig(CmbSmokeProfileA, ChkSmokeFrameGenA, TxtSmokeExtraA),
                SmokeConfig(CmbSmokeProfileB, ChkSmokeFrameGenB, TxtSmokeExtraB),
                ReadInt(TxtSmokeRuns, AbRunner.DefaultRunsPerConfig, 1, 20),
                ReadInt(TxtSmokeSkip, AbRunner.DefaultSkipSeconds, 0, 600),
                ReadInt(TxtSmokeRunLength, 180, 30, 1800),
                phases,
                usePresentMon,
                report,
                PanelPreflight.OverrideTicked,
                _abCts.Token);

            ShowAbSummary(session);
            BtnSmokeExport.IsEnabled = session.Summaries.Any(s => s.Runs.Count > 0);
        }
        catch (OperationCanceledException)
        {
            TxtSmokeStatus.Text = Strings.Get("Smoke_StoppedStatus");
            TxtSmokeStatus.Foreground = (Brush)FindResource("StatusWarn");
        }
        catch (Exception ex)
        {
            TxtSmokeStatus.Text = Strings.Get("Smoke_ErrorStatus", ex.Message);
            TxtSmokeStatus.Foreground = (Brush)FindResource("StatusError");
        }
        finally
        {
            BtnSmokeStart.IsEnabled = true;
            BtnSmokeStop.IsEnabled = false;
            TxtSmokeCountdown.Text = "—";
            TxtSmokePhase.Text = "";
            _abCts?.Dispose();
            _abCts = null;
        }
    }

    private void ShowAbSummary(AbSession session)
    {
        var configs = session.Summaries;
        if (configs.All(c => c.Runs.Count == 0))
        {
            TxtSmokeStatus.Text = Strings.Get("Smoke_NoMetrics");
            TxtSmokeStatus.Foreground = (Brush)FindResource("StatusWarn");
            return;
        }

        var headline = configs.Count == 2 ? AbRunner.Headline(configs[0], configs[1]) : null;
        TxtSmokeVerdict.Text = headline?.Text ?? Strings.Get("Smoke_VerdictNoise");
        TxtSmokeVerdict.Foreground = (Brush)FindResource(headline is { IsNoise: false } ? "StatusOk" : "StatusWarn");

        var (native, displayed) = AbRunner.SplitByFrameGen(configs);
        var text = new System.Text.StringBuilder();
        AppendSummaryBlock(text, Strings.Get("Smoke_Native"), native);
        if (displayed.Count > 0)
        {
            if (native.Count > 0) text.AppendLine(Strings.Get("Smoke_MixedNotice"));
            AppendSummaryBlock(text, Strings.Get("Smoke_Displayed"), displayed);
        }
        TxtSmokeSummary.Text = text.ToString();
        TxtSmokeStatus.Text = Strings.Get("Smoke_SessionWritten", session.SessionFolder);
        TxtSmokeStatus.Foreground = (Brush)FindResource("StatusOk");
    }

    private static void AppendSummaryBlock(System.Text.StringBuilder text, string title, IReadOnlyList<ConfigSummary> configs)
    {
        if (configs.Count == 0) return;
        text.AppendLine(title);
        foreach (var metric in RunMetrics.HeadlineMetrics)
        {
            var cells = configs.Select(c => $"{c.Config.Label}: {c.Metric(metric).Display}");
            text.AppendLine($"  {metric,-16} {string.Join("  |  ", cells)}");
        }
        text.AppendLine();
    }

    private void BtnSmokeStop_Click(object sender, RoutedEventArgs e)
    {
        BtnSmokeStop.IsEnabled = false;
        TxtSmokeStatus.Text = Strings.Get("Smoke_StoppingStatus");
        _abCts?.Cancel();
    }

    private void BtnSmokeExport_Click(object sender, RoutedEventArgs e)
    {
        if (_abSession == null) return;
        try
        {
            var headline = _abSession.Summaries.Count == 2
                ? AbRunner.Headline(_abSession.Summaries[0], _abSession.Summaries[1])
                : null;
            var path = ReportWriter.Write(
                _abSession.SessionFolder,
                _abSession.Summaries,
                headline,
                _abSession.Hardware,
                _wave.RuntimeSha256,
                RunCardWriter.RuntimeVersion(_rootDir),
                RunCardWriter.LauncherVersion(),
                DateTimeOffset.UtcNow,
                PanelPreflight.Report?.Summary(PanelPreflight.OverrideTicked),
                _abSession.RunsPerConfig,
                _abSession.SkipSeconds);

            TxtSmokeStatus.Text = Strings.Get("Smoke_ReportWritten", path);
            TxtSmokeStatus.Foreground = (Brush)FindResource("StatusOk");
            ProcessRunner.OpenInExplorer(path, selectFile: true);
        }
        catch (Exception ex)
        {
            TxtSmokeStatus.Text = Strings.Get("Smoke_ReportFailed", ex.Message);
            TxtSmokeStatus.Foreground = (Brush)FindResource("StatusError");
        }
    }
}
