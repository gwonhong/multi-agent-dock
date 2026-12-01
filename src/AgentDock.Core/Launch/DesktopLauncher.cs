using System.Collections;
using System.Diagnostics;
using AgentDock.Core.Prep;

namespace AgentDock.Core.Launch;

/// <summary>Starts claude-desktop.exe with the workspace environment (F3: CreateProcess passes the block to the MSIX app).</summary>
public sealed class DesktopLauncher
{
    private readonly AgentDockPaths _paths;

    public DesktopLauncher(AgentDockPaths paths) => _paths = paths;

    /// <summary>
    /// Variables inherited from whoever started us that must not reach a workspace instance
    /// (e.g. when launched from a Claude Code terminal or with another tool's ANTHROPIC_* set).
    /// </summary>
    public static bool IsScrubbed(string key) =>
        key.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_USER_DATA_DIR", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_AGENT_SDK_VERSION", StringComparison.OrdinalIgnoreCase);

    public static Dictionary<string, string> BuildEnvironment(IDictionary parent, PreparedWorkspace prepared)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in parent)
        {
            var k = (string)e.Key;
            if (!IsScrubbed(k)) env[k] = e.Value as string ?? "";
        }
        foreach (var (k, v) in prepared.Env) env[k] = v;
        return env;
    }

    public Process Start(PreparedWorkspace prepared)
    {
        var exe = _paths.DesktopAlias;
        if (!File.Exists(exe))
            throw new FileNotFoundException("Claude Desktop(App Execution Alias)를 찾을 수 없습니다. Microsoft Store 버전을 설치하세요.", exe);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = prepared.WorkspaceDir,
        };
        psi.Environment.Clear();
        foreach (var (k, v) in BuildEnvironment(Environment.GetEnvironmentVariables(), prepared)) psi.Environment[k] = v;
        return Process.Start(psi) ?? throw new InvalidOperationException("Desktop 프로세스를 시작하지 못했습니다.");
    }
}
