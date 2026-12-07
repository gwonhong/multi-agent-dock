using System.Diagnostics;
using System.Reflection;
using AgentDock.Core;
using AgentDock.Core.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AgentDock.App.Pages;

public sealed partial class SettingsPage : Page
{
    private static readonly ElementTheme[] Themes = [ElementTheme.Default, ElementTheme.Light, ElementTheme.Dark];
    private bool _loading;

    public SettingsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _loading = true;
        try
        {
            StartAtLoginSwitch.IsOn = StartAtLogin.IsEnabled;
            CloseToTraySwitch.IsOn = AppSettings.CloseToTray;
            ThemeChoice.SelectedIndex = Array.IndexOf(Themes, AppSettings.Theme);
        }
        finally
        {
            _loading = false;
        }

        var version = typeof(SettingsPage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";
        VersionText.Text = $"AgentDock {version}";
        PathsText.Text = $"데이터: {AgentDockPaths.Default.Root}\n설치: {AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)}";
    }

    private void StartAtLogin_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            StartAtLogin.Set(StartAtLoginSwitch.IsOn, Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AgentDock.App.exe"));
        }
        catch (Exception ex)
        {
            _loading = true;
            StartAtLoginSwitch.IsOn = StartAtLogin.IsEnabled;
            _loading = false;
            _ = Ui.MessageAsync(XamlRoot, "설정을 바꾸지 못했습니다", ex.Message);
        }
    }

    private void CloseToTray_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettings.CloseToTray = CloseToTraySwitch.IsOn;
    }

    private void Theme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeChoice.SelectedIndex < 0) return;
        var theme = Themes[ThemeChoice.SelectedIndex];
        AppSettings.Theme = theme;
        App.MainWindow?.ApplyTheme(theme);
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) => Open(AgentDockPaths.Default.Root);
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Open(AgentDockPaths.Default.LogsDir);
    private void OpenInstall_Click(object sender, RoutedEventArgs e) => Open(AppContext.BaseDirectory);

    private static void Open(string dir)
    {
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
    }
}
