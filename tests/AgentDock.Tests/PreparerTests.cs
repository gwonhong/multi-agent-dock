using System.Text.Json.Nodes;
using AgentDock.Core;
using AgentDock.Core.FileSystem;
using AgentDock.Core.Launch;
using AgentDock.Core.Prep;

namespace AgentDock.Tests;

public class PreparerTests
{
    private static Workspace NewWs(ClaudeMode mode)
    {
        var ws = new Workspace { Name = "Test", ClaudeMode = mode };
        ws.Slot(Tier.Haiku).UpstreamModel = "up-h";
        ws.Slot(Tier.Sonnet).UpstreamModel = "up-s";
        ws.Slot(Tier.Sonnet).Supports1M = true;
        ws.Slot(Tier.Opus).UpstreamModel = "up-o";
        ws.Mappings.Add(new Mapping { Alias = "claude-k2", UpstreamModel = "kimi-k2", Supports1M = true });
        return ws;
    }

    [Fact]
    public void Writes_3p_profile_and_junctions()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.Isolated);
        var r = new WorkspacePreparer(env.Paths).Prepare(ws, 15731);

        var ud = env.Paths.WorkspaceUserData(ws.Id);
        Assert.Equal("3p", JsonFile.ReadObject(Path.Combine(ud, "claude_desktop_config.json"))!["deploymentMode"]!.GetValue<string>());
        var meta = JsonFile.ReadObject(Path.Combine(ud, "configLibrary", "_meta.json"))!;
        Assert.Equal(WorkspacePreparer.ProfileId, meta["appliedId"]!.GetValue<string>());

        var profile = JsonFile.ReadObject(Path.Combine(ud, "configLibrary", WorkspacePreparer.ProfileId + ".json"))!;
        Assert.Equal("gateway", profile["inferenceProvider"]!.GetValue<string>());
        Assert.Equal($"http://127.0.0.1:15731/ws/{ws.Id}", profile["inferenceGatewayBaseUrl"]!.GetValue<string>());
        Assert.Equal(ws.GatewayToken, profile["inferenceGatewayApiKey"]!.GetValue<string>());
        Assert.True(profile["disableDeploymentModeChooser"]!.GetValue<bool>());
        var models = profile["inferenceModels"]!.AsArray();
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-k2"], models.Select(m => m!["name"]!.GetValue<string>()));
        Assert.Equal("claude-k2 → kimi-k2", models[3]!["labelOverride"]!.GetValue<string>());
        Assert.True(models[3]!["supports1m"]!.GetValue<bool>());
        Assert.Equal("Sonnet → up-s", models[1]!["labelOverride"]!.GetValue<string>());
        Assert.True(models[1]!["supports1m"]!.GetValue<bool>());
        Assert.Null(models[0]!["supports1m"]);
        Assert.Equal(["*"], profile["coworkEgressAllowedHosts"]!.AsArray().Select(h => h!.GetValue<string>()));

        Assert.True(Junction.SamePath(env.Paths.RealMicrosoftDir, Junction.GetTarget(Path.Combine(env.Paths.WorkspaceLocal(ws.Id), "Microsoft"))));
        Assert.True(Junction.SamePath(env.Paths.SharedVmBundles, Junction.GetTarget(Path.Combine(ud, "vm_bundles"))));
        Assert.Equal(env.Paths.WorkspaceLocal(ws.Id), r.Env["LOCALAPPDATA"]);
    }

    [Fact]
    public void Deleted_configLibrary_and_junctions_are_restored_on_next_prepare()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.Isolated);
        var prep = new WorkspacePreparer(env.Paths);
        prep.Prepare(ws, 15731);

        var ud = env.Paths.WorkspaceUserData(ws.Id);
        var cc = env.Paths.WorkspaceClaudeDir(ws.Id);
        // Put something in the shared VM cache: unlinking must never delete it.
        File.WriteAllText(Path.Combine(env.Paths.SharedVmBundles, "rootfs.vhdx"), "vm");
        Directory.Delete(Path.Combine(ud, "configLibrary"), recursive: true);
        Directory.Delete(Path.Combine(ud, "vm_bundles"));
        Directory.Delete(Path.Combine(env.Paths.WorkspaceLocal(ws.Id), "Microsoft"));
        Directory.Delete(Path.Combine(cc, "plugins"));
        File.Delete(Path.Combine(ud, "claude_desktop_config.json"));

        prep.Prepare(ws, 15731);

        Assert.True(File.Exists(Path.Combine(ud, "configLibrary", WorkspacePreparer.ProfileId + ".json")));
        Assert.True(File.Exists(Path.Combine(ud, "configLibrary", "_meta.json")));
        Assert.True(File.Exists(Path.Combine(ud, "claude_desktop_config.json")));
        Assert.True(Junction.IsJunction(Path.Combine(ud, "vm_bundles")));
        Assert.True(Junction.IsJunction(Path.Combine(env.Paths.WorkspaceLocal(ws.Id), "Microsoft")));
        Assert.True(Junction.IsJunction(Path.Combine(cc, "plugins")));
        Assert.True(File.Exists(Path.Combine(ud, "vm_bundles", "rootfs.vhdx")));
    }

    [Fact]
    public void Existing_desktop_config_keys_are_preserved()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.IsolatedAll);
        var ud = env.Paths.WorkspaceUserData(ws.Id);
        Directory.CreateDirectory(ud);
        File.WriteAllText(Path.Combine(ud, "claude_desktop_config.json"), """{"mcpServers":{"x":{"command":"y"}},"deploymentMode":"1p"}""");
        new WorkspacePreparer(env.Paths).Prepare(ws, 15731);
        var cfg = JsonFile.ReadObject(Path.Combine(ud, "claude_desktop_config.json"))!;
        Assert.Equal("3p", cfg["deploymentMode"]!.GetValue<string>());
        Assert.Equal("y", cfg["mcpServers"]!["x"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void A_workspace_vm_download_is_donated_to_the_shared_cache()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.IsolatedAll);
        var wsVm = Path.Combine(env.Paths.WorkspaceUserData(ws.Id), "vm_bundles");
        Directory.CreateDirectory(wsVm);
        File.WriteAllText(Path.Combine(wsVm, "bundle.txt"), "downloaded");
        new WorkspacePreparer(env.Paths).Prepare(ws, 15731);
        Assert.Equal("downloaded", File.ReadAllText(Path.Combine(env.Paths.SharedVmBundles, "bundle.txt")));
        Assert.True(Junction.IsJunction(wsVm));
    }

    [Fact]
    public void Mode_user_does_not_set_config_dir()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.User);
        var r = new WorkspacePreparer(env.Paths).Prepare(ws, 15731);
        Assert.False(r.Env.ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.False(Directory.Exists(env.Paths.WorkspaceClaudeDir(ws.Id)));
        Assert.Equal(env.Paths.UserPluginsDir, r.Env["CLAUDE_CODE_PLUGIN_CACHE_DIR"]);
        Assert.Equal("claude-haiku-5-5", r.Env["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.Equal("claude-sonnet-5-5", r.Env["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("claude-opus-5-5", r.Env["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("claude-haiku-5-5", r.Env["ANTHROPIC_SMALL_FAST_MODEL"]);
    }

    [Fact]
    public void Merge_adds_missing_entries_and_keeps_workspace_values()
    {
        using var env = new TestEnv();
        var dir = env.Paths.UserClaudeDir;
        var userFile = Path.Combine(dir, "settings.json");
        var wsFile = Path.Combine(dir, "ws-settings.json");
        File.WriteAllText(userFile, """
            {
              "enabledPlugins": { "a@mkt": true, "b@mkt": true, "c@mkt": false },
              "extraKnownMarketplaces": { "mkt": { "source": { "source": "github", "repo": "x/y" } } },
              "model": "opus"
            }
            """);
        File.WriteAllText(wsFile, """
            {
              "enabledPlugins": { "a@mkt": false, "c@mkt": true },
              "extraKnownMarketplaces": { "mkt": { "source": { "source": "github", "repo": "mine/fork" } } }
            }
            """);

        WorkspacePreparer.MergeSharedSettings(userFile, wsFile);
        var ws = JsonFile.ReadObject(wsFile)!;
        Assert.False(ws["enabledPlugins"]!["a@mkt"]!.GetValue<bool>());   // turned off here: stays off
        Assert.True(ws["enabledPlugins"]!["b@mkt"]!.GetValue<bool>());    // new in ~/.claude: added
        Assert.True(ws["enabledPlugins"]!["c@mkt"]!.GetValue<bool>());    // turned on here: stays on
        Assert.Equal("mine/fork", ws["extraKnownMarketplaces"]!["mkt"]!["source"]!["repo"]!.GetValue<string>());
        Assert.Null(ws["model"]);                                         // other keys are never merged

        // Nothing left to add: the file is not rewritten.
        var before = File.ReadAllText(wsFile);
        var stamp = File.GetLastWriteTimeUtc(wsFile);
        WorkspacePreparer.MergeSharedSettings(userFile, wsFile);
        Assert.Equal(before, File.ReadAllText(wsFile));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(wsFile));
    }

    [Fact]
    public void Mode_isolated_shares_extensions_and_merges_enabledPlugins_one_way()
    {
        using var env = new TestEnv();
        var userClaude = env.Paths.UserClaudeDir;
        File.WriteAllText(Path.Combine(userClaude, "settings.json"), """
            {
              "model": "opus",
              "env": { "ANTHROPIC_BASE_URL": "https://leak.invalid", "ANTHROPIC_MODEL": "glm-4.6", "FOO": "1" },
              "enabledPlugins": { "a@mkt": true },
              "extraKnownMarketplaces": { "mkt": { "source": { "source": "github", "repo": "x/y" } } }
            }
            """);
        File.WriteAllText(Path.Combine(userClaude, "CLAUDE.md"), "user memory");
        var ws = NewWs(ClaudeMode.Isolated);
        var prep = new WorkspacePreparer(env.Paths);
        var r = prep.Prepare(ws, 15731);

        var cc = env.Paths.WorkspaceClaudeDir(ws.Id);
        Assert.Equal(cc, r.Env["CLAUDE_CONFIG_DIR"]);
        Assert.Equal(env.Paths.UserPluginsDir, r.Env["CLAUDE_CODE_PLUGIN_CACHE_DIR"]);
        foreach (var d in WorkspacePreparer.SharedExtensionDirs)
            Assert.True(Junction.SamePath(Path.Combine(userClaude, d), Junction.GetTarget(Path.Combine(cc, d))), d);

        var settings = JsonFile.ReadObject(Path.Combine(cc, "settings.json"))!;
        Assert.Equal("opus", settings["model"]!.GetValue<string>());           // seeded copy
        Assert.Null(settings["env"]!["ANTHROPIC_BASE_URL"]);                     // R7: never copied
        Assert.Null(settings["env"]!["ANTHROPIC_MODEL"]);
        Assert.Equal("1", settings["env"]!["FOO"]!.GetValue<string>());
        Assert.True(settings["enabledPlugins"]!["a@mkt"]!.GetValue<bool>());

        // Workspace-only plugin survives; the workspace's own choice wins over ~/.claude; new user entries are added;
        // nothing flows back to ~/.claude.
        settings["enabledPlugins"]!["ws-only@mkt"] = true;
        settings["enabledPlugins"]!["a@mkt"] = false;
        settings["model"] = "sonnet";
        JsonFile.WriteAtomic(Path.Combine(cc, "settings.json"), settings);
        var user = JsonFile.ReadObject(Path.Combine(userClaude, "settings.json"))!;
        user["enabledPlugins"]!["b@mkt"] = true;
        JsonFile.WriteAtomic(Path.Combine(userClaude, "settings.json"), user);

        prep.Prepare(ws, 15731);
        settings = JsonFile.ReadObject(Path.Combine(cc, "settings.json"))!;
        Assert.False(settings["enabledPlugins"]!["a@mkt"]!.GetValue<bool>());
        Assert.True(settings["enabledPlugins"]!["b@mkt"]!.GetValue<bool>());
        Assert.True(settings["enabledPlugins"]!["ws-only@mkt"]!.GetValue<bool>());
        Assert.Equal("sonnet", settings["model"]!.GetValue<string>());
        Assert.Null(JsonFile.ReadObject(Path.Combine(userClaude, "settings.json"))!["enabledPlugins"]!["ws-only@mkt"]);

        // CLAUDE.md reference: a relative @ import of a mirror refreshed on every launch
        // (Claude Code ignores imports outside the config folder).
        Assert.Equal("@user-CLAUDE.md", File.ReadAllText(Path.Combine(cc, "CLAUDE.md")).Trim());
        Assert.Equal("user memory", File.ReadAllText(Path.Combine(cc, "user-CLAUDE.md")));
        File.WriteAllText(Path.Combine(userClaude, "CLAUDE.md"), "user memory v2");
        prep.Prepare(ws, 15731);
        Assert.Equal("user memory v2", File.ReadAllText(Path.Combine(cc, "user-CLAUDE.md")));
    }

    [Fact]
    public void Legacy_tilde_reference_is_upgraded_and_own_content_is_kept()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.IsolatedAll);
        var cc = env.Paths.WorkspaceClaudeDir(ws.Id);
        Directory.CreateDirectory(cc);
        File.WriteAllText(Path.Combine(cc, "CLAUDE.md"), "@~/.claude/CLAUDE.md\n");
        var prep = new WorkspacePreparer(env.Paths);
        prep.Prepare(ws, 15731);
        Assert.Equal("@user-CLAUDE.md", File.ReadAllText(Path.Combine(cc, "CLAUDE.md")).Trim());
        File.WriteAllText(Path.Combine(cc, "CLAUDE.md"), "@user-CLAUDE.md\nworkspace notes\n");
        prep.Prepare(ws, 15731);
        Assert.Contains("workspace notes", File.ReadAllText(Path.Combine(cc, "CLAUDE.md")));
    }

    [Fact]
    public void Mode_isolated_all_has_no_links_and_drops_old_ones()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.Isolated);
        var prep = new WorkspacePreparer(env.Paths);
        prep.Prepare(ws, 15731);
        ws.ClaudeMode = ClaudeMode.IsolatedAll;
        var r = prep.Prepare(ws, 15731);
        var cc = env.Paths.WorkspaceClaudeDir(ws.Id);
        Assert.Equal(cc, r.Env["CLAUDE_CONFIG_DIR"]);
        Assert.False(r.Env.ContainsKey("CLAUDE_CODE_PLUGIN_CACHE_DIR"));
        foreach (var d in WorkspacePreparer.SharedExtensionDirs) Assert.False(Junction.IsJunction(Path.Combine(cc, d)), d);
        Assert.True(Directory.Exists(env.Paths.UserPluginsDir)); // target untouched
    }

    [Fact]
    public void Real_non_empty_folder_is_moved_aside_not_deleted()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.IsolatedAll);
        var prep = new WorkspacePreparer(env.Paths);
        prep.Prepare(ws, 15731);
        var skills = Path.Combine(env.Paths.WorkspaceClaudeDir(ws.Id), "skills");
        Directory.CreateDirectory(Path.Combine(skills, "mine"));
        ws.ClaudeMode = ClaudeMode.Isolated;
        var r = prep.Prepare(ws, 15731);
        Assert.True(Junction.IsJunction(skills));
        Assert.Single(Directory.GetDirectories(env.Paths.WorkspaceClaudeDir(ws.Id), "skills.agentdock-bak-*"));
        Assert.Contains(r.Warnings, w => w.StartsWith("skills"));
    }

    [Fact]
    public void Subagent_model_is_pinned_only_when_settings_would_leak_one()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.User);
        var prep = new WorkspacePreparer(env.Paths);
        Assert.False(prep.Prepare(ws, 15731).Env.ContainsKey("CLAUDE_CODE_SUBAGENT_MODEL"));
        File.WriteAllText(Path.Combine(env.Paths.UserClaudeDir, "settings.json"), """{"env":{"CLAUDE_CODE_SUBAGENT_MODEL":"kimi-k2"}}""");
        Assert.Equal("claude-sonnet-5-5", prep.Prepare(ws, 15731).Env["CLAUDE_CODE_SUBAGENT_MODEL"]);
    }

    [Fact]
    public void Writes_workspace_theme_mod_and_points_plugin_dirs_at_it()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.Isolated);
        ws.Icon.Color = "#2563eb";
        ws.Env["CLAUDE_CODE_PLUGIN_DIRS"] = @"C:\my\mods";
        var prep = new WorkspacePreparer(env.Paths);
        var r = prep.Prepare(ws, 15731);

        var dir = WorkspaceThemeMod.Dir(env.Paths, ws.Id);
        Assert.Equal(dir + Path.PathSeparator + @"C:\my\mods", r.Env["CLAUDE_CODE_PLUGIN_DIRS"]);
        Assert.Equal(WorkspaceThemeMod.Name, JsonFile.ReadObject(Path.Combine(dir, ".claude-plugin", "plugin.json"))!["name"]!.GetValue<string>());
        Assert.Equal("./register.ts", JsonFile.ReadObject(Path.Combine(dir, "hooks", "hooks.json"))!["modules"]![0]!.GetValue<string>());
        Assert.True(new FileInfo(Path.Combine(dir, "hooks", "make-colors.js")).Length > 10_000);
        Assert.True(File.Exists(Path.Combine(dir, "hooks", "make-colors.d.ts")));
        var module = File.ReadAllText(Path.Combine(dir, "hooks", "register.ts"));
        Assert.Contains("\"accent\": \"#2563EB\"", module);
        Assert.Contains("AgentDock · Test", module);
        Assert.Contains("$.theme.set({ colors: theme })", module);

        // Unchanged workspace: nothing rewritten (a rewrite would hot-reload a running session).
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(dir, "hooks", "register.ts"));
        Thread.Sleep(20);
        prep.Prepare(ws, 15731);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(dir, "hooks", "register.ts")));

        // A new color is picked up.
        ws.Icon.Color = "#16A34A";
        prep.Prepare(ws, 15731);
        Assert.Contains("\"accent\": \"#16A34A\"", File.ReadAllText(Path.Combine(dir, "hooks", "register.ts")));
    }

    [Theory]
    [InlineData("#000000", "#FFFFFF", 0.5, "#808080")]
    [InlineData("#F0EEE6", "#2563EB", 0.0, "#F0EEE6")]
    [InlineData("#F0EEE6", "#2563EB", 1.0, "#2563EB")]
    public void Theme_mix(string a, string b, double t, string expected) => Assert.Equal(expected, WorkspaceThemeMod.Mix(a, b, t));

    [Fact]
    public void Free_env_skips_reserved_keys()
    {
        using var env = new TestEnv();
        var ws = NewWs(ClaudeMode.User);
        ws.Env["HTTPS_PROXY"] = "http://proxy:8080";
        ws.Env["ANTHROPIC_BASE_URL"] = "https://evil.invalid";
        ws.Env["LOCALAPPDATA"] = "C:\\nope";
        var r = new WorkspacePreparer(env.Paths).Prepare(ws, 15731);
        Assert.Equal("http://proxy:8080", r.Env["HTTPS_PROXY"]);
        Assert.False(r.Env.ContainsKey("ANTHROPIC_BASE_URL"));
        Assert.Equal(env.Paths.WorkspaceLocal(ws.Id), r.Env["LOCALAPPDATA"]);
        Assert.Equal(2, r.Warnings.Count(w => w.Contains("예약된")));
    }

    [Fact]
    public void Launch_environment_scrubs_inherited_claude_and_anthropic_vars()
    {
        var parent = new System.Collections.Hashtable
        {
            ["PATH"] = "C:\\Windows",
            ["ANTHROPIC_API_KEY"] = "leak",
            ["CLAUDECODE"] = "1",
            ["CLAUDE_CODE_ENTRYPOINT"] = "cli",
            ["CLAUDE_CONFIG_DIR"] = "C:\\other",
            ["LOCALAPPDATA"] = "C:\\real",
        };
        var prepared = new PreparedWorkspace { WorkspaceDir = "w", UserDataDir = "u", GatewayBaseUrl = "g" };
        prepared.Env["LOCALAPPDATA"] = "C:\\ws\\local";
        prepared.Env["ANTHROPIC_DEFAULT_SONNET_MODEL"] = "claude-sonnet-5-5";
        var env = DesktopLauncher.BuildEnvironment(parent, prepared);
        Assert.Equal("C:\\Windows", env["PATH"]);
        Assert.Equal("C:\\ws\\local", env["LOCALAPPDATA"]);
        Assert.Equal("claude-sonnet-5-5", env["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.False(env.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.False(env.ContainsKey("CLAUDECODE"));
        Assert.False(env.ContainsKey("CLAUDE_CODE_ENTRYPOINT"));
        Assert.False(env.ContainsKey("CLAUDE_CONFIG_DIR"));
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("api.example.com:443", true)]
    [InlineData("*.example.com", true)]
    [InlineData("$defaults", false)]
    [InlineData("http://x", false)]
    [InlineData("host:99999", false)]
    public void Egress_host_format(string h, bool ok) => Assert.Equal(ok, EgressHosts.IsValid(h));
}
