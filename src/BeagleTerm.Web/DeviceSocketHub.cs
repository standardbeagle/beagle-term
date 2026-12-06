using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web;

/// <summary>
/// The paired devices' sockets, as the web host router's one transport (DESIGN.md: in v1 every device shares
/// one router; replies are matched by correlation id).
///
/// <para>
/// Inbound: each frame is checked against ITS device's scopes (<see cref="DeviceGate.Refuse"/>) before the router
/// sees it, and a refusal is answered on that socket alone. Outbound: a broadcast to every socket, less the
/// only the types a device may be sent (an allowlist, <see cref="DeviceGate.MaySend"/>). Each socket has a bounded queue drained by
/// one writer (the CLR allows one outstanding send per socket); a socket that cannot keep up is closed, and
/// its client reconnects and resyncs, rather than holding memory for it.
/// </para>
/// <para>
/// Bounds: <see cref="MaxSocketsPerDevice"/> per device (reserved before the upgrade, so two racing upgrades
/// cannot both take the last one), <see cref="MaxInboundBytes"/> per frame. A socket closes itself with
/// <see cref="ClosedSessionEnded"/> when its session expires, and <see cref="Cut"/> closes a revoked device's
/// sockets at once.
/// </para>
/// </summary>
internal sealed class DeviceSocketHub : IMessageTransport, IDisposable
{
    public const int MaxSocketsPerDevice = 3;
    public const int MaxInboundBytes = 256 * 1024;
    public const int OutboundQueue = 2048;
    public const WebSocketCloseStatus ClosedSessionEnded = (WebSocketCloseStatus)4401;
    public const WebSocketCloseStatus ClosedRevoked = (WebSocketCloseStatus)4403;

    private readonly ConcurrentDictionary<string, Client> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _reserved = new(StringComparer.Ordinal);
    private readonly object _reserveLock = new();
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new();

    private sealed class Client(string id, DeviceSession session, WebSocket socket)
    {
        public string Id { get; } = id;
        public DeviceSession Session { get; } = session;
        public WebSocket Socket { get; } = socket;
        public Channel<string> Outbound { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(OutboundQueue)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        public CancellationTokenSource Closing { get; } = new();
        public WebSocketCloseStatus CloseStatus = WebSocketCloseStatus.NormalClosure;
        public string CloseReason = "";
        /// <summary>1 once the host decided to close this socket (the writer sends the close frame).</summary>
        public int Closed;
    }

    public DeviceSocketHub(TimeProvider time) => _time = time;

    public event Action<string>? MessageReceived;

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task StopAsync()
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>Reserves one of the device's sockets; false when it already has <see cref="MaxSocketsPerDevice"/>.</summary>
    public bool TryReserve(string deviceId)
    {
        lock (_reserveLock)
        {
            var n = _reserved.GetValueOrDefault(deviceId);
            if (n >= MaxSocketsPerDevice) return false;
            _reserved[deviceId] = n + 1;
            return true;
        }
    }

    public void Release(string deviceId)
    {
        lock (_reserveLock)
        {
            var n = _reserved.GetValueOrDefault(deviceId) - 1;
            if (n <= 0) _reserved.TryRemove(deviceId, out _);
            else _reserved[deviceId] = n;
        }
    }

