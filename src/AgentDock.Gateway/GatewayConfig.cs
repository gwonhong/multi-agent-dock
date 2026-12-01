using System.Collections.Concurrent;
using AgentDock.Core;
using AgentDock.Core.Data;

namespace AgentDock.Gateway;

/// <summary>Everything the gateway needs to serve one workspace (resolved from DB rows).</summary>
public sealed record WorkspaceRoute(
    string WorkspaceId,
    string Token,
    IReadOnlyList<Mapping> Mappings,
    Provider? Provider);

public interface IGatewayConfigSource
{
    /// <summary>Null when the workspace does not exist.</summary>
    WorkspaceRoute? Get(string workspaceId);

    void Invalidate(string? workspaceId);
}

/// <summary>
/// Reads agentdock.db read-only and caches per workspace. Unknown ids are looked up again every time, so a gateway
/// restart or a workspace created after start needs no extra state (3.3). The app sends "invalidate" after commits.
/// </summary>
public sealed class DbConfigSource : IGatewayConfigSource
{
    private readonly Store _store;
    private readonly ConcurrentDictionary<string, WorkspaceRoute> _cache = new(StringComparer.Ordinal);

    public DbConfigSource(Store store) => _store = store;

    public WorkspaceRoute? Get(string workspaceId)
    {
        if (_cache.TryGetValue(workspaceId, out var hit)) return hit;
        var ws = _store.GetWorkspace(workspaceId);
        if (ws is null || string.IsNullOrEmpty(ws.GatewayToken)) return null;
        var provider = ws.ProviderId is null ? null : _store.GetProvider(ws.ProviderId);
        var route = new WorkspaceRoute(ws.Id, ws.GatewayToken, ws.Mappings, provider);
        _cache[workspaceId] = route;
        return route;
    }

    public void Invalidate(string? workspaceId)
    {
        if (workspaceId is null) _cache.Clear();
        else _cache.TryRemove(workspaceId, out _);
    }
}

/// <summary>Fixed routes (tests).</summary>
public sealed class StaticConfigSource : IGatewayConfigSource
{
    private readonly ConcurrentDictionary<string, WorkspaceRoute> _routes = new();

    public StaticConfigSource(params WorkspaceRoute[] routes)
    {
        foreach (var r in routes) _routes[r.WorkspaceId] = r;
    }

    public void Set(WorkspaceRoute r) => _routes[r.WorkspaceId] = r;
    public WorkspaceRoute? Get(string workspaceId) => _routes.TryGetValue(workspaceId, out var r) ? r : null;
    public void Invalidate(string? workspaceId) { }
}
