using System.Windows;
using RedHexLauncher.Services;

namespace RedHexLauncher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        var rootDir = ConfigStore.FindRootDir();
        var lang = ConfigStore.ReadLanguagePref(rootDir);
        Strings.ApplyLanguage(lang);

        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
