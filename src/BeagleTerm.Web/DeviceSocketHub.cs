using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// sockets at once. <see cref="Rescope"/> gives a device's open sockets new scopes in place (Full terminal turned
/// on or off in Settings), so a revoked scope stops the very next frame.
/// </para>
/// <para>
/// Terminal views (W5, <c>screen:watch</c>): the one router relays every device's views over ONE daemon connection,
/// so the hub keeps who asked for each. A <c>screen:watch</c> is remembered by its correlation id until its reply
/// names the watch; from then the watch's <c>screen:event</c> frames go to that socket alone (another phone does not
/// pay for a screen it is not showing), a <c>screen:unwatch</c> is honoured only from the device that owns the
/// watch, and a socket that closes has its watches ended (<c>screen:unwatch</c> sent into the router for it) —
/// otherwise the daemon would keep redrawing for nobody until the web host stopped. At most
/// <see cref="MaxWatchesPerDevice"/> per device.
/// </para>
/// </summary>
internal sealed class DeviceSocketHub : IMessageTransport, IDisposable
{
    public const int MaxSocketsPerDevice = 3;
    public const int MaxInboundBytes = 256 * 1024;
    public const int OutboundQueue = 2048;
    /// <summary>Terminal views one device may hold at once (a phone shows one; a few cover a quick back-and-forth).</summary>
    public const int MaxWatchesPerDevice = 4;
    public const WebSocketCloseStatus ClosedSessionEnded = (WebSocketCloseStatus)4401;
    public const WebSocketCloseStatus ClosedRevoked = (WebSocketCloseStatus)4403;

    private readonly ConcurrentDictionary<string, Client> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _reserved = new(StringComparer.Ordinal);
    private readonly object _reserveLock = new();
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _watchLock = new();
    // A screen:watch / chat:watch in flight: correlation id -> the socket that asked, and which kind of watch.
    private readonly Dictionary<string, (string ClientId, string Family)> _pendingWatches = new(StringComparer.Ordinal);
    // A live watch: watch id -> the socket that holds it, the routing id to unwatch it by, and its kind
    // ("screen", a terminal view; "chat", an /acp chat).
    private readonly Dictionary<string, (string ClientId, string? SessionManagerId, string Family)> _watches = new(StringComparer.Ordinal);
    // Frames of a watch whose reply has not come through here yet, by watch id: the first whole screen is sent right behind the
    // reply, and can overtake it on its way. Kept only while a watch is being made, and handed over behind its reply. Null: there were
    // too many to keep them all.
    private readonly Dictionary<string, List<(string Frame, bool Ends)>?> _early = new(StringComparer.Ordinal);
    /// <summary>Frames kept for replies on their way. Past it a watch's frames are dropped, and its socket is closed when the reply comes, to watch afresh.</summary>
    internal const int MaxEarlyFrames = 512;
    // A file transfer request in flight (files:*): correlation id -> the socket that asked. Its reply carries file
    // bytes or a host path, so it goes to that socket alone, never to every device.
    private readonly Dictionary<string, (string ClientId, DateTimeOffset At)> _pendingPrivate = new(StringComparer.Ordinal);
    /// <summary>A file transfer request whose reply never came (cancelled, or answered by the generic error) is forgotten after this.</summary>
    internal static readonly TimeSpan PrivatePendingTtl = TimeSpan.FromMinutes(2);
    /// <summary>File transfer requests one socket may have in flight (a phone sends its chunks one at a time).</summary>
    public const int MaxPrivatePerSocket = 8;

    /// <summary>How long a phone may leave the close frame untaken before it is cut, and then how long it may leave it unanswered.</summary>
    internal static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(3);

    /// <summary>Why the host ends a socket.</summary>
    private sealed record Ending(WebSocketCloseStatus Status, string Reason);

