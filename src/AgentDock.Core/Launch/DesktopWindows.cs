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
        var host = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains((int)pid) || ClassOf(h) != TrayHostClass) return true;
            host = h;
            return false;
        }, IntPtr.Zero);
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
    private const uint GwOwner = 4;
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
