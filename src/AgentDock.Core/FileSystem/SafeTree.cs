namespace AgentDock.Core.FileSystem;

/// <summary>Directory walking that never follows junctions/symlinks (a workspace links to ~/.claude and the shared VM cache).</summary>
public static class SafeTree
{
    public static long SizeOf(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(dir));
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = d.EnumerateFileSystemInfos().ToList(); }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }
            foreach (var e in entries)
            {
                if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (e is DirectoryInfo sub) stack.Push(sub);
                else if (e is FileInfo f) total += f.Length;
            }
        }
        return total;
    }

    /// <summary>Deletes a tree. Reparse points are unlinked, never descended into.</summary>
    public static void Delete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var root = new DirectoryInfo(dir);
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) { root.Delete(); return; }
        foreach (var e in root.EnumerateFileSystemInfos().ToList())
        {
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (e is DirectoryInfo d) d.Delete(); else e.Delete();
            }
            else if (e is DirectoryInfo sub)
            {
                Delete(sub.FullName);
            }
            else
            {
                if (e.Attributes.HasFlag(FileAttributes.ReadOnly)) e.Attributes &= ~FileAttributes.ReadOnly;
                e.Delete();
            }
        }
        root.Delete();
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }
}
