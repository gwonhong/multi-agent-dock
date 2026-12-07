using System.Runtime.InteropServices;

namespace AgentDock.App;

/// <summary>
/// Notification-area icon of the AgentDock app, shown for as long as the app runs (closing the window only hides it).
/// Plain Win32 on its own STA thread, so it works whether or not the XAML window exists.
///   double-click   open the AgentDock window
///   right-click    status (gateway, running workspaces) · open · log folder · start/stop gateway · quit
/// The icon comes back by itself when Explorer restarts (TaskbarCreated).
/// Callbacks run on the tray thread: they must not block for long, and must marshal UI work themselves.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    public sealed record Actions(
        Func<IReadOnlyList<string>> Status,
        Func<bool> GatewayRunning,
        Action OpenApp,
        Action OpenLogs,
        Action StartGateway,
        Func<int> RunningWorkspaces,
        Action StopGateway,
        Action Quit);

    private const uint WmAppTray = 0x8000 + 1, WmAppQuit = 0x8000 + 2;
    private const uint IdOpen = 1, IdLogs = 2, IdGateway = 3, IdQuit = 4;
    private const uint TimerId = 1;

    private readonly Actions _actions;
    private readonly Action<string> _log;
    private readonly WndProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private IntPtr _hwnd;
    private IntPtr _icon;
    private uint _taskbarCreated;
    private bool _added;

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
            SetTimer(_hwnd, (UIntPtr)TimerId, 5_000, IntPtr.Zero); // refresh the tooltip; also retries a failed add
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
                AddOrUpdate();
                return IntPtr.Zero;
            }
            switch (msg)
            {
                case WmAppTray:
                    switch ((uint)(lParam.ToInt64() & 0xFFFF))
                    {
                        case WmContextMenu:
                            ShowMenu();
                            break;
                        case WmLButtonDblClk:
                        case NinKeySelect:
                            _actions.OpenApp();
                            break;
                    }
                    return IntPtr.Zero;
                case WmTimer:
                    AddOrUpdate();
                    return IntPtr.Zero;
                case WmAppQuit:
                    KillTimer(hwnd, (UIntPtr)TimerId);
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
            uID = 1,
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
        var data = new NotifyIconData { cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = _hwnd, uID = 1, szTip = "", szInfo = "", szInfoTitle = "" };
        Shell_NotifyIconW(NimDelete, ref data);
        _added = false;
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        try
        {
            foreach (var line in _actions.Status()) AppendMenuW(menu, MfString | MfGrayed, UIntPtr.Zero, line);
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)IdOpen, "AgentDock 열기");
            AppendMenuW(menu, MfString, (UIntPtr)IdLogs, "로그 폴더 열기");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            var gatewayRunning = _actions.GatewayRunning();
            AppendMenuW(menu, MfString, (UIntPtr)IdGateway, gatewayRunning ? "게이트웨이 종료" : "게이트웨이 시작");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)IdQuit, "AgentDock 종료");
            SetMenuDefaultItem(menu, IdOpen, 0);

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd); // otherwise the menu does not close when clicking elsewhere
            var cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton | TpmNoNotify, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero);

            switch ((uint)cmd)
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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, ref IntPtr large, ref IntPtr small, uint count);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
}
