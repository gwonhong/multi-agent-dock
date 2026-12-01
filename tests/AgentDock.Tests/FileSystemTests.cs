using AgentDock.Core;
using AgentDock.Core.FileSystem;
using AgentDock.Core.Launch;
using AgentDock.Core.Prep;

namespace AgentDock.Tests;

public class FileSystemTests
{
    [Fact]
    public void Junction_is_idempotent_and_replaces_wrong_target()
    {
        using var env = new TestEnv();
        var a = Path.Combine(env.Dir, "a");
        var b = Path.Combine(env.Dir, "b");
        var link = Path.Combine(env.Dir, "link");
        Assert.Equal(Junction.Outcome.Created, Junction.Ensure(link, a));
        Assert.Equal(Junction.Outcome.AlreadyCorrect, Junction.Ensure(link, a));
        File.WriteAllText(Path.Combine(a, "f.txt"), "x");
        Assert.Equal("x", File.ReadAllText(Path.Combine(link, "f.txt")));
        Assert.Equal(Junction.Outcome.Replaced, Junction.Ensure(link, b));
        Assert.True(Junction.SamePath(b, Junction.GetTarget(link)));
        Assert.True(File.Exists(Path.Combine(a, "f.txt")));
    }

    [Fact]
    public void SafeTree_delete_unlinks_junctions_without_touching_targets()
    {
        using var env = new TestEnv();
        var target = Path.Combine(env.Dir, "precious");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        var tree = Path.Combine(env.Dir, "tree");
        Directory.CreateDirectory(Path.Combine(tree, "sub"));
        File.WriteAllText(Path.Combine(tree, "sub", "x.txt"), "123");
        Junction.Ensure(Path.Combine(tree, "sub", "link"), target);

        Assert.Equal(3, SafeTree.SizeOf(tree)); // the 4-byte file behind the junction is not counted
        SafeTree.Delete(tree);
        Assert.False(Directory.Exists(tree));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    public void Plugin_paths_recorded_through_a_workspace_are_normalized()
    {
        using var env = new TestEnv();
        var plugins = env.Paths.UserPluginsDir;
        Directory.CreateDirectory(plugins);
        var wsPlugins = Path.Combine(env.Paths.WorkspacesDir, "abc12345", "claude", "plugins");
        var goneWs = Path.Combine(env.Paths.WorkspacesDir, "deleted1", "claude", "plugins");
        var installed = new System.Text.Json.Nodes.JsonObject
        {
            ["version"] = 2,
            ["plugins"] = new System.Text.Json.Nodes.JsonObject
            {
                ["a@m"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["installPath"] = Path.Combine(wsPlugins, "cache", "m", "a", "1.0.0"), ["version"] = "1.0.0" }),
                ["b@m"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["installPath"] = Path.Combine(plugins, "cache", "m", "b", "1.0.0") }),
                ["c@m"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["installPath"] = goneWs.Replace('\\', '/') + "/cache/m/c" }),
            },
        };
        JsonFile.WriteAtomic(Path.Combine(plugins, "installed_plugins.json"), installed);
        JsonFile.WriteAtomic(Path.Combine(plugins, "known_marketplaces.json"), new System.Text.Json.Nodes.JsonObject
        {
            ["m"] = new System.Text.Json.Nodes.JsonObject { ["installLocation"] = Path.Combine(wsPlugins.ToUpperInvariant(), "marketplaces", "m") },
        });

        var n = new PluginPathNormalizer(env.Paths);
        Assert.Equal(3, n.NormalizeAll());
        var back = JsonFile.ReadObject(Path.Combine(plugins, "installed_plugins.json"))!;
        Assert.Equal(Path.Combine(plugins, "cache", "m", "a", "1.0.0"), back["plugins"]!["a@m"]![0]!["installPath"]!.GetValue<string>());
        Assert.Equal(Path.Combine(plugins, "cache", "m", "b", "1.0.0"), back["plugins"]!["b@m"]![0]!["installPath"]!.GetValue<string>());
        Assert.Equal(plugins + "/cache/m/c", back["plugins"]!["c@m"]![0]!["installPath"]!.GetValue<string>());
        Assert.Equal("1.0.0", back["plugins"]!["a@m"]![0]!["version"]!.GetValue<string>());
        var km = JsonFile.ReadObject(Path.Combine(plugins, "known_marketplaces.json"))!;
        Assert.Equal(Path.Combine(plugins, "marketplaces", "m"), km["m"]!["installLocation"]!.GetValue<string>());

        Assert.Equal(0, n.NormalizeAll()); // nothing left, file not rewritten
    }

    [Fact]
    public void Plugin_normalizer_leaves_unrelated_paths()
    {
        using var env = new TestEnv();
        var n = new PluginPathNormalizer(env.Paths);
        Assert.Null(n.RewriteValue(@"C:\somewhere\workspaces\x\claude\plugins\a"));
        Assert.Null(n.RewriteValue(Path.Combine(env.Paths.WorkspacesDir, "x", "claude", "pluginsX")));
        Assert.Equal(env.Paths.UserPluginsDir, n.RewriteValue(Path.Combine(env.Paths.WorkspacesDir, "x", "claude", "plugins")));
    }

    [Fact]
    public void Instance_tracker_reads_workspace_from_chromium_child_command_line()
    {
        using var env = new TestEnv();
        var t = new InstanceTracker(env.Paths);
        var ud = env.Paths.WorkspaceUserData("k3x9abcd");
        Assert.Equal("k3x9abcd", t.WorkspaceIdFromCommandLine($"\"C:\\Program Files\\WindowsApps\\Claude\\app\\Claude.exe\" --type=renderer --user-data-dir=\"{ud}\" --foo"));
        Assert.Equal("k3x9abcd", t.WorkspaceIdFromCommandLine($"Claude.exe --type=crashpad-handler --user-data-dir={ud} /prefetch:4"));
        Assert.Null(t.WorkspaceIdFromCommandLine("Claude.exe --type=renderer --user-data-dir=\"C:\\Users\\x\\AppData\\Local\\Claude-Data\\claude_pzs8\""));
        Assert.Null(t.WorkspaceIdFromCommandLine("Claude.exe"));
    }
}
