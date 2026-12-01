namespace AgentDock.Core;

/// <summary>
/// All locations AgentDock touches. Production uses <see cref="Default"/>; tests build their own with temp roots.
/// </summary>
public sealed class AgentDockPaths
{
    public const string HomeOverrideEnv = "AGENTDOCK_HOME";
    public const string UserClaudeOverrideEnv = "AGENTDOCK_USER_CLAUDE";

    public AgentDockPaths(string root, string userClaudeDir, string realLocalAppData)
    {
        Root = Path.GetFullPath(root);
        UserClaudeDir = Path.GetFullPath(userClaudeDir);
        RealLocalAppData = Path.GetFullPath(realLocalAppData);
    }

    /// <summary>~/.agent-dock (or <c>AGENTDOCK_HOME</c>).</summary>
    public string Root { get; }

    /// <summary>The user's own ~/.claude (or <c>AGENTDOCK_USER_CLAUDE</c>).</summary>
    public string UserClaudeDir { get; }

    /// <summary>
    /// The real %LOCALAPPDATA%, resolved from the shell folder and never from an inherited LOCALAPPDATA
    /// (a launcher started from inside a workspace would otherwise see the redirected one).
    /// </summary>
    public string RealLocalAppData { get; }

    public string Database => Path.Combine(Root, "agentdock.db");
    public string WorkspacesDir => Path.Combine(Root, "workspaces");
    public string IconsDir => Path.Combine(Root, "icons");
    public string LogsDir => Path.Combine(Root, "logs");
    public string BackupsDir => Path.Combine(Root, "backups");

    public string WorkspaceDir(string id) => Path.Combine(WorkspacesDir, id);
    public string WorkspaceLocal(string id) => Path.Combine(WorkspaceDir(id), "local");
    public string WorkspaceUserData(string id) => Path.Combine(WorkspaceLocal(id), "Claude-3p");
    public string WorkspaceClaudeDir(string id) => Path.Combine(WorkspaceDir(id), "claude");
    public string IconPath(string id) => Path.Combine(IconsDir, id + ".ico");

    /// <summary>Shared Cowork VM cache. cowork-svc only opens this real folder (R13).</summary>
    public string SharedVmBundles => Path.Combine(RealLocalAppData, "Claude-3p", "vm_bundles");
    public string RealMicrosoftDir => Path.Combine(RealLocalAppData, "Microsoft");
    public string DesktopAlias => Path.Combine(RealLocalAppData, "Microsoft", "WindowsApps", "claude-desktop.exe");

    /// <summary>Fixed per-user install location so reinstalling keeps existing .lnk files working (2.7).</summary>
    public string InstallDir => Path.Combine(RealLocalAppData, "Programs", "AgentDock");

    public string UserPluginsDir => Path.Combine(UserClaudeDir, "plugins");

    public static AgentDockPaths Default { get; } = CreateDefault();

    private static AgentDockPaths CreateDefault()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var home = Environment.GetEnvironmentVariable(HomeOverrideEnv);
        var userClaude = Environment.GetEnvironmentVariable(UserClaudeOverrideEnv);
        return new AgentDockPaths(
            string.IsNullOrWhiteSpace(home) ? Path.Combine(profile, ".agent-dock") : home,
            string.IsNullOrWhiteSpace(userClaude) ? Path.Combine(profile, ".claude") : userClaude,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
    }

    public void EnsureRoot()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(WorkspacesDir);
        Directory.CreateDirectory(IconsDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(BackupsDir);
    }
}
