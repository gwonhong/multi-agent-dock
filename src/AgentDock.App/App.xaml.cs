using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentDock.Core;
using AgentDock.Core.Ipc;
using AgentDock.Core.Launch;
using AgentDock.Core.Shell;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AgentDock.App;

/// <summary>
/// The app lives in the notification area for the whole sign-in session: it starts with Windows ("--background",
/// no window), and closing the window only hides it. The tray's "AgentDock 종료" (or the installer, through
/// <see cref="AppSignals.QuitEventName"/>) is what ends the process. The gateway is a separate process with its own
/// lifetime; the tray only shows its state and can start or stop it.
/// </summary>
public partial class App : Application
{
    public const string BackgroundArg = StartAtLogin.BackgroundArg;

    private Mutex? _single;
    private TrayIcon? _tray;
    private DispatcherQueue _ui = null!;
    private volatile GatewayState _gateway = GatewayState.Stopped;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log("unhandled: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("unhandled (non-UI thread): " + e.ExceptionObject);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Log($"exit (quitting={Quitting})");
    }

    /// <summary>Shared services (DB migrated on first use).</summary>
    public static WorkspaceService Services { get; } = new(AgentDockPaths.Default);

    /// <summary>The settings window; null until it is first opened.</summary>
    public static MainWindow? MainWindow { get; private set; }

    /// <summary>True once the app is really exiting: the window then closes instead of hiding.</summary>
    public static bool Quitting { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var background = Environment.GetCommandLineArgs().Skip(1).Any(a => a.Equals(BackgroundArg, StringComparison.OrdinalIgnoreCase));

        _single = new Mutex(initiallyOwned: true, AppSignals.MutexName, out var first);
        if (!first)
        {
            // Already running (in the tray). A sign-in start has nothing to add; a shortcut click asks it to show
            // its window, and lets it take the foreground (we got that right from the click).
            if (!background)
            {
                AllowSetForegroundWindow(AsfwAny);
                AppSignals.Signal(AppSignals.ShowEventName);
            }
            _single.Dispose();
            _single = null;
            Exit();
            return;
        }

        _ui = DispatcherQueue.GetForCurrentThread();
        ListenForSignals();
        StartGatewayWatch();
        StartWorkspaceWatch();
        _tray = TrayIcon.TryStart(new TrayIcon.Actions(
            Status: () => _gateway.Lines,
            Workspaces: () => _running.Workspaces,
            ShowWorkspace: ShowWorkspaceWindow,
            EditWorkspace: id => _ui.TryEnqueue(() => EditWorkspace(id)),
            GatewayRunning: () => _gateway.Running,
            OpenApp: () => _ui.TryEnqueue(ShowMainWindow),
            OpenLogs: () => Process.Start(new ProcessStartInfo(AgentDockPaths.Default.LogsDir) { UseShellExecute = true })?.Dispose(),
            StartGateway: StartGateway,
            RunningWorkspaces: () => _gateway.RunningWorkspaces,
            StopGateway: () =>
            {
                _ = GatewayPipe.SendAsync("stop");
                _gateway = GatewayState.Stopped;
            },
            Quit: () => _ui.TryEnqueue(QuitWithWorkspaces)), Log);

        if (!background) ShowMainWindow();
    }

    /// <summary>Creates the window on first use, then brings it back from hidden or minimized.</summary>
    public void ShowMainWindow()
    {
        MainWindow ??= new MainWindow();
        var hwnd = MainWindow.Hwnd;
        MainWindow.AppWindow.Show();
        if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
        MainWindow.Activate();
        SetForegroundWindow(hwnd);
    }

    /// <summary>Opens the AgentDock window on the editor of one workspace.</summary>
    public void EditWorkspace(string id)
    {
        ShowMainWindow();
        MainWindow!.ShowWorkspaces();
        MainWindow.Frame.Navigate(typeof(Pages.WorkspaceEditorPage), id);
    }

    public void Quit()
    {
        if (Quitting) return;
        Quitting = true;
        Log("quit: " + Environment.StackTrace.Split('\n').Skip(2).FirstOrDefault()?.Trim());
        _tray?.Dispose();
        _tray = null;
        Exit();
    }

