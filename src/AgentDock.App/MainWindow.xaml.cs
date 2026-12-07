using AgentDock.App.Pages;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentDock.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 820));
        ApplyTheme(AppSettings.Theme);
        // By default closing only hides: the app keeps running in the tray until its "AgentDock 종료".
        AppWindow.Closing += (sender, e) =>
        {
            if (App.Quitting) return;
            e.Cancel = true;
            if (AppSettings.CloseToTray) sender.Hide();
            else ((App)Application.Current).Quit();
        };
        RootFrame.Navigate(typeof(WorkspacesPage));
        Nav.SelectedItem = Nav.MenuItems[0];
    }

    public IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public Frame Frame => RootFrame;

    /// <summary>Content and caption buttons; Default follows the Windows app mode.</summary>
    public void ApplyTheme(ElementTheme theme)
    {
        if (Content is FrameworkElement root) root.RequestedTheme = theme;
        AppWindow.TitleBar.PreferredTheme = theme switch
        {
            ElementTheme.Light => TitleBarTheme.Light,
            ElementTheme.Dark => TitleBarTheme.Dark,
            _ => TitleBarTheme.UseDefaultAppMode,
        };
    }

    public void ShowWorkspaces() => SelectTag("workspaces");

    private void SelectTag(string tag)
    {
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
            if ((string)item.Tag == tag) Nav.SelectedItem = item;
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args) =>
        Go(args.IsSettingsSelected ? "settings" : (args.SelectedItem as NavigationViewItem)?.Tag as string);

    // UI Automation "Invoke" (and keyboard) arrives here without necessarily changing the selection.
    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
        {
            Nav.SelectedItem = Nav.SettingsItem;
            Go("settings");
            return;
        }
        var tag = (args.InvokedItemContainer as NavigationViewItem)?.Tag as string;
        if (args.InvokedItemContainer is NavigationViewItem item) Nav.SelectedItem = item;
        Go(tag);
    }

    private void Go(string? tag)
    {
        var page = tag switch
        {
            "providers" => typeof(ProvidersPage),
            "gateway" => typeof(GatewayPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(WorkspacesPage),
        };
        if (RootFrame.CurrentSourcePageType != page) RootFrame.Navigate(page);
    }
}
