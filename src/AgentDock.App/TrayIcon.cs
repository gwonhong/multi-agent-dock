using System.Runtime.InteropServices;

namespace AgentDock.App;

/// <summary>
/// Notification-area icons of the AgentDock app, shown for as long as the app runs (closing the window only hides it).
/// Plain Win32 on its own STA thread, so it works whether or not the XAML window exists.
///   AgentDock icon (uID 1)
///     double-click   open the AgentDock window
///     right-click    status (gateway, running workspaces) · running workspaces · open · log folder · gateway · quit
///   one icon per running workspace (uID 100+), with the workspace icon and its name as tooltip
///     double-click   bring that workspace's Desktop window to the front
///     right-click    that workspace (show window, edit) + the AgentDock menu
/// Icons come back by themselves when Explorer restarts (TaskbarCreated).
/// Callbacks run on the tray thread: they must not block for long, and must marshal UI work themselves.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>A workspace whose Desktop is running.</summary>
    public sealed record RunningWorkspace(string Id, string Name, string IconPath);

    public sealed record Actions(
        Func<IReadOnlyList<string>> Status,
        Func<IReadOnlyList<RunningWorkspace>> Workspaces,
        Action<string> ShowWorkspace,
        Action<string> EditWorkspace,
        Func<bool> GatewayRunning,
        Action OpenApp,
        Action OpenLogs,
        Action StartGateway,
        Func<int> RunningWorkspaces,
        Action StopGateway,
        Action Quit);

    private const uint WmAppTray = 0x8000 + 1, WmAppQuit = 0x8000 + 2;
    private const uint IdOpen = 1, IdLogs = 2, IdGateway = 3, IdQuit = 4;
    private const uint TimerId = 1, MainUid = 1, FirstWorkspaceUid = 100;
    // Menu command ids for workspace items: base + index into the menu's workspace list.
    private const uint IdShowWsBase = 1000, IdEditWsBase = 2000;

    private readonly Actions _actions;
    private readonly Action<string> _log;
    private readonly WndProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private IntPtr _hwnd;
    private IntPtr _icon;
    private uint _taskbarCreated;
    private bool _added;

    /// <summary>Workspace icons currently in the notification area (tray thread only).</summary>
    private readonly Dictionary<string, WsIcon> _wsIcons = new(StringComparer.OrdinalIgnoreCase);
    private uint _nextUid = FirstWorkspaceUid;

    private sealed class WsIcon
    {
        public required uint Uid;
        public required string Name;
        public required string IconPath;
        public DateTime IconStamp;
        public IntPtr Icon;
        public bool Added;
    }

    private TrayIcon(Actions actions, Action<string> log)
    {
        _actions = actions;
        _log = log;
        _proc = WindowProc; // kept in a field: the native window calls it for as long as it lives
        _thread = new Thread(Loop) { IsBackground = true, Name = "AgentDock tray" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>Shows the icon. Null (and logged) when that fails: the gateway runs fine without it.</summary>
    public static TrayIcon? TryStart(Actions actions, Action<string> log)
    {
        try
        {
            var tray = new TrayIcon(actions, log);
            tray._thread.Start();
            tray._ready.Wait(TimeSpan.FromSeconds(5));
            return tray;
        }
        catch (Exception e)
        {
            log("tray: " + e.Message);
            return null;
        }
    }

    private void Loop()
    {
        try
        {
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            var hInst = GetModuleHandleW(null);
            const string cls = "AgentDock.GatewayTray";
            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = hInst,
                lpszClassName = cls,
            };
            RegisterClassExW(ref wc);
            // A hidden top-level window (not message-only), so it receives the TaskbarCreated broadcast.
            _hwnd = CreateWindowExW(0, cls, "AgentDock", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx failed: " + Marshal.GetLastWin32Error());

            var large = IntPtr.Zero;
            ExtractIconExW(Environment.ProcessPath ?? "", 0, ref large, ref _icon, 1);
            if (large != IntPtr.Zero) DestroyIcon(large);

            AddOrUpdate();
            SyncWorkspaces();
            SetTimer(_hwnd, (UIntPtr)TimerId, 3_000, IntPtr.Zero); // refresh tooltips and workspace icons; also retries a failed add
        }
        catch (Exception e)
        {
            _log("tray: " + e.Message);
            return;
        }
        finally
        {
            _ready.Set();
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == _taskbarCreated && _taskbarCreated != 0)
            {
                _added = false; // Explorer restarted and forgot every icon
                foreach (var w in _wsIcons.Values) w.Added = false;
                AddOrUpdate();
                SyncWorkspaces();
                return IntPtr.Zero;
            }
            switch (msg)
            {
                case WmAppTray:
                {
                    // NOTIFYICON_VERSION_4: LOWORD(lParam) is the event, HIWORD(lParam) the icon's uID.
                    var uid = (uint)((lParam.ToInt64() >> 16) & 0xFFFF);
                    var wsId = uid == MainUid ? null : _wsIcons.FirstOrDefault(p => p.Value.Uid == uid).Key;
                    switch ((uint)(lParam.ToInt64() & 0xFFFF))
                    {
                        case WmContextMenu:
                            ShowMenu(wsId);
                            break;
                        case WmLButtonDblClk:
                        case NinKeySelect:
                            if (wsId is null) _actions.OpenApp();
                            else _actions.ShowWorkspace(wsId);
                            break;
                    }
                    return IntPtr.Zero;
                }
                case WmTimer:
                    AddOrUpdate();
                    SyncWorkspaces();
                    return IntPtr.Zero;
                case WmAppQuit:
                    KillTimer(hwnd, (UIntPtr)TimerId);
                    foreach (var id in _wsIcons.Keys.ToList()) RemoveWorkspace(id);
                    Remove();
                    DestroyWindow(hwnd);
                    return IntPtr.Zero;
                case WmDestroy:
                    PostQuitMessage(0);
                    return IntPtr.Zero;
            }
        }
        catch (Exception e)
        {
            _log("tray: " + e);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void AddOrUpdate()
    {
        var tip = "AgentDock — " + string.Join(" · ", _actions.Status());
        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = MainUid,
            uFlags = NifMessage | NifIcon | NifTip | NifShowTip,
            uCallbackMessage = WmAppTray,
            hIcon = _icon,
            szTip = tip.Length > 127 ? tip[..127] : tip,
            szInfo = "",
            szInfoTitle = "",
        };
        if (_added && Shell_NotifyIconW(NimModify, ref data)) return;
        _added = Shell_NotifyIconW(NimAdd, ref data);
        if (!_added) return; // Explorer not up yet (sign-in); the timer or TaskbarCreated tries again
        data.uVersion = NotifyIconVersion4;
        Shell_NotifyIconW(NimSetVersion, ref data);
    }

    private void Remove()
    {
        if (!_added) return;
        var data = new NotifyIconData { cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = _hwnd, uID = MainUid, szTip = "", szInfo = "", szInfoTitle = "" };
        Shell_NotifyIconW(NimDelete, ref data);
        _added = false;
    }

    /// <summary>Adds an icon for each newly running workspace, removes those that stopped, picks up renames and new icons.</summary>
    private void SyncWorkspaces()
    {
        IReadOnlyList<RunningWorkspace> running;
        try
        {
            running = _actions.Workspaces();
        }
        catch (Exception e)
        {
            _log("tray workspaces: " + e.Message);
            return;
        }

        foreach (var id in _wsIcons.Keys.Where(id => !running.Any(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).ToList())
            RemoveWorkspace(id);

        foreach (var r in running)
        {
            if (!_wsIcons.TryGetValue(r.Id, out var w))
                _wsIcons[r.Id] = w = new WsIcon { Uid = _nextUid++, Name = r.Name, IconPath = r.IconPath };
            var stamp = File.Exists(r.IconPath) ? File.GetLastWriteTimeUtc(r.IconPath) : default;
            var changed = !w.Added || w.Name != r.Name || w.IconPath != r.IconPath || w.IconStamp != stamp;
            if (!changed) continue;

            if (w.Icon == IntPtr.Zero || w.IconPath != r.IconPath || w.IconStamp != stamp)
            {
                var icon = LoadSmallIcon(r.IconPath);
                if (icon != IntPtr.Zero || w.Icon == IntPtr.Zero)
                {
                    if (w.Icon != IntPtr.Zero && w.Icon != _icon) DestroyIcon(w.Icon);
                    w.Icon = icon != IntPtr.Zero ? icon : _icon; // no .ico yet: fall back to the AgentDock icon
                }
                w.IconStamp = stamp;
            }
            w.Name = r.Name;
            w.IconPath = r.IconPath;

            var tip = r.Name + " — AgentDock";
            var data = new NotifyIconData
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                hWnd = _hwnd,
                uID = w.Uid,
                uFlags = NifMessage | NifIcon | NifTip | NifShowTip,
                uCallbackMessage = WmAppTray,
                hIcon = w.Icon,
                szTip = tip.Length > 127 ? tip[..127] : tip,
                szInfo = "",
                szInfoTitle = "",
            };
            if (w.Added && Shell_NotifyIconW(NimModify, ref data)) continue;
            w.Added = Shell_NotifyIconW(NimAdd, ref data);
            if (!w.Added) continue;
            data.uVersion = NotifyIconVersion4;
            Shell_NotifyIconW(NimSetVersion, ref data);
        }
    }

    private void RemoveWorkspace(string id)
    {
        if (!_wsIcons.Remove(id, out var w)) return;
        if (w.Added)
        {
            var data = new NotifyIconData { cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = _hwnd, uID = w.Uid, szTip = "", szInfo = "", szInfoTitle = "" };
            Shell_NotifyIconW(NimDelete, ref data);
        }
        if (w.Icon != IntPtr.Zero && w.Icon != _icon) DestroyIcon(w.Icon);
    }

    /// <summary>The notification-area size from a multi-size .ico (zero when the file is missing or unreadable).</summary>
    private static IntPtr LoadSmallIcon(string path)
    {
        if (!File.Exists(path)) return IntPtr.Zero;
        var size = GetSystemMetricsForDpi(SmCxSmIcon, GetDpiForSystem());
        return LoadImageW(IntPtr.Zero, path, ImageIcon, size, size, LrLoadFromFile);
    }

    /// <param name="wsId">The workspace whose icon was clicked; null for the AgentDock icon.</param>
    private void ShowMenu(string? wsId)
    {
        var menu = CreatePopupMenu();
        try
        {
            var running = _wsIcons.Select(p => (Id: p.Key, p.Value.Name)).OrderBy(p => p.Name, StringComparer.CurrentCulture).ToList();
            if (wsId is not null && _wsIcons.TryGetValue(wsId, out var clicked))
            {
                var i = running.FindIndex(r => r.Id.Equals(wsId, StringComparison.OrdinalIgnoreCase));
                AppendMenuW(menu, MfString | MfGrayed, UIntPtr.Zero, clicked.Name);
                AppendMenuW(menu, MfString, (UIntPtr)(IdShowWsBase + (uint)i), "창 보기");
                AppendMenuW(menu, MfString, (UIntPtr)(IdEditWsBase + (uint)i), "워크스페이스 편집");
                SetMenuDefaultItem(menu, IdShowWsBase + (uint)i, 0);
                AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            }
            foreach (var line in _actions.Status()) AppendMenuW(menu, MfString | MfGrayed, UIntPtr.Zero, line);
            if (wsId is null && running.Count > 0)
            {
                for (var i = 0; i < running.Count; i++)
                    AppendMenuW(menu, MfString, (UIntPtr)(IdShowWsBase + (uint)i), running[i].Name + " 창 보기");
            }
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)IdOpen, "AgentDock 열기");
            AppendMenuW(menu, MfString, (UIntPtr)IdLogs, "로그 폴더 열기");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            var gatewayRunning = _actions.GatewayRunning();
            AppendMenuW(menu, MfString, (UIntPtr)IdGateway, gatewayRunning ? "게이트웨이 종료" : "게이트웨이 시작");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)IdQuit, running.Count > 0 ? $"AgentDock 종료 (워크스페이스 {running.Count}개도 종료)" : "AgentDock 종료");
            if (wsId is null) SetMenuDefaultItem(menu, IdOpen, 0);

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd); // otherwise the menu does not close when clicking elsewhere
            var cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton | TpmNoNotify, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);

            var c = (uint)cmd;
            if (c >= IdShowWsBase && c < IdShowWsBase + running.Count)
            {
                _actions.ShowWorkspace(running[(int)(c - IdShowWsBase)].Id);
                return;
            }
            if (c >= IdEditWsBase && c < IdEditWsBase + running.Count)
            {
                _actions.EditWorkspace(running[(int)(c - IdEditWsBase)].Id);
                return;
            }
            switch (c)
            {
                case IdOpen:
                    _actions.OpenApp();
                    break;
                case IdLogs:
                    _actions.OpenLogs();
                    break;
                case IdQuit:
                    _actions.Quit();
                    break;
                case IdGateway when !gatewayRunning:
                    _actions.StartGateway();
                    break;
                case IdGateway:
                    var n = _actions.RunningWorkspaces();
                    if (n > 0 && MessageBoxW(_hwnd,
                            $"워크스페이스 Desktop {n}개가 실행 중입니다. 게이트웨이를 종료하면 그 창의 대화 요청은 워크스페이스를 다시 실행할 때까지 실패합니다.\n\n종료할까요?",
                            "AgentDock", 0x04 | 0x30) != 6)
                        break;
                    _actions.StopGateway();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            PostMessageW(_hwnd, WmAppQuit, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(TimeSpan.FromSeconds(3));
        }
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _ready.Dispose();
    }

    // ---------------- Win32 ----------------

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WmDestroy = 0x0002, WmTimer = 0x0113, WmContextMenu = 0x007B, WmLButtonDblClk = 0x0203, NinKeySelect = 0x0401;
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4, NotifyIconVersion4 = 4;
    private const uint NifMessage = 0x01, NifIcon = 0x02, NifTip = 0x04, NifShowTip = 0x80;
    private const uint MfString = 0x0000, MfGrayed = 0x0001, MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002, TpmReturnCmd = 0x0100, TpmNoNotify = 0x0080;
    private const uint ImageIcon = 1, LrLoadFromFile = 0x0010;
    private const int SmCxSmIcon = 49;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Point pt;
        public uint lPrivate;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string lpString);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WndClassEx wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Msg msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hWnd, UIntPtr id);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPos);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hWnd, IntPtr tpm);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr inst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, ref IntPtr large, ref IntPtr small, uint count);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
}
