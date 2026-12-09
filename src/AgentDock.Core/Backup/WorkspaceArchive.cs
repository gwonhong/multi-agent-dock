using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDock.Core.Data;

namespace AgentDock.Core.Backup;

/// <summary>One workspace as listed in an archive's manifest (for the import preview).</summary>
public sealed record ArchivedWorkspace(string Id, string Name, bool HasData, string? ProviderName);

public sealed class ArchiveManifest
{
    public required DateTimeOffset ExportedAt { get; init; }
    public required string? AppVersion { get; init; }
    public required List<ArchivedWorkspace> Workspaces { get; init; }
}

public sealed class ExportResult
{
    public int Workspaces { get; set; }
    public int Files { get; set; }
    public long Bytes { get; set; }

    /// <summary>Files that could not be read (locked by another process); the archive is still written without them.</summary>
    public List<string> Skipped { get; } = [];
}

public sealed class ImportedWorkspace
{
    public required Workspace Workspace { get; init; }
    public required string OriginalId { get; init; }
    public bool Renamed => Workspace.Id != OriginalId;
    public required bool DataRestored { get; init; }
}

public sealed class ImportResult
{
    public List<ImportedWorkspace> Workspaces { get; } = [];

    /// <summary>Providers created by the import. API keys are never exported, so these need one entered.</summary>
    public List<Provider> ProvidersNeedingKey { get; } = [];
}

/// <summary>
/// Workspace backup / export &amp; import (2.8). A .zip with <c>agentdock-manifest.json</c> (settings, model mappings,
/// the providers they use without API keys), the icons, and optionally each workspace folder without caches,
/// junctions and files AgentDock rewrites on every launch.
/// Import never overwrites: an id already in use gets a new id, and absolute paths in the restored data are rewritten.
/// </summary>
public static class WorkspaceArchive
{
    public const string ManifestName = "agentdock-manifest.json";
    public const string Format = "agentdock-workspaces";
    public const int FormatVersion = 1;

    /// <summary>
    /// Relative paths (under a workspace folder, '/'-separated) left out of a data export: Chromium caches, logs, crash
    /// dumps, spellcheck dictionaries, the Claude Code binaries Desktop downloads again, the theme mod AgentDock rewrites, and the shared VM cache.
    /// </summary>
    public static readonly string[] ExcludedPaths =
    [
        "mods",
        "local/Microsoft",
        .. new[]
        {
            "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GPUPersistentCache",
            "GrShaderCache", "ShaderCache", "Dictionaries", "Crashpad", "logs", "sentry", "blob_storage", "component_crx_cache",
            "Service Worker/CacheStorage", "Service Worker/ScriptCache", "claude-code", "claude-code-vm", "vm_bundles",
        }.Select(p => "local/Claude-3p/" + p),
    ];

    /// <summary>Text files whose absolute paths are rewritten when the workspace lands in another folder.</summary>
    private static readonly string[] RewrittenExtensions = [".json", ".jsonl"];
    private const long MaxRewriteBytes = 64L * 1024 * 1024;

    // ---------- export ----------

