using Microsoft.Data.Sqlite;

namespace AgentDock.Core.Data;

/// <summary>
/// ~/.agent-dock\agentdock.db — the single source of truth (2.2). WAL so the gateway and launcher can read
/// while the app writes. Schema version lives in PRAGMA user_version; the DB is backed up before migrating.
/// </summary>
public sealed class AgentDockDb
{
    public const int CurrentVersion = 2;

    private readonly string _connectionString;
    private readonly bool _readOnly;

    public AgentDockDb(AgentDockPaths paths, bool readOnly = false)
    {
        Paths = paths;
        _readOnly = readOnly;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString();
    }

    public AgentDockPaths Paths { get; }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Exec(c, "PRAGMA busy_timeout = 5000;");
        if (!_readOnly) Exec(c, "PRAGMA foreign_keys = ON;");
        return c;
    }

    /// <summary>Creates or migrates the schema. Call from writers (app, launcher) — never from the read-only gateway.</summary>
    public void Migrate()
    {
        if (_readOnly) throw new InvalidOperationException("read-only database cannot migrate");
        Paths.EnsureRoot();
        var existed = File.Exists(Paths.Database) && new FileInfo(Paths.Database).Length > 0;
        using var c = Open();
        Exec(c, "PRAGMA journal_mode = WAL;");
        var version = Convert.ToInt32(Scalar(c, "PRAGMA user_version;"));
        if (version > CurrentVersion)
            throw new InvalidOperationException($"agentdock.db schema v{version} is newer than this app (v{CurrentVersion}). Update AgentDock.");
        if (version == CurrentVersion) return;

        if (existed && version > 0) Backup(c, version);

        using var tx = c.BeginTransaction();
        if (version < 1) Exec(c, SchemaV1, tx);
        if (version < 2) Exec(c, MigrateV2, tx);
        Exec(c, $"PRAGMA user_version = {CurrentVersion};", tx);
        tx.Commit();
    }

    private void Backup(SqliteConnection c, int fromVersion)
    {
        Directory.CreateDirectory(Paths.BackupsDir);
        var dest = Path.Combine(Paths.BackupsDir, $"agentdock-v{fromVersion}-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        using var d = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dest, Pooling = false }.ToString());
        d.Open();
        c.BackupDatabase(d);
    }

    internal static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    internal static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private const string SchemaV1 = """
        CREATE TABLE IF NOT EXISTS providers (
            id                 TEXT PRIMARY KEY,
            name               TEXT NOT NULL,
            preset_key         TEXT,
            protocol           TEXT NOT NULL CHECK (protocol IN ('anthropic','openai-chat','openai-responses')),
            base_url           TEXT NOT NULL,
            auth_scheme        TEXT NOT NULL CHECK (auth_scheme IN ('bearer','x-api-key')),
            extra_headers_json TEXT,
            api_key            BLOB,
            created_at         TEXT NOT NULL,
            updated_at         TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS workspaces (
            id                TEXT PRIMARY KEY,
            name              TEXT NOT NULL,
            icon              TEXT,
            provider_id       TEXT REFERENCES providers(id) ON DELETE SET NULL,
            claude_mode       TEXT NOT NULL DEFAULT 'isolated' CHECK (claude_mode IN ('user','isolated','isolated-all')),
            settings_seed     TEXT NOT NULL DEFAULT 'copy',
            claude_md_mode    TEXT NOT NULL DEFAULT 'reference',
            git_identity_json TEXT,
            env_json          TEXT,
            egress_hosts_json TEXT,
            gateway_token     BLOB NOT NULL,
            sort_order        INTEGER NOT NULL DEFAULT 0,
            pinned            INTEGER NOT NULL DEFAULT 0,
            restart_pending   INTEGER NOT NULL DEFAULT 0,
            created_at        TEXT NOT NULL,
            last_launched_at  TEXT
        );
        CREATE TABLE IF NOT EXISTS mappings (
            workspace_id   TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
            tier           TEXT NOT NULL CHECK (tier IN ('haiku','sonnet','opus')),
            alias          TEXT NOT NULL,
            upstream_model TEXT NOT NULL DEFAULT '',
            supports_1m    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (workspace_id, tier)
        );
        CREATE TABLE IF NOT EXISTS app_settings (
            key   TEXT PRIMARY KEY,
            value TEXT
        );
        """;

    /// <summary>v2: user-added models beyond the haiku/sonnet/opus slots. Alias must start with 'claude-' (F5).</summary>
    private const string MigrateV2 = """
        CREATE TABLE IF NOT EXISTS custom_models (
            workspace_id   TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
            alias          TEXT NOT NULL CHECK (alias LIKE 'claude-_%'),
            upstream_model TEXT NOT NULL DEFAULT '',
            supports_1m    INTEGER NOT NULL DEFAULT 0,
            sort_order     INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (workspace_id, alias)
        );
        """;
}
