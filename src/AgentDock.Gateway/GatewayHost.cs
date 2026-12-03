using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AgentDock.Core;
using AgentDock.Core.Data;
using AgentDock.Core.Ipc;
using AgentDock.Core.Launch;
using AgentDock.Core.Prep;
using Microsoft.AspNetCore.Builder;

namespace AgentDock.Gateway;

/// <summary>
/// The background process behind <c>AgentDock.exe serve</c>: Kestrel gateway + named pipe for change notifications +
/// plugin path watcher + idle shutdown (10 minutes after the last workspace Desktop exits, 3.3).
/// </summary>
public sealed class GatewayHost : IAsyncDisposable
{
    private readonly AgentDockPaths _paths;
    private readonly DbConfigSource _config;
    private readonly RequestLog _log = new();
    private readonly InstanceTracker _tracker;
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _idleTimeout;
    private readonly Action<string> _diag;
    private WebApplication? _app;
    private FileSystemWatcher? _pluginWatcher;
    private Timer? _debounce;
    private DateTime _lastActive = DateTime.UtcNow;
    private HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

    public GatewayHost(AgentDockPaths paths, TimeSpan? idleTimeout = null, Action<string>? diagnostics = null)
    {
        _paths = paths;
        var store = new Store(new AgentDockDb(paths, readOnly: true));
        Port = store.GatewayPort;
        _config = new DbConfigSource(store);
        _tracker = new InstanceTracker(paths);
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(10);
        _diag = diagnostics ?? (_ => { });
        _log.Sink = e => _diag($"{e.WorkspaceId} {e.Kind} {e.ClientModel} -> {e.Upstream} ({e.Via}) {e.Status} {e.LatencyMs}ms{(e.Note is null ? "" : " " + e.Note)}");
    }

    public int Port { get; }

    /// <summary>Workspaces with a running Desktop, as of the last idle check (every 20 s).</summary>
    public IReadOnlyCollection<string> RunningWorkspaces => _running;

    public async Task RunAsync()
    {
        _app = GatewayServer.Build(new GatewayOptions { Port = Port, Config = _config, Log = _log });
        await _app.StartAsync(_stop.Token);
        _diag($"gateway listening on http://127.0.0.1:{Port}");

        StartPluginWatcher();
        var pipeTask = Task.Run(() => PipeLoop(_stop.Token));
        var idleTask = Task.Run(() => IdleLoop(_stop.Token));
        try
        {
            await Task.Delay(Timeout.Infinite, _stop.Token);
        }
        catch (OperationCanceledException) { }
        _diag("gateway stopping");
        await _app.StopAsync(CancellationToken.None);
        await Task.WhenAll(pipeTask.ContinueWith(_ => { }), idleTask.ContinueWith(_ => { }));
    }

    public void Stop() => _stop.Cancel();

    // ---------- named pipe ----------

    private async Task PipeLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(GatewayPipe.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                var s = server;
                server = null;
                _ = Task.Run(() => Serve(s, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (IOException e)
            {
                _diag("pipe error: " + e.Message);
                await Task.Delay(500, ct).ContinueWith(_ => { });
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private async Task Serve(NamedPipeServerStream s, CancellationToken ct)
    {
        await using (s)
        {
            try
            {
                using var reader = new StreamReader(s, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(s, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct);
                await writer.WriteLineAsync(Handle(line ?? ""));
            }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
        }
    }

    internal string Handle(string line)
    {
        var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts.ElementAtOrDefault(0) ?? "";
        var arg = parts.ElementAtOrDefault(1);
        switch (cmd)
        {
            case "ping":
                return $"pong {Port}";
            case "invalidate":
                _config.Invalidate(arg);
                return "ok";
            case "invalidate-all":
                _config.Invalidate(null);
                return "ok";
            case "launched":
                _lastActive = DateTime.UtcNow;
                if (arg is not null) _config.Invalidate(arg);
                return "ok";
            case "status":
                return JsonSerializer.Serialize(new
                {
                    port = Port,
                    running = _running.ToArray(),
                    recent = _log.Recent(50),
                });
            case "stop":
                _stop.CancelAfter(100);
                return "ok";
            default:
                return "error unknown command";
        }
    }

    // ---------- idle shutdown ----------

    private async Task IdleLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct)) return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            _running = _tracker.RunningWorkspaceIds();
            if (_running.Count > 0) _lastActive = DateTime.UtcNow;
            else if (DateTime.UtcNow - _lastActive > _idleTimeout)
            {
                _diag($"no workspace instance for {_idleTimeout.TotalMinutes:0} min — exiting");
                _stop.Cancel();
                return;
            }
        }
    }

    // ---------- plugin path normalizer (4.2) ----------

    private void StartPluginWatcher()
    {
        var normalizer = new PluginPathNormalizer(_paths);
        try { Report(normalizer.NormalizeAll()); } catch (Exception e) { _diag("normalize: " + e.Message); }
        if (!Directory.Exists(_paths.UserPluginsDir)) return;
        _debounce = new Timer(_ =>
        {
            try { Report(normalizer.NormalizeAll()); } catch (Exception e) { _diag("normalize: " + e.Message); }
        });
        _pluginWatcher = new FileSystemWatcher(_paths.UserPluginsDir, "*.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            IncludeSubdirectories = false,
        };
        FileSystemEventHandler onChange = (_, e) =>
        {
            if (PluginPathNormalizer.Files.Contains(Path.GetFileName(e.FullPath), StringComparer.OrdinalIgnoreCase))
                _debounce.Change(700, Timeout.Infinite);
        };
        _pluginWatcher.Changed += onChange;
        _pluginWatcher.Created += onChange;
        _pluginWatcher.Renamed += (s, e) => onChange(s, e);
        _pluginWatcher.EnableRaisingEvents = true;
    }

    private void Report(int n)
    {
        if (n > 0) _diag($"plugin path normalizer rewrote {n} workspace path(s) to {_paths.UserPluginsDir}");
    }

    public async ValueTask DisposeAsync()
    {
        _pluginWatcher?.Dispose();
        if (_debounce is not null) await _debounce.DisposeAsync();
        if (_app is not null) await _app.DisposeAsync();
        _stop.Dispose();
    }
}