    /// <summary>
    /// "AgentDock 종료" from the tray: quits the running workspace Desktops too. Each is asked to quit as at sign-out
    /// (it saves and exits by itself); one still running after a few seconds is killed. The installer's quit signal
    /// goes to <see cref="Quit"/> alone, so an update leaves the workspaces running.
    /// </summary>
    private void QuitWithWorkspaces()
    {
        var running = _running.Pids;
        if (running.Count > 0)
        {
            Log($"quit: closing {running.Count} workspace(s)");
            foreach (var pids in running.Values) DesktopWindows.RequestQuit(pids);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            foreach (var pid in running.Values.SelectMany(p => p))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    var left = deadline - DateTime.UtcNow;
                    if (left > TimeSpan.Zero && p.WaitForExit(left)) continue;
                    p.Kill(entireProcessTree: true);
                    Log($"quit: killed Desktop pid {pid}");
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // already gone
                }
            }
        }
        Quit();
    }

    /// <summary>Waits for "show" (a second launch) and "quit" (installer, uninstaller) on a background thread.</summary>
    private void ListenForSignals()
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, AppSignals.ShowEventName);
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, AppSignals.QuitEventName);
        new Thread(() =>
        {
            while (true)
            {
                if (WaitHandle.WaitAny([show, quit]) == 1)
                {
                    _ui.TryEnqueue(Quit);
                    return;
                }
                _ui.TryEnqueue(ShowMainWindow);
            }
        }) { IsBackground = true, Name = "AgentDock.App signals" }.Start();
    }

    // ---------------- running workspaces ----------------

    private sealed record RunningState(IReadOnlyList<TrayIcon.RunningWorkspace> Workspaces, Dictionary<string, HashSet<int>> Pids)
    {
        public static readonly RunningState None = new([], new Dictionary<string, HashSet<int>>());
    }

    private volatile RunningState _running = RunningState.None;

    /// <summary>
    /// Finds running workspace Desktops off the tray thread (WMI takes a moment), for the per-workspace tray icons.
    /// Process ids are kept as well, to find each workspace's window. Desktop's own tray icon of each workspace is
    /// taken off the taskbar, since AgentDock shows the workspace's icon in its place.
    /// </summary>
    private void StartWorkspaceWatch()
    {
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    var pids = Services.Tracker.RunningInstances();
                    var list = new List<TrayIcon.RunningWorkspace>();
                    if (pids.Count > 0)
                    {
                        foreach (var ws in Services.Store.ListWorkspaces().Where(w => pids.ContainsKey(w.Id)))
                        {
                            list.Add(new TrayIcon.RunningWorkspace(ws.Id, ws.Name, Services.Paths.IconPath(ws.Id)));
                            if (DesktopWindows.RemoveTrayIcon(pids[ws.Id])) Log($"removed Desktop's tray icon of {ws.Id}");
                        }
                    }
                    _running = new RunningState(list, pids);
                }
                catch (Exception e)
                {
                    Log("workspace watch: " + e.Message);
                }
                Thread.Sleep(3000);
            }
        }) { IsBackground = true, Name = "AgentDock.App workspace watch" }.Start();
    }

    /// <summary>Brings the workspace's Desktop window forward (called on the tray thread, which holds the foreground right from the click).</summary>
    /// <remarks>
    /// A visible window is brought forward directly. A closed one is only hidden by Desktop, and showing it from
    /// outside leaves Electron out of step (the window then stops answering the tray). So click Desktop's own
    /// tray icon instead (fast), and when that does not work, launch the workspace again: the second instance hands
    /// over to the running Desktop, which shows its own window (about two seconds).
    /// </remarks>
    private void ShowWorkspaceWindow(string id)
    {
        var pids = _running.Pids.GetValueOrDefault(id);
        if (pids is not null && (DesktopWindows.ActivateVisible(pids) || DesktopWindows.ShowViaTray(pids))) return;
        if (pids is not null) Log($"show workspace {id}: tray click did not show a window, launching again");
        try
        {
            var exe = Services.LauncherExe;
            AllowSetForegroundWindow(AsfwAny); // the click gave us the foreground right; pass it on to Desktop
            var psi = new ProcessStartInfo(exe, Shortcuts.LaunchArguments(id)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
            foreach (var k in psi.Environment.Keys.Where(DesktopLauncher.IsScrubbed).ToList()) psi.Environment.Remove(k);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception e)
        {
            Log($"show workspace {id}: " + e.Message);
        }
    }

    // ---------------- gateway ----------------

    private sealed record GatewayState(bool Running, int Port, int RunningWorkspaces)
    {
        public static readonly GatewayState Stopped = new(false, 0, 0);

        public IReadOnlyList<string> Lines => Running
            ? ["게이트웨이 실행 중" + (Port > 0 ? $" · 포트 {Port}" : ""),RunningWorkspaces == 0 ? "실행 중인 워크스페이스 없음" : $"실행 중인 워크스페이스 {RunningWorkspaces}개"]
            : ["게이트웨이 중지됨"];
    }

    /// <summary>Polls the gateway off the tray thread, so the tray menu and tooltip never wait on the pipe.</summary>
    private void StartGatewayWatch()
    {
        new Thread(() =>
        {
            while (true)
            {
                _gateway = ReadGatewayState();
                Thread.Sleep(3000);
            }
        }) { IsBackground = true, Name = "AgentDock.App gateway watch" }.Start();
    }

    private static GatewayState ReadGatewayState()
    {
        var status = GatewayPipe.Send("status", 1000);
        if (status is null) return GatewayState.Stopped;
        try
        {
            using var doc = JsonDocument.Parse(status);
            return new GatewayState(true, doc.RootElement.GetProperty("port").GetInt32(), doc.RootElement.GetProperty("running").GetArrayLength());
        }
        catch (Exception)
        {
            return new GatewayState(true, 0, 0);
        }
    }

    /// <summary>Starts "AgentDock.exe serve" the way a workspace launch does (the gateway keeps itself single-instance).</summary>
    private void StartGateway()
    {
        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "AgentDock.exe");
            var psi = new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
            foreach (var k in psi.Environment.Keys.Where(DesktopLauncher.IsScrubbed).ToList()) psi.Environment.Remove(k);
            Process.Start(psi)?.Dispose();
            _gateway = GatewayState.Stopped with { Running = true }; // optimistic until the next poll
        }
        catch (Exception e)
        {
            Log("start gateway: " + e.Message);
        }
    }

    private static void Log(string line)
    {
        try
        {
            File.AppendAllText(Path.Combine(AgentDockPaths.Default.LogsDir, "app.log"), $"{DateTime.Now:O} {line}{Environment.NewLine}");
        }
        catch { }
    }

    private const int AsfwAny = -1, SwRestore = 9;
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
}
