using AgentDock.Core;
using AgentDock.Core.Data;
using Microsoft.Data.Sqlite;

namespace AgentDock.Tests;

public class DbTests
{
    [Fact]
    public void Migrate_creates_current_schema_and_is_idempotent()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        db.Migrate();
        using var c = db.Open();
        Assert.Equal((long)AgentDockDb.CurrentVersion, AgentDockDb.Scalar(c, "PRAGMA user_version;"));
        Assert.Equal("wal", AgentDockDb.Scalar(c, "PRAGMA journal_mode;"));
        foreach (var t in new[] { "providers", "workspaces", "mappings", "app_settings", "custom_models" })
            Assert.Equal(1L, AgentDockDb.Scalar(c, $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{t}'"));
        Assert.True(Directory.Exists(env.Paths.BackupsDir));
    }

    [Fact]
    public void V1_database_gains_custom_models_and_keeps_data()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        var store = new Store(db);
        var ws = new Workspace { Name = "old" };
        ws.Slot(Tier.Sonnet).UpstreamModel = "glm-4.6";
        store.SaveWorkspace(ws);
        // Roll back to a v1 file: no custom_models table.
        using (var c = db.Open())
        {
            AgentDockDb.Exec(c, "DROP TABLE custom_models;");
            AgentDockDb.Exec(c, "PRAGMA user_version = 1;");
        }

        // Readers (the gateway) cope before any writer migrates.
        Assert.Empty(new Store(new AgentDockDb(env.Paths, readOnly: true)).GetWorkspace(ws.Id)!.CustomModels);

        db.Migrate();
        var w2 = store.GetWorkspace(ws.Id)!;
        Assert.Equal("glm-4.6", w2.Slot(Tier.Sonnet).UpstreamModel);
        w2.Mappings.Add(new Mapping { Alias = "claude-k2", UpstreamModel = "kimi-k2" });
        store.SaveWorkspace(w2);
        Assert.Single(store.GetWorkspace(ws.Id)!.CustomModels);
        Assert.NotEmpty(Directory.GetFiles(env.Paths.BackupsDir, "agentdock-v1-*.db"));
    }

    [Fact]
    public void Custom_models_round_trip_in_order_and_can_be_removed()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        var store = new Store(db);
        var ws = new Workspace { Name = "C" };
        ws.Mappings.Add(new Mapping { Alias = "claude-zeta", UpstreamModel = "z-1", Supports1M = true });
        ws.Mappings.Add(new Mapping { Alias = "claude-alpha", UpstreamModel = "a-1" });
        store.SaveWorkspace(ws);

        var w2 = store.GetWorkspace(ws.Id)!;
        Assert.Equal(["claude-zeta", "claude-alpha"], w2.CustomModels.Select(m => m.Alias));
        Assert.True(w2.CustomModels.First().Supports1M);
        Assert.Equal("a-1", w2.CustomModels.Last().UpstreamModel);
        Assert.Equal(3, w2.Mappings.Count(m => !m.IsCustom));

        w2.Mappings.RemoveAll(m => m.Alias == "claude-zeta");
        store.SaveWorkspace(w2);
        Assert.Equal(["claude-alpha"], store.GetWorkspace(ws.Id)!.CustomModels.Select(m => m.Alias));

