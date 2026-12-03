using System.Diagnostics;
using System.Runtime.InteropServices;
using AgentDock.Core;
using AgentDock.Core.Data;
using AgentDock.Core.Ipc;
using AgentDock.Core.Launch;
using AgentDock.Core.Prep;
using AgentDock.Gateway;

namespace AgentDock.Host;

/// <summary>
/// AgentDock.exe — the .lnk target and gateway host (no window).
///   launch --id &lt;id&gt;   prepare the workspace, make sure the gateway runs, start Desktop
///   serve              run the gateway (single instance per user)
///   stop               ask a running gateway to exit
///   status             print gateway status (when started from a terminal)
///   register           Start menu + "Apps &amp; features" entry (run by the installer)
///   uninstall [--quiet] remove the program, keep ~/.agent-dock
/// </summary>
internal static class Program
{
    private static FileLog _log = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        var paths = AgentDockPaths.Default;
        paths.EnsureRoot();
        var cmd = args.FirstOrDefault()?.ToLowerInvariant();
        _log = new FileLog(Path.Combine(paths.LogsDir, cmd == "serve" ? "gateway.log" : "launcher.log"));
        try
        {
            return cmd switch
            {
                "launch" => Launch(paths, ArgValue(args, "--id")),
                "serve" => Serve(paths),
                "stop" => Print(GatewayPipe.Send("stop") is null ? "gateway not running" : "stopping"),
                "status" => Print(GatewayPipe.Send("status") ?? "gateway not running"),
                "register" => Installation.Register(),
                "uninstall" => Installation.Uninstall(paths, quiet: args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase))),
                // dev helper: AgentDock.exe make-icon <#rrggbb> <text> <out.ico>
                "make-icon" when args.Length == 4 => MakeIcon(args[1], args[2], args[3]),
                _ => Usage(),
            };
        }
        catch (Exception e)
        {
            _log.Write($"fatal ({cmd ?? "no command"}): " + e);
            // serve has no user in front of it; stop/status are run by scripts and the installer, which read the exit code.
            if (cmd is not ("serve" or "stop" or "status"))
                Native.Message("AgentDock", string.IsNullOrWhiteSpace(e.Message) ? e.ToString() : e.Message, error: true);
            return 1;
        }
    }

    private static string? ArgValue(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int Usage()
    {
        Native.Message("AgentDock", "사용법: AgentDock.exe launch --id <워크스페이스 id> | serve | stop | status", error: false);
        return 2;
    }

    private static int MakeIcon(string color, string text, string output)
    {
        Core.Shell.IconFactory.Badge(color, text, output);
        return 0;
    }

    /// <summary>
    /// Console output for stop/status when run from a terminal. A WinExe usually has no console at all, so a failure
    /// here (no parent console, or System.Console itself failing to load) is logged and otherwise ignored:
    /// the command has already done its work.
    /// </summary>
    private static int Print(string text)
    {
        try
        {
            WriteToParentConsole(text);
        }
        catch (Exception e)
        {
            _log.Write($"console output failed ({text}): " + e);
        }
        return 0;
    }

    // Separate method: System.Console is loaded when this is JIT-compiled, so a missing System.Console.dll
    // throws at the call site in Print, where it is caught.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void WriteToParentConsole(string text)
    {
        Native.AttachParentConsole();
        Console.WriteLine(text);
    }

    // ---------------- launch ----------------

    private static int Launch(AgentDockPaths paths, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return Usage();
        var svc = new WorkspaceService(paths);
        var ws = svc.Store.GetWorkspace(id);
        if (ws is null)
        {
            _log.Write($"launch {id}: workspace not found");
            Native.Message("AgentDock", $"삭제된 워크스페이스입니다 (id: {id}).\n\n이 바로가기는 더 이상 쓸 수 없습니다. AgentDock 앱에서 워크스페이스를 확인하거나 바로가기를 지우세요.", error: true);
            return 3;
        }

        if (string.IsNullOrEmpty(ws.GatewayToken))
        {
            // Sealed on another PC/user: the token is only a local secret, so just mint a new one.
            ws.GatewayToken = Ids.NewToken();
            svc.Store.SaveWorkspace(ws);
            _log.Write($"launch {id}: regenerated gateway token");
        }

        var provider = ws.ProviderId is null ? null : svc.Store.GetProvider(ws.ProviderId);
        var problem = provider is null ? "프로바이더가 지정되지 않았습니다."
            : provider.ApiKeyUnreadable ? $"프로바이더 '{provider.Name}'의 API 키를 이 PC에서 풀 수 없습니다. AgentDock 앱에서 키를 다시 입력하세요."
            : string.IsNullOrEmpty(provider.ApiKey) ? $"프로바이더 '{provider.Name}'에 API 키가 없습니다."
            : null;
        if (problem is not null)
            Native.Message("AgentDock", $"{ws.Name}: {problem}\n\nDesktop은 실행하지만 대화 요청은 실패합니다.", error: false);

        var port = svc.Store.GatewayPort;
        if (!EnsureGateway(port))
        {
            Native.Message("AgentDock", $"게이트웨이를 시작하지 못했습니다. 포트 {port}를 다른 프로그램이 쓰고 있는지 확인하세요.\n로그: {Path.Combine(paths.LogsDir, "gateway.log")}", error: true);
            return 4;
        }

        var prepared = new WorkspacePreparer(paths).Prepare(ws, port);
        foreach (var w in prepared.Warnings) _log.Write($"launch {id}: warning: {w}");

        var p = new DesktopLauncher(paths).Start(prepared);
        svc.Store.MarkLaunched(ws.Id);
        GatewayPipe.Send("launched " + ws.Id);
        _log.Write($"launch {id} ({ws.Name}): desktop pid {p.Id}, mode {ws.ClaudeMode.ToDb()}, gateway {prepared.GatewayBaseUrl}");
        return 0;
    }

    /// <summary>Starts "AgentDock.exe serve" when no gateway answers the pipe, then waits until it does.</summary>
    private static bool EnsureGateway(int port)
    {
        if (GatewayPipe.Send("ping", 800) is not null) return true;
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
        var psi = new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        // The gateway must not inherit anything workspace-specific.
        foreach (var k in psi.Environment.Keys.Where(DesktopLauncher.IsScrubbed).ToList()) psi.Environment.Remove(k);
        var gw = Process.Start(psi);
        _log.Write($"started gateway pid {gw?.Id} (port {port})");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (gw is { HasExited: true } && GatewayPipe.Send("ping", 300) is null) return false;
            if (GatewayPipe.Send("ping", 500) is not null) return true;
            Thread.Sleep(200);
        }
        return false;
    }

    // ---------------- serve ----------------

    private static int Serve(AgentDockPaths paths)
    {
        using var mutex = new Mutex(initiallyOwned: true, GatewayPipe.MutexName, out var created);
        if (!created)
        {
            _log.Write("serve: another gateway is already running");
            return 0;
        }
        new AgentDockDb(paths).Migrate();
        var host = new GatewayHost(paths, diagnostics: _log.Write);
        using var tray = TrayIcon.TryStart(new TrayIcon.Actions(
            Status: () =>
            {
                var n = host.RunningWorkspaces.Count;
                return [$"게이트웨이 실행 중 · 포트 {host.Port}", n == 0 ? "실행 중인 워크스페이스 없음" : $"실행 중인 워크스페이스 {n}개"];
            },
            OpenApp: OpenApp,
            OpenLogs: () => Process.Start(new ProcessStartInfo(paths.LogsDir) { UseShellExecute = true })?.Dispose(),
            RunningWorkspaces: () => host.RunningWorkspaces.Count,
            StopGateway: () =>
            {
                _log.Write("serve: stopped from the tray icon");
                host.Stop();
            }), _log.Write);
        try
        {
            host.RunAsync().GetAwaiter().GetResult();
        }
        catch (IOException e)
        {
            _log.Write($"serve: cannot listen on port {host.Port}: {e.Message}");
            return 5;
        }
        finally
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        return 0;
    }

    private static void OpenApp()
    {
        var app = Path.Combine(AppContext.BaseDirectory, "AgentDock.App.exe");
        if (!File.Exists(app))
        {
            Native.Message("AgentDock", $"AgentDock 앱을 찾을 수 없습니다.\n{app}", error: true);
            return;
        }
        Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory })?.Dispose();
    }
}

internal sealed class FileLog
{
    private readonly string _path;
    private readonly Lock _gate = new();

    public FileLog(string path) => _path = path;

    public void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                var fi = new FileInfo(_path);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024) File.Move(_path, _path + ".1", overwrite: true);
                File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {line}{Environment.NewLine}");
            }
            catch { /* never fail on logging */ }
        }
    }
}

internal static class Native
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    public static void Message(string caption, string text, bool error) =>
        MessageBoxW(IntPtr.Zero, text, caption, error ? 0x10u : 0x40u);

    public static void AttachParentConsole() => AttachConsole(-1);

    /// <summary>Yes/No question; true on Yes.</summary>
    public static bool Confirm(string caption, string text) =>
        MessageBoxW(IntPtr.Zero, text, caption, 0x04u | 0x20u) == 6; // MB_YESNO | MB_ICONQUESTION → IDYES
}
