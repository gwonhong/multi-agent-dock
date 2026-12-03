namespace AgentDock.Setup;

/// <summary>
/// Puts the extracted payload (<c>staging</c>) in place of the install folder (<c>dest</c>), in this order:
///   1. swap:     dest → dest.old, staging → dest (both retried with backoff: antivirus and the search indexer
///                hold freshly written files for a few seconds)
///   2. copy:     staging won't rename but dest is free → copy staging into dest
///   3. in place: dest itself won't rename (a terminal or Explorer window open in it, a process we cannot stop)
///                → move each old file aside and copy the new one in; rolled back if any file fails
///   4. ask:      Restart Manager names the processes holding files; ours are stopped, the rest are shown with
///                Retry / Cancel (quiet mode: a few rounds, then exit code 3)
/// The previous version is restored whenever a step fails half-way, so dest is never left missing or mixed.
/// </summary>
internal sealed class Replacer(string dest, string staging, RunningInstances running, bool quiet)
{
    private const int QuietRounds = 4;

    public void Run()
    {
        for (var round = 1; ; round++)
        {
            var failure = TrySwap();
            if (failure is null) return;

            var lockers = LockFinder.Find(Folders.Files(dest).Concat(Folders.Files(staging)));
            Log.Write($"round {round}: swap failed ({failure.GetType().Name}: {failure.Message}); lockers: " +
                      (lockers.Count == 0 ? "none found" : string.Join(", ", lockers.Select(l => $"{l.Name}#{l.Pid} {l.Path}"))));

            // Our own app or gateway that came back (or was missed): stop it and swap again.
            var ours = lockers.Where(l => running.IsOurs(l.Pid)).ToList();
            if (ours.Count > 0)
            {
                var failed = ours.Where(l => !running.Stop(l.Pid)).ToList();
                if (failed.Count == 0 && round <= 3) continue;
            }

            // Never replace files under a running AgentDock: make sure all are gone (or let the user decide).
            Program.StopOrAsk(running, quiet);
            if (Directory.Exists(dest) && TryInPlace()) return;

            var message = Describe(lockers, ours);
            if (quiet)
            {
                if (round >= QuietRounds) throw new FolderLockedException(message, failure);
                Thread.Sleep(3000 * round);
                continue;
            }
            if (!Native.RetryOrCancel(Program.Title, message + "\n\n[다시 시도]를 누르면 다시 설치합니다. [취소]를 누르면 기존 버전을 그대로 둡니다."))
                throw new InstallCancelledException();
            running.StopAll();
        }
    }

    /// <summary>Steps 1–2. Returns null on success, otherwise the error, with dest back as it was.</summary>
    private Exception? TrySwap()
    {
        string? old = null;
        if (Directory.Exists(dest))
        {
            old = Folders.FreshSibling(dest, ".old");
            // Recorded first, so a run that dies from here on is undone by the next one (Folders.Recover).
            Folders.WriteRestoreRecord(dest, old);
            var e = Folders.TryIo("move install → .old", () => Directory.Move(dest, old));
            if (e is not null)
            {
                Folders.ClearRestoreRecord(dest);
                return e;
            }
        }

        var moved = Folders.TryIo("move staging → install", () => Directory.Move(staging, dest));
        if (moved is null)
        {
            Log.Write("swapped folders");
            Folders.ClearRestoreRecord(dest);
            Folders.DeleteDir(old);
            return null;
        }

        // dest is free now; only the staging folder refuses to move. Reading it is enough.
        var copied = Folders.TryIo("copy staging → install", () =>
        {
            Folders.DeleteDir(dest);
            Folders.CopyTree(staging, dest);
        }, attempts: 3);
        if (copied is null)
        {
            Log.Write("copied staging into the install folder");
            Folders.ClearRestoreRecord(dest);
            Folders.DeleteDir(old);
            Folders.DeleteDir(staging);
            return null;
        }

        Restore(old);
        return moved;
    }