        // The store refuses an id Desktop would hide, and leaves the saved list alone.
        w2.Mappings.Add(new Mapping { Alias = "kimi-k2", UpstreamModel = "x" });
        Assert.Throws<ArgumentException>(() => store.SaveWorkspace(w2));
        Assert.Equal(["claude-alpha"], store.GetWorkspace(ws.Id)!.CustomModels.Select(m => m.Alias));
    }

    [Fact]
    public void Newer_schema_is_refused()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        using (var c = db.Open()) AgentDockDb.Exec(c, "PRAGMA user_version = 99;");
        Assert.Throws<InvalidOperationException>(db.Migrate);
    }

    [Fact]
    public void Provider_and_workspace_round_trip_with_dpapi_secrets()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        var store = new Store(db);

        var p = new Provider { Name = "GLM", BaseUrl = "https://example.invalid/api/anthropic", AuthScheme = AuthScheme.XApiKey, ApiKey = "sk-test-123" };
        p.ExtraHeaders["X-Trace"] = "1";
        store.SaveProvider(p, updateApiKey: true);

        var ws = new Workspace { Name = "A", ProviderId = p.Id, ClaudeMode = ClaudeMode.User };
        ws.Slot(Tier.Sonnet).UpstreamModel = "glm-4.6";
        ws.Slot(Tier.Sonnet).Supports1M = true;
        ws.Env["FOO"] = "bar";
        store.SaveWorkspace(ws);

        // The raw blobs must not contain the plaintext.
        using (var c = db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT api_key FROM providers";
            var blob = (byte[])cmd.ExecuteScalar()!;
            Assert.DoesNotContain("sk-test-123", System.Text.Encoding.UTF8.GetString(blob));
        }

        var p2 = store.GetProvider(p.Id)!;
        Assert.Equal("sk-test-123", p2.ApiKey);
        Assert.False(p2.ApiKeyUnreadable);
        Assert.Equal("1", p2.ExtraHeaders["x-trace"]);

        var w2 = store.GetWorkspace(ws.Id)!;
        Assert.Equal(ws.GatewayToken, w2.GatewayToken);
        Assert.Equal(ClaudeMode.User, w2.ClaudeMode);
        Assert.Equal("glm-4.6", w2.Slot(Tier.Sonnet).UpstreamModel);
        Assert.True(w2.Slot(Tier.Sonnet).Supports1M);
        Assert.Equal("claude-haiku-5-5", w2.Slot(Tier.Haiku).Alias);
        Assert.Equal("bar", w2.Env["FOO"]);

        // Saving without updateApiKey keeps the stored key.
        p2.Name = "GLM 2";
        p2.ApiKey = null;
        store.SaveProvider(p2, updateApiKey: false);
        Assert.Equal("sk-test-123", store.GetProvider(p.Id)!.ApiKey);
    }

    [Fact]
    public void Undecryptable_key_is_reported_not_thrown()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        var store = new Store(db);
        var p = new Provider { Name = "X", BaseUrl = "https://x.invalid", ApiKey = "k" };
        store.SaveProvider(p, true);
        using (var c = db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE providers SET api_key = $b";
            cmd.Parameters.AddWithValue("$b", new byte[] { 1, 2, 3, 4, 5 }); // e.g. sealed on another PC
            cmd.ExecuteNonQuery();
        }
        var back = store.GetProvider(p.Id)!;
        Assert.Null(back.ApiKey);
        Assert.True(back.ApiKeyUnreadable);
    }

    [Fact]
    public void Deleting_workspace_cascades_mappings_and_provider_delete_detaches()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        var store = new Store(db);
        var p = new Provider { Name = "P", BaseUrl = "https://p.invalid" };
        store.SaveProvider(p, false);
        var ws = new Workspace { Name = "W", ProviderId = p.Id };
        store.SaveWorkspace(ws);
        Assert.Equal(1, store.CountWorkspacesUsing(p.Id));

        store.DeleteProvider(p.Id);
        Assert.Null(store.GetWorkspace(ws.Id)!.ProviderId);

        store.DeleteWorkspace(ws.Id);
        using var c = db.Open();
        Assert.Equal(0L, AgentDockDb.Scalar(c, "SELECT COUNT(*) FROM mappings"));
    }

    [Fact]
    public void Read_only_connection_sees_writes()
    {
        using var env = new TestEnv();
        var db = new AgentDockDb(env.Paths);
        db.Migrate();
        var writer = new Store(db);
        var reader = new Store(new AgentDockDb(env.Paths, readOnly: true));
        var ws = new Workspace { Name = "R" };
        writer.SaveWorkspace(ws);
        Assert.Equal("R", reader.GetWorkspace(ws.Id)!.Name);
        Assert.Throws<SqliteException>(() => reader.SetSetting("k", "v"));
        writer.SetSetting(Store.GatewayPortKey, "15999");
        Assert.Equal(15999, reader.GatewayPort);
    }
}
