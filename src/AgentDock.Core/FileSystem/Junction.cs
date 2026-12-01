using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentDock.Core.FileSystem;

/// <summary>
/// NTFS directory junctions (mount-point reparse points). Unlike symlinks they need neither admin rights nor
/// developer mode (4.2 "링크 제약").
/// </summary>
public static class Junction
{
    public enum Outcome { AlreadyCorrect, Created, Replaced, MovedAsideAndCreated }

    /// <summary>
    /// Makes <paramref name="link"/> a junction to <paramref name="target"/> (idempotent).
    /// A wrong junction is replaced. A real directory is removed when empty, otherwise renamed to
    /// "&lt;name&gt;.agentdock-bak-&lt;time&gt;" so nothing is ever lost.
    /// </summary>
    public static Outcome Ensure(string link, string target, bool createTarget = true)
    {
        link = Path.GetFullPath(link);
        target = Path.GetFullPath(target);
        if (createTarget) Directory.CreateDirectory(target);
        else if (!Directory.Exists(target)) throw new DirectoryNotFoundException(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);

        var outcome = Outcome.Created;
        if (File.Exists(link))
        {
            File.Move(link, BackupName(link));
            outcome = Outcome.MovedAsideAndCreated;
        }
        else if (Directory.Exists(link))
        {
            var info = new DirectoryInfo(link);
            if (info.LinkTarget is not null)
            {
                if (SamePath(GetTarget(link), target)) return Outcome.AlreadyCorrect;
                Directory.Delete(link); // removes the reparse point only, never the target's content
                outcome = Outcome.Replaced;
            }
            else if (!info.EnumerateFileSystemInfos().Any())
            {
                Directory.Delete(link);
                outcome = Outcome.Replaced;
            }
            else
            {
                Directory.Move(link, BackupName(link));
                outcome = Outcome.MovedAsideAndCreated;
            }
        }
        Create(link, target);
        return outcome;
    }

    public static bool IsJunction(string path) =>
        Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null;

    public static string? GetTarget(string path)
    {
        var t = new DirectoryInfo(path).LinkTarget;
        if (t is null) return null;
        if (t.StartsWith(@"\??\", StringComparison.Ordinal)) t = t[4..];
        return Path.GetFullPath(t);
    }

    public static bool SamePath(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string BackupName(string link) => $"{link}.agentdock-bak-{DateTime.Now:yyyyMMdd-HHmmss}";

    // ---- native ----

    private const uint GenericWrite = 0x40000000;
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint IoReparseTagMountPoint = 0xA0000003;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

    private static void Create(string link, string target)
    {
        Directory.CreateDirectory(link);
        try
        {
            var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
            var print = Encoding.Unicode.GetBytes(target);
            // REPARSE_DATA_BUFFER (MountPointReparseBuffer)
            var pathBufferLength = substitute.Length + 2 + print.Length + 2;
            var dataLength = 8 + pathBufferLength;
            var buf = new byte[8 + dataLength];
            BitConverter.GetBytes(IoReparseTagMountPoint).CopyTo(buf, 0);
            BitConverter.GetBytes((ushort)dataLength).CopyTo(buf, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(buf, 8);                              // SubstituteNameOffset
            BitConverter.GetBytes((ushort)substitute.Length).CopyTo(buf, 10);             // SubstituteNameLength
            BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(buf, 12);       // PrintNameOffset
            BitConverter.GetBytes((ushort)print.Length).CopyTo(buf, 14);                  // PrintNameLength
            substitute.CopyTo(buf, 16);
            print.CopyTo(buf, 16 + substitute.Length + 2);

            using var h = CreateFileW(link, GenericWrite, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), $"open {link}");
            if (!DeviceIoControl(h, FsctlSetReparsePoint, buf, buf.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"junction {link} -> {target}");
        }
        catch
        {
            try { Directory.Delete(link); } catch { /* best effort */ }
            throw;
        }
    }
}