    public static ExportResult Export(Store store, AgentDockPaths paths, IReadOnlyList<string> workspaceIds, string zipPath, bool includeData,
        CancellationToken ct = default)
    {
        var workspaces = workspaceIds.Select(id => store.GetWorkspace(id) ?? throw new InvalidOperationException($"워크스페이스 {id}가 없습니다.")).ToList();
        var providers = workspaces.Select(w => w.ProviderId).OfType<string>().Distinct().Select(store.GetProvider).OfType<Provider>().ToList();
        var result = new ExportResult { Workspaces = workspaces.Count };

        var full = Path.GetFullPath(zipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = full + ".partial";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var wsNodes = new JsonArray();
                foreach (var w in workspaces)
                {
                    ct.ThrowIfCancellationRequested();
                    var node = WorkspaceToJson(w);
                    AddFileIfExists(zip, paths.IconPath(w.Id), $"icons/{w.Id}.ico");
                    if (w.Icon.Kind == "image" && !string.IsNullOrEmpty(w.Icon.Source) && File.Exists(w.Icon.Source))
                    {
                        var entry = $"icons/{w.Id}-source{Path.GetExtension(w.Icon.Source).ToLowerInvariant()}";
                        AddFileIfExists(zip, w.Icon.Source, entry);
                        ((JsonObject)node["icon"]!)["image"] = entry;
                    }
                    var dir = paths.WorkspaceDir(w.Id);
                    var hasData = includeData && Directory.Exists(dir);
                    if (hasData) AddTree(zip, dir, $"data/{w.Id}/", result, ct);
                    node["hasData"] = hasData;
                    node["dataDir"] = dir;
                    wsNodes.Add(node);
                }

                var manifest = new JsonObject
                {
                    ["format"] = Format,
                    ["version"] = FormatVersion,
                    ["exportedAt"] = Iso(DateTimeOffset.UtcNow),
                    ["appVersion"] = typeof(WorkspaceArchive).Assembly.GetName().Version?.ToString(3),
                    ["userClaudeDir"] = paths.UserClaudeDir,
                    ["providers"] = new JsonArray(providers.Select(p => (JsonNode)ProviderToJson(p)).ToArray()),
                    ["workspaces"] = wsNodes,
                };
                var me = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                using var ms = me.Open();
                ms.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
            }
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
        return result;
    }

