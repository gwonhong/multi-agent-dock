using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentDock.Setup;

/// <summary>
/// Which processes hold the given files open, via the Restart Manager (what Explorer uses for "file in use").
/// It sees open files and loaded images, not a folder that is merely some process's current directory.
/// </summary>
internal static class LockFinder
{
    public sealed record Locker(int Pid, string Name, string? Path);

    public static List<Locker> Find(IEnumerable<string> files)
    {
        var list = files.ToArray();
        if (list.Length == 0) return [];
        var key = new StringBuilder(CchRmSessionKey + 1);
        if (RmStartSession(out var session, 0, key) != 0) return [];
        try
        {
            foreach (var chunk in list.Chunk(256))
                if (RmRegisterResources(session, (uint)chunk.Length, chunk, 0, null, 0, null) != 0) return [];

            uint count = 0, reasons = 0;
            var r = RmGetList(session, out var needed, ref count, null, ref reasons);
            if (r == 0 || r != ErrorMoreData) return [];
            var infos = new RmProcessInfo[needed + 8];
            count = (uint)infos.Length;
            if (RmGetList(session, out _, ref count, infos, ref reasons) != 0) return [];

            var result = new List<Locker>();
            foreach (var info in infos.Take((int)count))
            {
                var pid = info.Process.dwProcessId;
                if (pid == Environment.ProcessId || result.Any(l => l.Pid == pid)) continue;
                string? path = null;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    path = p.MainModule?.FileName;
                }
                catch (Exception) { }
                result.Add(new Locker(pid, string.IsNullOrEmpty(info.strAppName) ? System.IO.Path.GetFileName(path) ?? "?" : info.strAppName, path));
            }
            return result;
        }
        catch (Exception e)
        {
            Log.Write("restart manager: " + e.Message);
            return [];
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private const int CchRmSessionKey = 32;
    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, RmUniqueProcess[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RmProcessInfo[]? rgAffectedApps, ref uint lpdwRebootReasons);
}
