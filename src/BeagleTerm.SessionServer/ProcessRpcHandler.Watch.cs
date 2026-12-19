using System.Collections.Concurrent;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.watch</c> / <c>process.unwatch</c> (docs/features/term-watch.md): a read-only subscription to
/// one terminal's screen — a snapshot, then deltas of changed rows, cursor, size and alternate screen, then
/// changes of activity state, then the exit — as <c>process.watchEvent</c> notifications.
///
/// <para>
/// Who may watch is who may read: any authenticated client may watch any live terminal, exactly as
/// <c>process.preview</c> (<c>term read</c>, <c>terminal_read</c>) reads one. A watcher never claims the
/// terminal, never reads the ring a holder drains and never touches flow control: it reads the daemon's
/// screen (<see cref="PtyScreen"/>) on its own timer (<see cref="ScreenWatchHub"/>). Two refusals are its
/// own: a terminal its caller's token proves is ITSELF (each line it printed would redraw the screen it
/// watches, forever), and a pipes process, which has no screen.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    internal const int MaxWatchesPerClient = 16;
    /// <summary>
    /// A window's bound: the web host is ONE connection that relays every paired phone's terminal views
    /// (each device is bounded by the host, <c>DeviceSocketHub.MaxWatchesPerDevice</c>).
    /// </summary>
    internal const int MaxWatchesPerWindow = 64;
    internal const int MaxWatches = 256;

    private readonly ConcurrentDictionary<string, ScreenWatchHub> _watchHubs = new(StringComparer.Ordinal);
    // watchId -> (client, process): unwatch and cleanup find a watcher without scanning every hub.
    private readonly ConcurrentDictionary<string, (string ClientId, string ProcessId)> _watches = new(StringComparer.Ordinal);
    private readonly object _watchLock = new();

    /// <summary>Test seam: the coalescing interval new hubs use, and their clock.</summary>
    internal TimeSpan? WatchIntervalForTest { get; set; }
    internal TimeProvider WatchClock { get; set; } = TimeProvider.System;

    /// <summary>Test seam: the hub watching <paramref name="processId"/>, if any.</summary>
    internal ScreenWatchHub? WatchHubForTest(string processId) => _watchHubs.TryGetValue(processId, out var h) ? h : null;

    private void RegisterWatchMethods()
    {
        Register("process.watch", RpcWork.Plumbing, HandleWatch);
        Register("process.unwatch", RpcWork.Plumbing, HandleUnwatch);
    }

    private async Task HandleWatch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'processId' parameter",
                new { reason = "bad-params" }, ct);
            return;
        }
        if (!_processIndex.TryGetValue(processId, out var managed) || managed.Model.State == ProcessModelState.Exited)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"No live terminal {processId} (unknown or already exited)", new { reason = "not-found", processId }, ct);
            return;
        }
        if (!managed.HasScreen)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"{processId} has no screen to watch (a pipes process; read its stream with process.transcript)",
                new { reason = "no-screen", processId }, ct);
            return;
        }
        if (CallerIdentity.Of(client, request).ProcessId == processId)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Refused: a terminal cannot watch itself (every line printed would redraw the screen it watches)",
                new { reason = "self", processId }, ct);
            return;
        }

        var styles = request.GetParam("styles") is { ValueKind: System.Text.Json.JsonValueKind.True };
        var watchId = "w-" + Guid.NewGuid().ToString("N")[..12];
        ScreenWatchHub? hub = null;
        string? refused = null;
        lock (_watchLock)
        {
            var mine = _watches.Values.Count(w => w.ClientId == client.Id);
            if (mine >= (client.IsWindow ? MaxWatchesPerWindow : MaxWatchesPerClient)) refused = "Too many watches on this connection";
            else if (_watches.Count >= MaxWatches) refused = "The daemon has too many watches";
            else
            {
                hub = _watchHubs.GetOrAdd(processId, _ => NewWatchHub(managed));
                var watcher = new ScreenWatcher(watchId, client.Id, styles,
                    line => client.WriteLineAsync(line, CancellationToken.None), hub.MarkDirty, WatchClock);
                if (hub.Add(watcher))
                {
                    _watches[watchId] = (client.Id, processId);
                    managed.WatchSignal = hub.MarkDirty;
                }
                else hub = null;
            }
        }
        if (refused is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "limit" }, ct);
            return;
        }
        if (hub is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"No live terminal {processId} (unknown or already exited)", new { reason = "not-found", processId }, ct);
            return;
        }

        // The reply first, then the snapshot: a client reads its watchId before the first line that names it.
        await client.WriteResponseAsync(request.Id, new
        {
            watchId,
            processId,
            daemonInstanceId = SessionServer.InstanceId,
            intervalMs = (int)hub.Interval.TotalMilliseconds,
        }, ct);
        hub.Tick();
    }

    /// <summary>The state a watcher is told while Ctrl+Z has the program stopped (<c>process.resume</c> continues it).</summary>
    internal const string SuspendedState = "suspended";

    private ScreenWatchHub NewWatchHub(ManagedProcess managed) =>
        new(managed.Id, managed.WatchFrame, () => managed.IsSuspended ? SuspendedState : managed.HandedState, WatchClock, WatchIntervalForTest);

    private async Task HandleUnwatch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var watchId = request.GetStringParam("watchId");
        var removed = false;
        if (!string.IsNullOrEmpty(watchId))
        {
            lock (_watchLock)
            {
                if (_watches.TryGetValue(watchId, out var w) && w.ClientId == client.Id)
                    removed = RemoveWatchLocked(watchId, w.ProcessId);
            }
        }
        if (!request.IsNotification) await client.ReplyAsync(request, new { unwatched = removed }, ct);
    }

    /// <summary>Under <see cref="_watchLock"/>. Drops the hub (and the process's signal) with its last watcher.</summary>
    private bool RemoveWatchLocked(string watchId, string processId)
    {
        _watches.TryRemove(watchId, out _);
        if (!_watchHubs.TryGetValue(processId, out var hub)) return false;
        var removed = hub.Remove(x => x.Id == watchId);
        if (hub.Count == 0)
        {
            _watchHubs.TryRemove(processId, out _);
            hub.Close();
            if (_processIndex.TryGetValue(processId, out var managed)) managed.WatchSignal = null;
        }
        return removed;
    }

    /// <summary>A disconnecting client's watches end with it.</summary>
    private void CleanupWatches(string clientId)
    {
        lock (_watchLock)
        {
            foreach (var (watchId, w) in _watches.Where(kv => kv.Value.ClientId == clientId).ToList())
                RemoveWatchLocked(watchId, w.ProcessId);
        }
    }

    /// <summary>
    /// The terminal ended: its watchers get the final frame and an <c>exit</c> line (with the code when
    /// it is known), then their streams close.
    /// </summary>
    private void EndWatches(string processId, int? exitCode)
    {
        ScreenWatchHub? hub;
        lock (_watchLock)
        {
            if (!_watchHubs.TryRemove(processId, out hub)) return;
            foreach (var watchId in _watches.Where(kv => kv.Value.ProcessId == processId).Select(kv => kv.Key).ToList())
                _watches.TryRemove(watchId, out _);
            if (_processIndex.TryGetValue(processId, out var managed)) managed.WatchSignal = null;
        }
        hub.Exit(exitCode);
    }
}