    /// <summary>The devices with a socket open, and how many each has.</summary>
    public IReadOnlyDictionary<string, int> Connected =>
        _clients.Values.GroupBy(c => c.Session.DeviceId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    public int SocketCount => _clients.Count;

    /// <summary>
    /// Serves one accepted socket until it closes. The caller reserved a slot (<see cref="TryReserve"/>); this
    /// releases it.
    /// </summary>
    public async Task RunAsync(WebSocket socket, DeviceSession session, CancellationToken ct)
    {
        var client = new Client(Guid.NewGuid().ToString("N"), session, socket);
        _clients[client.Id] = client;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, client.Closing.Token, _stopping.Token);
        var remaining = session.ExpiresAt - _time.GetUtcNow();
        using var expiry = _time.CreateTimer(_ => Close(client, ClosedSessionEnded, "session ended"),
            null, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        var writer = WriteLoopAsync(client, linked.Token);
        DiagnosticLog.Log($"[WebSockets] {session.DeviceId} connected ({_clients.Count} socket(s))");
        try
        {
            await ReadLoopAsync(client, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            Release(session.DeviceId);
            client.Outbound.Writer.TryComplete();
            try { await writer.ConfigureAwait(false); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            await CloseSocketAsync(client).ConfigureAwait(false);
            DiagnosticLog.Log($"[WebSockets] {session.DeviceId} disconnected ({client.CloseStatus})");
        }
    }

    private async Task ReadLoopAsync(Client client, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            var result = await client.Socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType != WebSocketMessageType.Text)
            {
                Close(client, WebSocketCloseStatus.InvalidMessageType, "text frames only");
                return;
            }
            if (message.Length + result.Count > MaxInboundBytes)
            {
                Close(client, WebSocketCloseStatus.MessageTooBig, "frame too large");
                return;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            Receive(client, text);
        }
    }

    /// <summary>One inbound frame: the device's gate, then the router.</summary>
    private void Receive(Client client, string text)
    {
        string? type = null;
        RequestIds ids = default;
        string? refusal;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;   // the router answers malformed frames; nothing to gate
            type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var payload = root.TryGetProperty("payload", out var p) ? p : default;
            if (payload.ValueKind == JsonValueKind.Object) ids = RequestIds.From(payload);
            refusal = type is null ? "no-type" : DeviceGate.Refuse(client.Session.Scopes, type, payload);
        }
        catch (JsonException)
        {
            refusal = "json";
        }

        if (refusal is not null)
        {
            DiagnosticLog.Log($"[WebSockets] {client.Session.DeviceId} refused {MessageDispatcher.LoggableType(type ?? "?")} ({refusal})");
            var error = new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = "Not allowed", ["code"] = "forbidden" };
            ids.MergeInto(error);
            client.Outbound.Writer.TryWrite(JsonSerializer.Serialize(new { type = "error", payload = error }));
            return;
        }
        MessageReceived?.Invoke(text);
    }

    private async Task WriteLoopAsync(Client client, CancellationToken ct)
    {
        await foreach (var json in client.Outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (client.Socket.State != WebSocketState.Open) return;
            await client.Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        // The queue was completed. When the host closed it, this (the one sender) sends the close frame with
        // its code, so the client reads 4401 / 4403; the read loop then sees the client's answering close.
        if (Volatile.Read(ref client.Closed) == 1 && client.Socket.State == WebSocketState.Open)
            await client.Socket.CloseOutputAsync(client.CloseStatus, client.CloseReason, ct).ConfigureAwait(false);
    }

    /// <summary>A broadcast from the router to every device socket, less the never-sent types.</summary>
    public void Send(string message)
    {
        if (DeviceGate.TypeOf(message) is not { } type || !DeviceGate.MaySend(type)) return;
        foreach (var client in _clients.Values)
            if (!client.Outbound.Writer.TryWrite(message))
                Close(client, WebSocketCloseStatus.PolicyViolation, "too slow");
    }

    /// <summary>Closes every socket of a device: revoked (<see cref="ClosedRevoked"/>) or signed out.</summary>
    public int Cut(string deviceId, WebSocketCloseStatus status, string reason)
    {
        var n = 0;
        foreach (var client in _clients.Values)
            if (client.Session.DeviceId == deviceId)
            {
                Close(client, status, reason);
                n++;
            }
        if (n > 0) DiagnosticLog.Log($"[WebSockets] cut {n} socket(s) of {deviceId} ({reason})");
        return n;
    }

    private static void Close(Client client, WebSocketCloseStatus status, string reason)
    {
        if (Interlocked.Exchange(ref client.Closed, 1) == 1) return;
        client.CloseStatus = status;
        client.CloseReason = reason;
        client.Outbound.Writer.TryComplete();
        // A client that never answers the close frame is dropped after this.
        try { client.Closing.CancelAfter(TimeSpan.FromSeconds(3)); } catch (ObjectDisposedException) { }
    }

    private static async Task CloseSocketAsync(Client client)
    {
        if (client.Socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.Socket.CloseOutputAsync(client.CloseStatus, client.CloseReason, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            client.Socket.Abort();
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        foreach (var c in _clients.Values) Close(c, WebSocketCloseStatus.EndpointUnavailable, "stopping");
    }
}
