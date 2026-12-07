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

    /// <summary>Main windows of these processes: visible ones first, then hidden ones (closed to its own tray).</summary>
    public static List<IntPtr> Find(IReadOnlySet<int> pids)
    {
        var visible = new List<IntPtr>();
        var hidden = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains((int)pid) || GetWindow(h, GwOwner) != IntPtr.Zero) return true;
            if (ClassOf(h) != ChromeClass || GetWindowTextLengthW(h) == 0) return true;
            (IsWindowVisible(h) ? visible : hidden).Add(h);
            return true;
        }, IntPtr.Zero);
        visible.AddRange(hidden);
        return visible;
    }

    /// <summary>Shows, restores and activates the first main window. False when there is none.</summary>
    public static bool Activate(IReadOnlySet<int> pids)
    {
        var h = Find(pids).FirstOrDefault();
        if (h == IntPtr.Zero) return false;
        if (!IsWindowVisible(h)) ShowWindow(h, SwShow);
        if (IsIconic(h)) ShowWindow(h, SwRestore);
        SetForegroundWindow(h);
        return true;
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(64);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    private const uint GwOwner = 4;
    private const int SwShow = 5, SwRestore = 9;
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
}
