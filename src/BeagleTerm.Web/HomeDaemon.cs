using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.Web;

/// <summary>Which daemon is this computer's for the web host (<see cref="HomeDaemon.Choose"/>).</summary>
internal enum HomeKind
{
    /// <summary>The local session server, through the router's local bridge (a desktop computer).</summary>
    Local,
    /// <summary>
    /// The session server the user's window deployed to this computer over SSH (remote mode, its socket and key in
    /// this instance's runtime directory): a server with no desktop window, where no local session server runs.
    /// </summary>
    CoLocated,
}

/// <summary>
/// The web host's HOME: the session server on its own computer, where a new device is approved (<c>webdevice.ask</c>)
/// and where the web host registers so the user's window can ask it for a pairing code (<c>webhost.register</c>,
/// docs/design/web-client/DESIGN.md, "Pairing from another computer").
///
/// <para>
/// On a desktop computer that is the local session server, as it always was. A Linux server the user only reaches
/// over SSH has none: its session server is the remote-mode one the window deployed, and the window is attached to
/// it as the user's LOCAL window — which is exactly who must see the approval card. So when no local session server
/// is serving and that one is, it is home, reached the way <c>--attach</c> reaches it: its socket, authenticated with
/// the owner-only key beside it. The web host never starts, deploys or replaces it (attach only), and declares itself
/// a REMOTE window there, so nothing it relays can answer the card.
/// </para>
/// <para>
/// Kept connected by <see cref="RunAsync"/>: each new connection is handed to <see cref="Connected"/> (the
/// registration), and a lost one is retried with backoff.
/// </para>
/// </summary>
internal sealed class HomeDaemon : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _local;
    private readonly Func<HomeKind> _choose;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _coLocated;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly EventSubscriptionTracker _tracker = new();
    /// <summary>The deployed session server's connection, while it lasts (never the router's local bridge).</summary>
    private ISessionBridge? _bridge;
    /// <summary>The last connection registered on, local or deployed.</summary>
    private ISessionBridge? _seen;
    private TaskCompletionSource _lost = NewLost();
    private bool _ownsBridge;
    private int _disposed;

    public HomeDaemon(Func<CancellationToken, Task<ISessionBridge>> local,
        Func<HomeKind>? choose = null, Func<CancellationToken, Task<ISessionBridge>>? coLocated = null)
    {
        _local = local;
        _choose = choose ?? ChooseHere;
        _coLocated = coLocated ?? (ct => CoLocatedDaemon.ConnectAsync(CoLocatedDaemon.SocketPathHere(), ct));
    }

    /// <summary>Called once for every new home connection, before it is used (the web host registers on it).</summary>
    public Func<ISessionBridge, CancellationToken, Task>? Connected { get; set; }

    /// <summary>Which daemon home is now (for the log and tests).</summary>
    public HomeKind? Kind { get; private set; }

    /// <summary>
    /// The rule: a remote-mode session server serving here, with its key, is home — it exists only because the user's
    /// window deployed it over SSH or WSL, so that window is attached to it. Otherwise the local one (a desktop
    /// computer), which the router may start — exactly where it would have started before there was a choice (the
    /// start-at-log-in entry before any window). Not "local first": on a server whose web host package carries a
    /// session server, the router starts a local one that no window will ever attach to, and a card asked there
    /// would never be seen.
    /// </summary>
    public static HomeKind Choose(bool localServing, bool coLocatedServing) =>
        coLocatedServing ? HomeKind.CoLocated : HomeKind.Local;

    private static HomeKind ChooseHere() =>
        Choose(LocalServerDiscovery.IsServed(LocalServerDiscovery.SocketPath), CoLocatedDaemon.IsServingHere());

    /// <summary>
    /// This computer's session server. The deployed one's connection is this class's, kept until it is lost. The local
    /// one's bridge is the router's, asked for every time (the router replaces it when its daemon restarts), and a new
    /// one is registered the first time it is seen.
    /// </summary>
    public async Task<ISessionBridge> GetAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _bridge) is { } live) return live;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_bridge is { } again) return again;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            var kind = _choose();
            var owns = kind == HomeKind.CoLocated;
            var bridge = owns ? await _coLocated(ct).ConfigureAwait(false) : await _local(ct).ConfigureAwait(false);
            if (Kind != kind) DiagnosticLog.Log($"[HomeDaemon] home is the {(owns ? "session server deployed to this computer" : "local session server")}");
            Kind = kind;
            if (ReferenceEquals(bridge, _seen)) return bridge;
            _seen = bridge;
            var lost = NewLost();
            _lost = lost;
            _ownsBridge = owns;
            IDisposable? subscription = null;
            EventHandler<TransportDisconnectedEventArgs> onLost = (_, _) =>
            {
                subscription?.Dispose();
                Interlocked.CompareExchange(ref _bridge, null, bridge);
                Interlocked.CompareExchange(ref _seen, null, bridge);
                if (owns) bridge.Dispose();
                lost.TrySetResult();
            };
            subscription = _tracker.Track(() => bridge.Disconnected += onLost, () => bridge.Disconnected -= onLost);
            if (Connected is { } connected)
            {
                try { await connected(bridge, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    DiagnosticLog.Log($"[HomeDaemon] registration failed: {ex.GetType().Name}");
                }
            }
            if (owns) Volatile.Write(ref _bridge, bridge);
            return bridge;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Keeps home connected until <paramref name="ct"/>: connect, wait for the loss, retry with backoff.</summary>
    public async Task RunAsync(CancellationToken ct, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var delay = TimeSpan.FromSeconds(5);
        string? lastFailure = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await GetAsync(ct).ConfigureAwait(false);
                lastFailure = null;
                delay = TimeSpan.FromSeconds(5);
                await _lost.Task.WaitAsync(ct).ConfigureAwait(false);
                DiagnosticLog.Log("[HomeDaemon] connection to this computer's session server lost; reconnecting");
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Once per kind of failure, not once per retry: a server with no session server yet waits quietly.
                if (lastFailure != ex.GetType().Name)
                    DiagnosticLog.Log($"[HomeDaemon] no session server on this computer yet ({ex.GetType().Name}); retrying");
                lastFailure = ex.GetType().Name;
            }
            try { await Task.Delay(delay, time, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromMinutes(2).Ticks));
        }
    }

    private static TaskCompletionSource NewLost() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return ValueTask.CompletedTask;
        var bridge = Interlocked.Exchange(ref _bridge, null);
        _tracker.Dispose();
        if (bridge is not null && _ownsBridge) bridge.Dispose();
        _lost.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The remote-mode session server on this computer, reached as <c>--attach</c> reaches it: its socket in this
