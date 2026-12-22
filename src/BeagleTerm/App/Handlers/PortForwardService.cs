using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Remembered per-port forwarding decision. Persisted on the connection profile (Phase 3);
/// unset means "ask" (the GUI shows a prompt the first time the port appears).
/// </summary>
internal enum ForwardPolicy
{
    Ask,
    Always,
    Never,
}

/// <summary>
/// Persists per-port forwarding decisions for a connection. Phase 3 backs this with the
/// connection profile; Phase 1/2 uses an in-memory implementation.
/// </summary>
internal interface IForwardPolicyStore
{
    ForwardPolicy Get(string connectionKey, int port);
    void Set(string connectionKey, int port, ForwardPolicy policy);

    /// <summary>
    /// Ports the user forwarded by hand (without committing to Always) and has not stopped.
    /// The tunnel itself is GUI-owned and cannot outlive the process, so this record is what
    /// lets a restart re-establish the user's forwards instead of coming back with none —
    /// starting a forward is a decision, and closing the app is not the opposite decision.
    /// </summary>
    IReadOnlyCollection<int> GetStartedPorts(string connectionKey);
    void SetStartedPorts(string connectionKey, IReadOnlyCollection<int> ports);
}

/// <summary>In-memory policy store (no persistence). Useful for tests.</summary>
internal sealed class InMemoryForwardPolicyStore : IForwardPolicyStore
{
    private readonly ConcurrentDictionary<(string, int), ForwardPolicy> _map = new();
    private readonly ConcurrentDictionary<string, int[]> _started = new();
    public ForwardPolicy Get(string connectionKey, int port)
        => _map.TryGetValue((connectionKey, port), out var p) ? p : ForwardPolicy.Ask;
    public void Set(string connectionKey, int port, ForwardPolicy policy)
        => _map[(connectionKey, port)] = policy;
    public IReadOnlyCollection<int> GetStartedPorts(string connectionKey)
        => _started.TryGetValue(connectionKey, out var ports) ? ports : [];
    public void SetStartedPorts(string connectionKey, IReadOnlyCollection<int> ports)
        => _started[connectionKey] = ports.ToArray();
}

/// <summary>
/// Persists per-port forwarding decisions to the server-side key/value store, scoped by
/// connection key. Survives GUI restarts, so a remembered Always/Never sticks per connection.
/// </summary>
internal sealed class SessionStoreForwardPolicyStore : IForwardPolicyStore
{
    private readonly SessionStore _store;

    public SessionStoreForwardPolicyStore(SessionStore store) => _store = store;

    public ForwardPolicy Get(string connectionKey, int port) => Parse(_store.GetUiPreference(Key(connectionKey, port)));

    public void Set(string connectionKey, int port, ForwardPolicy policy)
        => _store.SetUiPreference(Key(connectionKey, port), Stringify(policy));

    private static string Key(string connectionKey, int port) => $"forward.policy::{connectionKey}::{port}";

    public IReadOnlyCollection<int> GetStartedPorts(string connectionKey)
    {
        var raw = _store.GetUiPreference(StartedKey(connectionKey));
        if (string.IsNullOrEmpty(raw)) return [];
        try { return JsonSerializer.Deserialize<int[]>(raw) ?? []; }
        catch (JsonException) { return []; }
    }

    public void SetStartedPorts(string connectionKey, IReadOnlyCollection<int> ports)
        => _store.SetUiPreference(StartedKey(connectionKey), JsonSerializer.Serialize(ports.ToArray()));

    private static string StartedKey(string connectionKey) => $"forward.started::{connectionKey}";

    private static ForwardPolicy Parse(string? s) => s switch
    {
        "always" => ForwardPolicy.Always,
        "never" => ForwardPolicy.Never,
        _ => ForwardPolicy.Ask,
    };

    private static string Stringify(ForwardPolicy p) => p switch
    {
        ForwardPolicy.Always => "always",
        ForwardPolicy.Never => "never",
        _ => "ask",
    };
}

/// <summary>
/// Manages auto port-forwarding for a single SSH workspace connection:
///   - subscribes to the server's net.listener.added/removed notifications,
///   - applies the remembered per-port policy (ask / always / never),
///   - opens/closes SSH local forwards (127.0.0.1:&lt;local&gt; → remote localhost:&lt;remote&gt;).
///
/// One instance per sessionManagerId, owned by <see cref="PortForwardMessageHandler"/>.
/// </summary>
internal sealed class PortForwardService : IDisposable
{
    private readonly string _sessionManagerId;
    private readonly string _connectionKey;
    private readonly string _host;
    private readonly WorkspaceConnection _connection;
    private readonly Action<string, object?> _send;
    private readonly IForwardPolicyStore _policy;
    private readonly EventSubscriptionTracker _tracker = new();

