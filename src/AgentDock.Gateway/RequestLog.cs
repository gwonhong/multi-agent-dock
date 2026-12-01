using System.Collections.Concurrent;

namespace AgentDock.Gateway;

/// <summary>One gateway request (no bodies, no secrets).</summary>
public sealed record RequestEntry(
    DateTimeOffset Time,
    string WorkspaceId,
    string Kind,
    string? ClientModel,
    string? Upstream,
    string? Via,
    int Status,
    long LatencyMs,
    bool Stream,
    int? InputTokens,
    int? OutputTokens,
    string? Note);

/// <summary>Recent requests in memory (for the GUI gateway panel) + an optional line sink (log file).</summary>
public sealed class RequestLog
{
    private readonly ConcurrentQueue<RequestEntry> _entries = new();
    private readonly int _capacity;

    public RequestLog(int capacity = 500) => _capacity = capacity;

    public Action<RequestEntry>? Sink { get; set; }

    public void Add(RequestEntry e)
    {
        _entries.Enqueue(e);
        while (_entries.Count > _capacity && _entries.TryDequeue(out _)) { }
        try { Sink?.Invoke(e); } catch { /* logging must never break a request */ }
    }

    public IReadOnlyList<RequestEntry> Recent(int max = 100, string? workspaceId = null) =>
        _entries.Reverse().Where(e => workspaceId is null || e.WorkspaceId == workspaceId).Take(max).ToList();
}
