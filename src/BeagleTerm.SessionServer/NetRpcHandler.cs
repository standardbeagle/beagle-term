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

    /// <summary>
    /// The cheap half of a poll: the forwardable TCP ports, read from the kernel's own tables, or null where
    /// they cannot be read that way (not Linux, no procfs). See <see cref="ListenerTracker"/>.
    /// </summary>
    internal Func<IReadOnlySet<int>?> PortProbe { get; set; } = ProbeForwardablePorts;

    /// <summary>The costly half: <c>ss</c>, which names the process behind each port.</summary>
    internal Func<CancellationToken, Task<List<ForwardablePort>>>? SnapshotOverrideForTest { get; set; }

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
            // ServerLog, mirroring the File/Process/ACP handler boundaries.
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
        if (SnapshotOverrideForTest is { } fake) return await fake(ct);
        ListenerEntry[] listeners;
        try
        {
            // TCP only: a forward is a TCP forward, and the UDP half was a second `ss` every poll for nothing.
            listeners = await _network.GetTcpListenersAsync(ct);
        }
        catch
        {
            return [];
        }

        var byPort = new Dictionary<int, ForwardablePort>();
        foreach (var l in listeners)
        {
            if (!IsForwardable(l)) continue;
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

    /// <summary>Whether a listener is one <see cref="SnapshotAsync"/> would report: the one filter both halves share.</summary>
    internal static bool IsForwardable(ListenerEntry l) =>
        l.Protocol is NetworkProtocol.Tcp or NetworkProtocol.Tcp6 && l.Port != 22 && IsForwardableAddress(l.Address);

    private static IReadOnlySet<int>? ProbeForwardablePorts()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            if (NetworkService.ReadKernelTcpListeners() is not { } listeners) return null;
            return listeners.Where(IsForwardable).Select(l => l.Port).ToHashSet();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsForwardableAddress(string addr)
    {
        // Loopback or wildcard binds are reachable through an SSH local forward to "localhost:<port>" on the remote.
        // Binds to a specific external NIC are not, nor is another address of 127.0.0.0/8, where a host's own DNS
        // listens (systemd-resolved on 127.0.0.53, docker on 127.0.0.11).
        return addr is "127.0.0.1" or "::1" or "0.0.0.0" or "::" or "*" or "";
    }

    internal sealed record ForwardablePort
    {
        public required int Port { get; init; }
        public required string Protocol { get; init; }
        public string? ProcessName { get; init; }
        public string? ServiceName { get; init; }
    }

    /// <summary>
    /// One poller's view of the listeners, read cheaply when nothing changed. <c>ss -tlnp</c> names each port's
    /// process by walking every process's open files on the host, and ran (with a second <c>ss</c> for UDP) every
    /// 1.5 s for every watching window: on a host running agents and builds that was more CPU than the daemon
    /// itself spent on everything else. The set of ports is in the kernel's own table, which costs one small
    /// read, so <c>ss</c> runs only when that set differs from the one it last reported — a port appearing or
    /// going is exactly what a poll is for. Where the table cannot be read (<see cref="PortProbe"/> null), every
    /// tick runs the snapshot, as before.
    /// </summary>
    internal sealed class ListenerTracker(
        Func<IReadOnlySet<int>?> probe, Func<CancellationToken, Task<List<ForwardablePort>>> snapshot)
    {
        private HashSet<int>? _reported;
        private List<ForwardablePort> _last = [];

        /// <summary>How many times the costly snapshot ran (the regression guard counts it).</summary>
        public int Snapshots { get; private set; }

        public async Task<List<ForwardablePort>> NextAsync(CancellationToken ct)
        {
            var ports = probe();
            if (ports is not null && _reported is not null && _reported.SetEquals(ports)) return _last;
            _last = await snapshot(ct);
            Snapshots++;
            // Compared next time against what the snapshot SAW, not what the probe saw: a port that came or went
            // between the two reads differs from it next tick, and the snapshot runs again.
            _reported = ports is null ? null : _last.Select(p => p.Port).ToHashSet();
            return _last;
        }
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
            var tracker = new ListenerTracker(_owner.PortProbe, _owner.SnapshotAsync);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var current = await tracker.NextAsync(ct);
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
