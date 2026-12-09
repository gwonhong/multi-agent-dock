using System.Runtime.InteropServices;
using System.Text;

namespace AgentDock.Core.Launch;

/// <summary>
/// Top-level windows of a workspace's Desktop, found through the process ids from
/// <see cref="InstanceTracker.RunningInstances"/> (Chromium windows: class <c>Chrome_WidgetWin_1</c>, no owner, with a title).
/// </summary>
public static class DesktopWindows
{
    private const string ChromeClass = "Chrome_WidgetWin_1";

    /// <summary>
    /// Main windows of these processes. Hidden ones are included only on request: closing the Desktop window only
    /// hides it (same hwnd, title kept), and showing it from outside leaves Electron believing it is still hidden.
    /// </summary>
    public static List<IntPtr> Find(IReadOnlySet<int> pids, bool includeHidden = false)
    {
        var found = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains((int)pid) || GetWindow(h, GwOwner) != IntPtr.Zero) return true;
            if (ClassOf(h) != ChromeClass || GetWindowTextLengthW(h) == 0) return true;
            if (includeHidden || IsWindowVisible(h)) found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Brings a visible main window to the front (restoring it when minimized). False when every window is hidden
    /// (closed to Desktop's tray): then only Desktop itself may show it, e.g. by launching the workspace again.
    /// </summary>
    public static bool ActivateVisible(IReadOnlySet<int> pids)
    {
        var h = Find(pids).FirstOrDefault();
        if (h == IntPtr.Zero) return false;
        if (IsIconic(h)) ShowWindow(h, SwRestore);
        SetForegroundWindow(h);
        return true;
    }

    /// <summary>
    /// Shows a hidden main window the way Desktop's own tray icon does: posts a left click to the process's Electron
    /// tray host window, then waits briefly for a window to appear and brings it forward. Much faster than launching
    /// the workspace again (~50 ms against ~2 s), but it relies on Electron internals (the host window class, its
    /// callback message WM_APP+1 and the first icon id 3), so false means "fall back to a relaunch".
    /// </summary>
    public static bool ShowViaTray(IReadOnlySet<int> pids, int timeoutMs = 600)
    {
        var host = TrayHost(pids);
        if (host == IntPtr.Zero) return false;

        GetWindowThreadProcessId(host, out var hostPid);
        AllowSetForegroundWindow(hostPid);
        if (!PostMessageW(host, TrayCallback, TrayIconId, WmLButtonDown) || !PostMessageW(host, TrayCallback, TrayIconId, WmLButtonUp))
            return false;

        var deadline = Environment.TickCount64 + timeoutMs;
        do
        {
            var h = Find(pids).FirstOrDefault();
            if (h != IntPtr.Zero)
            {
                SetForegroundWindow(h);
                return true;
            }
            Thread.Sleep(20);
        } while (Environment.TickCount64 < deadline);
        return false;
    }

    /// <summary>
    /// Takes Desktop's own tray icon of these processes off the taskbar, where AgentDock shows the workspace's icon
    /// instead. Windows keeps tray visibility per executable, so every Desktop (the user's own included) shares one
    /// setting; removing the icon here hides only the workspace's. Desktop's tray stays enabled, so closing its
    /// window still only hides it (with the tray disabled in Desktop's settings, closing quits the app), and its
    /// tray host window still answers <see cref="ShowViaTray"/>. Electron adds the icon again only when Explorer
    /// restarts, so this is called on every refresh. True when an icon was removed.
    /// </summary>
    public static bool RemoveTrayIcon(IReadOnlySet<int> pids)
    {
        var host = TrayHost(pids);
        if (host == IntPtr.Zero) return false;
        var data = new NotifyIconData { cbSize = Marshal.SizeOf<NotifyIconData>(), hWnd = host, uID = (uint)TrayIconId };
        return Shell_NotifyIconW(NimDelete, ref data);
    }

    /// <summary>
    /// Asks these Desktop processes to quit the way Windows does at sign-out: WM_QUERYENDSESSION and WM_ENDSESSION
    /// (ENDSESSION_CLOSEAPP) to each Chromium window. Desktop then quits on its own ("Windows session ending
    /// (close-app) - quitting the app"), saving its state. Closing the window would only hide it.
    /// </summary>
    public static void RequestQuit(IReadOnlySet<int> pids)
    {
        var windows = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pids.Contains((int)pid) && ClassOf(h).StartsWith("Chrome_WidgetWin", StringComparison.Ordinal)) windows.Add(h);
            return true;
        }, IntPtr.Zero);
        foreach (var h in windows)
        {
            PostMessageW(h, WmQueryEndSession, IntPtr.Zero, EndSessionCloseApp);
            PostMessageW(h, WmEndSession, 1, EndSessionCloseApp);
        }
    }

    private static IntPtr TrayHost(IReadOnlySet<int> pids)
    {
        var host = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains((int)pid) || ClassOf(h) != TrayHostClass) return true;
            host = h;
            return false;
        }, IntPtr.Zero);
        return host;
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(64);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    private const string TrayHostClass = "Electron_NotifyIconHostWindow";
    private const uint TrayCallback = 0x8000 + 1; // WM_APP + 1
    private static readonly IntPtr TrayIconId = 3, WmLButtonDown = 0x201, WmLButtonUp = 0x202;
    private const uint GwOwner = 4, NimDelete = 2, WmQueryEndSession = 0x11, WmEndSession = 0x16;
    private static readonly IntPtr EndSessionCloseApp = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint msg, ref NotifyIconData data);
    private const int SwRestore = 9;
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);
}
