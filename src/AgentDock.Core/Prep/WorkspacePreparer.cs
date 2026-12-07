using System.Text.Json.Nodes;
using AgentDock.Core.FileSystem;

namespace AgentDock.Core.Prep;

public sealed class PreparedWorkspace
{
    public required string WorkspaceDir { get; init; }
    public required string UserDataDir { get; init; }
    public required string GatewayBaseUrl { get; init; }

    /// <summary>Variables to set on the Desktop process (on top of the cleaned parent environment).</summary>
    public Dictionary<string, string> Env { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Warnings { get; } = [];
}

/// <summary>
/// Idempotent preparation of ~/.agent-dock\workspaces\&lt;id&gt; before every launch (2.3 step 3):
/// folders, Microsoft/vm_bundles junctions, 3P profile, .claude mode, plugin path normalization, environment.
/// Anything deleted from the workspace (configLibrary, junctions) is recreated here.
/// </summary>
public sealed class WorkspacePreparer
{
    /// <summary>Fixed profile id so Desktop keeps treating the rewritten profile as the same one.</summary>
    public const string ProfileId = "00000000-0000-4000-8000-0000ad0c0001";

    /// <summary>Extension folders shared with ~/.claude in mode ② (4.2 "확장" axis).</summary>
    public static readonly string[] SharedExtensionDirs = ["plugins", "skills", "commands", "agents", "output-styles", "workflows", "routines"];

    /// <summary>settings.json keys merged one-way ~/.claude → workspace in mode ② (missing entries only).</summary>
    public static readonly string[] MergedSettingsKeys = ["enabledPlugins", "extraKnownMarketplaces"];

    /// <summary>Env keys never taken from the free-form table (4.4).</summary>
    public static bool IsReservedEnv(string key) =>
        key.Equals("LOCALAPPDATA", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("CLAUDE_CODE_PLUGIN_CACHE_DIR", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase);

    private readonly AgentDockPaths _paths;

    public WorkspacePreparer(AgentDockPaths paths) => _paths = paths;

    public PreparedWorkspace Prepare(Workspace ws, int gatewayPort)
    {
        var dir = _paths.WorkspaceDir(ws.Id);
        var local = _paths.WorkspaceLocal(ws.Id);
        var userData = _paths.WorkspaceUserData(ws.Id);
        var lib = Path.Combine(userData, "configLibrary");
        Directory.CreateDirectory(lib);

        var result = new PreparedWorkspace
        {
            WorkspaceDir = dir,
            UserDataDir = userData,
            GatewayBaseUrl = $"http://127.0.0.1:{gatewayPort}/ws/{ws.Id}",
        };

        // F6: keep the app execution alias reachable, otherwise Desktop deletes the "Open with" registration.
        if (Directory.Exists(_paths.RealMicrosoftDir))
            Note(result, "Microsoft", Junction.Ensure(Path.Combine(local, "Microsoft"), _paths.RealMicrosoftDir, createTarget: false));
        else
            result.Warnings.Add($"{_paths.RealMicrosoftDir} 가 없습니다. Desktop 설치를 확인하세요.");

        PrepareVmBundles(userData, result);
        WriteDesktopConfig(ws, userData, lib, result.GatewayBaseUrl);

        result.Env["LOCALAPPDATA"] = local;
        PrepareClaudeDir(ws, result);
        ApplyModelEnv(ws, result);

        foreach (var (k, v) in ws.Env)
        {
            if (IsReservedEnv(k)) { result.Warnings.Add($"예약된 환경 변수 {k}는 무시했습니다."); continue; }
            result.Env[k] = v;
        }

        try
        {
            WorkspaceThemeMod.AddToEnv(result.Env, WorkspaceThemeMod.Write(_paths, ws));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            result.Warnings.Add("워크스페이스 테마 mod를 쓰지 못했습니다: " + e.Message);
        }

        new PluginPathNormalizer(_paths).NormalizeAll();
        return result;
    }

    private static void Note(PreparedWorkspace r, string what, Junction.Outcome o)
    {
        if (o == Junction.Outcome.MovedAsideAndCreated)
            r.Warnings.Add($"{what}: 기존 폴더를 .agentdock-bak-* 로 옮기고 정션을 만들었습니다.");
    }

    /// <summary>
    /// R13: cowork-svc opens only the real %LOCALAPPDATA%\Claude-3p\vm_bundles and refuses a junction there.
    /// Keep that one real and link every workspace to it. A workspace that already downloaded one donates it.
    /// </summary>
    private void PrepareVmBundles(string userData, PreparedWorkspace result)
    {
        var shared = _paths.SharedVmBundles;
        var wsVm = Path.Combine(userData, "vm_bundles");
        if (Junction.IsJunction(shared))
        {
            result.Warnings.Add($"{shared} 가 정션입니다. cowork-svc가 거부하므로 VM 공유를 건너뜁니다.");
            return;
        }
        if (!Directory.Exists(shared) && Directory.Exists(wsVm) && !Junction.IsJunction(wsVm))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(shared)!);
            Directory.Move(wsVm, shared);
        }
        Note(result, "vm_bundles", Junction.Ensure(wsVm, shared));
    }

