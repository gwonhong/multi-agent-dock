using System.Management;
using System.Text.RegularExpressions;

namespace AgentDock.Core.Launch;

/// <summary>
/// Which workspaces have a running Desktop. Desktop restarts itself (new pid) after the first VM download (R9),
/// so track by workspace: every Chromium child carries <c>--user-data-dir=&lt;ws&gt;\local\Claude-3p</c>.
/// </summary>
public sealed partial class InstanceTracker
{
    private readonly AgentDockPaths _paths;

    public InstanceTracker(AgentDockPaths paths) => _paths = paths;

    [GeneratedRegex("--user-data-dir=(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex UserDataDirArg();

    public HashSet<string> RunningWorkspaceIds() => new(RunningInstances().Keys, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Workspace id → the process ids of its Desktop: every child that names the workspace, plus their parents.
    /// The main process (which owns the windows) is started through the app alias without <c>--user-data-dir</c>,
    /// so it only appears here as a parent. Empty when WMI is unavailable.
    /// </summary>
    public Dictionary<string, HashSet<int>> RunningInstances()
    {
        var result = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process WHERE Name = 'claude.exe'");
            foreach (var o in searcher.Get())
            {
                using (o)
                {
                    if (o["CommandLine"] is not string cmd || WorkspaceIdFromCommandLine(cmd) is not { } id) continue;
                    if (!result.TryGetValue(id, out var pids)) result[id] = pids = [];
                    pids.Add(Convert.ToInt32(o["ProcessId"]));
                    pids.Add(Convert.ToInt32(o["ParentProcessId"]));
                }
            }
        }
        catch (ManagementException) { /* WMI unavailable: report nothing rather than fail */ }
        catch (System.Runtime.InteropServices.COMException) { }
        return result;
    }

    internal string? WorkspaceIdFromCommandLine(string commandLine)
    {
        var m = UserDataDirArg().Match(commandLine);
        if (!m.Success) return null;
        var dir = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).TrimEnd('\\', '/');
        var prefix = _paths.WorkspacesDir.TrimEnd('\\') + "\\";
        if (!dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = dir[prefix.Length..].Split('\\');
        return rest.Length == 3 && rest[1].Equals("local", StringComparison.OrdinalIgnoreCase) && rest[2].Equals("Claude-3p", StringComparison.OrdinalIgnoreCase)
            ? rest[0]
            : null;
    }
}
