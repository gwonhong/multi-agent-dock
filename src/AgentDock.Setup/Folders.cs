namespace AgentDock.Setup;

internal static class Folders
{
    // ~11 s in all: long enough for an antivirus scan of a freshly written exe.
    private static readonly int[] Backoff = [150, 300, 600, 1000, 1500, 2000, 2500, 3000];

    /// <summary>Runs an IO action, retrying sharing violations and access denials. Returns the last error, or null.</summary>
    public static Exception? TryIo(string what, Action action, int attempts = 9)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                action();
                if (i > 0) Log.Write($"{what}: ok after {i + 1} attempts");
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Messages are resource keys in the trimmed build; the HRESULT says what happened (0x80070020 sharing violation, 0x80070005 access denied).
                if (i == 0 || i + 1 >= attempts) Log.Write($"{what}: attempt {i + 1} failed: {e.GetType().Name} 0x{e.HResult:X8}: {e.Message}");
                if (i + 1 >= attempts) return e;
                Thread.Sleep(Backoff[Math.Min(i, Backoff.Length - 1)]);
            }
        }
    }

    public static void RetryIo(string what, Action action, int attempts = 9)
    {
        var e = TryIo(what, action, attempts);
        if (e is not null) throw e;
    }

    /// <summary><paramref name="dir"/> + suffix, or + suffix-2, -3… when a leftover with that name cannot be deleted.</summary>
    public static string FreshSibling(string dir, string suffix)
    {
        for (var n = 1; ; n++)
        {
            var candidate = dir + suffix + (n == 1 ? "" : "-" + n);
            DeleteDir(candidate);
            if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
            if (n >= 20) throw new IOException($"{dir}{suffix} 폴더를 만들 수 없습니다.");
        }
    }

    // ---------- restore record: "the previous version is at <old>" while a swap is in progress ----------

    private static string RestoreRecord(string dest) => dest + ".restore";

    /// <summary>Must succeed: without it an interrupted swap could not be undone.</summary>
    public static void WriteRestoreRecord(string dest, string old) =>
        RetryIo("write restore record", () => File.WriteAllText(RestoreRecord(dest), old), attempts: 4);

    /// <summary>Must succeed before old is deleted: a stale record would later "restore" a deleted or outdated folder.</summary>
    public static void ClearRestoreRecord(string dest) =>
        RetryIo("clear restore record", () => File.Delete(RestoreRecord(dest)), attempts: 4);

    /// <summary>
    /// Undoes an update that died half-way, before anything else touches the folders:
    ///   restore record present → the unfinished install goes aside, the recorded previous version comes back
    ///   no record, install folder missing → the newest AgentDock.old* that holds AgentDock.exe comes back
    /// Throws when that is not possible (the folders are in use): installing on top would lose the previous version.
    /// </summary>
    public static void Recover(string dest)
    {
        var record = RestoreRecord(dest);
        if (File.Exists(record))
        {
            var old = File.ReadAllText(record).Trim();
            var valid = old.StartsWith(dest + ".old", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(old, "AgentDock.exe"));
            if (valid)
            {
                Log.Write($"recover: an earlier update was interrupted; restoring {old}");
                if (Directory.Exists(dest))
                {
                    var broken = FreshSibling(dest, ".broken");
                    RetryIo("recover: move unfinished install aside", () => Directory.Move(dest, broken));
                }
                RetryIo("recover: restore previous version", () => Directory.Move(old, dest));
            }
            else
            {
                Log.Write($"recover: stale restore record ({old}) ignored");
            }
            ClearRestoreRecord(dest);
            return;
        }

        if (Directory.Exists(dest)) return;
        var parent = Path.GetDirectoryName(dest)!;
        if (!Directory.Exists(parent)) return;
        var candidate = Directory.EnumerateDirectories(parent, Path.GetFileName(dest) + ".old*")
            .Where(d => File.Exists(Path.Combine(d, "AgentDock.exe")))
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (candidate is null) return;
        Log.Write($"recover: install folder missing; restoring {candidate}");
        RetryIo("recover: restore previous version", () => Directory.Move(candidate, dest));
    }

    /// <summary>Removes AgentDock.old*/.new*/.broken* and *.del-* files left by earlier (failed or in-place) updates. Run after <see cref="Recover"/>.</summary>
    public static void SweepLeftovers(string dest)
    {
        var parent = Path.GetDirectoryName(dest)!;
        var name = Path.GetFileName(dest);
        if (Directory.Exists(parent))
        {
            foreach (var d in Directory.EnumerateDirectories(parent))
            {
                var n = Path.GetFileName(d);
                if (new[] { ".old", ".new", ".broken" }.Any(s => n.StartsWith(name + s, StringComparison.OrdinalIgnoreCase)))
                {
                    DeleteDir(d);
                    Log.Write(Directory.Exists(d) ? $"leftover {d} could not be removed" : $"removed leftover {d}");
                }
            }
        }
        foreach (var f in Files(dest).Where(f => Path.GetExtension(f).StartsWith(".del-", StringComparison.OrdinalIgnoreCase)))
        {
            try { File.Delete(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static IEnumerable<string> Files(string dir)
    {
        if (!Directory.Exists(dir)) return [];
        try { return Directory.GetFiles(dir, "*", SearchOption.AllDirectories); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var d in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, d)));
        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(dst, Path.GetRelativePath(src, f)), overwrite: true);
    }

    /// <summary>Best effort: a leftover is swept at the next install.</summary>
    public static void DeleteDir(string? dir)
    {
        if (dir is null || !Directory.Exists(dir)) return;
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Read-only files (copied from a zip or a share) refuse deletion: clear the flag once and try again.
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (IOException) { }
    }
}