/// instance's runtime directory, then <c>auth</c> with the key file beside it (mode 0600, so only the user's own
/// processes read it — the boundary every client of that daemon already has).
/// </summary>
internal static class CoLocatedDaemon
{
    /// <summary>The socket this instance's remote-mode session server binds (the daemon computes the same).</summary>
    public static string SocketPathHere() => SocketPathBuilder.Build("session-server");

    /// <summary>Whether it is serving here: a key beside a socket something listens on.</summary>
    public static bool IsServingHere()
    {
        if (OperatingSystem.IsWindows()) return false;
        var socket = SocketPathHere();
        return File.Exists(socket + ".key") && LocalServerDiscovery.IsServed(socket);
    }

    public static async Task<ISessionBridge> ConnectAsync(string socketPath, CancellationToken ct)
    {
        var key = (await File.ReadAllTextAsync(socketPath + ".key", ct).ConfigureAwait(false)).Trim();
        if (key.Length == 0) throw new IOException("The session server's key file is empty");
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        SessionBridge? bridge = null;
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var made = new SessionBridge(new StreamReader(stream, bufferSize: 65536), new StreamWriter(stream) { AutoFlush = true },
                "this computer");
            bridge = made;
            // A SessionBridge never closes the streams it was handed: the socket is this connection's, and goes with it.
            var closing = new EventSubscriptionTracker();
            EventHandler onClosed = (_, _) => { closing.Dispose(); socket.Dispose(); };
            closing.Track(() => made.Closed += onClosed, () => made.Closed -= onClosed);
            bridge.StartReading();
            var auth = await bridge.SendRequestAsync("auth", new Dictionary<string, object?> { ["key"] = key, ["place"] = "window" }, ct).ConfigureAwait(false);
            if (auth.Error is not null) throw new UnauthorizedAccessException("The session server refused its own key");
            return bridge;
        }
        catch
        {
            bridge?.Dispose();
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The web host's side of <c>webhost.*</c>: it registers its origin with home, and answers the calls the user's
/// window makes through it — a pairing code, its devices, a revocation — and nothing else.
/// </summary>
internal sealed class WebHostRegistration(Func<JsonElement, Task<object>> control, Func<string> origin) : IDisposable
{
    private readonly EventSubscriptionTracker _tracker = new();

    private static readonly string[] Ops = ["code.create", "devices.list", "device.revoke", "device.setScope"];

    /// <summary>
    /// Subscribes to the bridge's <c>webhost.request</c> notifications and registers. The subscription goes with the
    /// bridge: a new connection is registered again.
    /// </summary>
    public async Task OnConnectedAsync(ISessionBridge bridge, CancellationToken ct)
    {
        EventHandler<WorkspaceNotificationEventArgs> onRequest = (_, e) =>
        {
            if (e.Method != "webhost.request" || e.Params is not { ValueKind: JsonValueKind.Object } p) return;
            _ = AnswerAsync(bridge, p.Clone());
        };
        var requests = _tracker.Track(() => bridge.NotificationReceived += onRequest, () => bridge.NotificationReceived -= onRequest);
        IDisposable? lost = null;
        EventHandler<TransportDisconnectedEventArgs> onLost = (_, _) =>
        {
            requests.Dispose();
            lost?.Dispose();
        };
        lost = _tracker.Track(() => bridge.Disconnected += onLost, () => bridge.Disconnected -= onLost);

        var reply = await bridge.SendRequestAsync("webhost.register",
            WindowDeclaration.Remote.Into(new Dictionary<string, object?> { ["origin"] = origin() }), ct).ConfigureAwait(false);
        if (reply.Error is { } error)
        {
            // An older session server has no webhost.register: pairing still works from a window on this computer.
            DiagnosticLog.Log($"[WebHost] not registered with this computer's session server ({error.Code})");
            return;
        }
        DiagnosticLog.Log("[WebHost] registered with this computer's session server");
    }

    private async Task AnswerAsync(ISessionBridge bridge, JsonElement p)
    {
        var requestId = p.TryGetProperty("requestId", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        var op = p.TryGetProperty("op", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
        if (requestId is not { Length: > 0 and <= 64 }) return;
        object result;
        try
        {
            if (op is null || !Ops.Contains(op, StringComparer.Ordinal)) result = new { error = "bad-request" };
            else
            {
                var request = new Dictionary<string, object?> { ["method"] = op };
                if (p.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String) request["id"] = d.GetString();
                if (p.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.String) request["scope"] = sc.GetString();
                if (p.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    request["enabled"] = en.ValueKind == JsonValueKind.True;
                result = await control(JsonSerializer.SerializeToElement(request)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebHost] {op} for the window failed: {ex.GetType().Name}");
            result = new { error = "failed" };
        }
        try
        {
            await bridge.SendRequestAsync("webhost.reply",
                new Dictionary<string, object?> { ["requestId"] = requestId, ["result"] = result }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebHost] reply to the window lost: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Where a phone reaches this web host: the first configured name (<c>--allow-host</c>, as the browser sends it,
    /// over https: <c>tailscale serve</c> terminates TLS), else its loopback address.
    /// </summary>
    public static string OriginFor(IReadOnlyList<string> allowedHosts, int port) =>
        allowedHosts.Count > 0 ? $"https://{allowedHosts[0]}" : $"http://127.0.0.1:{port}";

    public void Dispose() => _tracker.Dispose();
}
