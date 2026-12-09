using AgentDock.Core.Backup;
using AgentDock.Core.Data;
using AgentDock.Core.FileSystem;
using AgentDock.Core.Ipc;
using AgentDock.Core.Launch;
using AgentDock.Core.Shell;

namespace AgentDock.Core;

/// <summary>High-level workspace operations shared by the GUI and the launcher.</summary>
public sealed class WorkspaceService
{
    public WorkspaceService(AgentDockPaths paths)
    {
        Paths = paths;
        Db = new AgentDockDb(paths);
        Db.Migrate();
        Store = new Store(Db);
        Tracker = new InstanceTracker(paths);
    }

    public AgentDockPaths Paths { get; }
    public AgentDockDb Db { get; }
    public Store Store { get; }
    public InstanceTracker Tracker { get; }

    /// <summary>The launcher shortcuts point to: next to this app when present (installed layout), else the fixed install path.</summary>
    public string LauncherExe
    {
        get
        {
            var sibling = Path.Combine(AppContext.BaseDirectory, "AgentDock.exe");
            return File.Exists(sibling) ? sibling : Path.Combine(Paths.InstallDir, "AgentDock.exe");
        }
    }

    public Workspace Create(Workspace ws)
    {
        if (string.IsNullOrWhiteSpace(ws.Icon.Text)) ws.Icon.Text = IconFactory.DefaultBadgeText(ws.Name);
        ws.SortOrder = Store.ListWorkspaces().Select(w => w.SortOrder).DefaultIfEmpty(-1).Max() + 1;
        Store.SaveWorkspace(ws);
        Directory.CreateDirectory(Paths.WorkspaceDir(ws.Id));
        RenderIcon(ws);
        return ws;
    }

    /// <summary>
    /// Saves edits. Flags "restart required" when something Desktop only reads at startup changed while it runs
    /// (model aliases/labels, .claude mode, egress, env). Mapping-only changes reach the gateway immediately.
    /// </summary>
    public void Update(Workspace ws, Workspace before)
    {
        var restart = RequiresRestart(before, ws);
        if (restart && Tracker.RunningWorkspaceIds().Contains(ws.Id)) ws.RestartPending = true;
        Store.SaveWorkspace(ws);
        if (!IconSpecEquals(before.Icon, ws.Icon) || before.Name != ws.Name) RenderIcon(ws);
        NotifyGateway(ws.Id);
    }

    internal static bool RequiresRestart(Workspace a, Workspace b)
    {
        if (a.ClaudeMode != b.ClaudeMode || a.ProviderId != b.ProviderId) return true;
        if (!a.EgressHosts.SequenceEqual(b.EgressHosts)) return true;
        if (a.Env.Count != b.Env.Count || a.Env.Any(kv => !b.Env.TryGetValue(kv.Key, out var v) || v != kv.Value)) return true;
        foreach (var t in Enum.GetValues<Tier>())
        {
            var x = a.Slot(t);
            var y = b.Slot(t);
            // Labels show the upstream name, so an upstream change is a label change too.
            if (x.Alias != y.Alias || x.Supports1M != y.Supports1M) return true;
            if (ModelMapper.EffectiveUpstream(a.Mappings, t) != ModelMapper.EffectiveUpstream(b.Mappings, t)) return true;
        }
        // Custom models are model-list entries too: any add/remove/rename/label change needs a restart.
        var ca = a.CustomModels.Select(m => (m.Alias, m.Supports1M, ModelMapper.EffectiveUpstream(a.Mappings, m))).ToList();
        var cb = b.CustomModels.Select(m => (m.Alias, m.Supports1M, ModelMapper.EffectiveUpstream(b.Mappings, m))).ToList();
        if (!ca.SequenceEqual(cb)) return true;
        return false;
    }

    private static bool IconSpecEquals(IconSpec a, IconSpec b) => a.Kind == b.Kind && a.Color == b.Color && a.Text == b.Text && a.Source == b.Source;

    /// <summary>Renders icons\&lt;id&gt;.ico and rewrites the workspace's existing .lnk files so they pick it up.</summary>
    public void RenderIcon(Workspace ws)
    {
        IconFactory.Render(ws.Icon, Paths.IconPath(ws.Id));
        IconFactory.RenderPng(ws.Icon, 64, PreviewPath(ws.Id));
        Shortcuts.RefreshForWorkspace(ws.Id, ws.Name, LauncherExe, Paths.IconPath(ws.Id));
        Shortcuts.NotifyIconsChanged();
    }

