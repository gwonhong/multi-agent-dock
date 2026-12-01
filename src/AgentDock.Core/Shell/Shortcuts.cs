using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace AgentDock.Core.Shell;

public enum ShortcutLocation { Desktop, StartMenu }

public sealed record ShortcutInfo(string Path, string Target, string Arguments, string IconLocation);

/// <summary>.lnk files via IShellLinkW (2.7). Shortcuts launch by id: <c>AgentDock.exe launch --id &lt;id&gt;</c>.</summary>
public static class Shortcuts
{
    public static string LaunchArguments(string workspaceId) => $"launch --id {workspaceId}";

    public static string FolderFor(ShortcutLocation location) => location switch
    {
        ShortcutLocation.Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        _ => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AgentDock"),
    };

    public static string SafeFileName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrEmpty(s) ? "Workspace" : s;
    }

    /// <summary>Creates or overwrites "&lt;folder&gt;\&lt;name&gt;.lnk". Returns the path.</summary>
    public static string Create(string folder, string displayName, string launcherExe, string workspaceId, string iconPath)
    {
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, SafeFileName(displayName) + ".lnk");
        Write(path, launcherExe, LaunchArguments(workspaceId), iconPath, $"AgentDock 워크스페이스: {displayName}");
        return path;
    }

    public static void Write(string lnkPath, string target, string arguments, string iconPath, string description)
    {
        var link = (IShellLinkW)new CShellLink();
        try
        {
            link.SetPath(target);
            link.SetArguments(arguments);
            link.SetWorkingDirectory(System.IO.Path.GetDirectoryName(target) ?? "");
            link.SetDescription(description.Length > 250 ? description[..250] : description);
            if (!string.IsNullOrEmpty(iconPath)) link.SetIconLocation(iconPath, 0);
            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
        NotifyChanged(lnkPath);
    }

    public static ShortcutInfo Read(string lnkPath)
    {
        var link = (IShellLinkW)new CShellLink();
        try
        {
            ((IPersistFile)link).Load(lnkPath, 0);
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var target = sb.ToString();
            sb.Clear();
            link.GetArguments(sb, sb.Capacity);
            var args = sb.ToString();
            sb.Clear();
            link.GetIconLocation(sb, sb.Capacity, out _);
            return new ShortcutInfo(lnkPath, target, args, sb.ToString());
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    /// <summary>All shortcuts (desktop + Start menu AgentDock folder, or the given folders) that launch this workspace — even renamed ones.</summary>
    public static List<ShortcutInfo> FindForWorkspace(string workspaceId, IEnumerable<string>? folders = null)
    {
        var expected = LaunchArguments(workspaceId);
        var found = new List<ShortcutInfo>();
        foreach (var folder in folders ?? [FolderFor(ShortcutLocation.Desktop), FolderFor(ShortcutLocation.StartMenu)])
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var lnk in Directory.EnumerateFiles(folder, "*.lnk"))
            {
                try
                {
                    var info = Read(lnk);
                    if (string.Equals(info.Arguments.Trim(), expected, StringComparison.OrdinalIgnoreCase)) found.Add(info);
                }
                catch (COMException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return found;
    }

    /// <summary>Rewrites every existing shortcut of a workspace (icon or launcher path changed).</summary>
    public static int RefreshForWorkspace(string workspaceId, string displayName, string launcherExe, string iconPath, IEnumerable<string>? folders = null)
    {
        var list = FindForWorkspace(workspaceId, folders);
        foreach (var s in list) Write(s.Path, launcherExe, LaunchArguments(workspaceId), iconPath, $"AgentDock 워크스페이스: {displayName}");
        return list.Count;
    }

    public static int DeleteForWorkspace(string workspaceId, IEnumerable<string>? folders = null)
    {
        var list = FindForWorkspace(workspaceId, folders);
        foreach (var s in list) File.Delete(s.Path);
        return list.Count;
    }

    // ---- shell notification so Explorer re-reads the icon ----

    private const int ShcneUpdateItem = 0x00002000;
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfIdList = 0x0000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string? item1, IntPtr item2);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    public static void NotifyChanged(string path) => SHChangeNotify(ShcneUpdateItem, ShcnfPathW, path, IntPtr.Zero);

    /// <summary>Asks Explorer to drop cached icons (used after an icon file is rewritten in place).</summary>
    public static void NotifyIconsChanged() => SHChangeNotify(ShcneAssocChanged, ShcnfIdList, IntPtr.Zero, IntPtr.Zero);

    // ---- COM ----

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