    internal static bool IsExcluded(string relative)
    {
        // Spellcheck dictionaries Desktop downloads again (e.g. ko-3-0.bdic, ~11 MB).
        if (relative.EndsWith(".bdic", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var x in ExcludedPaths)
            if (relative.Equals(x, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(x + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static void AddTree(ZipArchive zip, string root, string prefix, ExportResult result, CancellationToken ct)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var d = stack.Pop();
            List<FileSystemInfo> entries;
            try { entries = d.EnumerateFileSystemInfos().ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result.Skipped.Add(d.FullName); continue; }
            foreach (var e in entries)
            {
                // Junctions (~/.claude extensions, Microsoft, vm_bundles) are recreated by the preparer on launch.
                if (e.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var rel = Path.GetRelativePath(root, e.FullName).Replace('\\', '/');
                if (IsExcluded(rel)) continue;
                if (e is DirectoryInfo sub) { stack.Push(sub); continue; }
                if (e is not FileInfo f) continue;
                try
                {
                    // Desktop may hold files open; share everything so a copy is still possible.
                    using var src = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var entry = zip.CreateEntry(prefix + rel, CompressionLevel.Optimal);
                    entry.LastWriteTime = f.LastWriteTime;
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                    result.Files++;
                    result.Bytes += f.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Skipped.Add(f.FullName);
                }
            }
        }
    }

    private static void AddFileIfExists(ZipArchive zip, string path, string entryName)
    {
        if (!File.Exists(path)) return;
        using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = zip.CreateEntry(entryName, CompressionLevel.Optimal).Open();
        src.CopyTo(dst);
    }

    private static JsonObject WorkspaceToJson(Workspace w) => new()
    {
        ["id"] = w.Id,
        ["name"] = w.Name,
        ["icon"] = new JsonObject { ["kind"] = w.Icon.Kind, ["color"] = w.Icon.Color, ["text"] = w.Icon.Text },
        ["providerId"] = w.ProviderId,
        ["claudeMode"] = w.ClaudeMode.ToDb(),
        ["settingsSeed"] = w.SettingsSeed.ToDb(),
        ["claudeMdMode"] = w.ClaudeMdMode.ToDb(),
        ["gitIdentityJson"] = w.GitIdentityJson,
        ["env"] = new JsonObject(w.Env.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
        ["egressHosts"] = new JsonArray(w.EgressHosts.Select(h => (JsonNode)h).ToArray()),
        ["pinned"] = w.Pinned,
        ["createdAt"] = Iso(w.CreatedAt),
        ["lastLaunchedAt"] = w.LastLaunchedAt is { } l ? Iso(l) : null,
        ["mappings"] = new JsonArray(w.Mappings.Select(m => (JsonNode)new JsonObject
        {
            ["tier"] = m.Tier?.ToDb(),
            ["alias"] = m.Alias,
            ["upstreamModel"] = m.UpstreamModel,
            ["supports1M"] = m.Supports1M,
        }).ToArray()),
    };

    private static JsonObject ProviderToJson(Provider p) => new()
    {
        ["id"] = p.Id,
        ["name"] = p.Name,
        ["presetKey"] = p.PresetKey,
        ["protocol"] = p.Protocol.ToDb(),
        ["baseUrl"] = p.BaseUrl,
        ["authScheme"] = p.AuthScheme.ToDb(),
        ["extraHeaders"] = new JsonObject(p.ExtraHeaders.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
    };

    // ---------- import ----------

    public static ArchiveManifest ReadManifest(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var m = LoadManifest(zip);
        var providers = (m["providers"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(p => Str(p, "id") ?? "", p => Str(p, "name"));
        return new ArchiveManifest
        {
            ExportedAt = ParseIso(Str(m, "exportedAt")) ?? DateTimeOffset.MinValue,
            AppVersion = Str(m, "appVersion"),
            Workspaces = Workspaces(m).Select(w => new ArchivedWorkspace(
                Str(w, "id") ?? "", Str(w, "name") ?? "", Bool(w, "hasData"),
                Str(w, "providerId") is { } pid && providers.TryGetValue(pid, out var pn) ? pn : null)).ToList(),
        };
    }

    /// <summary>Imports every workspace in the archive (or only <paramref name="onlyIds"/>). Never overwrites existing ones.</summary>
    public static ImportResult Import(Store store, AgentDockPaths paths, string zipPath, IReadOnlyCollection<string>? onlyIds = null,
        CancellationToken ct = default)
    {
        paths.EnsureRoot();
        using var zip = ZipFile.OpenRead(zipPath);
        var m = LoadManifest(zip);
        var result = new ImportResult();
        var archivedProviders = (m["providers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var providerMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var sourceUserClaude = Str(m, "userClaudeDir");
        var nextSort = store.ListWorkspaces().Select(w => w.SortOrder).DefaultIfEmpty(-1).Max() + 1;

        foreach (var node in Workspaces(m))
        {
            ct.ThrowIfCancellationRequested();
            var originalId = Str(node, "id") ?? throw new InvalidDataException("워크스페이스 id가 없는 항목이 있습니다.");
            if (onlyIds is not null && !onlyIds.Contains(originalId)) continue;

            var ws = WorkspaceFromJson(node);
            if (store.GetWorkspace(originalId) is not null || Directory.Exists(paths.WorkspaceDir(originalId)))
            {
                ws.Id = Ids.New();
                ws.Name += " (가져옴)";
            }
            else
            {
                ws.Id = originalId;
            }
            ws.SortOrder = nextSort++;

            if (Str(node, "providerId") is { } pid)
                ws.ProviderId = ResolveProvider(store, pid, archivedProviders, providerMap, result);

            var dataPrefix = $"data/{originalId}/";
            var restore = Bool(node, "hasData");
            var dir = paths.WorkspaceDir(ws.Id);
            try
            {
                Directory.CreateDirectory(dir);
                if (restore)
                {
                    ExtractTree(zip, dataPrefix, dir, ct);
                    var replacements = new List<(string From, string To)>();
                    if (Str(node, "dataDir") is { } oldDir && !SamePath(oldDir, dir)) replacements.Add((oldDir, dir));
                    if (sourceUserClaude is not null && !SamePath(sourceUserClaude, paths.UserClaudeDir)) replacements.Add((sourceUserClaude, paths.UserClaudeDir));
                    if (replacements.Count > 0) RewritePaths(dir, replacements);
                }

                Directory.CreateDirectory(paths.IconsDir);
                if (zip.GetEntry($"icons/{originalId}.ico") is { } ico) ico.ExtractToFile(paths.IconPath(ws.Id), overwrite: true);
                if (ws.Icon.Kind == "image")
                {
                    ws.Icon.Source = null;
                    if (Str((JsonObject)node["icon"]!, "image") is { } imgEntry && zip.GetEntry(imgEntry) is { } img)
                    {
                        var dest = Path.Combine(paths.IconsDir, $"{ws.Id}-source{Path.GetExtension(imgEntry)}");
                        img.ExtractToFile(dest, overwrite: true);
                        ws.Icon.Source = dest;
                    }
                    else
                    {
                        ws.Icon.Kind = "badge";
                    }
                }

                store.SaveWorkspace(ws);
            }
            catch
            {
                // Leave nothing half-imported behind.
                try { FileSystem.SafeTree.Delete(dir); } catch { /* best effort */ }
                throw;
            }
            result.Workspaces.Add(new ImportedWorkspace { Workspace = ws, OriginalId = originalId, DataRestored = restore });
        }
        return result;
    }

    private static string? ResolveProvider(Store store, string archivedId, List<JsonObject> archived, Dictionary<string, string> map, ImportResult result)
    {
        if (map.TryGetValue(archivedId, out var mapped)) return mapped;
        string? resolved;
        if (store.GetProvider(archivedId) is not null)
        {
            resolved = archivedId;
        }
        else if (archived.FirstOrDefault(p => Str(p, "id") == archivedId) is not { } node)
        {
            resolved = null;
        }
        else
        {
            var protocol = EnumText.ParseProtocol(Str(node, "protocol") ?? "anthropic");
            var baseUrl = (Str(node, "baseUrl") ?? "").Trim();
            // Same endpoint already registered here (e.g. entered by hand on this PC): reuse it and its key.
            var same = store.ListProviders().FirstOrDefault(p => p.Protocol == protocol && string.Equals(p.BaseUrl.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                resolved = same.Id;
            }
            else
            {
                var p = new Provider
                {
                    Id = archivedId,
                    Name = Str(node, "name") ?? "가져온 프로바이더",
                    PresetKey = Str(node, "presetKey"),
                    Protocol = protocol,
                    BaseUrl = baseUrl,
                    AuthScheme = EnumText.ParseAuth(Str(node, "authScheme") ?? "x-api-key"),
                    ExtraHeaders = StringMap(node["extraHeaders"]),
                };
                store.SaveProvider(p, updateApiKey: true);
                result.ProvidersNeedingKey.Add(p);
                resolved = p.Id;
            }
        }
        if (resolved is not null) map[archivedId] = resolved;
        return resolved;
    }

    private static void ExtractTree(ZipArchive zip, string prefix, string dir, CancellationToken ct)
    {
        var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
        foreach (var e in zip.Entries)
        {
            if (!e.FullName.StartsWith(prefix, StringComparison.Ordinal) || e.FullName.Length == prefix.Length) continue;
            ct.ThrowIfCancellationRequested();
            var rel = e.FullName[prefix.Length..];
            var dest = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"잘못된 경로가 들어 있습니다: {e.FullName}");
            if (rel.EndsWith('/')) { Directory.CreateDirectory(dest); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            e.ExtractToFile(dest, overwrite: true);
        }
    }

    /// <summary>
    /// Desktop and Claude Code record absolute paths (Cowork sessions, installed_plugins.json, ...). Point them at the
    /// new location: plain, JSON-escaped and forward-slash spellings.
    /// </summary>
    internal static void RewritePaths(string dir, IReadOnlyList<(string From, string To)> replacements)
    {
        var pairs = replacements
            .Select(r => (From: Path.TrimEndingDirectorySeparator(r.From), To: Path.TrimEndingDirectorySeparator(r.To)))
            .SelectMany(r => new[]
            {
                (r.From.Replace("\\", "\\\\"), r.To.Replace("\\", "\\\\")),
                (r.From, r.To),
                (r.From.Replace('\\', '/'), r.To.Replace('\\', '/')),
            })
            .Where(p => p.Item1.Length > 0)
            .Distinct()
            .ToList();

        foreach (var file in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (!RewrittenExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            var info = new FileInfo(file);
            if (info.Length == 0 || info.Length > MaxRewriteBytes) continue;
            var text = File.ReadAllText(file);
            var changed = text;
            foreach (var (from, to) in pairs) changed = changed.Replace(from, to, StringComparison.OrdinalIgnoreCase);
            if (changed != text)
            {
                var stamp = info.LastWriteTimeUtc;
                File.WriteAllText(file, changed, new UTF8Encoding(false));
                File.SetLastWriteTimeUtc(file, stamp);
            }
        }
    }

    private static Workspace WorkspaceFromJson(JsonObject n)
    {
        var icon = n["icon"] as JsonObject ?? [];
        var mappings = (n["mappings"] as JsonArray ?? []).OfType<JsonObject>().Select(x => new Mapping
        {
            Tier = Str(x, "tier") is { } t ? EnumText.ParseTier(t) : null,
            Alias = Str(x, "alias") ?? "",
            UpstreamModel = Str(x, "upstreamModel") ?? "",
            Supports1M = Bool(x, "supports1M"),
        }).ToList();
        foreach (var t in Enum.GetValues<Tier>())
            if (mappings.All(x => x.Tier != t)) mappings.Add(new Mapping { Tier = t, Alias = ModelAliases.DefaultAlias(t) });

        return new Workspace
        {
            Name = Str(n, "name") ?? "가져온 워크스페이스",
            Icon = new IconSpec { Kind = Str(icon, "kind") ?? "badge", Color = Str(icon, "color") ?? "#D97757", Text = Str(icon, "text") ?? "" },
            ClaudeMode = EnumText.ParseClaudeMode(Str(n, "claudeMode") ?? "isolated"),
            SettingsSeed = EnumText.ParseSettingsSeed(Str(n, "settingsSeed")),
            ClaudeMdMode = EnumText.ParseClaudeMdMode(Str(n, "claudeMdMode")),
            GitIdentityJson = Str(n, "gitIdentityJson"),
            Env = StringMap(n["env"]),
            EgressHosts = n["egressHosts"] is JsonArray eg ? eg.Select(h => h?.GetValue<string>()).OfType<string>().ToList() : Prep.EgressHosts.Default,
            Pinned = Bool(n, "pinned"),
            CreatedAt = ParseIso(Str(n, "createdAt")) ?? DateTimeOffset.UtcNow,
            LastLaunchedAt = ParseIso(Str(n, "lastLaunchedAt")),
            Mappings = mappings.OrderBy(x => x.Tier is null).ThenBy(x => x.Tier).ToList(),
            // A fresh local secret: the archived one is never exported.
            GatewayToken = Ids.NewToken(),
        };
    }

    private static JsonObject LoadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("AgentDock 워크스페이스 백업 파일이 아닙니다 (manifest 없음).");
        using var s = entry.Open();
        var m = JsonNode.Parse(s) as JsonObject ?? throw new InvalidDataException("manifest를 읽지 못했습니다.");
        if (Str(m, "format") != Format) throw new InvalidDataException("AgentDock 워크스페이스 백업 파일이 아닙니다.");
        if (m["version"]?.GetValue<int>() is not { } v || v > FormatVersion)
            throw new InvalidDataException("더 새 버전의 AgentDock에서 만든 백업입니다. AgentDock을 업데이트하세요.");
        return m;
    }

    private static IEnumerable<JsonObject> Workspaces(JsonObject m) => (m["workspaces"] as JsonArray ?? []).OfType<JsonObject>();

    private static Dictionary<string, string> StringMap(JsonNode? n) =>
        new((n as JsonObject ?? []).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>()), StringComparer.OrdinalIgnoreCase);

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseIso(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
