using AgentDock.App.Pages;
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
        // Closing only hides: the app keeps running in the tray until its "AgentDock 종료".
        AppWindow.Closing += (sender, e) =>
        {
            if (App.Quitting) return;
            e.Cancel = true;
            sender.Hide();
        };
        RootFrame.Navigate(typeof(WorkspacesPage));
        Nav.SelectedItem = Nav.MenuItems[0];
    }

    public IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public Frame Frame => RootFrame;

    public void ShowWorkspaces() => SelectTag("workspaces");

    private void SelectTag(string tag)
    {
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
            if ((string)item.Tag == tag) Nav.SelectedItem = item;
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args) =>
        Go((args.SelectedItem as NavigationViewItem)?.Tag as string);

    // UI Automation "Invoke" (and keyboard) arrives here without necessarily changing the selection.
    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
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
            _ => typeof(WorkspacesPage),
        };
        if (RootFrame.CurrentSourcePageType != page) RootFrame.Navigate(page);
    }
}
