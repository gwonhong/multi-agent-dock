using System.Diagnostics;

namespace AgentDock.Setup;

/// <summary>
/// AgentDock processes started from the install folder (or from a .old/.new folder left by an earlier update):
/// the gateway (AgentDock.exe serve), shortcut launches (AgentDock.exe launch) and the app (AgentDock.App.exe).
/// Workspace Desktop windows are not ours and never touched: they run from the Store package.
/// </summary>
internal sealed class RunningInstances(string dest)
{
    private static readonly string[] Names = ["AgentDock", "AgentDock.App"];

    /// <summary>True once a gateway was stopped, so the installer starts it again afterwards.</summary>
    public bool GatewayStopped { get; private set; }

    private bool IsOurPath(string? path) =>
        path is not null && (
            path.StartsWith(dest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(dest + ".old", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(dest + ".new", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(dest + ".broken", StringComparison.OrdinalIgnoreCase));

    private static string? PathOf(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch (Exception) { return null; } // exited, or elevated (access denied)
    }

    public bool IsOurs(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return IsOurPath(PathOf(p)) ||
                   // An elevated AgentDock hides its path; by name it is most likely ours.
                   (PathOf(p) is null && Names.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase));
        }
        catch (ArgumentException) { return false; } // gone
    }

    /// <summary>
    /// Stops every AgentDock process of this install (dest, and .old/.new folders of earlier runs).
    /// Returns the ones still running afterwards ("name (PID n)"); empty when all are gone.
    /// </summary>
    public List<string> StopAll()
    {
        var gateways = Find("AgentDock");
        var apps = Find("AgentDock.App");
        if (gateways.Count + apps.Count > 0)
            Log.Write($"stopping {gateways.Count} AgentDock.exe and {apps.Count} AgentDock.App.exe process(es)");

        try
        {
            if (gateways.Count > 0)
            {
                // Graceful first: the gateway finishes in-flight requests on "stop". Sent over its pipe rather than by
                // running the installed AgentDock.exe: that is the old version, and it may be the very thing that is broken.
                GatewayStopped = true;
                Log.Write(GatewayPipe.Stop() ? "asked the gateway to stop" : "gateway pipe did not answer");
            }

            // The app only hides on window close; its quit event makes it exit and take its tray icon along.
            if (apps.Count > 0) Log.Write(AppQuit.Signal() ? "asked the app to quit" : "app quit event not found");

            var survivors = new List<string>();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            foreach (var p in gateways.Concat(apps))
            {
                var left = deadline - DateTime.UtcNow;
                try
                {
                    if (p.HasExited || (left > TimeSpan.Zero && p.WaitForExit(left))) continue;
                }
                catch (Exception) { continue; }
                if (!Kill(p)) survivors.Add($"{p.ProcessName} (PID {p.Id})");
            }
            return survivors;
        }
        finally
        {
            foreach (var p in gateways.Concat(apps)) p.Dispose();
        }
    }

    /// <summary>Stops one process Restart Manager found holding a file. False when it would not die (e.g. elevated).</summary>
    public bool Stop(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.ProcessName.Equals("AgentDock", StringComparison.OrdinalIgnoreCase)) GatewayStopped = true;
            return Kill(p);
        }
        catch (ArgumentException) { return true; } // gone
    }

    private static bool Kill(Process p)
    {
        try
        {
            Log.Write($"killing {p.ProcessName}#{p.Id}");
            p.Kill(entireProcessTree: true);
            if (p.WaitForExit(5_000)) return true;
            Log.Write($"{p.ProcessName}#{p.Id} still running 5 s after kill");
            return false;
        }
        catch (Exception e)
        {
            try
            {
                if (p.HasExited) return true; // exited on its own meanwhile
            }
            catch (Exception) { }
            Log.Write($"could not stop {p.ProcessName}#{p.Id}: {e.GetType().Name} 0x{e.HResult:X8}: {e.Message}");
            return false;
        }
    }

    private List<Process> Find(string name)
    {
        var mine = new List<Process>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            if (p.Id != Environment.ProcessId && IsOurPath(PathOf(p))) mine.Add(p);
            else p.Dispose();
        }
        return mine;
    }
}

/// <summary>
/// The app's quit event (same name as AgentDock.Core.Ipc.AppSignals.QuitEventName; setup does not reference Core).
/// </summary>
internal static class AppQuit
{
    public static bool Signal()
    {
        if (!EventWaitHandle.TryOpenExisting(@"Local\AgentDock.App.Quit." + Environment.UserName, out var handle)) return false;
        using (handle) return handle.Set();
    }
}

/// <summary>
/// Client side of the gateway's control pipe (same name and line protocol as AgentDock.Core.Ipc.GatewayPipe;
/// setup does not reference Core, so the name is repeated here and must stay in step with it).
/// </summary>
internal static class GatewayPipe
{
    public static bool Stop()
    {
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", "AgentDock.Gateway." + Environment.UserName,
                System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.CurrentUserOnly);
            pipe.Connect(1500);
            using var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.WriteLine("stop");
            return reader.ReadLine() == "ok";
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
