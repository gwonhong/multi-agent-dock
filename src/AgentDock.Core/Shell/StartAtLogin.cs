using Microsoft.Win32;

namespace AgentDock.Core.Shell;

/// <summary>
/// "Start AgentDock at sign-in": the app, hidden in the tray (HKCU Run). The user's choice is remembered apart from
/// the Run value, so reinstalling or updating does not turn it back on, and Windows' own Startup apps switch
/// (StartupApproved) counts as off.
/// </summary>
public static class StartAtLogin
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string PrefKey = @"Software\AgentDock";
    private const string ValueName = "AgentDock", PrefName = "StartAtLogin";

    public const string BackgroundArg = "--background";

    public static bool IsEnabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(ValueName) is not string) return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            // First byte 2/6: enabled; odd (3/7): turned off in Settings › Apps › Startup or Task Manager.
            return approved?.GetValue(ValueName) is not byte[] { Length: > 0 } b || (b[0] & 1) == 0;
        }
    }

    public static void Set(bool enabled, string appExe)
    {
        using (var pref = Registry.CurrentUser.CreateSubKey(PrefKey))
            pref.SetValue(PrefName, enabled ? 1 : 0, RegistryValueKind.DWord);
        if (enabled) Write(appExe);
        else Remove();
    }

    /// <summary>Installer: register at sign-in unless the user turned it off before.</summary>
    public static void ApplyOnInstall(string appExe)
    {
        using var pref = Registry.CurrentUser.OpenSubKey(PrefKey);
        if (pref?.GetValue(PrefName) is 0) Remove();
        else Write(appExe);
    }

    /// <summary>Uninstall: drop the Run entry, keep the preference for a later reinstall.</summary>
    public static void Remove()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static void Write(string appExe)
    {
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            run.SetValue(ValueName, $"\"{appExe}\" {BackgroundArg}");
        // Clear a "disabled" mark left by Windows' Startup apps page, or our value stays off.
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