    private readonly ConcurrentDictionary<int, DetectedPort> _detected = new();
    private readonly ConcurrentDictionary<int, ActiveForward> _active = new();
    private int _disposed;
    private int _started;

    public PortForwardService(
        string sessionManagerId,
        string connectionKey,
        WorkspaceConnection connection,
        Action<string, object?> send,
        IForwardPolicyStore policy,
        Action<PortForwardService>? connectionClosed = null)
    {
        _sessionManagerId = sessionManagerId;
        _connectionKey = connectionKey;
        _host = connection.Host;
        _connection = connection;
        _send = send;
        _policy = policy;
        _connectionClosed = connectionClosed;
    }

    private readonly Action<PortForwardService>? _connectionClosed;

    /// <summary>The session manager whose connection this service forwards (for message tagging).</summary>
    public string SessionManagerId => _sessionManagerId;

    /// <summary>The connection this service forwards over (fixed for its lifetime).</summary>
    internal WorkspaceConnection Connection => _connection;

    /// <summary>The connection key this service is shared under.</summary>
    internal string ConnectionKey => _connectionKey;

    /// <summary>Subscribes to listener notifications and asks the server to start polling.</summary>
    public void Start()
    {
        Volatile.Write(ref _started, 1);
        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) => OnNotification(e);
        _tracker.Track(
            () => _connection.NotificationReceived += handler,
            () => _connection.NotificationReceived -= handler);

        // The owner learns when the connection under this service is gone, so it can let go of
        // the service (and the dead connection it pins) instead of holding both until a watcher
        // leaves or a reconnect happens to replace them.
        if (_connectionClosed is { } closed)
        {
            EventHandler onClosed = (_, _) => closed(this);
            _tracker.Track(
                () => _connection.Closed += onClosed,
                () => _connection.Closed -= onClosed);
        }

