using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentDock.Core.Data;

/// <summary>Typed access to agentdock.db. Every call opens its own short connection (safe across processes).</summary>
public sealed class Store
{
    public const string GatewayPortKey = "gateway.port";
    public const int DefaultGatewayPort = 15731;

    private readonly AgentDockDb _db;

    public Store(AgentDockDb db) => _db = db;

    public AgentDockPaths Paths => _db.Paths;

    // ---------- providers ----------

    public List<Provider> ListProviders()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM providers ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<Provider>();
        while (r.Read()) list.Add(ReadProvider(r));
        return list;
    }

    public Provider? GetProvider(string id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM providers WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadProvider(r) : null;
    }

    /// <summary>Upsert. The stored key changes only when <paramref name="updateApiKey"/> is set (null/empty clears it).</summary>
    public void SaveProvider(Provider p, bool updateApiKey)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO providers (id, name, preset_key, protocol, base_url, auth_scheme, extra_headers_json, api_key, created_at, updated_at)
            VALUES ($id, $name, $preset, $protocol, $base, $auth, $headers, $key, $created, $updated)
            ON CONFLICT(id) DO UPDATE SET
              name = excluded.name, preset_key = excluded.preset_key, protocol = excluded.protocol,
              base_url = excluded.base_url, auth_scheme = excluded.auth_scheme, extra_headers_json = excluded.extra_headers_json,
              api_key = CASE WHEN $updateKey = 1 THEN excluded.api_key ELSE providers.api_key END,
              updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$id", p.Id);
        cmd.Parameters.AddWithValue("$name", p.Name);
        cmd.Parameters.AddWithValue("$preset", (object?)p.PresetKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$protocol", p.Protocol.ToDb());
        cmd.Parameters.AddWithValue("$base", p.BaseUrl.Trim());
        cmd.Parameters.AddWithValue("$auth", p.AuthScheme.ToDb());
        cmd.Parameters.AddWithValue("$headers", p.ExtraHeaders.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(p.ExtraHeaders, CoreJson.Default.DictionaryStringString));
        cmd.Parameters.AddWithValue("$key", string.IsNullOrEmpty(p.ApiKey) ? DBNull.Value : Secrets.Protect(p.ApiKey));
        cmd.Parameters.AddWithValue("$updateKey", updateApiKey ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", Iso(p.CreatedAt));
        cmd.Parameters.AddWithValue("$updated", Iso(p.UpdatedAt));
        cmd.ExecuteNonQuery();
        if (updateApiKey) p.ApiKeyUnreadable = false;
    }

    public void DeleteProvider(string id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM providers WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public int CountWorkspacesUsing(string providerId)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM workspaces WHERE provider_id = $id";
        cmd.Parameters.AddWithValue("$id", providerId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static Provider ReadProvider(SqliteDataReader r)
    {
        var blob = r["api_key"] as byte[];
        var key = Secrets.TryUnprotect(blob);
        return new Provider
        {
            Id = r.GetString(r.GetOrdinal("id")),
            Name = r.GetString(r.GetOrdinal("name")),
            PresetKey = r["preset_key"] as string,
            Protocol = EnumText.ParseProtocol(r.GetString(r.GetOrdinal("protocol"))),
            BaseUrl = r.GetString(r.GetOrdinal("base_url")),
            AuthScheme = EnumText.ParseAuth(r.GetString(r.GetOrdinal("auth_scheme"))),
            ExtraHeaders = r["extra_headers_json"] is string h
                ? new Dictionary<string, string>(JsonSerializer.Deserialize(h, CoreJson.Default.DictionaryStringString) ?? [], StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase),
            ApiKey = key,
            ApiKeyUnreadable = blob is { Length: > 0 } && key is null,
            CreatedAt = ParseIso(r.GetString(r.GetOrdinal("created_at"))),
            UpdatedAt = ParseIso(r.GetString(r.GetOrdinal("updated_at"))),
        };
    }

    // ---------- workspaces ----------

    public List<Workspace> ListWorkspaces()
    {
        using var c = _db.Open();
        var list = new List<Workspace>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM workspaces ORDER BY pinned DESC, sort_order, created_at";
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(ReadWorkspace(r));
        }
        foreach (var w in list) w.Mappings = ReadMappings(c, w.Id);
        return list;
    }

    public Workspace? GetWorkspace(string id)
    {
        using var c = _db.Open();
        Workspace? w;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM workspaces WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            w = r.Read() ? ReadWorkspace(r) : null;
        }
        if (w is not null) w.Mappings = ReadMappings(c, w.Id);
        return w;
    }

    public void SaveWorkspace(Workspace w)
    {
        foreach (var t in Enum.GetValues<Tier>())
            if (w.Mappings.All(m => m.Tier != t)) w.Mappings.Add(new Mapping { Tier = t, Alias = ModelAliases.DefaultAlias(t) });
        if (string.IsNullOrEmpty(w.GatewayToken)) w.GatewayToken = Ids.NewToken();

        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO workspaces (id, name, icon, provider_id, claude_mode, settings_seed, claude_md_mode, git_identity_json,
                                        env_json, egress_hosts_json, gateway_token, sort_order, pinned, restart_pending, created_at, last_launched_at)
                VALUES ($id, $name, $icon, $provider, $mode, $seed, $md, $git, $env, $egress, $token, $sort, $pinned, $restart, $created, $launched)
                ON CONFLICT(id) DO UPDATE SET
                  name = excluded.name, icon = excluded.icon, provider_id = excluded.provider_id, claude_mode = excluded.claude_mode,
                  settings_seed = excluded.settings_seed, claude_md_mode = excluded.claude_md_mode, git_identity_json = excluded.git_identity_json,
                  env_json = excluded.env_json, egress_hosts_json = excluded.egress_hosts_json, gateway_token = excluded.gateway_token,
                  sort_order = excluded.sort_order, pinned = excluded.pinned, restart_pending = excluded.restart_pending,
                  last_launched_at = excluded.last_launched_at
                """;
            cmd.Parameters.AddWithValue("$id", w.Id);
            cmd.Parameters.AddWithValue("$name", w.Name);
            cmd.Parameters.AddWithValue("$icon", JsonSerializer.Serialize(w.Icon, CoreJson.Default.IconSpec));
            cmd.Parameters.AddWithValue("$provider", (object?)w.ProviderId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$mode", w.ClaudeMode.ToDb());
            cmd.Parameters.AddWithValue("$seed", w.SettingsSeed.ToDb());
            cmd.Parameters.AddWithValue("$md", w.ClaudeMdMode.ToDb());
            cmd.Parameters.AddWithValue("$git", (object?)w.GitIdentityJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$env", w.Env.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(w.Env, CoreJson.Default.DictionaryStringString));
            cmd.Parameters.AddWithValue("$egress", JsonSerializer.Serialize(w.EgressHosts, CoreJson.Default.ListString));
            cmd.Parameters.AddWithValue("$token", Secrets.Protect(w.GatewayToken));
            cmd.Parameters.AddWithValue("$sort", w.SortOrder);
            cmd.Parameters.AddWithValue("$pinned", w.Pinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$restart", w.RestartPending ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", Iso(w.CreatedAt));
            cmd.Parameters.AddWithValue("$launched", w.LastLaunchedAt is { } l ? Iso(l) : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        foreach (var m in w.Mappings.Where(m => !m.IsCustom))
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO mappings (workspace_id, tier, alias, upstream_model, supports_1m) VALUES ($ws, $tier, $alias, $up, $m1)
                ON CONFLICT(workspace_id, tier) DO UPDATE SET alias = excluded.alias, upstream_model = excluded.upstream_model, supports_1m = excluded.supports_1m
                """;
            cmd.Parameters.AddWithValue("$ws", w.Id);
            cmd.Parameters.AddWithValue("$tier", m.Tier!.Value.ToDb());
            cmd.Parameters.AddWithValue("$alias", m.Alias.Trim());
            cmd.Parameters.AddWithValue("$up", m.UpstreamModel.Trim());
            cmd.Parameters.AddWithValue("$m1", m.Supports1M ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        // Custom models: the list is the truth, so replace it wholesale (removed rows disappear).
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM custom_models WHERE workspace_id = $ws";
            del.Parameters.AddWithValue("$ws", w.Id);
            del.ExecuteNonQuery();
        }
        var order = 0;
        foreach (var m in w.CustomModels)
        {
            var alias = m.Alias.Trim();
            if (ModelAliases.ValidateCustom(alias) is { } bad) throw new ArgumentException($"사용자 정의 모델 '{alias}': {bad}");
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO custom_models (workspace_id, alias, upstream_model, supports_1m, sort_order) VALUES ($ws, $alias, $up, $m1, $order)";
            cmd.Parameters.AddWithValue("$ws", w.Id);
            cmd.Parameters.AddWithValue("$alias", alias);
            cmd.Parameters.AddWithValue("$up", m.UpstreamModel.Trim());
            cmd.Parameters.AddWithValue("$m1", m.Supports1M ? 1 : 0);
            cmd.Parameters.AddWithValue("$order", order++);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void DeleteWorkspace(string id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM workspaces WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void MarkLaunched(string id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE workspaces SET last_launched_at = $now, restart_pending = 0 WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$now", Iso(DateTimeOffset.UtcNow));
        cmd.ExecuteNonQuery();
    }

    private static Workspace ReadWorkspace(SqliteDataReader r)
    {
        var token = Secrets.TryUnprotect(r["gateway_token"] as byte[]);
        return new Workspace
        {
            Id = r.GetString(r.GetOrdinal("id")),
            Name = r.GetString(r.GetOrdinal("name")),
            Icon = r["icon"] is string icon ? JsonSerializer.Deserialize(icon, CoreJson.Default.IconSpec) ?? new IconSpec() : new IconSpec(),
            ProviderId = r["provider_id"] as string,
            ClaudeMode = EnumText.ParseClaudeMode(r.GetString(r.GetOrdinal("claude_mode"))),
            SettingsSeed = EnumText.ParseSettingsSeed(r["settings_seed"] as string),
            ClaudeMdMode = EnumText.ParseClaudeMdMode(r["claude_md_mode"] as string),
            GitIdentityJson = r["git_identity_json"] as string,
            Env = r["env_json"] is string e
                ? new Dictionary<string, string>(JsonSerializer.Deserialize(e, CoreJson.Default.DictionaryStringString) ?? [], StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase),
            EgressHosts = r["egress_hosts_json"] is string eg ? JsonSerializer.Deserialize(eg, CoreJson.Default.ListString) ?? [] : Prep.EgressHosts.Default,
            // Token sealed on another PC/user: empty here, writers regenerate it (it is only a local secret).
            GatewayToken = token ?? "",
            SortOrder = r.GetInt32(r.GetOrdinal("sort_order")),
            Pinned = r.GetInt32(r.GetOrdinal("pinned")) != 0,
            RestartPending = r.GetInt32(r.GetOrdinal("restart_pending")) != 0,
            CreatedAt = ParseIso(r.GetString(r.GetOrdinal("created_at"))),
            LastLaunchedAt = r["last_launched_at"] is string l ? ParseIso(l) : null,
        };
    }

    private static List<Mapping> ReadMappings(SqliteConnection c, string wsId)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT tier, alias, upstream_model, supports_1m FROM mappings WHERE workspace_id = $id";
        cmd.Parameters.AddWithValue("$id", wsId);
        using var r = cmd.ExecuteReader();
        var list = new List<Mapping>();
        while (r.Read())
            list.Add(new Mapping { Tier = EnumText.ParseTier(r.GetString(0)), Alias = r.GetString(1), UpstreamModel = r.GetString(2), Supports1M = r.GetInt32(3) != 0 });
        foreach (var t in Enum.GetValues<Tier>())
            if (list.All(m => m.Tier != t)) list.Add(new Mapping { Tier = t, Alias = ModelAliases.DefaultAlias(t) });
        list = list.OrderBy(m => m.Tier).ToList();
        r.Close();

        // The read-only gateway may meet a DB a writer has not migrated to v2 yet.
        if (Convert.ToInt32(AgentDockDb.Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'custom_models'"), CultureInfo.InvariantCulture) == 0)
            return list;
        using var cc = c.CreateCommand();
        cc.CommandText = "SELECT alias, upstream_model, supports_1m FROM custom_models WHERE workspace_id = $id ORDER BY sort_order, alias";
        cc.Parameters.AddWithValue("$id", wsId);
        using var cr = cc.ExecuteReader();
        while (cr.Read())
            list.Add(new Mapping { Tier = null, Alias = cr.GetString(0), UpstreamModel = cr.GetString(1), Supports1M = cr.GetInt32(2) != 0 });
        return list;
    }

    // ---------- app settings ----------

    public string? GetSetting(string key)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO app_settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public int GatewayPort =>
        int.TryParse(GetSetting(GatewayPortKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : DefaultGatewayPort;

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseIso(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