    private sealed class Client(string id, DeviceSession session, WebSocket socket, TimeProvider time)
    {
        private volatile DeviceSession _session = session;
        public string Id { get; } = id;
        /// <summary>The session this socket stands for; replaced in place when the device is rescoped.</summary>
        public DeviceSession Session { get => _session; set => _session = value; }
        public WebSocket Socket { get; } = socket;
        public Channel<string> Outbound { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(OutboundQueue)
        {
            SingleReader = true,
            // Not a Drop mode: those say they took the frame they drop, and "too slow" would never be seen.
            FullMode = BoundedChannelFullMode.Wait,
        });
        /// <summary>Cuts the connection: the phone took nothing for <see cref="CloseGrace"/>, so not even the close could be sent.</summary>
        public CancellationTokenSource Cut { get; } = new(Timeout.InfiniteTimeSpan, time);
        /// <summary>The phone did not answer the close within <see cref="CloseGrace"/> of its being sent.</summary>
        public TaskCompletionSource Unanswered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Ending? _end;
        /// <summary>Set once, when the host decides to end this socket: from then on nothing it sends counts and nothing queued goes out.</summary>
        public Ending? End => Volatile.Read(ref _end);
        public bool TryEnd(Ending end)
        {
            lock (Cut)
            {
                if (_end is not null) return false;
                // Set before the end can be seen: the writer, once it sees it and has sent the close, calls this off.
                Cut.CancelAfter(CloseGrace);
                Volatile.Write(ref _end, end);
                return true;
            }
        }
        public WebSocketCloseStatus CloseStatus => End?.Status ?? WebSocketCloseStatus.NormalClosure;
        public string CloseReason => End?.Reason ?? "";
    }

    public DeviceSocketHub(TimeProvider time)
    {
        _time = time;
        Grants = new HeldTerminalGrants(time);
        _pages = new RateLimiter(PagesPerMinute, TimeSpan.FromMinutes(1), time);
    }

    /// <summary>Pages a device may have the computer open in a minute (<c>process:open-url</c>): each is a tab there.</summary>
    internal const int PagesPerMinute = 10;
    private readonly RateLimiter _pages;

    /// <summary>The device sessions' "Type anyway" grants (<see cref="HeldTerminalGrants"/>).</summary>
    public HeldTerminalGrants Grants { get; }

    /// <summary>A device's typing: what a "Type anyway" grant applies to.</summary>
    private static readonly HashSet<string> TypingTypes = new(StringComparer.Ordinal) { "screen:input", "screen:inputAny", "msg:send" };

    public event Action<string>? MessageReceived;

    /// <summary>
    /// Sees every frame a device may be sent, whether or not one is connected (the push notifier: a phone that is
    /// asleep is the one that needs telling). Called before the fan-out; it must be quick and is never allowed to throw.
    /// </summary>
    public Action<string, string>? Observer { get; set; }