    public string PreviewPath(string id) => Path.Combine(Paths.IconsDir, id + ".png");

    public string CreateShortcut(Workspace ws, ShortcutLocation location)
    {
        if (!File.Exists(Paths.IconPath(ws.Id))) RenderIcon(ws);
        return Shortcuts.Create(Shortcuts.FolderFor(location), ws.Name, LauncherExe, ws.Id, Paths.IconPath(ws.Id));
    }

    public Workspace Duplicate(Workspace src)
    {
        var copy = new Workspace
        {
            Name = src.Name + " (복사본)",
            Icon = new IconSpec { Kind = src.Icon.Kind, Color = src.Icon.Color, Text = src.Icon.Text, Source = src.Icon.Source },
            ProviderId = src.ProviderId,
            ClaudeMode = src.ClaudeMode,
            SettingsSeed = src.SettingsSeed,
            ClaudeMdMode = src.ClaudeMdMode,
            GitIdentityJson = src.GitIdentityJson,
            Env = new Dictionary<string, string>(src.Env, StringComparer.OrdinalIgnoreCase),
            EgressHosts = [.. src.EgressHosts],
            Mappings = src.Mappings.Select(m => m.Clone()).ToList(),
        };
        return Create(copy);
    }

    public long WorkspaceSize(string id) => SafeTree.SizeOf(Paths.WorkspaceDir(id));

    /// <summary>Deletes DB row, workspace folder (junction targets untouched), icon files and the workspace's shortcuts.</summary>
    public void Delete(string id)
    {
        if (Tracker.RunningWorkspaceIds().Contains(id))
            throw new InvalidOperationException("실행 중인 워크스페이스는 삭제할 수 없습니다. Desktop 창을 먼저 닫으세요.");
        Store.DeleteWorkspace(id);
        SafeTree.Delete(Paths.WorkspaceDir(id));
        foreach (var f in new[] { Paths.IconPath(id), PreviewPath(id) }) if (File.Exists(f)) File.Delete(f);
        Shortcuts.DeleteForWorkspace(id);
        NotifyGateway(id);
    }

    /// <summary>
    /// Writes a backup .zip of the given workspaces (2.8). With data, running workspaces are refused: Desktop keeps
    /// its databases open and a copy taken meanwhile may be inconsistent.
    /// </summary>
    public ExportResult Export(IReadOnlyList<string> ids, string zipPath, bool includeData, CancellationToken ct = default)
    {
        if (includeData)
        {
            var running = Tracker.RunningWorkspaceIds();
            var busy = ids.Where(running.Contains).Select(id => Store.GetWorkspace(id)?.Name ?? id).ToList();
            if (busy.Count > 0)
                throw new InvalidOperationException($"실행 중인 워크스페이스는 데이터와 함께 내보낼 수 없습니다: {string.Join(", ", busy)}\nDesktop 창을 먼저 닫거나 '설정만' 내보내세요.");
        }
        return WorkspaceArchive.Export(Store, Paths, ids, zipPath, includeData, ct);
    }

    /// <summary>Imports a backup .zip, then renders icons and tells the gateway about the new workspaces.</summary>
    public ImportResult Import(string zipPath, IReadOnlyCollection<string>? onlyIds = null, CancellationToken ct = default)
    {
        var result = WorkspaceArchive.Import(Store, Paths, zipPath, onlyIds, ct);
        foreach (var w in result.Workspaces)
        {
            try { RenderIcon(w.Workspace); } catch { /* the archived .ico stays; the list re-renders on demand */ }
            NotifyGateway(w.Workspace.Id);
        }
        if (result.ProvidersNeedingKey.Count > 0) GatewayPipe.Send("invalidate-all", 500);
        return result;
    }

    public void SaveProvider(Provider p, bool updateApiKey)
    {
        Store.SaveProvider(p, updateApiKey);
        GatewayPipe.Send("invalidate-all", 500);
    }

    public void DeleteProvider(string id)
    {
        Store.DeleteProvider(id);
        GatewayPipe.Send("invalidate-all", 500);
    }

    public static void NotifyGateway(string wsId) => GatewayPipe.Send("invalidate " + wsId, 500);
}
