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
}

/// <summary>In-memory policy store (no persistence). Useful for tests.</summary>
internal sealed class InMemoryForwardPolicyStore : IForwardPolicyStore
{
    private readonly ConcurrentDictionary<(string, int), ForwardPolicy> _map = new();
    public ForwardPolicy Get(string connectionKey, int port)
        => _map.TryGetValue((connectionKey, port), out var p) ? p : ForwardPolicy.Ask;
    public void Set(string connectionKey, int port, ForwardPolicy policy)
        => _map[(connectionKey, port)] = policy;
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

    public PortForwardService(
        string sessionManagerId,
        string connectionKey,
        WorkspaceConnection connection,
        Action<string, object?> send,
        IForwardPolicyStore policy)
    {
        _sessionManagerId = sessionManagerId;
        _connectionKey = connectionKey;
        _host = connection.Host;
        _connection = connection;
        _send = send;
        _policy = policy;
    }

    /// <summary>The session manager whose connection this service forwards (for message tagging).</summary>
    public string SessionManagerId => _sessionManagerId;

    /// <summary>Subscribes to listener notifications and asks the server to start polling.</summary>
    public void Start()
    {
        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) => OnNotification(e);
        _tracker.Track(
            () => _connection.NotificationReceived += handler,
            () => _connection.NotificationReceived -= handler);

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
            Protocol = GetString(p, "protocol") ?? "tcp",
            ProcessName = GetString(p, "processName"),
            ServiceName = GetString(p, "serviceName"),
        };
        _detected[port] = detected;

        var policy = _policy.Get(_connectionKey, port);
        EmitDetected(detected, policy);

        if (policy == ForwardPolicy.Always && !_active.ContainsKey(port))
            _ = StartForwardAsync(port);
    }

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

    /// <summary>Starts a local forward for <paramref name="remotePort"/> (idempotent).</summary>
    public async Task StartForwardAsync(int remotePort)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        if (_active.ContainsKey(remotePort)) return;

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
                sessionManagerId = _sessionManagerId, remotePort, error = ex.Message,
            });
            return;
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
            // Lost a race; tear down our just-created listener.
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
            return;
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

        await Task.CompletedTask;
    }

    /// <summary>Stops a local forward (idempotent).</summary>
    public void StopForward(int remotePort)
    {
        if (!_active.TryRemove(remotePort, out var forward)) return;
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
            _ = StartForwardAsync(remotePort);
        else if (policy == ForwardPolicy.Never)
            StopForward(remotePort);
    }

    /// <summary>Emits the current detected/active set (for panel open / reattach).</summary>
    public void EmitList()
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

        _send("forward:list:result", new { sessionManagerId = _sessionManagerId, host = _host, forwards });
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
            try
            {
                using var localStream = local.GetStream();
                await using var remote = await _connection.OpenForwardedStreamAsync("localhost", remotePort, ct);
                var toRemote = localStream.CopyToAsync(remote, ct);
                var toLocal = remote.CopyToAsync(localStream, ct);
                await Task.WhenAny(toRemote, toLocal);
            }
            catch (Exception ex)
            {
                if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
                    DiagnosticLog.Log($"[port-forward] pump {_host}:{remotePort} closed: {ex.Message}");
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

    private static string? GetString(JsonElement p, string name)
        => p.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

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
