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
    private string? _pinnedSettingKey;
    private string _activeSettingsTab = "General";
    private bool _previewFullEnv;
    private string _firstOverrideTab = "General";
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

        // Profiles combo (Home + Settings synced)
        CmbProfile.Items.Clear();
        CmbSettingsProfile.Items.Clear();
        foreach (var p in EnvCatalog.Profiles)
        {
            var title = Strings.GetOrFallback($"Profile_{p.Key}_Title", p.Title);
            CmbProfile.Items.Add(title);
            CmbSettingsProfile.Items.Add(title);
        }
        RefreshUserPresetsCombo();
        BannerNonRdna4.Visibility = _hw.GpuGen == "RDNA4" ? Visibility.Collapsed : Visibility.Visible;
        SelectSettingsTab("General");
        UpdatePreviewModeButtons();

        // Smoke tab: two configurations, same profile list + quick scenarios
        foreach (var box in new[] { CmbSmokeProfileA, CmbSmokeProfileB })
        {
            box.Items.Clear();
            foreach (var p in EnvCatalog.Profiles)
                box.Items.Add(Strings.GetOrFallback($"Profile_{p.Key}_Title", p.Title));
        }
        CmbSmokeProfileA.SelectedIndex = 0;
        CmbSmokeProfileB.SelectedIndex = Math.Min(3, EnvCatalog.Profiles.Length - 1);
        CmbSmokeScenario.Items.Clear();
        foreach (var sc in SmokePresets.All)
            CmbSmokeScenario.Items.Add(new ComboBoxItem { Content = Strings.Get(sc.LabelKey), Tag = sc.Key });
        CmbSmokeScenario.SelectedIndex = 0;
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
        TxtSmokePresentMonHint.Visibility = PresentMonTool.Find(_rootDir) == null
            ? Visibility.Visible
            : Visibility.Collapsed;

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
        int profileIndex = idx >= 0 ? idx : 0;
        CmbProfile.SelectedIndex = profileIndex;
        CmbSettingsProfile.SelectedIndex = profileIndex;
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
        FillWarmJobs(prefs.WarmJobs);
        _initialLanguage = ConfigStore.NormalizeLanguage(prefs.Language);
        SelectComboByTag(CmbLanguage, _initialLanguage);
        PanelLanguageRestart.Visibility = Visibility.Collapsed;

        _testVars.Clear();
        foreach (var tv in ConfigStore.ReadTestVariables(_rootDir))
            _testVars.Add(tv);
        if (!string.IsNullOrWhiteSpace(prefs.ExtraSwitches))
        {
            var (parsedExtra, _) = EnvCatalog.ParseExtraSwitches(prefs.ExtraSwitches);
            bool importedAny = false;
            foreach (var kv in parsedExtra)
            {
                if (_testVars.All(v => !string.Equals(v.Key, kv.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    _testVars.Add(new TestVariable { Enabled = true, Key = kv.Key, Value = kv.Value });
                    importedAny = true;
                }
            }
            if (importedAny)
            {
                try { ConfigStore.WriteTestVariables(_rootDir, _testVars); } catch { }
            }
            try { ConfigStore.WritePrefs(_rootDir, prefs with { ExtraSwitches = "" }); } catch { }
        }
        ListTestVars.ItemsSource = _testVars;

        _custom = ConfigStore.ReadCustomOverrides(_rootDir);
        if (_custom.Customized)
        {
            // Legacy JSON saved OverlayEnabled without moving ChkOverlayStart: keep ChkOverlayStart aligned.
            if ((_custom.SetFields == null || _custom.SetFields.Contains(nameof(CustomOverrides.OverlayEnabled)))
                && _custom.OverlayEnabled != prefs.OverlayAtStart)
            {
                ChkOverlayStart.IsChecked = _custom.OverlayEnabled;
            }
            ApplyCustomToControls(_custom);
        }
        else
        {
            SyncCustomControlsToProfile(prefs);
        }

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
            ExtraSwitches: ""
        );
    }

    private static string ComboValue(ComboBox box, string fallback)
    {
        if (box.SelectedItem is ComboBoxItem item)
            return item.Tag?.ToString() ?? item.Content?.ToString() ?? fallback;
        return fallback;
    }

    private void RefreshPreflight() =>
        PanelPreflight.Refresh(_rootDir, _hw, CurrentPrefs().Profile, CurrentCustom().Customized);

    private static string EnvVal(Dictionary<string, string> env, string key, string fallback) =>
        env.TryGetValue(key, out var val) ? val : fallback;

    private CustomOverrides CurrentCustom()
    {
        var baseEnv = ComputeSelectedProfileEnv(CurrentPrefs());
        var setFields = new HashSet<string>(StringComparer.Ordinal);

        bool ReadBoolCombo(ComboBox box, string envKey, bool defaultVal, string fieldName)
        {
            var tag = ComboValue(box, "");
            if (tag is "1" or "0")
            {
                setFields.Add(fieldName);
                return tag == "1";
            }
            return EnvVal(baseEnv, envKey, defaultVal ? "1" : "0") == "1";
        }

        int ReadIntCombo(ComboBox box, string envKey, int defaultVal, string fieldName)
        {
            var tag = ComboValue(box, "");
            if (int.TryParse(tag, out var parsed))
            {
                setFields.Add(fieldName);
                return parsed;
            }
            return int.TryParse(EnvVal(baseEnv, envKey, defaultVal.ToString()), out var dval) ? dval : defaultVal;
        }

        int? ReadNullableIntCombo(ComboBox box, string envKey, string fieldName)
        {
            var tag = ComboValue(box, "");
            if (int.TryParse(tag, out var parsed))
            {
                setFields.Add(fieldName);
                return parsed;
            }
            return int.TryParse(EnvVal(baseEnv, envKey, ""), out var dval) ? dval : null;
        }

        _custom.VSync = ReadBoolCombo(CmbCustVsync, "REDHEX_VSYNC", false, nameof(CustomOverrides.VSync));
        _custom.AllowTearing = ReadBoolCombo(CmbCustTearing, "REDHEX_ALLOW_TEARING", true, nameof(CustomOverrides.AllowTearing));
        _custom.HudlessFg = ReadBoolCombo(CmbCustHudless, "REDHEX_FRAMEGEN_HUDLESS", true, nameof(CustomOverrides.HudlessFg));
        _custom.AntiLag2 = ReadBoolCombo(CmbCustAntiLag2, "REDHEX_ANTILAG2", false, nameof(CustomOverrides.AntiLag2));
        _custom.WaitableSwapchain = ReadNullableIntCombo(CmbCustWaitable, "REDHEX_WAITABLE_SWAPCHAIN", nameof(CustomOverrides.WaitableSwapchain));
        _custom.OverlayEnabled = ChkOverlayStart.IsChecked == true;

        var corner = ComboValue(CmbCustCorner, "");
        if (!string.IsNullOrEmpty(corner))
        {
            _custom.OverlayCorner = corner;
            setFields.Add(nameof(CustomOverrides.OverlayCorner));
        }
        else
        {
            _custom.OverlayCorner = EnvVal(baseEnv, "REDHEX_PANEL_POS", "top-right");
        }

        var filePhys = ComboValue(CmbCustFilePhys, "auto");
        _custom.FilePhysical = filePhys;
        if (!string.Equals(filePhys, "auto", StringComparison.OrdinalIgnoreCase))
            setFields.Add(nameof(CustomOverrides.FilePhysical));

        _custom.TextureKeepFreeMb = ReadNullableIntCombo(CmbCustKeepFree, "REDHEX_TEXTURE_KEEP_FREE_MB", nameof(CustomOverrides.TextureKeepFreeMb));
        _custom.PipelineWorkers = ReadIntCombo(CmbCustPipeWorkers, "REDHEX_PIPELINE_WORKERS", 4, nameof(CustomOverrides.PipelineWorkers));
        _custom.ThinThreads = ReadIntCombo(CmbCustThinThreads, "REDHEX_THIN_THREADS", 4, nameof(CustomOverrides.ThinThreads));
        _custom.JoinParts = ReadIntCombo(CmbCustJoinParts, "REDHEX_JOIN_PARTS", 16, nameof(CustomOverrides.JoinParts));
        _custom.SubmitFrames = ReadIntCombo(CmbCustSubmit, "REDHEX_SUBMIT_FRAMES", 2, nameof(CustomOverrides.SubmitFrames));
        _custom.HelperPriority = ReadBoolCombo(CmbCustHelperPrio, "REDHEX_HELPER_PRIORITY", true, nameof(CustomOverrides.HelperPriority));
        _custom.PortDescriptors = ReadBoolCombo(CmbCustPortDesc, "REDHEX_PORT_DESCRIPTORS", true, nameof(CustomOverrides.PortDescriptors));

        _custom.TightAlignment = ReadBoolCombo(CmbCustTightAlign, "REDHEX_TIGHT_ALIGNMENT", false, nameof(CustomOverrides.TightAlignment));
        _custom.EnhancedBarriers = ReadBoolCombo(CmbCustEnhancedBarriers, "REDHEX_ENHANCED_BARRIERS", false, nameof(CustomOverrides.EnhancedBarriers));
        _custom.ConstRingUpload = ReadBoolCombo(CmbCustConstRing, "REDHEX_CONST_RING_UPLOAD", false, nameof(CustomOverrides.ConstRingUpload));
        _custom.RootConstantsFirst = ReadBoolCombo(CmbCustRootFirst, "REDHEX_ROOT_CONSTANTS_FIRST", true, nameof(CustomOverrides.RootConstantsFirst));
        _custom.WaveRange = ReadBoolCombo(CmbCustWaveRange, "REDHEX_WAVE_RANGE", true, nameof(CustomOverrides.WaveRange));
        _custom.HelperWaves = ReadBoolCombo(CmbCustHelperWaves, "REDHEX_HELPER_WAVES", false, nameof(CustomOverrides.HelperWaves));

        var heapTag = ComboValue(CmbCustHeapRecheck, "");
        if (heapTag is "1" or "0")
        {
            _custom.HeapRecheck = heapTag == "1";
            setFields.Add(nameof(CustomOverrides.HeapRecheck));
        }
        else
        {
            _custom.HeapRecheck = EnvVal(baseEnv, "REDHEX_HEAP_RECHECK", "1") != "0";
        }

        _custom.PipelineWaitMs = ReadNullableIntCombo(CmbCustPipeWait, "REDHEX_PIPELINE_WAIT_MS", nameof(CustomOverrides.PipelineWaitMs));
        _custom.LaneCore = ReadBoolCombo(CmbCustLaneCore, "REDHEX_LANE_CORE", false, nameof(CustomOverrides.LaneCore));

        var cbvTag = ComboValue(CmbCustCbv, "");
        if (cbvTag is "1" or "0")
        {
            _custom.ExperimentalCbv = cbvTag == "1";
            setFields.Add(nameof(CustomOverrides.ExperimentalCbv));
        }
        else
        {
            _custom.ExperimentalCbv = EnvVal(baseEnv, "REDHEX_PORT_CBV_PLACE", "0") == "1"
                                      && EnvVal(baseEnv, "REDHEX_PORT_CBV_SHADOW", "0") == "2";
        }

        var lodScale = TxtCustLodScale?.Text?.Trim();
        if (!string.IsNullOrEmpty(lodScale))
        {
            _custom.LodScale = lodScale;
            setFields.Add(nameof(CustomOverrides.LodScale));
        }
        else
        {
            var baseLod = EnvVal(baseEnv, "REDHEX_LOD_SCALE", "");
            _custom.LodScale = string.IsNullOrEmpty(baseLod) ? null : baseLod;
        }

        _custom.TestVramBudgetMb = ReadNullableIntCombo(CmbCustTestVram, "REDHEX_TEST_VRAM_BUDGET_MB", nameof(CustomOverrides.TestVramBudgetMb));

        _custom.SetFields = setFields;
        _custom.Customized = setFields.Count > 0;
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
                RefreshPreflight();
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

        if (tag == "Smoke")
            RefreshRecentRuns();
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
        RefreshPreflight();
        ValidateHomeState();
    }

    private void TxtHomeGameExe_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingUi) ValidateHomeState();
    }

    private void CmbProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingUi && CmbSettingsProfile.SelectedIndex != CmbProfile.SelectedIndex)
        {
            _loadingUi = true;
            try { CmbSettingsProfile.SelectedIndex = CmbProfile.SelectedIndex; }
            finally { _loadingUi = false; }
        }
        OnProfileSelectionUpdated();
    }

    private void CmbSettingsProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        if (CmbProfile.SelectedIndex != CmbSettingsProfile.SelectedIndex)
        {
            _loadingUi = true;
            try { CmbProfile.SelectedIndex = CmbSettingsProfile.SelectedIndex; }
            finally { _loadingUi = false; }
        }
        OnProfileSelectionUpdated();
    }

    private void OnProfileSelectionUpdated()
    {
        UpdateProfileBlurb();
        if (!_loadingUi)
        {
            if (!_custom.Customized)
                SyncCustomControlsToProfile(CurrentPrefs());
            else
                ApplyCustomToControls(_custom);
        }
        UpdateHomeSummary();
        SavePrefsQuietly();
        if (!_loadingUi)
        {
            RefreshCustomDiffIndicators();
            var inspectKey = _pinnedSettingKey ?? _hoveredSettingKey;
            if (!string.IsNullOrEmpty(inspectKey))
                ShowSettingDetails(inspectKey);
            if (IsLoaded)
                RefreshPreflight();
        }
    }

    private void BtnMoreVideoSettings_Click(object sender, RoutedEventArgs e)
    {
        SelectNav("Settings");
        SelectSettingsTab("General");
    }

    private void BtnSummaryOverrides_Click(object sender, RoutedEventArgs e)
    {
        SelectNav("Settings");
        SelectSettingsTab(_firstOverrideTab);
    }

    private void SettingsTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tab)
            SelectSettingsTab(tab);
    }

    private void SelectSettingsTab(string tag)
    {
        _activeSettingsTab = tag;
        PanelTabGeneral.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PanelTabCpuMem.Visibility = tag == "CpuMem" ? Visibility.Visible : Visibility.Collapsed;
        PanelTabRdna4.Visibility = tag == "Rdna4" ? Visibility.Visible : Visibility.Collapsed;
        PanelTabQa.Visibility = tag == "Qa" ? Visibility.Visible : Visibility.Collapsed;

        foreach (var btn in new[] { TabSettingsGeneral, TabSettingsCpuMem, TabSettingsRdna4, TabSettingsQa })
        {
            bool active = string.Equals(btn.Tag?.ToString(), tag, StringComparison.Ordinal);
            btn.Background = active ? (Brush)FindResource("BgControl") : Brushes.Transparent;
            btn.BorderBrush = active ? (Brush)FindResource("BrandRed") : Brushes.Transparent;
            btn.Foreground = (Brush)FindResource(active ? "TextPrimary" : "TextMuted");
        }
        SettingsScroll?.ScrollToTop();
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
        RefreshCustomDiffIndicators();
    }

    private void PrefsControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        UpdateHomeSummary();
        SavePrefsQuietly();
        RefreshCustomDiffIndicators();
    }

    private void Custom_ComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
        RefreshEffectiveEnvPreview();
        if (IsLoaded) RefreshPreflight();
    }

    private void Custom_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingUi) return;
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
        RefreshEffectiveEnvPreview();
    }

    private void BtnResetSingleCustom_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string fieldName) return;
        _loadingUi = true;
        try
        {
            switch (fieldName)
            {
                case nameof(CustomOverrides.VSync): CmbCustVsync.SelectedIndex = 0; break;
                case nameof(CustomOverrides.AllowTearing): CmbCustTearing.SelectedIndex = 0; break;
                case nameof(CustomOverrides.HudlessFg): CmbCustHudless.SelectedIndex = 0; break;
                case nameof(CustomOverrides.AntiLag2): CmbCustAntiLag2.SelectedIndex = 0; break;
                case nameof(CustomOverrides.WaitableSwapchain): CmbCustWaitable.SelectedIndex = 0; break;
                case nameof(CustomOverrides.OverlayCorner): CmbCustCorner.SelectedIndex = 0; break;
                case nameof(CustomOverrides.FilePhysical): CmbCustFilePhys.SelectedIndex = 0; break;
                case nameof(CustomOverrides.TextureKeepFreeMb): CmbCustKeepFree.SelectedIndex = 0; break;
                case nameof(CustomOverrides.PipelineWorkers): CmbCustPipeWorkers.SelectedIndex = 0; break;
                case nameof(CustomOverrides.ThinThreads): CmbCustThinThreads.SelectedIndex = 0; break;
                case nameof(CustomOverrides.JoinParts): CmbCustJoinParts.SelectedIndex = 0; break;
                case nameof(CustomOverrides.SubmitFrames): CmbCustSubmit.SelectedIndex = 0; break;
                case nameof(CustomOverrides.HelperPriority): CmbCustHelperPrio.SelectedIndex = 0; break;
                case nameof(CustomOverrides.PortDescriptors): CmbCustPortDesc.SelectedIndex = 0; break;
                case nameof(CustomOverrides.TightAlignment): CmbCustTightAlign.SelectedIndex = 0; break;
                case nameof(CustomOverrides.EnhancedBarriers): CmbCustEnhancedBarriers.SelectedIndex = 0; break;
                case nameof(CustomOverrides.ConstRingUpload): CmbCustConstRing.SelectedIndex = 0; break;
                case nameof(CustomOverrides.RootConstantsFirst): CmbCustRootFirst.SelectedIndex = 0; break;
                case nameof(CustomOverrides.WaveRange): CmbCustWaveRange.SelectedIndex = 0; break;
                case nameof(CustomOverrides.HelperWaves): CmbCustHelperWaves.SelectedIndex = 0; break;
                case nameof(CustomOverrides.HeapRecheck): CmbCustHeapRecheck.SelectedIndex = 0; break;
                case nameof(CustomOverrides.PipelineWaitMs): CmbCustPipeWait.SelectedIndex = 0; break;
                case nameof(CustomOverrides.LaneCore): CmbCustLaneCore.SelectedIndex = 0; break;
                case nameof(CustomOverrides.ExperimentalCbv): CmbCustCbv.SelectedIndex = 0; break;
                case nameof(CustomOverrides.LodScale): TxtCustLodScale.Text = ""; break;
                case nameof(CustomOverrides.TestVramBudgetMb): CmbCustTestVram.SelectedIndex = 0; break;
            }
        }
        finally
        {
            _loadingUi = false;
        }
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
        RefreshEffectiveEnvPreview();
        if (IsLoaded) RefreshPreflight();
    }

    private void RefreshUserPresetsCombo(string? selectName = null)
    {
        if (CmbUserPresets == null) return;
        var prev = _loadingUi;
        _loadingUi = true;
        try
        {
            CmbUserPresets.Items.Clear();
            CmbUserPresets.Items.Add(new ComboBoxItem { Content = Strings.Get("Settings_PresetNone"), Tag = "" });
            foreach (var name in ConfigStore.ListUserPresets(_rootDir))
                CmbUserPresets.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            if (!string.IsNullOrEmpty(selectName))
                SelectComboValue(CmbUserPresets, selectName);
            else
                CmbUserPresets.SelectedIndex = 0;
            BtnDeletePreset.IsEnabled = !string.IsNullOrEmpty(ComboValue(CmbUserPresets, ""));
        }
        finally
        {
            _loadingUi = prev;
        }
    }

    private void CmbUserPresets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        var name = ComboValue(CmbUserPresets, "");
        BtnDeletePreset.IsEnabled = !string.IsNullOrEmpty(name);
        if (string.IsNullOrEmpty(name)) return;
        var loaded = ConfigStore.LoadUserPreset(_rootDir, name);
        if (loaded == null) return;
        TxtPresetName.Text = name;
        ApplyCustomToControls(loaded);
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
        RefreshEffectiveEnvPreview();
        if (IsLoaded) RefreshPreflight();
    }

    private void BtnSavePreset_Click(object sender, RoutedEventArgs e)
    {
        var raw = string.IsNullOrWhiteSpace(TxtPresetName.Text)
            ? ComboValue(CmbUserPresets, "")
            : TxtPresetName.Text;
        var safe = ConfigStore.SanitizePresetName(raw);
        if (string.IsNullOrEmpty(safe))
        {
            MessageBox.Show(this, Strings.Get("Settings_PresetNeedName"), "RedHex", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (ConfigStore.SaveUserPreset(_rootDir, safe, CurrentCustom()))
        {
            TxtPresetName.Text = safe;
            RefreshUserPresetsCombo(safe);
        }
    }

    private void BtnDeletePreset_Click(object sender, RoutedEventArgs e)
    {
        var name = ComboValue(CmbUserPresets, "");
        if (string.IsNullOrEmpty(name)) return;
        ConfigStore.DeleteUserPreset(_rootDir, name);
        TxtPresetName.Text = "";
        RefreshUserPresetsCombo();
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
        var rawKey = TxtNewTestVarKey.Text.Trim();
        var value = TxtNewTestVarValue.Text.Trim();

        // Support pasting KEY=value;KEY2=value2 directly into the name box.
        if (rawKey.Contains('=') || rawKey.Contains(';'))
        {
            var (valid, invalid) = EnvCatalog.ParseExtraSwitches(rawKey);
            if (invalid.Count > 0 && valid.Count == 0)
            {
                TxtTestVarError.Text = Strings.Get("Settings_TestVarInvalidKey");
                TxtTestVarError.Visibility = Visibility.Visible;
                return;
            }
            foreach (var kv in valid)
                UpsertTestVar(kv.Key, kv.Value);
            if (invalid.Count > 0)
            {
                TxtTestVarError.Text = Strings.Get("Settings_ExtraSwitchesInvalid", string.Join(", ", invalid));
                TxtTestVarError.Visibility = Visibility.Visible;
            }
            else
            {
                TxtTestVarError.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            if (!EnvCatalog.IsValidTestVariableKey(rawKey))
            {
                TxtTestVarError.Text = Strings.Get("Settings_TestVarInvalidKey");
                TxtTestVarError.Visibility = Visibility.Visible;
                return;
            }
            TxtTestVarError.Visibility = Visibility.Collapsed;
            UpsertTestVar(rawKey, value);
        }

        TxtNewTestVarKey.Text = "";
        TxtNewTestVarValue.Text = "";
        SaveTestVarsQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
    }

    private void UpsertTestVar(string key, string value)
    {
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
    }

    private void TestVar_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        SaveTestVarsQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
    }

    private void BtnRemoveTestVar_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is TestVariable tv)
        {
            _testVars.Remove(tv);
            SaveTestVarsQuietly();
            RefreshCustomDiffIndicators();
            UpdateHomeSummary();
        }
    }

    private void BtnPreviewMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string mode)
        {
            _previewFullEnv = string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase);
            UpdatePreviewModeButtons();
            RefreshEffectiveEnvPreview();
        }
    }

    private void UpdatePreviewModeButtons()
    {
        if (BtnPreviewDiff == null || BtnPreviewFull == null) return;
        BtnPreviewDiff.BorderBrush = (Brush)FindResource(!_previewFullEnv ? "BrandRed" : "BorderBrush");
        BtnPreviewFull.BorderBrush = (Brush)FindResource(_previewFullEnv ? "BrandRed" : "BorderBrush");
    }

    private void BtnCopyPreview_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(TxtEnvPreview.Text))
                Clipboard.SetText(TxtEnvPreview.Text);
        }
        catch { }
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
        RefreshPreflight();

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

                if (prepCode == 0 && prepTracker.Snapshot.NoPipelinesRecorded)
                {
                    // Nothing was warmed: not recorded as a warm cache.
                    TxtLaunchStatus.Text = Strings.Get("Tools_WarmNoPipelines");
                    TxtLaunchStatus.Foreground = (Brush)FindResource("StatusWarn");
                }
                else if (prepCode == 0)
                {
                    var sha = ConfigStore.ComputeSha256(ProcessRunner.RuntimeExePath(_rootDir));
                    if (sha.Length == 64)
                    {
                        ShaderCache.Record(_rootDir, sha, warmJobs);
                        InitWarmProgress();
                        RefreshPreflight();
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

        var profileEnvWithoutCustom = EnvCatalog.ResolveLaunchPlan(
            _rootDir, gameDir, prefs, custom: null, _hw, testVariables: _testVars).Env;
        var envWithoutLogFiles = new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase);
        envWithoutLogFiles.Remove("REDHEX_LOG_FILE");
        envWithoutLogFiles.Remove("REDHEX_FRAME_TIMES_FILE");
        var customDiff = custom.Customized
            ? RunCardWriter.Diff(profileEnvWithoutCustom, envWithoutLogFiles)
            : new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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
            FrameTimesFile: frameTimesFile,
            Customized: custom.Customized,
            CustomOverridesDiff: customDiff);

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
            RefreshRecentRuns();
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
                // With no pipeline known nothing was warmed: not recorded as a
                // warm cache, and not [OK] (QA F6 follow-up).
                if (finalState.NoPipelinesRecorded)
                {
                    TxtWarmOutput.AppendText($"\r\n[WARN] {Strings.Get("Tools_WarmNoPipelines")}");
                }
                else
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
                RefreshPreflight();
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
        if (_pinnedSettingKey != null) return;
        if (sender is FrameworkElement fe && fe.Tag is string key)
            ShowSettingDetails(key);
    }

    private void Setting_Pin(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string key)
        {
            _pinnedSettingKey = key;
            ShowSettingDetails(key);
        }
    }

    private void BtnUnpinDetails_Click(object sender, RoutedEventArgs e)
    {
        _pinnedSettingKey = null;
        BadgeDescPinned.Visibility = Visibility.Collapsed;
        BtnUnpinDetails.Visibility = Visibility.Collapsed;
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

        bool pinned = string.Equals(_pinnedSettingKey, key, StringComparison.OrdinalIgnoreCase);
        BadgeDescPinned.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        BtnUnpinDetails.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;

        TxtDescTitle.Text = label;
        TxtDescKey.Text = meta.Key;
        TxtDescSummary.Text = summary;
        TxtDescImpact.Text = impact;

        var prefs = CurrentPrefs();
        int pIdx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var profileTitle = Strings.GetOrFallback($"Profile_{EnvCatalog.Profiles[pIdx].Key}_Title", EnvCatalog.Profiles[pIdx].Title);
        var profileEnv = ComputeSelectedProfileEnv(prefs);
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var effectiveEnv = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, prefs, CurrentCustom(), _hw, testVariables: _testVars).Env;

        var profileVal = profileEnv.TryGetValue(meta.Key, out var pv) ? (string.IsNullOrEmpty(pv) ? unset : pv) : unset;
        var effectiveVal = effectiveEnv.TryGetValue(meta.Key, out var ev) ? (string.IsNullOrEmpty(ev) ? unset : ev) : unset;

        TxtDescDefault.Text = Strings.Get(
            "Settings_DetailsProfileEffectiveValue",
            profileTitle,
            profileVal,
            effectiveVal,
            string.Join(", ", meta.AllowedValues.Select(v => string.IsNullOrEmpty(v) ? unset : v)));

        string? warning = null;
        if (prefs.FrameGen && meta.Key.Equals("REDHEX_ANTILAG2", StringComparison.OrdinalIgnoreCase))
            warning = Strings.Get("Settings_Warn_AntiLagFg");
        else if (prefs.FrameGen && meta.Key.Equals("REDHEX_WAITABLE_SWAPCHAIN", StringComparison.OrdinalIgnoreCase))
            warning = Strings.Get("Settings_Warn_WaitableFg");
        else if (EnvCatalog.IsShaderCacheSwitch(meta.Key))
            warning = Strings.Get("Settings_ShaderCacheKeyNote");

        if (!string.IsNullOrEmpty(warning))
        {
            TxtDescWarning.Text = warning;
            BorderDescWarning.Visibility = Visibility.Visible;
        }
        else
        {
            BorderDescWarning.Visibility = Visibility.Collapsed;
        }
    }

    private static (string ImpactTextKey, string BgRes, string BorderRes, string FgRes) ImpactBadgeResources(string key) =>
        key.ToUpperInvariant() switch
        {
            "REDHEX_HEAP_RECHECK" or "REDHEX_PIPELINE_WAIT_MS" or "REDHEX_LANE_CORE" or "REDHEX_PORT_CBV" or "REDHEX_LOD_SCALE"
                or "REDHEX_ENHANCED_BARRIERS" or "REDHEX_HELPER_WAVES" or "REDHEX_TEST_VRAM_BUDGET_MB"
                => ("Settings_Impact_Experimental", "StatusErrorBg", "StatusErrorBorder", "StatusError"),
            "REDHEX_FILE_PHYSICAL" or "REDHEX_PORT_DESCRIPTORS" or "REDHEX_PIPELINE_WORKERS" or "REDHEX_WAVE_RANGE"
                => ("Settings_Impact_High", "StatusWarnBg", "StatusWarnBorder", "StatusWarn"),
            "REDHEX_FRAMEGEN_HUDLESS" or "REDHEX_PANEL" or "REDHEX_PANEL_POS" or "REDHEX_SKIP_INTRO"
                => ("Settings_Impact_Low", "StatusOkBg", "StatusOkBorder", "StatusOk"),
            _ => ("Settings_Impact_Medium", "StatusInfoBg", "StatusInfoBorder", "StatusInfo")
        };

    private Dictionary<string, string> ComputeSelectedProfileEnv(LauncherPrefs prefs)
    {
        var resolved = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolved) ? (Path.GetDirectoryName(resolved) ?? "") : "";
        return EnvCatalog.ResolveProfileBaseline(_rootDir, gameDir, prefs, _hw);
    }

    private void UpdateCustomAutoLabels(Dictionary<string, string> baseEnv)
    {
        static void SetAutoLabel(ComboBox box, string tag, string effective)
        {
            foreach (var item in box.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString() ?? "", tag, StringComparison.OrdinalIgnoreCase))
                {
                    item.Content = Strings.Get("Settings_ProfileValue", effective);
                    return;
                }
            }
        }

        string BoolLabel(string key, bool def) =>
            Strings.Get(EnvVal(baseEnv, key, def ? "1" : "0") == "1" ? "Settings_StateOnShort" : "Settings_StateOffShort");

        var unset = Strings.Get("Settings_UnsetValue");

        SetAutoLabel(CmbCustVsync, "", BoolLabel("REDHEX_VSYNC", false));
        SetAutoLabel(CmbCustTearing, "", BoolLabel("REDHEX_ALLOW_TEARING", true));
        SetAutoLabel(CmbCustHudless, "", BoolLabel("REDHEX_FRAMEGEN_HUDLESS", true));
        SetAutoLabel(CmbCustAntiLag2, "", BoolLabel("REDHEX_ANTILAG2", false));
        var waitableEff = EnvVal(baseEnv, "REDHEX_WAITABLE_SWAPCHAIN", "");
        SetAutoLabel(CmbCustWaitable, "", string.IsNullOrEmpty(waitableEff) ? unset : waitableEff);
        SetAutoLabel(CmbCustCorner, "", EnvVal(baseEnv, "REDHEX_PANEL_POS", "top-right"));
        SetAutoLabel(CmbCustFilePhys, "auto", EnvVal(baseEnv, "REDHEX_FILE_PHYSICAL", "0"));
        var keepFreeEff = EnvVal(baseEnv, "REDHEX_TEXTURE_KEEP_FREE_MB", "");
        SetAutoLabel(CmbCustKeepFree, "", string.IsNullOrEmpty(keepFreeEff) ? Strings.Get("Settings_KeepFree_AutoFloor") : keepFreeEff);
        SetAutoLabel(CmbCustPipeWorkers, "", EnvVal(baseEnv, "REDHEX_PIPELINE_WORKERS", "4"));
        SetAutoLabel(CmbCustThinThreads, "", EnvVal(baseEnv, "REDHEX_THIN_THREADS", "4"));
        SetAutoLabel(CmbCustJoinParts, "", EnvVal(baseEnv, "REDHEX_JOIN_PARTS", "16"));
        SetAutoLabel(CmbCustSubmit, "", EnvVal(baseEnv, "REDHEX_SUBMIT_FRAMES", "2"));
        SetAutoLabel(CmbCustHelperPrio, "", BoolLabel("REDHEX_HELPER_PRIORITY", true));
        SetAutoLabel(CmbCustPortDesc, "", BoolLabel("REDHEX_PORT_DESCRIPTORS", true));

        SetAutoLabel(CmbCustTightAlign, "", BoolLabel("REDHEX_TIGHT_ALIGNMENT", false));
        SetAutoLabel(CmbCustEnhancedBarriers, "", BoolLabel("REDHEX_ENHANCED_BARRIERS", false));
        SetAutoLabel(CmbCustConstRing, "", BoolLabel("REDHEX_CONST_RING_UPLOAD", false));
        SetAutoLabel(CmbCustRootFirst, "", BoolLabel("REDHEX_ROOT_CONSTANTS_FIRST", true));
        SetAutoLabel(CmbCustWaveRange, "", BoolLabel("REDHEX_WAVE_RANGE", true));
        SetAutoLabel(CmbCustHelperWaves, "", BoolLabel("REDHEX_HELPER_WAVES", false));

        var heapEff = EnvVal(baseEnv, "REDHEX_HEAP_RECHECK", "1") != "0";
        SetAutoLabel(CmbCustHeapRecheck, "", Strings.Get(heapEff ? "Settings_StateOnShort" : "Settings_StateOffShort"));
        var waitEff = EnvVal(baseEnv, "REDHEX_PIPELINE_WAIT_MS", "");
        SetAutoLabel(CmbCustPipeWait, "", string.IsNullOrEmpty(waitEff) ? "500 ms" : waitEff);
        SetAutoLabel(CmbCustLaneCore, "", BoolLabel("REDHEX_LANE_CORE", false));
        var cbvEff = EnvVal(baseEnv, "REDHEX_PORT_CBV_PLACE", "0") == "1" && EnvVal(baseEnv, "REDHEX_PORT_CBV_SHADOW", "0") == "2";
        SetAutoLabel(CmbCustCbv, "", Strings.Get(cbvEff ? "Settings_StateOnShort" : "Settings_StateOffShort"));
        var testVramEff = EnvVal(baseEnv, "REDHEX_TEST_VRAM_BUDGET_MB", "");
        SetAutoLabel(CmbCustTestVram, "", string.IsNullOrEmpty(testVramEff) ? unset : testVramEff);
    }

    private void RefreshCustomDiffIndicators()
    {
        var prefs = CurrentPrefs();
        int pIdx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
        var profileTitle = Strings.GetOrFallback($"Profile_{EnvCatalog.Profiles[pIdx].Key}_Title", EnvCatalog.Profiles[pIdx].Title);
        var baseEnv = ComputeSelectedProfileEnv(prefs);
        UpdateCustomAutoLabels(baseEnv);

        static bool ComboOverridden(ComboBox box, string inheritTag = "")
        {
            var tag = ComboValue(box, inheritTag);
            return !string.Equals(tag, inheritTag, StringComparison.OrdinalIgnoreCase);
        }

        static bool ComboDiffers(ComboBox box, string envVal, string inheritTag = "")
        {
            var tag = ComboValue(box, inheritTag);
            return !string.Equals(tag, inheritTag, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(tag, envVal, StringComparison.OrdinalIgnoreCase);
        }

        var rows = new (string Tab, bool Differs, bool Overridden, Border Badge, Button ResetBtn)[]
        {
            ("General", ComboDiffers(CmbCustVsync, EnvVal(baseEnv, "REDHEX_VSYNC", "0")), ComboOverridden(CmbCustVsync), ModVsync, ResetVsync),
            ("General", ComboDiffers(CmbCustTearing, EnvVal(baseEnv, "REDHEX_ALLOW_TEARING", "1")), ComboOverridden(CmbCustTearing), ModTearing, ResetTearing),
            ("General", ComboDiffers(CmbCustHudless, EnvVal(baseEnv, "REDHEX_FRAMEGEN_HUDLESS", "1")), ComboOverridden(CmbCustHudless), ModHudless, ResetHudless),
            ("General", ComboDiffers(CmbCustAntiLag2, EnvVal(baseEnv, "REDHEX_ANTILAG2", "0")), ComboOverridden(CmbCustAntiLag2), ModAntiLag2, ResetAntiLag2),
            ("General", ComboDiffers(CmbCustWaitable, EnvVal(baseEnv, "REDHEX_WAITABLE_SWAPCHAIN", "")), ComboOverridden(CmbCustWaitable), ModWaitable, ResetWaitable),
            ("General", ComboDiffers(CmbCustCorner, EnvVal(baseEnv, "REDHEX_PANEL_POS", "top-right")), ComboOverridden(CmbCustCorner), ModCorner, ResetCorner),

            ("CpuMem", ComboDiffers(CmbCustFilePhys, EnvVal(baseEnv, "REDHEX_FILE_PHYSICAL", "0"), "auto"), ComboOverridden(CmbCustFilePhys, "auto"), ModFilePhys, ResetFilePhys),
            ("CpuMem", ComboDiffers(CmbCustKeepFree, EnvVal(baseEnv, "REDHEX_TEXTURE_KEEP_FREE_MB", "")), ComboOverridden(CmbCustKeepFree), ModKeepFree, ResetKeepFree),
            ("CpuMem", ComboDiffers(CmbCustPipeWorkers, EnvVal(baseEnv, "REDHEX_PIPELINE_WORKERS", "4")), ComboOverridden(CmbCustPipeWorkers), ModPipeWorkers, ResetPipeWorkers),
            ("CpuMem", ComboDiffers(CmbCustThinThreads, EnvVal(baseEnv, "REDHEX_THIN_THREADS", "4")), ComboOverridden(CmbCustThinThreads), ModThinThreads, ResetThinThreads),
            ("CpuMem", ComboDiffers(CmbCustJoinParts, EnvVal(baseEnv, "REDHEX_JOIN_PARTS", "16")), ComboOverridden(CmbCustJoinParts), ModJoinParts, ResetJoinParts),
            ("CpuMem", ComboDiffers(CmbCustSubmit, EnvVal(baseEnv, "REDHEX_SUBMIT_FRAMES", "2")), ComboOverridden(CmbCustSubmit), ModSubmit, ResetSubmit),
            ("CpuMem", ComboDiffers(CmbCustHelperPrio, EnvVal(baseEnv, "REDHEX_HELPER_PRIORITY", "1")), ComboOverridden(CmbCustHelperPrio), ModHelperPrio, ResetHelperPrio),
            ("CpuMem", ComboDiffers(CmbCustPortDesc, EnvVal(baseEnv, "REDHEX_PORT_DESCRIPTORS", "1")), ComboOverridden(CmbCustPortDesc), ModPortDesc, ResetPortDesc),

            ("Rdna4", ComboDiffers(CmbCustTightAlign, EnvVal(baseEnv, "REDHEX_TIGHT_ALIGNMENT", "0")), ComboOverridden(CmbCustTightAlign), ModTightAlign, ResetTightAlign),
            ("Rdna4", ComboDiffers(CmbCustEnhancedBarriers, EnvVal(baseEnv, "REDHEX_ENHANCED_BARRIERS", "0")), ComboOverridden(CmbCustEnhancedBarriers), ModEnhancedBarriers, ResetEnhancedBarriers),
            ("Rdna4", ComboDiffers(CmbCustConstRing, EnvVal(baseEnv, "REDHEX_CONST_RING_UPLOAD", "0")), ComboOverridden(CmbCustConstRing), ModConstRing, ResetConstRing),
            ("Rdna4", ComboDiffers(CmbCustRootFirst, EnvVal(baseEnv, "REDHEX_ROOT_CONSTANTS_FIRST", "1")), ComboOverridden(CmbCustRootFirst), ModRootFirst, ResetRootFirst),
            ("Rdna4", ComboDiffers(CmbCustWaveRange, EnvVal(baseEnv, "REDHEX_WAVE_RANGE", "1")), ComboOverridden(CmbCustWaveRange), ModWaveRange, ResetWaveRange),
            ("Rdna4", ComboDiffers(CmbCustHelperWaves, EnvVal(baseEnv, "REDHEX_HELPER_WAVES", "0")), ComboOverridden(CmbCustHelperWaves), ModHelperWaves, ResetHelperWaves),
            ("Rdna4", ComboDiffers(CmbCustHeapRecheck, EnvVal(baseEnv, "REDHEX_HEAP_RECHECK", "1") != "0" ? "1" : "0"), ComboOverridden(CmbCustHeapRecheck), ModHeapRecheck, ResetHeapRecheck),
            ("Rdna4", ComboDiffers(CmbCustPipeWait, EnvVal(baseEnv, "REDHEX_PIPELINE_WAIT_MS", "")), ComboOverridden(CmbCustPipeWait), ModPipeWait, ResetPipeWait),
            ("Rdna4", ComboDiffers(CmbCustLaneCore, EnvVal(baseEnv, "REDHEX_LANE_CORE", "0")), ComboOverridden(CmbCustLaneCore), ModLaneCore, ResetLaneCore),
            ("Rdna4", ComboDiffers(CmbCustCbv, (EnvVal(baseEnv, "REDHEX_PORT_CBV_PLACE", "0") == "1" && EnvVal(baseEnv, "REDHEX_PORT_CBV_SHADOW", "0") == "2") ? "1" : "0"), ComboOverridden(CmbCustCbv), ModCbv, ResetCbv),
            ("Rdna4", !string.IsNullOrEmpty((TxtCustLodScale.Text ?? "").Trim()) && !string.Equals((TxtCustLodScale.Text ?? "").Trim(), EnvVal(baseEnv, "REDHEX_LOD_SCALE", ""), StringComparison.OrdinalIgnoreCase), !string.IsNullOrEmpty((TxtCustLodScale.Text ?? "").Trim()), ModLodScale, ResetLodScale),

            ("Qa", ComboDiffers(CmbCustTestVram, EnvVal(baseEnv, "REDHEX_TEST_VRAM_BUDGET_MB", "")), ComboOverridden(CmbCustTestVram), ModTestVram, ResetTestVram),
        };

        int diffCount = 0;
        int overriddenCount = 0;
        var tabCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["General"] = 0,
            ["CpuMem"] = 0,
            ["Rdna4"] = 0,
            ["Qa"] = _testVars.Count(v => v.Enabled)
        };

        foreach (var (tab, differs, overridden, badge, resetBtn) in rows)
        {
            if (differs)
            {
                diffCount++;
                tabCounts[tab]++;
            }
            if (overridden) overriddenCount++;
            badge.Visibility = differs ? Visibility.Visible : Visibility.Collapsed;
            resetBtn.Visibility = overridden ? Visibility.Visible : Visibility.Collapsed;
        }

        int enabledTestVars = _testVars.Count(v => v.Enabled);
        int totalActiveDiffs = diffCount + enabledTestVars;

        TxtTabGeneral.Text = tabCounts["General"] > 0 ? $"{Strings.Get("Settings_Tab_General")} ({tabCounts["General"]})" : Strings.Get("Settings_Tab_General");
        TxtTabCpuMem.Text = tabCounts["CpuMem"] > 0 ? $"{Strings.Get("Settings_Tab_CpuMem")} ({tabCounts["CpuMem"]})" : Strings.Get("Settings_Tab_CpuMem");
        TxtTabRdna4.Text = tabCounts["Rdna4"] > 0 ? $"{Strings.Get("Settings_Tab_Rdna4")} ({tabCounts["Rdna4"]})" : Strings.Get("Settings_Tab_Rdna4");
        TxtTabQa.Text = tabCounts["Qa"] > 0 ? $"{Strings.Get("Settings_Tab_Qa")} ({tabCounts["Qa"]})" : Strings.Get("Settings_Tab_Qa");

        _firstOverrideTab = tabCounts.FirstOrDefault(kv => kv.Value > 0).Key ?? "General";

        // Inline conflict warnings for FrameGen vs Anti-Lag 2 / Waitable Swapchain
        var antiLagTag = ComboValue(CmbCustAntiLag2, "");
        bool antiLagOn = antiLagTag == "1" || (antiLagTag == "" && EnvVal(baseEnv, "REDHEX_ANTILAG2", "0") == "1");
        TxtWarnAntiLagFg.Visibility = prefs.FrameGen && antiLagOn ? Visibility.Visible : Visibility.Collapsed;

        var waitableTag = ComboValue(CmbCustWaitable, "");
        bool waitableOn = !string.IsNullOrEmpty(waitableTag) || !string.IsNullOrEmpty(EnvVal(baseEnv, "REDHEX_WAITABLE_SWAPCHAIN", ""));
        TxtWarnWaitableFg.Visibility = prefs.FrameGen && waitableOn ? Visibility.Visible : Visibility.Collapsed;

        BtnResetCustom.IsEnabled = overriddenCount > 0;

        string diffChipText;
        if (totalActiveDiffs == 0)
        {
            diffChipText = Strings.Get("Settings_DiffMatchesProfile", profileTitle);
            TxtProfileDiff.Text = diffChipText;
            TxtProfileDiff.Foreground = (Brush)FindResource("StatusOk");
            ChipProfileDiff.Background = (Brush)FindResource("StatusOkBg");
            ChipProfileDiff.BorderBrush = (Brush)FindResource("StatusOkBorder");
        }
        else
        {
            diffChipText = Strings.Get("Settings_DiffOverridesCount", totalActiveDiffs, profileTitle);
            TxtProfileDiff.Text = diffChipText;
            TxtProfileDiff.Foreground = (Brush)FindResource("StatusWarn");
            ChipProfileDiff.Background = (Brush)FindResource("StatusWarnBg");
            ChipProfileDiff.BorderBrush = (Brush)FindResource("StatusWarnBorder");
        }

        TxtSettingsCascade.Text = Strings.Get(
            "Settings_CascadeSummary",
            profileTitle,
            _hw.PrimaryGpu,
            _hw.VramGb,
            _hw.RamGb,
            _hw.LogicalCores,
            diffChipText);

        // Home hero summary pill for overrides / QA cap
        var testVramStr = ComboValue(CmbCustTestVram, "");
        if (int.TryParse(testVramStr, out var capMb) && capMb > 0)
        {
            _firstOverrideTab = "Qa";
            TxtSummaryOverrides.Text = Strings.Get("Home_SummaryQaCap", capMb);
            TxtSummaryOverrides.Foreground = (Brush)FindResource("StatusError");
            BtnSummaryOverrides.Background = (Brush)FindResource("StatusErrorBg");
            BtnSummaryOverrides.BorderBrush = (Brush)FindResource("StatusErrorBorder");
            BtnSummaryOverrides.Visibility = Visibility.Visible;
        }
        else if (totalActiveDiffs > 0)
        {
            TxtSummaryOverrides.Text = Strings.Get("Home_SummaryOverrides", totalActiveDiffs);
            TxtSummaryOverrides.Foreground = (Brush)FindResource("StatusWarn");
            BtnSummaryOverrides.Background = (Brush)FindResource("StatusWarnBg");
            BtnSummaryOverrides.BorderBrush = (Brush)FindResource("StatusWarnBorder");
            BtnSummaryOverrides.Visibility = Visibility.Visible;
        }
        else
        {
            BtnSummaryOverrides.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrEmpty(_pinnedSettingKey))
            ShowSettingDetails(_pinnedSettingKey);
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

    private void ApplyCustomToControls(CustomOverrides loaded)
    {
        var baseEnv = ComputeSelectedProfileEnv(CurrentPrefs());
        bool Has(string field) => loaded.SetFields == null || loaded.SetFields.Contains(field);

        _loadingUi = true;
        try
        {
            UpdateCustomAutoLabels(baseEnv);
            SelectComboValue(CmbCustVsync, Has(nameof(CustomOverrides.VSync)) ? (loaded.VSync ? "1" : "0") : "");
            SelectComboValue(CmbCustTearing, Has(nameof(CustomOverrides.AllowTearing)) ? (loaded.AllowTearing ? "1" : "0") : "");
            SelectComboValue(CmbCustHudless, Has(nameof(CustomOverrides.HudlessFg)) ? (loaded.HudlessFg ? "1" : "0") : "");
            SelectComboValue(CmbCustAntiLag2, Has(nameof(CustomOverrides.AntiLag2)) ? (loaded.AntiLag2 ? "1" : "0") : "");
            SelectComboValue(CmbCustWaitable, Has(nameof(CustomOverrides.WaitableSwapchain)) ? (loaded.WaitableSwapchain?.ToString() ?? "") : "");
            SelectComboValue(CmbCustCorner, Has(nameof(CustomOverrides.OverlayCorner)) ? loaded.OverlayCorner : "");
            SelectComboValue(CmbCustFilePhys, Has(nameof(CustomOverrides.FilePhysical)) ? loaded.FilePhysical : "auto");
            SelectComboValue(CmbCustKeepFree, Has(nameof(CustomOverrides.TextureKeepFreeMb)) ? (loaded.TextureKeepFreeMb?.ToString() ?? "") : "");
            SelectComboValue(CmbCustPipeWorkers, Has(nameof(CustomOverrides.PipelineWorkers)) ? loaded.PipelineWorkers.ToString() : "");
            SelectComboValue(CmbCustThinThreads, Has(nameof(CustomOverrides.ThinThreads)) ? loaded.ThinThreads.ToString() : "");
            SelectComboValue(CmbCustJoinParts, Has(nameof(CustomOverrides.JoinParts)) ? loaded.JoinParts.ToString() : "");
            SelectComboValue(CmbCustSubmit, Has(nameof(CustomOverrides.SubmitFrames)) ? loaded.SubmitFrames.ToString() : "");
            SelectComboValue(CmbCustHelperPrio, Has(nameof(CustomOverrides.HelperPriority)) ? (loaded.HelperPriority ? "1" : "0") : "");
            SelectComboValue(CmbCustPortDesc, Has(nameof(CustomOverrides.PortDescriptors)) ? (loaded.PortDescriptors ? "1" : "0") : "");
            SelectComboValue(CmbCustTightAlign, Has(nameof(CustomOverrides.TightAlignment)) ? (loaded.TightAlignment ? "1" : "0") : "");
            SelectComboValue(CmbCustEnhancedBarriers, Has(nameof(CustomOverrides.EnhancedBarriers)) ? (loaded.EnhancedBarriers ? "1" : "0") : "");
            SelectComboValue(CmbCustConstRing, Has(nameof(CustomOverrides.ConstRingUpload)) ? (loaded.ConstRingUpload ? "1" : "0") : "");
            SelectComboValue(CmbCustRootFirst, Has(nameof(CustomOverrides.RootConstantsFirst)) ? (loaded.RootConstantsFirst ? "1" : "0") : "");
            SelectComboValue(CmbCustWaveRange, Has(nameof(CustomOverrides.WaveRange)) ? (loaded.WaveRange ? "1" : "0") : "");
            SelectComboValue(CmbCustHelperWaves, Has(nameof(CustomOverrides.HelperWaves)) ? (loaded.HelperWaves ? "1" : "0") : "");
            SelectComboValue(CmbCustHeapRecheck, Has(nameof(CustomOverrides.HeapRecheck)) ? (loaded.HeapRecheck ? "1" : "0") : "");
            SelectComboValue(CmbCustPipeWait, Has(nameof(CustomOverrides.PipelineWaitMs)) ? (loaded.PipelineWaitMs?.ToString() ?? "") : "");
            SelectComboValue(CmbCustLaneCore, Has(nameof(CustomOverrides.LaneCore)) ? (loaded.LaneCore ? "1" : "0") : "");
            SelectComboValue(CmbCustCbv, Has(nameof(CustomOverrides.ExperimentalCbv)) ? (loaded.ExperimentalCbv ? "1" : "0") : "");
            TxtCustLodScale.Text = Has(nameof(CustomOverrides.LodScale)) ? (loaded.LodScale ?? "") : "";
            SelectComboValue(CmbCustTestVram, Has(nameof(CustomOverrides.TestVramBudgetMb)) ? (loaded.TestVramBudgetMb?.ToString() ?? "") : "");
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void SyncCustomControlsToProfile(LauncherPrefs prefs)
    {
        var env = ComputeSelectedProfileEnv(prefs);

        _loadingUi = true;
        try
        {
            UpdateCustomAutoLabels(env);
            SelectComboValue(CmbCustVsync, "");
            SelectComboValue(CmbCustTearing, "");
            SelectComboValue(CmbCustHudless, "");
            SelectComboValue(CmbCustAntiLag2, "");
            SelectComboValue(CmbCustWaitable, "");
            SelectComboValue(CmbCustCorner, "");
            SelectComboValue(CmbCustFilePhys, "auto");
            SelectComboValue(CmbCustKeepFree, "");
            SelectComboValue(CmbCustPipeWorkers, "");
            SelectComboValue(CmbCustThinThreads, "");
            SelectComboValue(CmbCustJoinParts, "");
            SelectComboValue(CmbCustSubmit, "");
            SelectComboValue(CmbCustHelperPrio, "");
            SelectComboValue(CmbCustPortDesc, "");
            SelectComboValue(CmbCustTightAlign, "");
            SelectComboValue(CmbCustEnhancedBarriers, "");
            SelectComboValue(CmbCustConstRing, "");
            SelectComboValue(CmbCustRootFirst, "");
            SelectComboValue(CmbCustWaveRange, "");
            SelectComboValue(CmbCustHelperWaves, "");
            SelectComboValue(CmbCustHeapRecheck, "");
            SelectComboValue(CmbCustPipeWait, "");
            SelectComboValue(CmbCustLaneCore, "");
            SelectComboValue(CmbCustCbv, "");
            TxtCustLodScale.Text = "";
            SelectComboValue(CmbCustTestVram, "");
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void RefreshEffectiveEnvPreview()
    {
        if (TxtEnvPreview == null) return;
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var prefs = CurrentPrefs();
        var plan = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, prefs, CurrentCustom(), _hw, testVariables: _testVars);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"\"{ProcessRunner.RuntimeExePath(_rootDir)}\" run --console {plan.Console} \"{resolvedExe}\" --execute");
        sb.AppendLine();

        if (!_previewFullEnv)
        {
            var baseline = ComputeSelectedProfileEnv(prefs);
            var diff = RunCardWriter.Diff(baseline, plan.Env);
            if (diff.Count == 0)
            {
                int pIdx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);
                var profileTitle = Strings.GetOrFallback($"Profile_{EnvCatalog.Profiles[pIdx].Key}_Title", EnvCatalog.Profiles[pIdx].Title);
                sb.AppendLine(Strings.Get("Settings_PreviewNoDiff", profileTitle));
            }
            else
            {
                foreach (var kv in diff)
                    sb.AppendLine($"{kv.Key}={kv.Value}");
            }
        }
        else
        {
            foreach (var kv in plan.Env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"{kv.Key}={kv.Value}");
        }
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
            ApplyCustomToControls(loaded);
            SaveCustomQuietly();
            RefreshCustomDiffIndicators();
            UpdateHomeSummary();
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
        SyncCustomControlsToProfile(CurrentPrefs());
        RefreshUserPresetsCombo();
        SaveCustomQuietly();
        RefreshCustomDiffIndicators();
        UpdateHomeSummary();
        RefreshEffectiveEnvPreview();
        if (IsLoaded) RefreshPreflight();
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
            RefreshPreflight();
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
            RefreshPreflight();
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
        UpdateSmokeNotices();
    }

    private void SmokeExtra_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingUi) return;
        UpdateSmokeNotices();
    }

    private void UpdateSmokeNotices()
    {
        var a = SmokeConfig(CmbSmokeProfileA, ChkSmokeFrameGenA, TxtSmokeExtraA);
        var b = SmokeConfig(CmbSmokeProfileB, ChkSmokeFrameGenB, TxtSmokeExtraB);
        TxtSmokeFgNotice.Visibility = AbRunner.FrameGenDiffers(a, b) ? Visibility.Visible : Visibility.Collapsed;
        TxtSmokeShaderNotice.Visibility = SmokePresets.ShaderCacheKeysDiffer(TxtSmokeExtraA.Text, TxtSmokeExtraB.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void CmbSmokeScenario_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        var key = ComboValue(CmbSmokeScenario, "");
        var scenario = SmokePresets.All.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
        if (scenario == null) return;
        if (scenario.UsesCurrentSettings)
        {
            ApplyCurrentSettingsToSmokeB();
            return;
        }
        if (scenario.Key == "manual") return;

        int idxA = Math.Max(0, Array.FindIndex(EnvCatalog.Profiles, p => p.Key.Equals(scenario.ProfileA, StringComparison.OrdinalIgnoreCase)));
        int idxB = Math.Max(0, Array.FindIndex(EnvCatalog.Profiles, p => p.Key.Equals(scenario.ProfileB, StringComparison.OrdinalIgnoreCase)));

        _loadingUi = true;
        try
        {
            CmbSmokeProfileA.SelectedIndex = idxA;
            ChkSmokeFrameGenA.IsChecked = scenario.FrameGenA;
            TxtSmokeExtraA.Text = scenario.ExtraA;
            CmbSmokeProfileB.SelectedIndex = idxB;
            ChkSmokeFrameGenB.IsChecked = scenario.FrameGenB;
            TxtSmokeExtraB.Text = scenario.ExtraB;
        }
        finally
        {
            _loadingUi = false;
        }
        UpdateSmokeNotices();
    }

    private void BtnSmokeUseCurrent_Click(object sender, RoutedEventArgs e) => ApplyCurrentSettingsToSmokeB();

    private void ApplyCurrentSettingsToSmokeB()
    {
        var prefs = CurrentPrefs();
        var resolvedExe = ConfigStore.ResolveGameExeInput(TxtHomeGameExe.Text);
        var gameDir = File.Exists(resolvedExe) ? (Path.GetDirectoryName(resolvedExe) ?? "") : "";
        var baseline = EnvCatalog.ResolveProfileBaseline(_rootDir, gameDir, prefs, _hw, allowResolutionMod: false);
        var effective = EnvCatalog.ResolveLaunchPlan(_rootDir, gameDir, prefs, CurrentCustom(), _hw, allowResolutionMod: false, testVariables: _testVars).Env;

        var diff = RunCardWriter.Diff(baseline, effective)
            .Where(kv => kv.Value != "(unset)")
            .Select(kv => $"{kv.Key}={kv.Value}");
        int idx = Math.Clamp(CmbProfile.SelectedIndex, 0, EnvCatalog.Profiles.Length - 1);

        _loadingUi = true;
        try
        {
            CmbSmokeProfileA.SelectedIndex = idx;
            ChkSmokeFrameGenA.IsChecked = prefs.FrameGen;
            TxtSmokeExtraA.Text = "";
            CmbSmokeProfileB.SelectedIndex = idx;
            ChkSmokeFrameGenB.IsChecked = prefs.FrameGen;
            TxtSmokeExtraB.Text = string.Join(";", diff);
        }
        finally
        {
            _loadingUi = false;
        }
        UpdateSmokeNotices();
    }

    private void RefreshRecentRuns()
    {
        if (ListRecentRuns == null || TxtRecentRunsEmpty == null) return;
        var items = RunHistory.LoadRecent(_rootDir, maxCount: 8);
        ListRecentRuns.ItemsSource = items;
        TxtRecentRunsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnRefreshRecentRuns_Click(object sender, RoutedEventArgs e) => RefreshRecentRuns();

    private void BtnOpenRecentRunFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string folder && Directory.Exists(folder))
            ProcessRunner.OpenInExplorer(folder);
    }

    private void BtnOpenRecentRunLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string logFile && File.Exists(logFile))
            ProcessRunner.OpenInExplorer(logFile, selectFile: true);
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
        RefreshPreflight();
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
            RefreshRecentRuns();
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
