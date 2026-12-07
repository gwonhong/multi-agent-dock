using Microsoft.UI.Xaml;

namespace AgentDock.App;

/// <summary>App-only preferences, kept in the app_settings table next to the gateway port.</summary>
internal static class AppSettings
{
    private const string ThemeKey = "app.theme", CloseToTrayKey = "app.close_to_tray";

    /// <summary>Default follows Windows; "light" / "dark" force one.</summary>
    public static ElementTheme Theme
    {
        get => App.Services.Store.GetSetting(ThemeKey) switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        set => App.Services.Store.SetSetting(ThemeKey, value switch
        {
            ElementTheme.Light => "light",
            ElementTheme.Dark => "dark",
            _ => null,
        });
    }

    /// <summary>True (default): the close button hides the window and the app stays in the tray. False: it quits.</summary>
    public static bool CloseToTray
    {
        get => App.Services.Store.GetSetting(CloseToTrayKey) != "0";
        set => App.Services.Store.SetSetting(CloseToTrayKey, value ? null : "0");
    }
}