    /// <summary>Puts the previous version back after a failed swap.</summary>
    private void Restore(string? old)
    {
        if (old is null)
        {
            Folders.DeleteDir(dest); // fresh install: nothing to restore, drop the partial copy
            return;
        }
        // Only the partial new copy is ever deleted; old stays untouched until it is back in place.
        Folders.DeleteDir(dest);
        var e = Directory.Exists(dest)
            ? Folders.TryIo("restore by copy", () => Folders.CopyTree(old, dest))
            : Folders.TryIo("restore by move", () => Directory.Move(old, dest));
        if (e is null)
        {
            Log.Write("restored the previous version");
            Folders.ClearRestoreRecord(dest);
            Folders.DeleteDir(old);
        }
        else
        {
            // Nothing more to try now. old and the restore record stay, so the next setup run puts old back first.
            Log.Write($"CRITICAL: could not restore {old} → {dest}: {e.Message}");
            throw new FolderLockedException($"설치 폴더를 바꾸지 못했고, 이전 버전도 되돌리지 못했습니다.\n이전 버전은 {old}에 그대로 있습니다.\n\n" +
                                            $"{dest} 폴더를 사용 중인 프로그램을 닫고 설치 파일을 다시 실행하세요. 이전 버전을 먼저 되돌린 뒤 설치합니다.", e);
        }
    }

    /// <summary>Step 3: replace files one by one inside dest. True on success; on failure everything is put back.</summary>
    private bool TryInPlace()
    {
        Log.Write("trying in-place update");
        var stamp = ".del-" + DateTime.Now.ToString("yyyyMMddHHmmss");
        var journal = new List<(string Target, string? Aside)>();
        try
        {
            foreach (var src in Folders.Files(staging))
            {
                var target = Path.Combine(dest, Path.GetRelativePath(staging, src));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string? aside = null;
                if (File.Exists(target))
                {
                    aside = target + stamp;
                    // A file in use can usually still be renamed, even a running exe.
                    Folders.RetryIo("move aside " + target, () => File.Move(target, aside), attempts: 3);
                }
                journal.Add((target, aside));
                Folders.RetryIo("copy " + target, () => File.Copy(src, target, overwrite: true), attempts: 3);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write($"in-place update failed after {journal.Count} file(s): {e.Message}; rolling back");
            foreach (var (target, aside) in Enumerable.Reverse(journal))
            {
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    if (aside is not null) File.Move(aside, target);
                }
                catch (Exception re) when (re is IOException or UnauthorizedAccessException)
                {
                    Log.Write($"rollback: {target}: {re.Message}");
                }
            }
            return false;
        }

        // Files the new version no longer ships, and the moved-aside old ones (leftovers go at the next install).
        var shipped = new HashSet<string>(Folders.Files(staging).Select(f => Path.GetRelativePath(staging, f)), StringComparer.OrdinalIgnoreCase);
        foreach (var f in Folders.Files(dest))
        {
            var rel = Path.GetRelativePath(dest, f);
            if (shipped.Contains(rel)) continue;
            try { File.Delete(f); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* swept next time */ }
        }
        Folders.DeleteDir(staging);
        Log.Write($"in-place update done ({journal.Count} files)");
        return true;
    }

    private string Describe(List<LockFinder.Locker> lockers, List<LockFinder.Locker> ours)
    {
        var text = $"{dest} 폴더의 파일을 다른 프로그램이 사용 중이라 업데이트하지 못했습니다. 기존 버전은 그대로 있습니다.";
        if (lockers.Count > 0)
        {
            text += "\n\n사용 중인 프로그램:\n" + string.Join("\n", lockers.Take(8).Select(l => $" • {l.Name} (PID {l.Pid})"));
            if (lockers.Count > 8) text += $"\n • 외 {lockers.Count - 8}개";
            text += "\n\n이 프로그램을 닫으세요.";
            if (ours.Count > 0)
                text += " AgentDock이 종료되지 않으면 관리자 권한으로 실행됐을 수 있으니 작업 관리자에서 종료하세요.";
        }
        else
        {
            text += "\n\n어떤 프로그램인지 찾지 못했습니다. 이 폴더를 열어 둔 탐색기 창이나 터미널을 닫거나, 백신 검사가 끝나도록 잠시 기다리세요.";
        }
        return text;
    }
}