    private static void WriteDesktopConfig(Workspace ws, string userData, string lib, string baseUrl)
    {
        var cfgPath = Path.Combine(userData, "claude_desktop_config.json");
        var cfg = JsonFile.ReadObjectOrEmpty(cfgPath);
        cfg["deploymentMode"] = "3p";
        JsonFile.WriteAtomic(cfgPath, cfg);

        JsonFile.WriteAtomic(Path.Combine(lib, "_meta.json"), new JsonObject
        {
            ["appliedId"] = ProfileId,
            ["entries"] = new JsonArray(new JsonObject { ["id"] = ProfileId, ["name"] = "AgentDock" }),
        });

        var models = new JsonArray();
        foreach (var tier in new[] { Tier.Opus, Tier.Sonnet, Tier.Haiku })
        {
            var slot = ws.Slot(tier);
            var m = new JsonObject { ["name"] = slot.Alias, ["labelOverride"] = ModelMapper.Label(ws.Mappings, tier) };
            if (slot.Supports1M) m["supports1m"] = true;
            models.Add(m);
        }
        foreach (var custom in ws.CustomModels)
        {
            var m = new JsonObject { ["name"] = custom.Alias, ["labelOverride"] = ModelMapper.Label(ws.Mappings, custom) };
            if (custom.Supports1M) m["supports1m"] = true;
            models.Add(m);
        }

        var egress = new JsonArray();
        foreach (var h in ws.EgressHosts.Where(EgressHosts.IsValid).Distinct(StringComparer.OrdinalIgnoreCase)) egress.Add(h);

        JsonFile.WriteAtomic(Path.Combine(lib, ProfileId + ".json"), new JsonObject
        {
            ["inferenceProvider"] = "gateway",
            ["inferenceGatewayBaseUrl"] = baseUrl,
            // Local workspace token only; Desktop re-seals it with DPAPI (F7). The provider key stays in the gateway.
            ["inferenceGatewayApiKey"] = ws.GatewayToken,
            ["inferenceGatewayAuthScheme"] = "bearer",
            ["disableDeploymentModeChooser"] = true,
            ["inferenceModels"] = models,
            ["coworkEgressAllowedHosts"] = egress,
        });
    }