    /// <summary>
    /// The first frame every socket is sent, before anything the router says (<c>web:hello</c>: the build this host
    /// serves, <see cref="MobileBuild"/>); null sends nothing. Must be quick and is never allowed to throw.
    /// </summary>
    public Func<string?>? Hello { get; set; }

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
        var client = new Client(Guid.NewGuid().ToString("N"), session, socket, _time);
        try
        {
            if (Hello?.Invoke() is { } hello) client.Outbound.Writer.TryWrite(hello);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebSockets] hello failed: {ex.GetType().Name}");
        }
        _clients[client.Id] = client;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, client.Cut.Token, _stopping.Token);
        var remaining = session.ExpiresAt - _time.GetUtcNow();
        using var expiry = _time.CreateTimer(_ => Close(client, ClosedSessionEnded, "session ended"),
            null, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        var writer = WriteLoopAsync(client, linked.Token);
        DiagnosticLog.Log($"[WebSockets] {session.DeviceId} connected ({_clients.Count} socket(s))");
        try
        {
            var read = ReadLoopAsync(client, linked.Token);
            // An unanswered close is not a reason to cancel the read: a cancelled read cuts the connection (RST), and Windows
            // then throws away what the phone has received and not read yet, the close with its reason included. Returning
            // ends the connection in order, behind the close.
            if (await Task.WhenAny(read, client.Unanswered.Task).ConfigureAwait(false) == read) await read.ConfigureAwait(false);
            else _ = read.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            Release(session.DeviceId);
            EndWatchesOf(client);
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
        while (!ct.IsCancellationRequested && client.Socket.State is (WebSocketState.Open or WebSocketState.CloseSent))
        {
            var result = await client.Socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            // The host has ended this socket (a revoked device, say): it is read only for the answer to the close.
            if (client.End is not null) continue;
            if (result.MessageType != WebSocketMessageType.Text)
            {
                Close(client, WebSocketCloseStatus.InvalidMessageType, "text frames only");
                continue;
            }
            if (message.Length + result.Count > MaxInboundBytes)
            {
                Close(client, WebSocketCloseStatus.MessageTooBig, "frame too large");
                continue;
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
            if (refusal is null && WatchFamily(type!) is { } family && type!.EndsWith("watch", StringComparison.Ordinal))
                refusal = AdmitWatch(client, type, family, payload, ids);
            if (refusal is null && type == "process:open-url" && !_pages.TryTake(client.Session.DeviceId, out _)) refusal = "page-limit";
            if (refusal is null && DeviceGate.IsPrivateReply(type!)) refusal = AdmitPrivate(client, ids);
        }
        catch (JsonException)
        {
            refusal = "json";
        }

        if (refusal is not null)
        {
            DiagnosticLog.Log($"[WebSockets] {client.Session.DeviceId} refused {MessageDispatcher.LoggableType(type ?? "?")} ({refusal})");
            var error = refusal is "limit" or "file-limit" or "page-limit"
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["message"] = refusal switch
                    {
                        "limit" => "Too many terminal views open on this device",
                        "page-limit" => "Too many pages at once. Try again in a minute.",
                        _ => "Too many file transfers at once on this device",
                    },
                    ["code"] = "limit",
                }
                : new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = "Not allowed", ["code"] = "forbidden" };
            ids.MergeInto(error);
            client.Outbound.Writer.TryWrite(JsonSerializer.Serialize(new { type = "error", payload = error }));
            return;
        }
        if (TypingTypes.Contains(type!)) text = ApplyHeldGrant(client, text, ids);
        if (type == "delivery:give") text = WithDevice(client, text);
        MessageReceived?.Invoke(text);
    }

    /// <summary>The frame with the web host's own word on which device sent it: removing that device takes back what it gave.</summary>
    private static string WithDevice(Client client, string text)
    {
        if (JsonNode.Parse(text) is not JsonObject root || root["payload"] is not JsonObject payload) return text;
        payload["device"] = client.Session.DeviceId;
        return root.ToJsonString();
    }

    /// <summary>
    /// A device's typing frame, with the web host's own word on "Type anyway": any <c>typeWhileHeld</c> the device
    /// put there is removed; a frame that names a holder in <c>force</c> (the user tapped "Type anyway") records the
    /// grant for this session and terminal; a frame that does not is marked <c>typeWhileHeld</c> when the session
    /// already holds that grant, so the router repeats a held refusal naming the holder instead of asking again.
    /// </summary>
    private string ApplyHeldGrant(Client client, string text, RequestIds ids)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return text; }
        if (root?["payload"] is not JsonObject payload) return text;
        payload.Remove(ScreenHandler.TypeWhileHeldField);
        var processId = payload["processId"] is JsonValue p && p.TryGetValue<string>(out var pid) && pid.Length is > 0 and <= 128 ? pid : null;
        if (processId is not null)
        {
            var route = ids.RoutingSessionId;
            var forced = payload["force"] is JsonValue f && f.TryGetValue<string>(out var force) && force.Length > 0;
            if (forced) Grants.Allow(client.Session, route, processId);
            else if (Grants.IsAllowed(client.Session, route, processId)) payload[ScreenHandler.TypeWhileHeldField] = true;
        }
        return root.ToJsonString();
    }

    private async Task WriteLoopAsync(Client client, CancellationToken ct)
    {
        await foreach (var json in client.Outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (client.End is not null) break;   // what is queued is not for it any more
            if (client.Socket.State != WebSocketState.Open) return;
            await client.Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        // When the host ended the socket, this (the one sender) sends the close frame with its code, so the client
        // reads 4401 / 4403; the read loop then sees the client's answering close, which has its own time.
        if (client.End is not { } end || client.Socket.State != WebSocketState.Open) return;
        await client.Socket.CloseOutputAsync(end.Status, end.Reason, ct).ConfigureAwait(false);
        client.Cut.CancelAfter(Timeout.InfiniteTimeSpan);
        _ = Task.Delay(CloseGrace, _time, ct).ContinueWith(static (_, c) => ((Client)c!).Unanswered.TrySetResult(), client,
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    /// <summary>
    /// A broadcast from the router to every device socket, less the never-sent types. A terminal view's frames
    /// (<c>screen:watch</c>'s reply, <c>screen:event</c>) go to the socket that holds the watch instead.
    /// </summary>
    public void Send(string message)
    {
        if (DeviceGate.TypeOf(message) is not { } type || !DeviceGate.MaySend(type)) return;
        if (Observer is { } observe)
        {
            try { observe(type, message); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DiagnosticLog.Log($"[WebSockets] observer failed: {ex.GetType().Name}");
            }
        }
        if (type == "process:exited") ForgetExitedGrants(message);
        if (DeviceGate.IsPrivateReply(type))
        {
            if (PrivateTarget(type, message) is { } asker && _clients.TryGetValue(asker, out var target)
                && !target.Outbound.Writer.TryWrite(message))
                Close(target, WebSocketCloseStatus.PolicyViolation, "too slow");
            return;
        }
        if (type is "screen:event" or "screen:watch:result" or "screen:watch:error"
            or "chat:event" or "chat:watch:result" or "chat:watch:error")
        {
            SendWatchFrame(type, message);
            return;
        }
        foreach (var client in _clients.Values)
            if (!client.Outbound.Writer.TryWrite(message))
                Close(client, WebSocketCloseStatus.PolicyViolation, "too slow");
    }

    /// <summary>A terminal that ended takes its "Type anyway" grants with it.</summary>
    private void ForgetExitedGrants(string message)
    {
        if (Grants.Count == 0) return;
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (doc.RootElement.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("processId", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } pid)
                Grants.ForgetProcess(pid);
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>
    /// Admits a terminal-view request from <paramref name="client"/>: a <c>screen:watch</c> within its device's
    /// bound (remembered by correlation id until its reply names the watch), a <c>screen:unwatch</c> only of a
    /// watch the device holds. Null to pass it on, else the refusal.
    /// </summary>
    private string? AdmitWatch(Client client, string type, string family, JsonElement payload, RequestIds ids)
    {
        var device = client.Session.DeviceId;
        lock (_watchLock)
        {
            if (type == family + ":watch")
            {
                if (ids.CorrelationId is not { Length: > 0 and <= 128 } correlation || _pendingWatches.ContainsKey(correlation))
                    return "no-correlation";
                var held = _watches.Values.Count(w => w.Family == family && DeviceOf(w.ClientId) == device)
                           + _pendingWatches.Values.Count(c => c.Family == family && DeviceOf(c.ClientId) == device);
                if (held >= MaxWatchesPerDevice) return "limit";
                _pendingWatches[correlation] = (client.Id, family);
                return null;
            }
            var watchId = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("watchId", out var w)
                && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            if (watchId is null || !_watches.TryGetValue(watchId, out var owner) || owner.Family != family
                || DeviceOf(owner.ClientId) != device)
                return "not-yours";
            _watches.Remove(watchId);
            return null;
        }

        string? DeviceOf(string clientId) =>
            clientId == client.Id ? device : _clients.TryGetValue(clientId, out var c) ? c.Session.DeviceId : null;
    }

    /// <summary>
    /// Sends a terminal view's frame to the socket it is for, recording a new watch from its reply; a frame that is nobody's is
    /// dropped. Queued under the lock, so a watch's frames go behind its reply whichever came first. Model <c>watch-first-screen</c>.
    /// </summary>
    private void SendWatchFrame(string type, string message)
    {
        string? correlation = null, watchId = null, sessionManagerId = null, eventType = null;
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (!doc.RootElement.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
            correlation = Str(p, "correlationId");
            watchId = Str(p, "watchId");
            sessionManagerId = Str(p, "sessionManagerId");
            if (p.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.Object) eventType = Str(e, "type");
        }
        catch (JsonException)
        {
            return;
        }
        var orphaned = false;
        lock (_watchLock)
        {
            var family = WatchFamily(type)!;
            if (type == family + ":event")
            {
                if (watchId is null) return;
                var ends = family == "screen" && eventType == "exit";   // the daemon's stream ends after exit
                if (_watches.TryGetValue(watchId, out var owner))
                {
                    if (owner.Family == family) Pass(watchId, owner.ClientId, message, ends);
                }
                else if (_pendingWatches.Values.Any(w => w.Family == family)) KeepEarly(watchId, message, ends);
                return;
            }
            if (correlation is null || !_pendingWatches.Remove(correlation, out var pending)) return;
            var overtook = _early.Remove(watchId ?? "", out var early);
            if (type == family + ":watch:result" && watchId is not null)
            {
                if (_clients.ContainsKey(pending.ClientId)) _watches[watchId] = (pending.ClientId, sessionManagerId, family);
                else orphaned = true;
            }
            Write(pending.ClientId, message);
            foreach (var (frame, ends) in early ?? []) Pass(watchId!, pending.ClientId, frame, ends);
            if (overtook && early is null && _clients.TryGetValue(pending.ClientId, out var behind))
                Close(behind, WebSocketCloseStatus.PolicyViolation, "too slow");
            // Nobody waits for a reply any more: what is left is no watch of a socket here.
            if (_pendingWatches.Count == 0) _early.Clear();
        }
        // A socket that closed while its watch was being made: end the watch it will never show.
        if (orphaned) Unwatch(watchId!, sessionManagerId, WatchFamily(type)!);

        void Write(string clientId, string frame)
        {
            if (_clients.TryGetValue(clientId, out var target) && !target.Outbound.Writer.TryWrite(frame))
                Close(target, WebSocketCloseStatus.PolicyViolation, "too slow");
        }

        void Pass(string watch, string clientId, string frame, bool ends)
        {
            if (ends) _watches.Remove(watch);
            Write(clientId, frame);
        }

        void KeepEarly(string watch, string frame, bool ends)
        {
            if (_early.TryGetValue(watch, out var kept) && kept is null) return;
            if (EarlyFrames >= MaxEarlyFrames) _early[watch] = null;
            else if (kept is not null) kept.Add((frame, ends));
            else _early[watch] = [(frame, ends)];
        }

        static string? Str(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>Frames kept for a reply on its way (tests, and the bound).</summary>
    internal int EarlyFrames { get { lock (_watchLock) return _early.Values.Sum(f => f?.Count ?? 0); } }

    /// <summary>
    /// Admits a file transfer request: it must carry a correlation id (its reply is matched by it and sent to this
    /// socket alone), and a socket may have at most <see cref="MaxPrivatePerSocket"/> in flight. Null to pass it on.
    /// </summary>
    private string? AdmitPrivate(Client client, RequestIds ids)
    {
        if (ids.CorrelationId is not { Length: > 0 and <= 128 } correlation) return "no-correlation";
        lock (_watchLock)
        {
            var now = _time.GetUtcNow();
            foreach (var (stale, entry) in _pendingPrivate.ToList())
                if (now - entry.At > PrivatePendingTtl) _pendingPrivate.Remove(stale);
            if (_pendingPrivate.ContainsKey(correlation)) return "no-correlation";
            if (_pendingPrivate.Values.Count(c => c.ClientId == client.Id) >= MaxPrivatePerSocket) return "file-limit";
            _pendingPrivate[correlation] = (client.Id, now);
            return null;
        }
    }

    /// <summary>
    /// The socket a file transfer frame is for: the one that asked, by the reply's correlation id. A final reply
    /// (<c>:result</c> / <c>:error</c>) forgets the request; a progress frame keeps it. Null (dropped) when no socket
    /// asked — a file transfer's reply is never broadcast.
    /// </summary>
    private string? PrivateTarget(string type, string message)
    {
        string? correlation;
        try
        {
            using var doc = JsonDocument.Parse(message);
            correlation = doc.RootElement.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("correlationId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
        if (correlation is null) return null;
        lock (_watchLock)
        {
            if (type.EndsWith(":progress", StringComparison.Ordinal))
                return _pendingPrivate.TryGetValue(correlation, out var keep) ? keep.ClientId : null;
            return _pendingPrivate.Remove(correlation, out var asker) ? asker.ClientId : null;
        }
    }

    /// <summary>File transfer requests in flight (tests).</summary>
    internal int PrivatePending { get { lock (_watchLock) return _pendingPrivate.Count; } }

    /// <summary>A closing socket's watches end with it: the router is told to unwatch each.</summary>
    private void EndWatchesOf(Client client)
    {
        List<(string WatchId, string? SessionManagerId, string Family)> ended;
        lock (_watchLock)
        {
            // A watch still being made stays pending: its reply names the watch to end (SendWatchFrame).
            foreach (var (correlation, asker) in _pendingPrivate.ToList())
                if (asker.ClientId == client.Id) _pendingPrivate.Remove(correlation);
            ended = _watches.Where(w => w.Value.ClientId == client.Id)
                .Select(w => (w.Key, w.Value.SessionManagerId, w.Value.Family)).ToList();
            foreach (var (watchId, _, _) in ended) _watches.Remove(watchId);
        }
        foreach (var (watchId, sessionManagerId, family) in ended) Unwatch(watchId, sessionManagerId, family);
    }

    /// <summary>The kind of watch a frame type belongs to (<c>screen</c> or <c>chat</c>), or null.</summary>
    private static string? WatchFamily(string type) =>
        type.StartsWith("screen:", StringComparison.Ordinal) ? "screen"
        : type.StartsWith("chat:", StringComparison.Ordinal) ? "chat" : null;

    private void Unwatch(string watchId, string? sessionManagerId, string family)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["watchId"] = watchId };
        if (sessionManagerId is not null) payload["sessionManagerId"] = sessionManagerId;
        try { MessageReceived?.Invoke(JsonSerializer.Serialize(new { type = family + ":unwatch", payload })); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebSockets] unwatch after close failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Terminal views held now (tests).</summary>
    internal int WatchCount { get { lock (_watchLock) return _watches.Count; } }

    /// <summary>
    /// Gives every open socket of a device new scopes (the device row changed). Returns how many sockets took them.
    /// </summary>
    public int Rescope(string deviceId, IReadOnlyList<string> scopes)
    {
        var n = 0;
        var changed = false;
        foreach (var client in _clients.Values)
            if (client.Session.DeviceId == deviceId)
            {
                if (!client.Session.Scopes.SequenceEqual(scopes, StringComparer.Ordinal))
                {
                    client.Session = client.Session with { Scopes = scopes };
                    changed = true;
                }
                n++;
            }
        // A scope turned off (or on) is the user changing what this device may do: what it was allowed while held is
        // asked again.
        if (changed) Grants.ForgetDevice(deviceId);
        return n;
    }

    /// <summary>Closes every socket of a device: revoked (<see cref="ClosedRevoked"/>) or signed out.</summary>
    public int Cut(string deviceId, WebSocketCloseStatus status, string reason)
    {
        Grants.ForgetDevice(deviceId);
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

    /// <summary>
    /// Ends a socket: its access is over now, whatever the phone does, and the writer sends the close frame next. Model
    /// <c>device-socket-close</c>.
    /// </summary>
    private static void Close(Client client, WebSocketCloseStatus status, string reason)
    {
        if (!client.TryEnd(new Ending(status, reason))) return;
        client.Outbound.Writer.TryComplete();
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
