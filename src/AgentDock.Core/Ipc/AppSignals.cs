namespace AgentDock.Core.Ipc;

/// <summary>
/// Named kernel objects shared by the settings app (AgentDock.App) and the gateway tray.
/// The app owns them; anyone else only opens and signals them.
/// </summary>
public static class AppSignals
{
    /// <summary>Held by the running settings app: a second instance hands off to it and exits.</summary>
    public static string MutexName => @"Local\AgentDock.App." + Environment.UserName;

    /// <summary>Set to bring the running settings app's window to the front.</summary>
    public static string ShowEventName => @"Local\AgentDock.App.Show." + Environment.UserName;

    /// <summary>Set to make the running settings app exit (the tray's "종료").</summary>
    public static string QuitEventName => @"Local\AgentDock.App.Quit." + Environment.UserName;

    /// <summary>Signals a named event if the app has created it. Returns false when no app is running.</summary>
    public static bool Signal(string eventName)
    {
        if (!EventWaitHandle.TryOpenExisting(eventName, out var handle)) return false;
        using (handle) return handle.Set();
    }
}
