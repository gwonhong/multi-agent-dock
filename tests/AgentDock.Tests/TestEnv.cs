using AgentDock.Core;
using AgentDock.Core.FileSystem;

namespace AgentDock.Tests;

/// <summary>An isolated fake world: ~/.agent-dock, ~/.claude and the "real" LOCALAPPDATA all under one temp folder.</summary>
public sealed class TestEnv : IDisposable
{
    public TestEnv()
    {
        Dir = Path.Combine(Path.GetTempPath(), "agentdock-tests", Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Dir);
        var realLocal = Path.Combine(Dir, "RealLocal");
        Directory.CreateDirectory(Path.Combine(realLocal, "Microsoft", "WindowsApps"));
        Paths = new AgentDockPaths(Path.Combine(Dir, "home", ".agent-dock"), Path.Combine(Dir, "home", ".claude"), realLocal);
        Directory.CreateDirectory(Paths.UserClaudeDir);
    }

    public string Dir { get; }
    public AgentDockPaths Paths { get; }

    public void Dispose()
    {
        try { SafeTree.Delete(Dir); } catch { /* leave it for the OS temp cleanup */ }
    }
}