        // Fire-and-forget: tell the remote daemon to start polling listeners for this bridge.
        _ = SafeSendNotificationAsync("net.watch");
    }

    private async Task SafeSendNotificationAsync(string method)
    {
        try { await _connection.SendNotificationAsync(method); }
        catch (Exception ex) { DiagnosticLog.Log($"[port-forward] {method} failed for {_host}: {ex.Message}"); }
    }

    private void OnNotification(WorkspaceNotificationEventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        if (e.Params is not { } p || p.ValueKind != JsonValueKind.Object) return;

        switch (e.Method)
        {
            case "net.listener.added": OnListenerAdded(p); break;
            case "net.listener.removed": OnListenerRemoved(p); break;
        }
    }

    private void OnListenerAdded(JsonElement p)
    {
        if (!p.TryGetProperty("port", out var portEl) || portEl.ValueKind != JsonValueKind.Number) return;
        var port = portEl.GetInt32();

        var detected = new DetectedPort
        {
            Port = port,
            Protocol = JsonPayload.String(p, "protocol") ?? "tcp",
            ProcessName = JsonPayload.String(p, "processName"),
            ServiceName = JsonPayload.String(p, "serviceName"),
        };
        _detected[port] = detected;

        var policy = _policy.Get(_connectionKey, port);
        EmitDetected(detected, policy);

        // Always re-forwards by standing policy. A user-STARTED port re-forwards too — the user
        // opened it and never stopped it, and both a GUI restart and a dev-server restart arrive
        // here as a fresh detection. Never wins over a stale started record: an explicit "never"
        // is the stronger, later statement.
        if (policy != ForwardPolicy.Never
            && (policy == ForwardPolicy.Always || IsUserStarted(port))
            && !_active.ContainsKey(port))
        {
            _ = StartForwardAsync(port);
        }
    }

    /// <summary>Whether the user forwarded this port by hand and has not stopped it since.</summary>
    private bool IsUserStarted(int port) => _policy.GetStartedPorts(_connectionKey).Contains(port);

    private void MarkUserStarted(int port, bool started)
    {
        lock (_startedLock)
        {
            var ports = new HashSet<int>(_policy.GetStartedPorts(_connectionKey));
            var changed = started ? ports.Add(port) : ports.Remove(port);
            if (changed) _policy.SetStartedPorts(_connectionKey, ports);
        }
    }

    private readonly object _startedLock = new();

    private void OnListenerRemoved(JsonElement p)
    {
        if (!p.TryGetProperty("port", out var portEl) || portEl.ValueKind != JsonValueKind.Number) return;
        var port = portEl.GetInt32();

        _detected.TryRemove(port, out _);
        StopForward(port);
        _send("forward:removed", new { sessionManagerId = _sessionManagerId, remotePort = port });
    }

    private void EmitDetected(DetectedPort d, ForwardPolicy policy)
    {
        _send("forward:detected", new
        {
            sessionManagerId = _sessionManagerId,
            host = _host,
            remotePort = d.Port,
            protocol = d.Protocol,
            processName = d.ProcessName,
            serviceName = d.ServiceName,
            policy = PolicyString(policy),
            active = _active.ContainsKey(d.Port),
        });
    }

    /// <summary>
    /// Starts a local forward for <paramref name="remotePort"/> (idempotent).
    /// <paramref name="userInitiated"/> records the decision so a restart re-establishes it —
    /// auto-starts (policy, resurrection) must not re-record what is already recorded, and a
    /// failed bind still records: the user's intent does not depend on the attempt landing.
    /// </summary>
    /// <returns>The local port the forward listens on, or null when none could be started.</returns>
    public Task<int?> StartForwardAsync(int remotePort, bool userInitiated = false)
    {
        if (Volatile.Read(ref _disposed) == 1) return Task.FromResult<int?>(null);
        if (!userInitiated) return Task.FromResult(Start(remotePort)?.LocalPort);
        lock (_whose)
        {
            MarkUserStarted(remotePort, true);
            return Task.FromResult(Start(remotePort)?.LocalPort);
        }
    }

    /// <summary>
    /// The forward of a port: found, or started and then <c>Own</c> names it, for <see cref="StopOwn"/>. Which of the two it was is decided by the one
    /// add that wins, so a forward somebody else starts in the same moment is never taken for one's own.
    /// </summary>
    public (int LocalPort, object? Own)? Start(int remotePort)
    {
        if (Volatile.Read(ref _disposed) == 1) return null;
        if (_active.TryGetValue(remotePort, out var existing)) return (existing.LocalPort, null);

        TcpListener listener;
        int localPort;
        try
        {
            listener = BindLocal(remotePort, out localPort);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[port-forward] bind failed for {_host}:{remotePort}: {ex.Message}");
            _send("forward:error", new
            {
                sessionManagerId = _sessionManagerId, remotePort, error = ErrorSanitizer.ForClient(ex),
            });
            return null;
        }

        var cts = new CancellationTokenSource();
        var forward = new ActiveForward
        {
            RemotePort = remotePort,
            LocalPort = localPort,
            Listener = listener,
            Cts = cts,
            ServiceName = _detected.TryGetValue(remotePort, out var d) ? d.ServiceName : null,
        };

        if (!_active.TryAdd(remotePort, forward))
        {
            // Lost a race; tear down our just-created listener. The winner's port is the answer.
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
            return _active.TryGetValue(remotePort, out var winner) ? (winner.LocalPort, null) : null;
        }

        _ = AcceptLoopAsync(forward, cts.Token);

        _send("forward:started", new
        {
            sessionManagerId = _sessionManagerId,
            host = _host,
            remotePort,
            localPort,
            remapped = localPort != remotePort,
            serviceName = forward.ServiceName,
        });

        return (localPort, forward);
    }

    /// <summary>Stops the forward <see cref="Start"/> named, and no other on that port: not one started since, nor one the user has asked for since.</summary>
    public void StopOwn(int remotePort, object own)
    {
        lock (_whose)
            if (own is ActiveForward f && !IsUserStarted(remotePort) && _active.TryRemove(new KeyValuePair<int, ActiveForward>(remotePort, f))) End(remotePort, f);
    }

    /// <summary>The user taking a forward over and a lease letting it go are one or the other, never both.</summary>
    private readonly object _whose = new();

    /// <summary>
    /// Stops a local forward (idempotent). Only a USER stop clears the started record: the
    /// lifecycle stops (a vanished remote listener, this service being disposed on shutdown or
    /// reconnect) are not the user deciding they no longer want the forward, and clearing on
    /// them is exactly what would stop a forward surviving a dev-server or GUI restart.
    /// </summary>
    public void StopForward(int remotePort, bool userInitiated = false)
    {
        if (userInitiated) MarkUserStarted(remotePort, false);
        if (_active.TryRemove(remotePort, out var forward)) End(remotePort, forward);
    }

    private void End(int remotePort, ActiveForward forward)
    {
        try { forward.Cts.Cancel(); } catch { /* disposed */ }
        try { forward.Listener.Stop(); } catch { /* already stopped */ }
        forward.Cts.Dispose();
        _send("forward:stopped", new { sessionManagerId = _sessionManagerId, remotePort });
    }

    /// <summary>Persists a per-port decision and applies it immediately.</summary>
    public void SetPolicy(int remotePort, ForwardPolicy policy)
    {
        _policy.Set(_connectionKey, remotePort, policy);
        if (policy == ForwardPolicy.Always)
        {
            _ = StartForwardAsync(remotePort);
        }
        else if (policy == ForwardPolicy.Never)
        {
            // An explicit Never supersedes any earlier one-off start; clearing the record keeps
            // the two stores from ever disagreeing about this port.
            MarkUserStarted(remotePort, false);
            StopForward(remotePort);
        }
    }

    /// <summary>Emits the current detected/active set (for panel open / reattach).</summary>
    public void EmitList() => _send("forward:list:result", Snapshot());

    /// <summary>
    /// The current detected/active set as a <c>forward:list:result</c> payload. Detection is
    /// edge-triggered — a listener is announced once, when it appears — so this is the only way
    /// someone who started watching afterwards learns what is already there.
    /// </summary>
    public object Snapshot()
    {
        var forwards = _detected.Values.Select(d =>
        {
            _active.TryGetValue(d.Port, out var a);
            return new
            {
                remotePort = d.Port,
                localPort = a?.LocalPort,
                protocol = d.Protocol,
                processName = d.ProcessName,
                serviceName = d.ServiceName,
                policy = PolicyString(_policy.Get(_connectionKey, d.Port)),
                active = a is not null,
            };
        }).ToList();

        return new { sessionManagerId = _sessionManagerId, host = _host, forwards };
    }

    private async Task AcceptLoopAsync(ActiveForward forward, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient local;
                try { local = await forward.Listener.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }

                _ = PumpAsync(local, forward.RemotePort, ct);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[port-forward] accept loop ended for {_host}:{forward.RemotePort}: {ex.Message}");
        }
    }

    private async Task PumpAsync(TcpClient local, int remotePort, CancellationToken ct)
    {
        using (local)
        {
            Stream remote;
            try
            {
                remote = await _connection.OpenForwardedStreamAsync("localhost", remotePort, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A connection that could not be carried at all is always logged: it is the only
                // trace of a forward that accepts and then closes, which is what a refused SSH
                // forwarding channel looked like — a browser's sign-in callback that just failed.
                DiagnosticLog.Log($"[port-forward] could not reach {_host}:{remotePort}: {ex.GetType().Name}: {ex.Message}");
                return;
            }
            catch (Exception)
            {
                return;
            }

            await using (remote)
            {
                try
                {
                    using var localStream = local.GetStream();
                    await TunnelRelay.RunAsync(
                        localStream, remote,
                        shutdownLocalWrite: () => { try { local.Client.Shutdown(SocketShutdown.Send); } catch { } },
                        shutdownRemoteWrite: () => WorkspaceConnection.ShutdownForwardedWrite(remote),
                        ct);
                }
                catch (Exception ex)
                {
                    if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
                        DiagnosticLog.Log($"[port-forward] pump {_host}:{remotePort} closed: {ex.Message}");
                }
            }
        }
    }

    private static TcpListener BindLocal(int preferredPort, out int localPort)
    {
        // Prefer the same port number so links the user copies stay intuitive; fall back to an
        // OS-assigned free port and report the remap.
        try
        {
            var l = new TcpListener(IPAddress.Loopback, preferredPort);
            l.Start();
            localPort = preferredPort;
            return l;
        }
        catch (SocketException)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            localPort = ((IPEndPoint)l.LocalEndpoint).Port;
            return l;
        }
    }

    private static string PolicyString(ForwardPolicy p) => p switch
    {
        ForwardPolicy.Always => "always",
        ForwardPolicy.Never => "never",
        _ => "ask",
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _tracker.Dispose();
        foreach (var port in _active.Keys.ToList())
            StopForward(port);
        // net.watch/net.unwatch act on the shared bridge, so only an instance that sent watch may
        // send unwatch — a never-started candidate that lost a creation race would otherwise
        // switch off the winner's watch.
        if (Volatile.Read(ref _started) == 1)
            _ = SafeSendNotificationAsync("net.unwatch");
    }

    private sealed record DetectedPort
    {
        public required int Port { get; init; }
        public required string Protocol { get; init; }
        public string? ProcessName { get; init; }
        public string? ServiceName { get; init; }
    }

    private sealed class ActiveForward
    {
        public required int RemotePort { get; init; }
        public required int LocalPort { get; init; }
        public required TcpListener Listener { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public string? ServiceName { get; init; }
    }
}
