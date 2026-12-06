using System.Collections.Concurrent;
using BeagleTerm.PowerShell.Network;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles net.* RPC methods used by the GUI's auto port-forwarding feature:
///   - net.listeners : one-shot snapshot of forwardable TCP listeners.
///   - net.watch     : start a per-client poller that pushes net.listener.added /
///                     net.listener.removed notifications as listeners come and go.
///   - net.unwatch   : stop the poller.
///
/// Detection is server-side (the session server is the source of truth, per the tmux
/// model): it runs <c>ss -tlnp</c> via <see cref="NetworkService"/> on the remote host.
/// The GUI decides whether/what to forward.
/// </summary>
internal sealed class NetRpcHandler : RpcHandlerBase
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);

    private readonly NetworkService _network = new();
    private readonly ConcurrentDictionary<string, Lazy<Poller>> _pollers = new();

    public NetRpcHandler()
    {
        Register("net.listeners", RpcWork.Plumbing, HandleListeners);
        Register("net.watch", RpcWork.Plumbing, HandleWatch);
        Register("net.unwatch", RpcWork.Plumbing, HandleUnwatch);
    }

    /// <summary>
    /// Test seam: when set, invoked inside <see cref="HandleListeners"/>'s try-block so a test can
    /// force a marker-bearing fault and verify the handler scrubs it through
    /// <see cref="RpcErrorScrub"/> (used by the error-disclosure sentinel tests) without a real
    /// socket. Production leaves this null (a single null-check on the listeners path).
    /// </summary>
    internal Action? ListenersFaultHookForTest { get; set; }

    private async Task HandleListeners(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            ListenersFaultHookForTest?.Invoke();
            var ports = await SnapshotAsync(cancellationToken);
            await client.ReplyAsync(request, new { ports }, cancellationToken);
        }
        catch (Exception ex)
        {
            // Opaque public message only — raw detail (host paths, ss/IO internals) stays in
            // ServerLog, mirroring the File/Process/Copilot handler boundaries.
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "net.listeners", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("net.listeners", ex);
        }
    }

    private Task HandleWatch(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        // Idempotent: one poller per client. A second net.watch is a no-op. Starting a poller is a
        // side effect (it launches a loop), and GetOrAdd may run its factory more than once under a
        // race while keeping only one result — the losers would be live, undisposable loops. The
        // Lazy makes the factory itself side-effect free: only the winner's value is ever created.
        var lazy = _pollers.GetOrAdd(client.Id,
            _ => new Lazy<Poller>(() =>
            {
                Interlocked.Increment(ref _pollersStarted);
                return Poller.Start(this, client);
            }, LazyThreadSafetyMode.ExecutionAndPublication));
        _ = lazy.Value;
        if (LateRegistration.UndoIfClientGone(client, () => StopPoller(client.Id)))
            return Task.CompletedTask;
        return request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { watching = true }, cancellationToken);
    }

    private Task HandleUnwatch(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        StopPoller(client.Id);
        return request.IsNotification
            ? Task.CompletedTask
            : client.WriteResponseAsync(request.Id, new { watching = false }, cancellationToken);
    }

    /// <summary>Stops and disposes the poller for a disconnected client.</summary>
    public void CleanupClient(string clientId)
    {
        StopPoller(clientId);
    }

    private void StopPoller(string clientId)
    {
        if (_pollers.TryRemove(clientId, out var poller) && poller.IsValueCreated)
            poller.Value.Dispose();
    }

    /// <summary>Test seam: pollers currently registered.</summary>
    internal int PollerCountForTest => _pollers.Count;

    private int _pollersStarted;

    /// <summary>Test seam: pollers (loops) ever started by this handler.</summary>
    internal int PollersStartedForTest => Volatile.Read(ref _pollersStarted);

    /// <summary>
    /// Returns the current set of forwardable ports: TCP listeners bound to loopback or a
    /// wildcard address, deduped by port, excluding SSH (22) which is never user-forwarded.
    /// </summary>
    private async Task<List<ForwardablePort>> SnapshotAsync(CancellationToken ct)
    {
        ListenerEntry[] listeners;
        try
        {
            listeners = await _network.GetListenersAsync(ct: ct);
        }
        catch
        {
            return [];
        }

        var byPort = new Dictionary<int, ForwardablePort>();
        foreach (var l in listeners)
        {
            if (l.Protocol is not (NetworkProtocol.Tcp or NetworkProtocol.Tcp6)) continue;
            if (l.Port == 22) continue;
            if (!IsForwardableAddress(l.Address)) continue;
            // First entry wins; a service bound on both 0.0.0.0 and :: collapses to one.
            byPort.TryAdd(l.Port, new ForwardablePort
            {
                Port = l.Port,
                Protocol = l.Protocol == NetworkProtocol.Tcp6 ? "tcp6" : "tcp",
                ProcessName = l.ProcessName,
                ServiceName = l.ServiceName,
            });
        }

        return byPort.Values.OrderBy(p => p.Port).ToList();
    }

    private static bool IsForwardableAddress(string addr)
    {
        // Loopback or wildcard binds are reachable through an SSH local forward to
        // "localhost:<port>" on the remote. Binds to a specific external NIC are not.
        return addr is "127.0.0.1" or "::1" or "0.0.0.0" or "::" or "*" or ""
            || addr.StartsWith("127.", StringComparison.Ordinal);
    }

    internal sealed record ForwardablePort
    {
        public required int Port { get; init; }
        public required string Protocol { get; init; }
        public string? ProcessName { get; init; }
        public string? ServiceName { get; init; }
    }

    /// <summary>
    /// Per-client background poller. Diffs successive listener snapshots and pushes
    /// net.listener.added / net.listener.removed notifications to its client.
    /// </summary>
    private sealed class Poller : IDisposable
    {
        private readonly NetRpcHandler _owner;
        private readonly ServerClient _client;
        private readonly CancellationTokenSource _cts = new();

        private Poller(NetRpcHandler owner, ServerClient client)
        {
            _owner = owner;
            _client = client;
            _ = RunAsync(_cts.Token);
        }

        public static Poller Start(NetRpcHandler owner, ServerClient client) => new(owner, client);

        // A listener must be absent for this many consecutive polls before we report it gone.
        // Bridges a dev server's quick restart (npm run dev / HMR) so the forward doesn't flap.
        private const int RemovalGraceCycles = 2;

        private async Task RunAsync(CancellationToken ct)
        {
            var known = new Dictionary<int, ForwardablePort>();
            var missing = new Dictionary<int, int>();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var current = await _owner.SnapshotAsync(ct);
                    var currentByPort = current.ToDictionary(p => p.Port);

                    foreach (var p in current)
                    {
                        missing.Remove(p.Port);
                        if (!known.ContainsKey(p.Port))
                        {
                            known[p.Port] = p;
                            await PushAsync("net.listener.added", p, ct);
                        }
                    }

                    foreach (var port in known.Keys.ToList())
                    {
                        if (currentByPort.ContainsKey(port)) continue;
                        var misses = missing.GetValueOrDefault(port) + 1;
                        if (misses < RemovalGraceCycles)
                        {
                            missing[port] = misses; // tolerate a transient gap (HMR restart)
                            continue;
                        }
                        missing.Remove(port);
                        known.Remove(port);
                        await PushAsync("net.listener.removed",
                            new ForwardablePort { Port = port, Protocol = "tcp" }, ct);
                    }

                    await Task.Delay(PollInterval, ct);
                }
            }
            catch (OperationCanceledException) { /* stopped */ }
            catch (Exception ex)
            {
                ServerLog.Log($"net poller for {_client.Id[..8]} stopped: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private async Task PushAsync(string method, ForwardablePort port, CancellationToken ct)
        {
            var notification = JsonRpcProtocol.SerializeNotification(method, new
            {
                port = port.Port,
                protocol = port.Protocol,
                processName = port.ProcessName,
                serviceName = port.ServiceName,
            });
            await _client.WriteLineAsync(notification, ct);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { /* already disposed */ }
            _cts.Dispose();
        }
    }
}