    private void PrepareClaudeDir(Workspace ws, PreparedWorkspace result)
    {
        var userClaude = _paths.UserClaudeDir;
        switch (ws.ClaudeMode)
        {
            case ClaudeMode.User:
                // ①: no CLAUDE_CONFIG_DIR → ~/.claude and ~/.claude.json, exactly like the default instance.
                result.Env["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = _paths.UserPluginsDir;
                return;

            case ClaudeMode.Isolated:
            {
                var cc = _paths.WorkspaceClaudeDir(ws.Id);
                Directory.CreateDirectory(cc);
                SeedInitialFiles(ws, cc);
                foreach (var name in SharedExtensionDirs)
                    Note(result, name, Junction.Ensure(Path.Combine(cc, name), Path.Combine(userClaude, name)));
                MergeSharedSettings(Path.Combine(userClaude, "settings.json"), Path.Combine(cc, "settings.json"));
                result.Env["CLAUDE_CONFIG_DIR"] = cc;
                // F9: Desktop's plugin UI reads <config>\plugins (the junction), Claude Code reads this variable.
                result.Env["CLAUDE_CODE_PLUGIN_CACHE_DIR"] = _paths.UserPluginsDir;
                return;
            }

            case ClaudeMode.IsolatedAll:
            {
                var cc = _paths.WorkspaceClaudeDir(ws.Id);
                Directory.CreateDirectory(cc);
                SeedInitialFiles(ws, cc);
                // Switching from ② leaves junctions behind: drop them so nothing is shared any more.
                foreach (var name in SharedExtensionDirs)
                {
                    var p = Path.Combine(cc, name);
                    if (Junction.IsJunction(p)) Directory.Delete(p);
                }
                result.Env["CLAUDE_CONFIG_DIR"] = cc;
                return;
            }
        }
    }

    /// <summary>Initial settings.json / CLAUDE.md for ②③, written only when absent ("생성 시 1회").</summary>
    private void SeedInitialFiles(Workspace ws, string cc)
    {
        var settings = Path.Combine(cc, "settings.json");
        if (!File.Exists(settings))
        {
            JsonObject seed = ws.SettingsSeed == SettingsSeed.Copy
                ? JsonFile.ReadObjectOrEmpty(Path.Combine(_paths.UserClaudeDir, "settings.json"))
                : new JsonObject();
            // R7: never copy ANTHROPIC_* env (it would leak another provider's endpoint/model).
            if (seed["env"] is JsonObject env)
            {
                foreach (var k in env.Select(p => p.Key).Where(k => k.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)).ToList())
                    env.Remove(k);
                if (env.Count == 0) seed.Remove("env");
            }
            JsonFile.WriteAtomic(settings, seed);
        }

        var md = Path.Combine(cc, "CLAUDE.md");
        var userMd = Path.Combine(_paths.UserClaudeDir, "CLAUDE.md");
        if (!File.Exists(md))
        {
            switch (ws.ClaudeMdMode)
            {
                case ClaudeMdMode.Copy:
                    if (File.Exists(userMd)) File.Copy(userMd, md);
                    break;
                case ClaudeMdMode.Reference:
                    File.WriteAllText(md, ReferenceLine + "\n");
                    break;
            }
        }
        else if (ws.ClaudeMdMode == ClaudeMdMode.Reference && File.ReadAllText(md).Trim() == LegacyReferenceLine)
        {
            File.WriteAllText(md, ReferenceLine + "\n");
        }

        // Reference mode: Claude Code (2.1.330, non-interactive as in the Desktop Code tab) does not expand
        // imports that point outside the config folder (~/… or absolute paths), only relative ones. So mirror the
        // user memory next to the workspace CLAUDE.md on every launch and import it relatively (one-way).
        if (ws.ClaudeMdMode == ClaudeMdMode.Reference)
        {
            var mirror = Path.Combine(cc, MirroredUserMemory);
            if (File.Exists(userMd)) File.Copy(userMd, mirror, overwrite: true);
            else File.WriteAllText(mirror, "");
        }
    }

    /// <summary>Copy of ~/.claude/CLAUDE.md refreshed at each launch (reference mode).</summary>
    public const string MirroredUserMemory = "user-CLAUDE.md";

    internal const string ReferenceLine = "@" + MirroredUserMemory;

