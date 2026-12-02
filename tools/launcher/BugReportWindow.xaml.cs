using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RedHexLauncher.Services;

namespace RedHexLauncher;

public partial class BugReportWindow : Window
{
    private readonly string _rootDir;
    private readonly HardwareReport _hw;
    private readonly WaveInfo _wave;
    private readonly LauncherPrefs _prefs;
    private readonly Dictionary<string, string> _appliedEnv;
    private BugReportBundle? _bundle;

    public BugReportWindow(
        string rootDir,
        HardwareReport hw,
        WaveInfo wave,
        LauncherPrefs prefs,
        Dictionary<string, string> appliedEnv)
    {
        InitializeComponent();
        _rootDir = rootDir;
        _hw = hw;
        _wave = wave;
        _prefs = prefs;
        _appliedEnv = appliedEnv;
    }

    private void BtnPickShot_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Strings.Get("BugReport_PickImageTitle"),
            Filter = Strings.Get("BugReport_ImageFileFilter")
        };
        if (dlg.ShowDialog(this) == true)
            TxtScreenshot.Text = dlg.FileName;
    }

    private void BtnBuildPreview_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtWhat.Text))
        {
            MessageBox.Show(this, Strings.Get("BugReport_MissingWhatMessage"), "RedHex",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        double? natFps = double.TryParse(TxtNativeFps.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var nf) ? nf : null;
        double? fgFps = double.TryParse(TxtFgFps.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ff) ? ff : null;
        string repro = (CmbRepro.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "not sure";

        var input = new BugReportInput(
            WhatHappened: TxtWhat.Text.Trim(),
            Scene: TxtScene.Text.Trim(),
            Repro: repro,
            NativeFpsUser: natFps,
            FgFpsUser: fgFps,
            UsedThisLauncher: ChkUsedLauncher.IsChecked == true,
            ScreenshotPath: string.IsNullOrWhiteSpace(TxtScreenshot.Text) ? null : TxtScreenshot.Text.Trim()
        );

        _bundle = LocalZipReportSink.BuildPreview(_rootDir, _hw, _wave, _prefs, _appliedEnv, input);
        TxtRedactionSummary.Text = Strings.Get("BugReport_RemovedPrefix", _bundle.Stats.Summary());
        TxtPreviewJson.Text = _bundle.ReportJson;
        TxtPreviewLog.Text = _bundle.LogExcerpt;

        PanelForm.Visibility = Visibility.Collapsed;
        PanelPreview.Visibility = Visibility.Visible;
        BtnBuildPreview.Visibility = Visibility.Collapsed;
        BtnBack.Visibility = Visibility.Visible;
        BtnSendDisabled.Visibility = Visibility.Visible;
        BtnSaveZip.Visibility = Visibility.Visible;
        BtnSaveZip.Focus();
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        PanelPreview.Visibility = Visibility.Collapsed;
        PanelForm.Visibility = Visibility.Visible;
        BtnBuildPreview.Visibility = Visibility.Visible;
        BtnBack.Visibility = Visibility.Collapsed;
        BtnSendDisabled.Visibility = Visibility.Collapsed;
        BtnSaveZip.Visibility = Visibility.Collapsed;
    }

    private async void BtnSaveZip_Click(object sender, RoutedEventArgs e)
    {
        if (_bundle == null) return;
        var waveLabel = _bundle.WaveNumber.HasValue ? $"Wave{_bundle.WaveNumber}" : "WaveUnknown";
        var defaultName = $"RedHex-bug-{waveLabel}-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        var logsDir = Path.Combine(_rootDir, "logs");
        Directory.CreateDirectory(logsDir);

        var dlg = new SaveFileDialog
        {
            Title = Strings.Get("BugReport_SaveZipTitle"),
            InitialDirectory = logsDir,
            FileName = defaultName,
            Filter = Strings.Get("BugReport_ZipFileFilter")
        };
        if (dlg.ShowDialog(this) != true) return;

        var sink = new LocalZipReportSink();
        var saved = await sink.ExportAsync(_bundle, dlg.FileName);
        ProcessRunner.OpenInExplorer(saved, selectFile: true);
        MessageBox.Show(
            this,
            Strings.Get("BugReport_SavedMessage", saved),
            "RedHex",
            MessageBoxButton.OK,
            MessageBoxImage.Information
        );
        Close();
    }
}
