param(
    [Parameter(Mandatory)][string]$WorkspaceId,
    [string]$IconPath,
    [string]$Aumid,
    [switch]$Inspect
)
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class WinIcon
{
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr h, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore ps);

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        int GetCount(out uint c);
        int GetAt(uint i, out PropertyKey k);
        int GetValue(ref PropertyKey k, out PropVariant v);
        int SetValue(ref PropertyKey k, ref PropVariant v);
        int Commit();
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct PropertyKey { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Explicit)]
    struct PropVariant { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr p; }
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant v);

    static PropertyKey AumidKey = new PropertyKey { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };

    public static List<IntPtr> TopWindows(HashSet<uint> pids)
    {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pids.Contains(pid) && IsWindowVisible(h) && GetWindow(h, 4 /*GW_OWNER*/) == IntPtr.Zero) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string Describe(IntPtr h)
    {
        var t = new StringBuilder(256); GetWindowText(h, t, 256);
        var c = new StringBuilder(256); GetClassName(h, c, 256);
        IntPtr big = SendMessage(h, 0x7F /*WM_GETICON*/, (IntPtr)1, IntPtr.Zero);
        IntPtr small = SendMessage(h, 0x7F, IntPtr.Zero, IntPtr.Zero);
        return string.Format("0x{0:X} class={1} title='{2}' bigIcon=0x{3:X} smallIcon=0x{4:X} aumid={5}", (long)h, c, t, (long)big, (long)small, GetAumid(h) ?? "(none)");
    }

    public static string SetIcon(IntPtr h, string ico)
    {
        IntPtr big = LoadImage(IntPtr.Zero, ico, 1, GetSystemMetrics(11), GetSystemMetrics(12), 0x10);
        IntPtr small = LoadImage(IntPtr.Zero, ico, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x10);
        if (big == IntPtr.Zero || small == IntPtr.Zero) return "LoadImage failed: " + Marshal.GetLastWin32Error();
        SendMessage(h, 0x80 /*WM_SETICON*/, (IntPtr)1, big);
        SendMessage(h, 0x80, IntPtr.Zero, small);
        return string.Format("set big=0x{0:X} small=0x{1:X}", (long)big, (long)small);
    }

    static IPropertyStore Store(IntPtr h)
    {
        var iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        IPropertyStore ps; int hr = SHGetPropertyStoreForWindow(h, ref iid, out ps);
        if (hr != 0) throw new COMException("SHGetPropertyStoreForWindow", hr);
        return ps;
    }

    public static string GetAumid(IntPtr h)
    {
        try {
            var ps = Store(h); var k = AumidKey; PropVariant v;
            ps.GetValue(ref k, out v);
            string s = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : null;
            PropVariantClear(ref v); Marshal.ReleaseComObject(ps);
            return s;
        } catch (Exception e) { return "err:" + e.Message; }
    }

    public static string SetAumid(IntPtr h, string id)
    {
        var ps = Store(h); var k = AumidKey;
        var v = new PropVariant { vt = 31, p = Marshal.StringToCoTaskMemUni(id) };
        int hr = ps.SetValue(ref k, ref v);
        PropVariantClear(ref v); Marshal.ReleaseComObject(ps);
        return "SetValue hr=0x" + hr.ToString("X");
    }
}
'@

$dir = Join-Path $env:USERPROFILE ".agent-dock\workspaces\$WorkspaceId\local\Claude-3p"
$pids = [System.Collections.Generic.HashSet[uint32]]::new()
Get-CimInstance Win32_Process -Filter "Name='claude.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($dir, [StringComparison]::OrdinalIgnoreCase) -ge 0 } |
    ForEach-Object { [void]$pids.Add([uint32]$_.ProcessId); [void]$pids.Add([uint32]$_.ParentProcessId) }
"pids: $($pids -join ', ')"
$wins = [WinIcon]::TopWindows($pids)
if ($wins.Count -eq 0) { "no visible top-level windows"; return }
foreach ($h in $wins) {
    "before: " + [WinIcon]::Describe($h)
    if ($Inspect) { continue }
    if ($Aumid) { "aumid: " + [WinIcon]::SetAumid($h, $Aumid) }
    if ($IconPath) { "icon: " + [WinIcon]::SetIcon($h, $IconPath) }
    "after:  " + [WinIcon]::Describe($h)
}