    /// <summary>What earlier builds wrote; it is not expanded by Claude Code, so it gets upgraded.</summary>
    internal const string LegacyReferenceLine = "@~/.claude/CLAUDE.md";

    /// <summary>
    /// One-way merge (②): entries of ~/.claude that the workspace does not have yet are added (a plugin newly
    /// enabled in ~/.claude shows up here). An entry the workspace already has keeps the workspace's value, so a
    /// plugin turned off in this workspace stays off. Never written back to ~/.claude.
    /// </summary>
    internal static void MergeSharedSettings(string userSettings, string wsSettings)
    {
        var user = JsonFile.ReadObjectOrEmpty(userSettings);
        var mine = JsonFile.ReadObjectOrEmpty(wsSettings);
        var changed = false;
        foreach (var key in MergedSettingsKeys)
        {
            if (user[key] is not JsonObject src) continue;
            if (mine[key] is not JsonObject dst) { dst = new JsonObject(); mine[key] = dst; changed = true; }
            foreach (var (k, v) in src)
            {
                if (dst.ContainsKey(k)) continue;
                dst[k] = v?.DeepClone();
                changed = true;
            }
        }
        if (changed || !File.Exists(wsSettings)) JsonFile.WriteAtomic(wsSettings, mine);
    }

    /// <summary>
    /// R7: launch env beats settings.json env, but keys missing from the launch env leak in from settings.json
    /// (e.g. ANTHROPIC_MODEL=glm-4.6). Always pin the model variables to the workspace aliases.
    /// </summary>
    private void ApplyModelEnv(Workspace ws, PreparedWorkspace result)
    {
        var haiku = ws.Slot(Tier.Haiku).Alias;
        var sonnet = ws.Slot(Tier.Sonnet).Alias;
        var opus = ws.Slot(Tier.Opus).Alias;
        result.Env["ANTHROPIC_DEFAULT_HAIKU_MODEL"] = haiku;
        result.Env["ANTHROPIC_DEFAULT_SONNET_MODEL"] = sonnet;
        result.Env["ANTHROPIC_DEFAULT_OPUS_MODEL"] = opus;
        result.Env["ANTHROPIC_SMALL_FAST_MODEL"] = haiku;
        result.Env["ANTHROPIC_MODEL"] = sonnet;

        // Only override the subagent model when some settings.json would otherwise inject a foreign one;
        // forcing it always would flatten subagents that ask for haiku/opus.
        var settingsFile = ws.ClaudeMode == ClaudeMode.User
            ? Path.Combine(_paths.UserClaudeDir, "settings.json")
            : Path.Combine(_paths.WorkspaceClaudeDir(ws.Id), "settings.json");
        if (JsonFile.ReadObjectOrEmpty(settingsFile)["env"] is JsonObject env && env.ContainsKey("CLAUDE_CODE_SUBAGENT_MODEL"))
            result.Env["CLAUDE_CODE_SUBAGENT_MODEL"] = sonnet;
    }
}

public static class EgressHosts
{
    /// <summary>New workspaces let the Cowork VM reach any host; narrow it per workspace in the editor.</summary>
    public static List<string> Default => ["*"];

    /// <summary>R20: allowed forms are *, localhost, host[:port], *.host[:port]. Anything else triggers a Desktop banner.</summary>
    public static bool IsValid(string h)
    {
        if (string.IsNullOrWhiteSpace(h)) return false;
        h = h.Trim();
        if (h == "*") return true;
        var host = h.StartsWith("*.", StringComparison.Ordinal) ? h[2..] : h;
        var colon = host.LastIndexOf(':');
        if (colon > 0)
        {
            if (!int.TryParse(host[(colon + 1)..], out var port) || port is < 1 or > 65535) return false;
            host = host[..colon];
        }
        return host.Length > 0 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') && !host.StartsWith('.') && !host.EndsWith('.');
    }
}
