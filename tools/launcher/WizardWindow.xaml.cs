using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using RedHexLauncher.Services;

namespace RedHexLauncher;

public partial class WizardWindow : Window
{
    private readonly string _rootDir;
    private readonly HardwareReport _hw;
    private bool _runtimeOk;
    private bool _gameOk;

    public string SelectedGameExe { get; private set; } = "";

    public WizardWindow(string rootDir, HardwareReport hw, string currentGameExe)
    {
        InitializeComponent();
        _rootDir = rootDir;
        _hw = hw;

        RefreshRuntimeValidation();

        TxtHwHeadline.Text = hw.BannerHeadline;
        TxtHwDetail.Text = hw.BannerDetail;
        TxtHwHeadline.Foreground = (Brush)FindResource(hw.BannerSeverity switch
        {
            "error" => "StatusError",
            "warn" => "StatusWarn",
            _ => "StatusOk"
        });
        if (!string.IsNullOrEmpty(hw.ExternalLinkUrl))
        {
            BtnExternalFork.Content = hw.ExternalLinkLabel ?? Strings.Get("Common_OpenLink");
            BtnExternalFork.Visibility = Visibility.Visible;
        }

        TxtGameExe.Text = string.IsNullOrWhiteSpace(currentGameExe)
            ? ConfigStore.AutoDetectGameExe(rootDir)
            : currentGameExe;
        ValidateGame();
    }

    private void RefreshRuntimeValidation()
    {
        var rt = ConfigStore.ValidateRuntimeFolder(_rootDir);
        _runtimeOk = rt.Ok;
        TxtRuntimeStatus.Text = rt.Ok
            ? Strings.Get("Wizard_StatusOk", ProcessRunner.RuntimeExePath(_rootDir))
            : $"{rt.Title}\n{rt.Detail}";
        TxtRuntimeStatus.Foreground = (Brush)FindResource(rt.Ok ? "StatusOk" : "StatusError");
        BtnLocateRuntime.Visibility = rt.Ok ? Visibility.Collapsed : Visibility.Visible;
        BtnFinish.IsEnabled = _runtimeOk && _gameOk;
    }

    private void BtnLocateRuntime_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Strings.Get("Home_SelectRuntimeExeTitle"),
            Filter = Strings.Get("Home_RuntimeExeFilter")
        };
        if (dlg.ShowDialog(this) == true)
        {
            ConfigStore.WriteRuntimeExeOverride(_rootDir, dlg.FileName);
            RefreshRuntimeValidation();
            ValidateGame();
        }
    }

    private void TxtGameExe_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ValidateGame();

    private void ValidateGame()
    {
        var resolved = ConfigStore.ResolveGameExeInput(TxtGameExe.Text);
        var res = ConfigStore.ValidateGameExe(resolved, _rootDir);
        _gameOk = res.Ok;
        TxtGameValidation.Text = res.Ok ? Strings.Get("Wizard_StatusOk", res.Detail) : $"{res.Title}\n{res.Detail}";
        TxtGameValidation.Foreground = (Brush)FindResource(res.Ok ? "StatusOk" : "StatusError");
        BtnFinish.IsEnabled = _runtimeOk && _gameOk;
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = Strings.Get("Common_SelectGameExeTitle"),
            Filter = Strings.Get("Common_ExeFileFilter")
        };
        if (dlg.ShowDialog(this) == true)
            TxtGameExe.Text = dlg.FileName;
    }

    private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = Strings.Get("Home_SelectGameFolderTitle")
        };
        if (dlg.ShowDialog(this) == true)
        {
            var info = ConfigStore.ReadTitleInfo(dlg.FolderName);
            if (info != null && System.IO.File.Exists(info.ExeFullPath))
                TxtGameExe.Text = info.ExeFullPath;
            else
                MessageBox.Show(this, Strings.Get("Home_GameFolderInvalid"), "RedHex", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnExternalFork_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_hw.ExternalLinkUrl))
            ProcessRunner.OpenUrl(_hw.ExternalLinkUrl);
    }

    private void BtnFinish_Click(object sender, RoutedEventArgs e)
    {
        SelectedGameExe = ConfigStore.ResolveGameExeInput(TxtGameExe.Text);
        ConfigStore.WriteConfigBat(_rootDir, SelectedGameExe);
        DialogResult = true;
        Close();
    }
}
