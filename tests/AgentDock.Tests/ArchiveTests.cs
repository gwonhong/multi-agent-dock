using System.IO.Compression;
using AgentDock.Core;
using AgentDock.Core.Backup;
using AgentDock.Core.Data;
using AgentDock.Core.FileSystem;

namespace AgentDock.Tests;

public class ArchiveTests
{
    private static Store NewStore(TestEnv env)
    {
        env.Paths.EnsureRoot();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        return new Store(db);
    }

    private static (Provider P, Workspace W) Seed(TestEnv env, Store store)
    {
        var p = new Provider { Name = "GLM", BaseUrl = "https://glm.example/api", Protocol = UpstreamProtocol.Anthropic, ApiKey = "sk-secret" };
        p.ExtraHeaders["X-Team"] = "a";
        store.SaveProvider(p, updateApiKey: true);
        var picked = Path.Combine(env.Dir, "Pictures", "logo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(picked)!);
        File.WriteAllText(picked, "png");
        var w = new Workspace
        {
            Name = "업무", ProviderId = p.Id, Pinned = true, ClaudeMode = ClaudeMode.IsolatedAll,
            Icon = new IconSpec { Kind = "image", Color = "#123456", Text = "W", Source = picked },
        };
        w.Env["FOO"] = "bar";
        File.WriteAllText(env.Paths.IconPath(w.Id), "ico");
        w.Slot(Tier.Sonnet).UpstreamModel = "glm-4.6";
        w.Mappings.Add(new Mapping { Alias = "claude-k2", UpstreamModel = "kimi-k2", Supports1M = true });
        store.SaveWorkspace(w);

        var dir = env.Paths.WorkspaceDir(w.Id);
        var ud = env.Paths.WorkspaceUserData(w.Id);
        Directory.CreateDirectory(Path.Combine(ud, "Cache"));
        File.WriteAllText(Path.Combine(ud, "Cache", "data_0"), "cache");
        Directory.CreateDirectory(Path.Combine(ud, "claude-code", "2.0"));
        File.WriteAllText(Path.Combine(ud, "claude-code", "2.0", "claude.exe"), "bin");
        File.WriteAllText(Path.Combine(ud, "ko-3-0.bdic"), "dict");
        Directory.CreateDirectory(Path.Combine(ud, "local-agent-mode-sessions"));
        var escaped = dir.Replace("\\", "\\\\");
        File.WriteAllText(Path.Combine(ud, "local-agent-mode-sessions", "s.json"), $"{{\"cwd\":\"{escaped}\\\\x\",\"u\":\"{env.Paths.UserClaudeDir.Replace("\\", "\\\\")}\"}}");
        Directory.CreateDirectory(Path.Combine(dir, "claude", "projects"));
        File.WriteAllText(Path.Combine(dir, "claude", "projects", "a.jsonl"), "{\"m\":\"hello\"}\n");
        Directory.CreateDirectory(Path.Combine(dir, "mods", "agentdock-theme"));
        File.WriteAllText(Path.Combine(dir, "mods", "agentdock-theme", "x.js"), "x");
        // A junction (shared extensions) must never be followed or archived.
        var shared = Path.Combine(env.Dir, "shared-skills");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "big.bin"), "shared");
        Junction.Ensure(Path.Combine(dir, "claude", "skills"), shared);
        return (p, w);
    }

    [Fact]
    public void Export_writes_manifest_and_data_without_caches_junctions_or_keys()
    {
        using var env = new TestEnv();
        var store = NewStore(env);
        var (_, w) = Seed(env, store);
        var zipPath = Path.Combine(env.Dir, "out", "backup.zip");

        var r = WorkspaceArchive.Export(store, env.Paths, [w.Id], zipPath, includeData: true);

        Assert.Equal(1, r.Workspaces);
        Assert.Empty(r.Skipped);
        Assert.False(File.Exists(zipPath + ".partial"));
        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains(WorkspaceArchive.ManifestName, names);
        Assert.Contains($"data/{w.Id}/claude/projects/a.jsonl", names);
        Assert.Contains($"data/{w.Id}/local/Claude-3p/local-agent-mode-sessions/s.json", names);
        Assert.DoesNotContain(names, n => n.Contains("/Cache/") || n.Contains("claude-code/") || n.Contains("/mods/") || n.Contains("skills") || n.EndsWith(".bdic"));
        using var reader = new StreamReader(zip.GetEntry(WorkspaceArchive.ManifestName)!.Open());
        var manifest = reader.ReadToEnd();
        Assert.DoesNotContain("sk-secret", manifest);
        Assert.DoesNotContain(w.GatewayToken, manifest);

        var m = WorkspaceArchive.ReadManifest(zipPath);
        var aw = Assert.Single(m.Workspaces);
        Assert.Equal(("업무", true, "GLM"), (aw.Name, aw.HasData, aw.ProviderName));
    }

    [Fact]
    public void Import_on_another_pc_restores_settings_data_and_provider_without_key()
    {
        using var src = new TestEnv();
        var store = NewStore(src);
        var (p, w) = Seed(src, store);
        var zipPath = Path.Combine(src.Dir, "backup.zip");
        WorkspaceArchive.Export(store, src.Paths, [w.Id], zipPath, includeData: true);

        using var dst = new TestEnv();
        var store2 = NewStore(dst);
        var r = WorkspaceArchive.Import(store2, dst.Paths, zipPath);

        var iw = Assert.Single(r.Workspaces);
        Assert.False(iw.Renamed);
        var w2 = store2.GetWorkspace(w.Id)!;
        Assert.Equal("업무", w2.Name);
        Assert.Equal(ClaudeMode.IsolatedAll, w2.ClaudeMode);
        Assert.True(w2.Pinned);
        Assert.Equal("bar", w2.Env["FOO"]);
        Assert.Equal("glm-4.6", w2.Slot(Tier.Sonnet).UpstreamModel);
        var custom = Assert.Single(w2.CustomModels);
        Assert.Equal(("claude-k2", "kimi-k2", true), (custom.Alias, custom.UpstreamModel, custom.Supports1M));
        Assert.NotEqual(w.GatewayToken, w2.GatewayToken);
        Assert.StartsWith("adk_", w2.GatewayToken);

        var p2 = Assert.Single(store2.ListProviders());
        Assert.Equal((p.Id, "GLM", "https://glm.example/api", "a"), (p2.Id, p2.Name, p2.BaseUrl, p2.ExtraHeaders["X-Team"]));
        Assert.Null(p2.ApiKey);
        Assert.Single(r.ProvidersNeedingKey);

        Assert.Equal("{\"m\":\"hello\"}\n", File.ReadAllText(Path.Combine(dst.Paths.WorkspaceDir(w.Id), "claude", "projects", "a.jsonl")));
        // Absolute paths now point into this PC's data root and ~/.claude.
        var session = File.ReadAllText(Path.Combine(dst.Paths.WorkspaceUserData(w.Id), "local-agent-mode-sessions", "s.json"));
        Assert.Contains(dst.Paths.WorkspaceDir(w.Id).Replace("\\", "\\\\"), session);
        Assert.Contains(dst.Paths.UserClaudeDir.Replace("\\", "\\\\"), session);
        Assert.DoesNotContain(src.Dir.Replace("\\", "\\\\"), session);
        Assert.Equal("ico", File.ReadAllText(dst.Paths.IconPath(w.Id)));
        // The picked image travels with the archive and lives in the icons folder now.
        Assert.Equal(("image", "#123456"), (w2.Icon.Kind, w2.Icon.Color));
        Assert.StartsWith(dst.Paths.IconsDir, w2.Icon.Source);
        Assert.Equal("png", File.ReadAllText(w2.Icon.Source!));
    }

    [Fact]
    public void Import_next_to_the_original_gets_a_new_id_and_reuses_the_provider()
    {
        using var env = new TestEnv();
        var store = NewStore(env);
        var (p, w) = Seed(env, store);
        var zipPath = Path.Combine(env.Dir, "backup.zip");
        WorkspaceArchive.Export(store, env.Paths, [w.Id], zipPath, includeData: true);

        var r = WorkspaceArchive.Import(store, env.Paths, zipPath);

        var iw = Assert.Single(r.Workspaces);
        Assert.True(iw.Renamed);
        Assert.Equal("업무 (가져옴)", iw.Workspace.Name);
        Assert.Equal(2, store.ListWorkspaces().Count);
        Assert.Empty(r.ProvidersNeedingKey);
        Assert.Equal(p.Id, store.GetWorkspace(iw.Workspace.Id)!.ProviderId);
        Assert.Equal("sk-secret", store.GetProvider(p.Id)!.ApiKey);
        var session = File.ReadAllText(Path.Combine(env.Paths.WorkspaceUserData(iw.Workspace.Id), "local-agent-mode-sessions", "s.json"));
        Assert.Contains(iw.Workspace.Id, session);
        Assert.DoesNotContain(w.Id, session);
    }

    [Fact]
    public void Settings_only_export_has_no_data_and_imports_an_empty_folder()
    {
        using var env = new TestEnv();
        var store = NewStore(env);
        var (_, w) = Seed(env, store);
        var zipPath = Path.Combine(env.Dir, "settings.zip");
        WorkspaceArchive.Export(store, env.Paths, [w.Id], zipPath, includeData: false);
        using (var zip = ZipFile.OpenRead(zipPath))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("data/"));

        using var dst = new TestEnv();
        var store2 = NewStore(dst);
        var r = WorkspaceArchive.Import(store2, dst.Paths, zipPath);
        Assert.False(Assert.Single(r.Workspaces).DataRestored);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dst.Paths.WorkspaceDir(w.Id)));
    }

    [Fact]
    public void Import_rejects_foreign_zip_and_path_traversal()
    {
        using var env = new TestEnv();
        var store = NewStore(env);
        var plain = Path.Combine(env.Dir, "plain.zip");
        using (var zip = ZipFile.Open(plain, ZipArchiveMode.Create)) zip.CreateEntry("hello.txt");
        Assert.Throws<InvalidDataException>(() => WorkspaceArchive.ReadManifest(plain));

        var evil = Path.Combine(env.Dir, "evil.zip");
        using (var zip = ZipFile.Open(evil, ZipArchiveMode.Create))
        {
            using (var s = new StreamWriter(zip.CreateEntry(WorkspaceArchive.ManifestName).Open()))
                s.Write("""{"format":"agentdock-workspaces","version":1,"workspaces":[{"id":"evil0001","name":"e","hasData":true}]}""");
            using (var s = new StreamWriter(zip.CreateEntry("data/evil0001/../../../escaped.txt").Open())) s.Write("x");
        }
        Assert.Throws<InvalidDataException>(() => WorkspaceArchive.Import(store, env.Paths, evil));
        Assert.Empty(store.ListWorkspaces());
        Assert.False(Directory.Exists(env.Paths.WorkspaceDir("evil0001")));
    }
}
