using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The live half of <see cref="DaemonDesktopBackend"/>: every bridge it reaches is subscribed to
/// <c>desktop.changed</c> as a <b>window</b>, and what the daemons announce reaches the frontend —
/// <c>desktop:changed</c> (a write some client made, with its resulting rows), and the requests only
/// a window can act on, <c>desktop:focusRequested</c> / <c>desktop:splitRequested</c> / <c>desktop:placeRequested</c>.
///
/// <para>
/// It is also the window's end of cross-host forwarding. A daemon that is asked to edit a desktop
/// it does not own (a CLI on buildhost2 naming a desktop the Windows daemon owns) hands the request to
/// this window as <c>desktop.forwardRequested</c>; this resolves the reference across every host it
/// can reach, performs the edit on the owner, and answers <c>desktop.forwardResult</c>. Each daemon
/// is also told which desktops the OTHER hosts own (<c>desktop.directory</c>), so its CLI can list
/// them and, with no window attached, name the owner instead of just failing.
/// </para>
/// </summary>
internal sealed partial class DaemonDesktopBackend : IDisposable, IAsyncDisposable
{
    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    private const string LocalKey = "local";
    private static readonly TimeSpan DirectoryDebounce = TimeSpan.FromMilliseconds(500);

    private readonly Action<string, object>? _notify;
    private readonly object _liveGate = new();
    private readonly Dictionary<string, Subscription> _live = new(StringComparer.Ordinal);

    /// <summary>
    /// This window's one subscription on a connection. A host may go by several names (with and without its port) that lead to one connection:
    /// each is told what changes there, as the page keeps its lists by the name it used, and what the daemon asks of this window is done once.
    /// It ends with the connection, or with the last name that uses it. Guarded by <see cref="_liveGate"/>.
    /// </summary>
    private sealed class Subscription(ISessionBridge bridge)
    {
        public readonly ISessionBridge Bridge = bridge;
        public readonly EventSubscriptionTracker Tracker = new();
        /// <summary>The keys of <see cref="_live"/> that lead here, oldest first.</summary>
        public readonly List<string> Names = [];
        /// <summary>The name the connection itself gave it, when nothing had used the host yet; not one the page uses.</summary>
        public string? ConnectionName;
        /// <summary>The daemon and its revision as last heard; null until it has accepted the subscription.</summary>
        public (string? Instance, long Rev)? At;
    }

    // The last row seen of every desktop, by id, with its owner: what the directory is built from.
    private readonly ConcurrentDictionary<string, (string? Host, DesktopSnapshot Row)> _rows = new();
    private int _directoryScheduled;
    private bool _disposed;

    /// <summary>The hosts whose bridge is subscribed (tests and diagnostics).</summary>
    internal IReadOnlyCollection<string> LiveHosts { get { lock (_liveGate) return _live.Keys.ToArray(); } }

    /// <inheritdoc />
    public IReadOnlyCollection<string> ConnectedHosts
    {
        get
        {
            // The name the page uses, once it uses one: two spellings of one host would list it twice.
            lock (_liveGate) return _live.Where(x => x.Key != LocalKey && (x.Key != x.Value.ConnectionName || x.Value.Names.Count == 1)).Select(x => x.Key).ToArray();
        }
    }

    /// <summary>
    /// The page's line to what is each host's own (<see cref="HostLinks"/>), made and ended with the subscription here. Null in a backend
    /// with no page of this window behind it (the web host, whose phones ask for themselves).
    /// </summary>
    public HostLinks? Links { get; init; }

    /// <summary>
    /// Offers another host this window's signing key once it is subscribed to as a window (<see cref="WindowKeyHandOver.OfferAsync"/>).
    /// Null in a backend that does not sign.
    /// </summary>
    public Func<string, ISessionBridge, Task>? OfferKey { get; init; }
    private readonly EventSubscriptionTracker _connections = new();

    /// <summary>
    /// Subscribes to every host as soon as this window is connected to it, whoever connected it and whatever for: a host with no tab and no
    /// desktop here is heard like any other. Nothing is connected for it.
    /// </summary>
    public void Follow(IEnumerable<ISessionBridgeManager> managers)
    {
        foreach (var manager in managers)
        {
            EventHandler<SessionBridgeConnectedEventArgs> onConnected = (_, e) =>
            {
                Connected(e.Config, e.Bridge);
                // Ended before it was listened to: its end was announced to nobody here, and will not be again.
                if (ReferenceEquals(manager.TryGetConnectedBridge(e.Config), e.Bridge)) return;
                Subscription? sub;
                lock (_liveGate) sub = _live.Values.FirstOrDefault(x => ReferenceEquals(x.Bridge, e.Bridge));
                if (sub is not null) DropLive(sub);
            };
            _connections.Track(() => manager.BridgeConnected += onConnected, () => manager.BridgeConnected -= onConnected);
        }
    }

    /// <summary>The window is connected to a host.</summary>
    internal void Connected(TransportConfig config, ISessionBridge bridge)
    {
        var host = config.ServedByLocalDaemon ? null : config.Uri;
        if (host is null && !config.ServedByLocalDaemon) return;
        EnsureLive(host, bridge, config);
    }

    private static object? WithOrigin(object? args)
    {
        var origin = DesktopOrigin.RequestId.Value;
        if (origin is null || args is null) return args;
        if (JsonSerializer.SerializeToNode(args, Json) is not JsonObject obj) return args;
        obj["originRequestId"] = origin;
        return obj;
    }

    /// <summary>
    /// Subscribes a bridge the first time it is used, whatever name led to it; a further name joins that subscription. A host whose bridge
    /// was replaced (a reconnect, a restarted daemon) moves to the new one's. <paramref name="connected"/> is the host as its connection
    /// names it, when that and no use of it leads here.
    /// </summary>
    private void EnsureLive(string? host, ISessionBridge bridge, TransportConfig? connected = null)
    {
        if (_notify is null) return;
        var key = host ?? LocalKey;
        Subscription sub;
        bool isNew;
        (string? Instance, long Rev)? at;
        ISessionBridge? ended = null;
        lock (_liveGate)
        {
            if (_disposed) return;
            // Heard already, by a name the page uses.
            if (connected is not null && _live.Values.Any(x => ReferenceEquals(x.Bridge, bridge))) return;
            if (_live.TryGetValue(key, out var current))
            {
                if (ReferenceEquals(current.Bridge, bridge)) return;
                current.Names.Remove(key);
                if (current.Names.Count == 0)
                {
                    current.Tracker.Dispose();
                    ended = current.Bridge;
                }
            }
            var found = _live.Values.FirstOrDefault(x => ReferenceEquals(x.Bridge, bridge));
            isNew = found is null;
            sub = found ?? new Subscription(bridge) { ConnectionName = connected is not null ? key : null };
            sub.Names.Add(key);
            _live[key] = sub;
            at = sub.At;
        }
        if (!isNew)
        {
            if (ended is not null) Links?.Unlinked(ended);
            // Until the daemon has answered, SubscribeAsync tells every name that is here by then.
            if (at is { } now) Subscribed(key, bridge, now);
            return;
        }

        EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) => OnBridgeNotification(sub, e);
        EventHandler onClosed = (_, _) => DropLive(sub);
        sub.Tracker.Track(() => bridge.NotificationReceived += onNotification, () => bridge.NotificationReceived -= onNotification);
        sub.Tracker.Track(() => bridge.Closed += onClosed, () => bridge.Closed -= onClosed);
        // A bridge whose transport dropped is not live either (Closed comes only with its Dispose): a restore
        // must not list — and so reconnect — a host that went down (ConnectedHosts).
        EventHandler<TransportDisconnectedEventArgs> onDisconnected = (_, _) => DropLive(sub);
        sub.Tracker.Track(() => bridge.Disconnected += onDisconnected, () => bridge.Disconnected -= onDisconnected);
        // The new one first: a host that only changed its connection is never unlinked in between.
        Link(connected ?? (host is null ? new LocalTransportConfig() : ParseHost(host)), sub);
        if (ended is not null) Links?.Unlinked(ended);
        _ = SubscribeAsync(host, sub);
    }

    private void Link(TransportConfig? config, Subscription sub)
    {
        if (Links is not { } links || config is null) return;
        links.Linked(config, sub.Bridge);
        // It may have ended while it was being linked, and then nobody else would end the link.
        bool gone;
        lock (_liveGate) gone = sub.Names.Count == 0;
        if (gone) links.Unlinked(sub.Bridge);
    }

    private static TransportConfig? ParseHost(string host)
    {
        try { return TransportConfig.Parse(host); }
        catch (Exception) { return null; }
    }

    private void DropLive(Subscription sub)
    {
        string[] names;
        lock (_liveGate)
        {
            names = [.. sub.Names];
            sub.Names.Clear();
            sub.Tracker.Dispose();
            foreach (var key in names) _live.Remove(key);
        }
        foreach (var key in names) _courier?.Detach(HostOf(key), sub.Bridge);
        Links?.Unlinked(sub.Bridge);
    }

    private static string? HostOf(string key) => key == LocalKey ? null : key;

    private async Task SubscribeAsync(string? host, Subscription sub)
    {
        var bridge = sub.Bridge;
        try
        {
            var args = Window.Params();
            // What the host is called here: a desktop it makes itself (from a layout) names it so in its rows.
            if (host is not null && host != LocalKey) args["hostUri"] = host;
            var r = await bridge.SendRequestAsync("desktop.subscribe", args).ConfigureAwait(false);
            // An older daemon has no live updates: it keeps working exactly as before, unannounced.
            if (r.IsError) { DiagnosticLog.Log($"[DaemonDesktopBackend] desktop.subscribe refused by {host ?? LocalKey}: {r.Error?.Code}"); return; }
            var at = (Instance: r.Result is { ValueKind: JsonValueKind.Object } o ? Str(o, "daemonInstanceId") : null,
                Rev: r.Result is { ValueKind: JsonValueKind.Object } o2 && o2.TryGetProperty("rev", out var v) && v.TryGetInt64(out var n) ? n : 0);
            string[] names;
            lock (_liveGate)
            {
                // A change may have been announced since.
                if (sub.At is null || sub.At.Value.Rev < at.Rev) sub.At = at;
                names = [.. sub.Names];
            }
            foreach (var key in names) Subscribed(key, bridge, at);
            ScheduleDirectory();
            if (host is not null && host != LocalKey && OfferKey is { } offer) _ = offer(WindowHostKey(host) ?? host, bridge);   // answers for itself, and nothing here waits for it
            await ResendFormatsAsync(host ?? LocalKey, bridge).ConfigureAwait(false);
            await SubscribeUnplacedAsync(host, bridge).ConfigureAwait(false);
            await SubscribeFleetAsync(host, bridge).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] desktop.subscribe on {host ?? LocalKey} failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The host is subscribed under this name. It may have missed changes before: the frontend re-lists it when the revision is not the one it
    /// knows, the same way it does for a gap.
    /// </summary>
    private void Subscribed(string key, ISessionBridge bridge, (string? Instance, long Rev) at)
    {
        _notify?.Invoke("desktop:subscribed", new { host = HostOf(key), daemonInstanceId = at.Instance, rev = at.Rev });
        lock (_liveGate)
            if (!_disposed && _live.TryGetValue(key, out var live) && ReferenceEquals(live.Bridge, bridge)) Courier?.Attach(HostOf(key), bridge);
    }

    // ---- the Unplaced list, on events rather than only its poll ----------------------------------

    /// <summary>The subscription id this window uses on every daemon for what changes the Unplaced list.</summary>
    internal const string UnplacedSubscriptionId = "window-unplaced";
    private static readonly TimeSpan UnplacedDebounce = TimeSpan.FromMilliseconds(250);
    private readonly ConcurrentDictionary<string, byte> _unplacedScheduled = new(StringComparer.Ordinal);

    /// <summary>
    /// Asks the daemon to say when a terminal starts or ends, or a desktop changes: each can move a
    /// terminal into or out of the dock's Unplaced list (<c>process.unplaced</c>, which stays the
    /// daemon's decision). The frontend is told <c>process:unplacedChanged</c> and asks again, so a
    /// headless <c>op start</c> shows within a moment instead of on the next 15 s poll — the poll stays
    /// as the fallback. A daemon without <c>events.*</c> refuses, and only the poll remains.
    /// </summary>
    private async Task SubscribeUnplacedAsync(string? host, ISessionBridge bridge)
    {
        var r = await bridge.SendRequestAsync("events.subscribe", new
        {
            subscriptionId = UnplacedSubscriptionId,
            types = new[] { "process.started", "process.exited", "desktop.changed" },
        }).ConfigureAwait(false);
        if (r.IsError) { DiagnosticLog.Log($"[DaemonDesktopBackend] events.subscribe refused by {host ?? LocalKey}: {r.Error?.Code}"); return; }
        // What changed before this subscription existed (a reconnect, a restarted daemon) is asked for now.
        OnUnplacedEvent(host);
    }

    /// <summary>One <c>process:unplacedChanged</c> per host per burst: a tmux layout spawns several at once.</summary>
    internal void OnUnplacedEvent(string? host)
    {
        var key = host ?? LocalKey;
        if (!_unplacedScheduled.TryAdd(key, 0)) return;
        _ = Task.Delay(UnplacedDebounce).ContinueWith(_ =>
        {
            _unplacedScheduled.TryRemove(key, out byte _);
            if (!_disposed) _notify?.Invoke("process:unplacedChanged", new { host });
        }, TaskScheduler.Default);
    }

    /// <summary>The "Claude account is running out" notice was pressed, here or on a phone; set by the router.</summary>
    internal Action? ClaudeSwitchRequested { get; set; }

    /// <summary>A host's daemon said that a task this window's person started there is done; set by the router.</summary>
    internal Action? FirstTaskHappened { get; set; }

    /// <summary>This computer's daemon has the first task on record now; set by the router.</summary>
    internal Action? FirstTaskNoted { get; set; }

    /// <summary>Answers <c>bctl claude</c>; set by the router.</summary>
    internal Func<string, JsonElement?, Task<WindowHub.Answer>>? ClaudeCall { get; set; }

    /// <summary>What changed is told under every name the host goes by here; what the daemon asks of this window is done once.</summary>
    private void OnBridgeNotification(Subscription sub, WorkspaceNotificationEventArgs e)
    {
        string[] names;
        lock (_liveGate)
        {
            names = [.. sub.Names];
            if (e.Method == "desktop.changed" && e.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("rev", out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var rev))
                sub.At = (Str(p, "daemonInstanceId"), rev);
        }
        var asks = e.Method.EndsWith("Requested", StringComparison.Ordinal);
        foreach (var key in asks ? names.Take(1) : names) OnNotification(HostOf(key), sub.Bridge, e);
    }

    private void OnNotification(string? host, ISessionBridge bridge, WorkspaceNotificationEventArgs e)
    {
        try
        {
            switch (e.Method)
            {
                case "desktop.changed" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    OnChanged(host, bridge, p);
                    break;
                case "desktop.focusRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = RelayResolvedAsync("desktop:focusRequested", p.Clone(), host);
                    break;
                case "desktop.splitRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = RelayResolvedAsync("desktop:splitRequested", p.Clone(), host);
                    break;
                // `bctl term create --readonly --desktop D`: show a new terminal on a desktop.
                case "desktop.placeRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = RelayResolvedAsync("desktop:placeRequested", p.Clone(), host);
                    break;
                case "desktop.forwardRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = PerformForwardAsync(host, bridge, p.Clone());
                    break;
                case "events.event" or "events.gap" when e.Params is { ValueKind: JsonValueKind.Object } p
                        && p.TryGetProperty("subscriptionId", out var sub) && sub.GetString() == UnplacedSubscriptionId:
                    OnUnplacedEvent(host);
                    break;
                case "window.callRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = PerformWindowCallAsync(host, bridge, p.Clone());
                    break;
                // The notice is this computer's own daemon's, so its press is too: another host saying so is that host, not the user.
                case BeagleTerm.Capabilities.ClaudeAccountMethods.SwitchRequested when host is null || host == LocalKey:
                    ClaudeSwitchRequested?.Invoke();
                    break;
                case "firstTask.happened":
                    FirstTaskHappened?.Invoke();
                    break;
                // Only this computer's daemon decides whether the question may show here.
                case "firstTask.noted" when host is null || host == LocalKey:
                    FirstTaskNoted?.Invoke();
                    break;
                case "delivery.changed" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _courier?.Changed(host == LocalKey ? null : host, p);
                    break;
                case "delivery.hostChanged":
                    _courier?.HostChanged(host == LocalKey ? null : host);
                    break;
                case "msg.forwardRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = PerformMessageForwardAsync(host, bridge, p.Clone());
                    break;
                case "provenance.forwardRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = PerformProvenanceForwardAsync(host, bridge, p.Clone());
                    break;
                case "smartcd.forwardRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = PerformSmartCdForwardAsync(host, bridge, p.Clone());
                    break;
                case "fleet.forwardRequested" when e.Params is { ValueKind: JsonValueKind.Object } p:
                    _ = PerformFleetForwardAsync(host, bridge, p.Clone());
                    break;
                case "events.event" or "events.gap" when e.Params is { ValueKind: JsonValueKind.Object } p
                        && p.TryGetProperty("subscriptionId", out var fsub) && fsub.GetString() == FleetSubscriptionId:
                    OnFleetEvent();
                    break;
                case "fleet.allocationChanged" when (host is null || host == LocalKey) && e.Params is { ValueKind: JsonValueKind.Object } p:
                    OnFleetAllocationChanged(p.Clone());
                    break;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] {e.Method} from {host ?? LocalKey} not handled: {ex}");
        }
    }

    /// <summary>
    /// A window request with its references resolved HERE, by the one rule (<see cref="DesktopReference"/>)
    /// over every host this window reaches, before the page sees it: <c>desktopId</c> /
    /// <c>processId</c> are added when the reference names exactly one, and <c>ambiguous</c> names
    /// which reference matched more than one. The page used to resolve the desktop itself, over its
    /// own tabs only, with a third copy of the rule.
    /// </summary>
    private async Task RelayResolvedAsync(string type, JsonElement p, string? host)
    {
        var relay = Relay(p, host);
        try
        {
            var desktopRef = p.TryGetProperty("desktop", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            var processRef = p.TryGetProperty("process", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null;
            if (desktopRef is not null || processRef is not null)
            {
                var all = await ReachableDesktopsAsync().ConfigureAwait(false);
                var ambiguous = new List<string>();
                if (desktopRef is not null)
                {
                    var (m, hits) = DesktopReference.Resolve(all, desktopRef, x => x.Row.Id, x => x.Row.Name);
                    if (m == DesktopReferenceMatch.One) relay["desktopId"] = hits[0].Row.Id;
                    else if (m == DesktopReferenceMatch.Many) ambiguous.Add("desktop");
                }
                if (processRef is not null)
                {
                    var procs = all.SelectMany(x => x.Row.Processes.Select(pp => new ProcessAt(x.Host, x.Row, pp))).ToList();
                    var (m, hits) = DesktopReference.Resolve(procs, processRef, x => x.Process.Id, x => x.Process.Name,
                        x => x.Process.DaemonProcessId);
                    if (m == DesktopReferenceMatch.One)
                    {
                        relay["processId"] = hits[0].Process.Id;
                        relay["processDesktopId"] = hits[0].Desktop.Id;
                    }
                    else if (m == DesktopReferenceMatch.Many) ambiguous.Add("process");
                }
                if (ambiguous.Count > 0) relay["ambiguous"] = ambiguous;
            }
        }
        catch (Exception ex)
        {
            // Relayed unresolved: the page then finds nothing to show and says so.
            DiagnosticLog.Log($"[DaemonDesktopBackend] {type}: resolving failed: {ex.GetType().Name}");
        }
        _notify?.Invoke(type, relay);
    }

    /// <summary>The daemon's params, as an object the frontend gets, with the host that sent them.</summary>
    private static Dictionary<string, object?> Relay(JsonElement p, string? host)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in p.EnumerateObject()) d[prop.Name] = prop.Value.Clone();
        d["host"] = host;
        return d;
    }

    private void OnChanged(string? host, ISessionBridge bridge, JsonElement p)
    {
        // Routing first: a later edit from this window must find the owner of what just appeared.
        if (p.TryGetProperty("desktops", out var rows) && rows.ValueKind == JsonValueKind.Array)
            Learn(host, rows.Deserialize<DesktopSnapshot[]>(Json) ?? []);
        if (p.TryGetProperty("removed", out var removed) && removed.ValueKind == JsonValueKind.Array)
            foreach (var id in removed.EnumerateArray())
                if (id.GetString() is { } rid) ForgetDesktop(rid, null);

        var relay = Relay(p, host);
        // Made through THIS backend (any of its pages). The frontend still matches its own edits by
        // requestId; `self` lets it skip an echo of an edit it made without one.
        var originClient = p.TryGetProperty("origin", out var o) && o.ValueKind == JsonValueKind.Object
            && o.TryGetProperty("clientId", out var c) ? c.GetString() : null;
        relay["self"] = originClient is not null && originClient == bridge.ClientId;
        _notify?.Invoke("desktop:changed", relay);

        var op = p.TryGetProperty("op", out var opEl) ? opEl.GetString() : null;
        if (op is "create" or "rename" or "detach" or "reattach" or "shutdown" or "addProcess" or "removeProcess"
            or "moveProcess" or "updateProcess")
            ScheduleDirectory();
    }

    // -- Directory --------------------------------------------------------------------------------

    private void ScheduleDirectory()
    {
        if (Interlocked.Exchange(ref _directoryScheduled, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DirectoryDebounce).ConfigureAwait(false);
                Interlocked.Exchange(ref _directoryScheduled, 0);
                await PublishDirectoryAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _directoryScheduled, 0);
                DiagnosticLog.Log($"[DaemonDesktopBackend] directory publish failed: {ex.GetType().Name}");
            }
        });
    }

    /// <summary>How a host is named to a CLI on another host. This computer's daemon has no URI of its own.</summary>
    internal static string OwnerLabel(string? host) =>
        host ?? $"{Environment.MachineName} (the computer running the BeagleTerm window)";

    internal IReadOnlyList<object> DirectoryFor(string? exceptHost)
    {
        var except = SameHostKey(exceptHost);
        return _rows.Values
            .Where(r => SameHostKey(r.Host) != except)
            .Take(1024)
            .Select(r => (object)new
            {
                id = r.Row.Id,
                name = r.Row.Name,
                owner = OwnerLabel(r.Host),
                detached = r.Row.DetachedAt is not null,
                processes = r.Row.Processes.Take(512).Select(x => new { id = x.Id, daemonProcessId = x.DaemonProcessId, name = x.Name }),
            })
            .ToList();
    }

    private async Task PublishDirectoryAsync()
    {
        (string Key, ISessionBridge Bridge)[] targets;
        lock (_liveGate) targets = _live.Values.Distinct().Select(x => (x.Names[0], x.Bridge)).ToArray();
        foreach (var (key, bridge) in targets)
        {
            var host = key == LocalKey ? null : key;
            try
            {
                using var cts = new CancellationTokenSource(_listBudget);
                await bridge.SendRequestAsync("desktop.directory", new { entries = DirectoryFor(host) }, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[DaemonDesktopBackend] desktop.directory to {key} failed: {ex.GetType().Name}");
            }
        }
    }

    // -- Forwarding -------------------------------------------------------------------------------

    /// <summary>
    /// Shuts a desktop down for the daemon that owns it: (ok, reason, the records still running). Set by the
    /// router to the window's own shutdown (<see cref="LayoutHandler.ShutdownForwardedAsync"/>), which ends
    /// the work on every host the window reaches; null in a backend with no window behind it.
    /// </summary>
    internal Func<string, string?, Task<(bool Ok, string? Reason, object? Result)>>? ShutdownForwarded { get; set; }

    private async Task PerformForwardAsync(string? host, ISessionBridge from, JsonElement p)
    {
        var forwardId = p.TryGetProperty("forwardId", out var f) ? f.GetString() : null;
        if (string.IsNullOrEmpty(forwardId)) return;
        object answer;
        try
        {
            // Not this window's edit, though this backend makes it: the echo must not read as one
            // (the frontend skips its own edits, and `self` with no request id means "ours").
            DesktopOrigin.RequestId.Value = "forward:" + forwardId;
            answer = Str(p, "method") == "desktop.shutdown"
                ? await ForwardShutdownAsync(host, p).ConfigureAwait(false)
                : await ForwardAsync(p).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] forward failed: {ex}");
            answer = new { ok = false, reason = ex is DesktopHostException { Message: "That host could not be reached" } ? "unreachable" : "refused" };
        }
        try
        {
            var body = JsonSerializer.SerializeToNode(answer, Json)!.AsObject();
            body["forwardId"] = forwardId;
            await from.SendRequestAsync("desktop.forwardResult", body).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] desktop.forwardResult not delivered: {ex.GetType().Name}");
        }
    }

    // -- Window calls -----------------------------------------------------------------------------

    private readonly WindowHub? _windows;

    /// <summary>Browser panel telemetry leases (<c>browser watch</c>); set by the router, null in tests that do not watch.</summary>
    internal Browser.BrowserTelemetryRelay? TelemetryRelay { get; set; }

    /// <summary>Answers <c>window.call window forwardPort|releasePort</c>; set by the router.</summary>
    internal PortLeases? Ports { get; set; }

    /// <summary>
    /// A daemon's <c>window.call</c>: performed in the page (<see cref="WindowHub.CallAsync"/>, which
    /// sends <c>window:call</c> with <c>host</c> = the host whose bridge asked, so a path names a file
    /// ON THAT HOST) and answered with <c>window.callResult</c> on the same bridge. Only the daemon's
    /// fixed vocabulary goes back: the hub has already reduced the page's answer to a reason and a
    /// scrubbed detail. Not resolved here: the page owns overlays, and the caller's process id is
    /// passed through for it to place them.
    /// </summary>
    /// <summary>
    /// The calling host as the page keys terminals: their <c>ConnectionKey</c> (<c>user@host:22</c>,
    /// a distro), never the owner URI this backend keys a bridge by (<c>workspace://user@host</c>).
    /// The page matched the two raw, so every editor/viewer/panel/chat verb from an SSH host found no
    /// terminal on that host and answered <c>not-found</c>. <see cref="TransportConfig"/> owns the mapping.
    /// </summary>
    internal static string? WindowHostKey(string? host)
    {
        if (string.IsNullOrEmpty(host) || host == LocalKey) return host;
        return ParseHost(host)?.ConnectionKey ?? host;
    }

    private async Task PerformWindowCallAsync(string? host, ISessionBridge from, JsonElement p)
    {
        var callId = p.TryGetProperty("callId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (string.IsNullOrEmpty(callId)) return;
        WindowHub.Answer answer;
        try
        {
            var domain = Str(p, "domain");
            var cmd = Str(p, "cmd");
            if (_windows is null) answer = new WindowHub.Answer(false, null, "no-window", null);
            else if (domain is null || !WindowCallContract.Domains.Contains(domain)) answer = new WindowHub.Answer(false, null, "unsupported", null);
            else if (!WindowCallContract.IsCommandWord(cmd)) answer = new WindowHub.Answer(false, null, "invalid", null);
            else
            {
                JsonElement? args = p.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : null;
                TimeSpan? timeout = p.TryGetProperty("timeoutMs", out var t) && t.ValueKind == JsonValueKind.Number
                    && t.TryGetDouble(out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : null;
                // A browser watch is a lease held by THIS bridge (the daemon that asked), so the relay, not the
                // page round trip alone, answers it: the page's telemetry is then forwarded on this bridge.
                if (domain == "browser" && cmd is "watch" or "unwatch" && TelemetryRelay is { } relay)
                    answer = cmd == "watch"
                        ? await relay.WatchAsync(from, args, timeout, CancellationToken.None).ConfigureAwait(false)
                        : await relay.UnwatchAsync(from, args, timeout, CancellationToken.None).ConfigureAwait(false);
                // The host is the one whose daemon asked: a program brings its own host's port here and no other's.
                else if (domain == "window" && cmd is "forwardPort" or "releasePort" && Ports is { } ports)
                    answer = ports.Answer(cmd, WindowHostKey(host), args);
                else if (domain == "window" && cmd!.StartsWith("claude.", StringComparison.Ordinal) && ClaudeCall is { } claude)
                    answer = await claude(cmd, args).ConfigureAwait(false);
                else
                    answer = await _windows.CallAsync(domain, cmd!, args, Str(p, "callerProcessId"), WindowHostKey(host), timeout, CancellationToken.None)
                        .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] window call failed: {ex.GetType().Name}");
            answer = new WindowHub.Answer(false, null, "failed", null);
        }
        try
        {
            await from.SendRequestAsync("window.callResult", new
            {
                callId,
                ok = answer.Ok,
                result = answer.Ok ? answer.Result : null,
                reason = answer.Ok ? null : answer.Reason,
                detail = answer.Ok ? null : answer.Detail,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] window.callResult not delivered: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// A typed desktop reference resolved by <see cref="DesktopReference"/> over every desktop this
    /// window reaches, for <see cref="WindowHub.ResolveDesktop"/>: one id, or <c>not-found</c> /
    /// <c>ambiguous</c>.
    /// </summary>
    internal async Task<(string? Id, string? Reason)> ResolveDesktopRefAsync(string desktopRef, CancellationToken ct)
    {
        var all = await ReachableDesktopsAsync().ConfigureAwait(false);
        var (m, hits) = DesktopReference.Resolve(all, desktopRef, x => x.Row.Id, x => x.Row.Name);
        return m switch
        {
            DesktopReferenceMatch.One => (hits[0].Row.Id, null),
            DesktopReferenceMatch.Many => (null, "ambiguous"),
            _ => (null, "not-found"),
        };
    }

    private static string? Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Every host this window can reach now: this computer, each subscribed bridge, each desktop's owner. A host that goes by two spellings
    /// is there once (<see cref="SameHostKey"/>), by one that is connected when there is one.
    /// </summary>
    private List<string?> ReachableHosts()
    {
        List<string> live;
        lock (_liveGate) live = [.. _live.Keys.Order(StringComparer.Ordinal)];
        return [.. live.Concat(_desktopHost.Values.Order(StringComparer.Ordinal)).Prepend(null)
            .Select(h => h == LocalKey ? null : h).DistinctBy(SameHostKey, StringComparer.Ordinal)];
    }

    /// <summary>What two spellings of one host have in common: the key its connection goes by.</summary>
    private static string SameHostKey(string? host) => WindowHostKey(string.IsNullOrEmpty(host) ? LocalKey : host)!;

    /// <summary>Every desktop this window can reach, freshly listed; a host that cannot be asked is skipped.</summary>
    private async Task<List<(string? Host, DesktopSnapshot Row)>> ReachableDesktopsAsync()
    {
        var all = new List<(string? Host, DesktopSnapshot Row)>();
        foreach (var host in ReachableHosts())
        {
            try { all.AddRange((await ListAsync(host).ConfigureAwait(false)).Select(d => (host, d))); }
            catch (DesktopHostException) { /* unreachable: its desktops are simply not candidates */ }
        }
        return all;
    }

    /// <summary>Only the daemon that owns the desktop may have it shut down here, and only by its id.</summary>
    private async Task<object> ForwardShutdownAsync(string? host, JsonElement p)
    {
        host = Normalize(host);
        if (ShutdownForwarded is not { } shutdown) return new { ok = false, reason = "unsupported" };
        if (Str(p, "desktop") is not { Length: > 0 } id || (await ListAsync(host).ConfigureAwait(false)).All(d => d.Id != id))
            return new { ok = false, reason = "not-found" };
        var (ok, reason, result) = await shutdown(id, host).ConfigureAwait(false);
        return new { ok, reason, result };
    }

    private sealed record ProcessAt(string? Host, DesktopSnapshot Desktop, ProcessSnapshot Process);

    private async Task<object> ForwardAsync(JsonElement p)
    {
        var method = p.TryGetProperty("method", out var m) ? m.GetString() : null;
        var desktopRef = p.TryGetProperty("desktop", out var dr) && dr.ValueKind == JsonValueKind.String ? dr.GetString() : null;
        var processRef = p.TryGetProperty("process", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null;
        var args = new JsonObject();
        if (p.TryGetProperty("params", out var pa) && pa.ValueKind == JsonValueKind.Object)
            foreach (var prop in pa.EnumerateObject()) args[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());

        var all = await ReachableDesktopsAsync().ConfigureAwait(false);

        (string? Host, DesktopSnapshot Row)? desktop = null;
        if (desktopRef is not null)
        {
            var (match, hits) = DesktopReference.Resolve(all, desktopRef, x => x.Row.Id, x => x.Row.Name);
            if (match == DesktopReferenceMatch.Many) return new { ok = false, reason = "ambiguous" };
            if (match == DesktopReferenceMatch.One) desktop = hits[0];
            else if (processRef is null || method == "desktop.moveProcess") return new { ok = false, reason = "not-found" };
        }

        ProcessAt? process = null;
        if (processRef is not null)
        {
            var procs = all.SelectMany(x => x.Row.Processes.Select(pp => new ProcessAt(x.Host, x.Row, pp))).ToList();
            var (match, hits) = DesktopReference.Resolve(procs, processRef, x => x.Process.Id, x => x.Process.Name, x => x.Process.DaemonProcessId);
            if (match == DesktopReferenceMatch.Many) return new { ok = false, reason = "ambiguous" };
            if (match == DesktopReferenceMatch.None) return new { ok = false, reason = "not-found" };
            process = hits[0];
        }

        switch (method)
        {
            case "desktop.rename" or "desktop.detach" or "desktop.reattach" when desktop is { } d:
                args["id"] = d.Row.Id;
                return new { ok = true, owner = OwnerLabel(d.Host), result = await CallAsync(d.Host, method, args).ConfigureAwait(false) };
            case "desktop.setDockColumns" when desktop is { } dc:
                args["desktopId"] = dc.Row.Id;
                return new { ok = true, owner = OwnerLabel(dc.Host), result = await CallAsync(dc.Host, method, args).ConfigureAwait(false) };
            case "desktop.setPlacement" when process is not null:
                args["processId"] = process.Process.Id;
                return new { ok = true, owner = OwnerLabel(process.Host), result = await CallAsync(process.Host, method, args).ConfigureAwait(false) };
            case "desktop.moveProcess" when process is not null && desktop is { } target:
                await MoveProcessAsync(process.Process.Id, target.Row.Id).ConfigureAwait(false);
                return new { ok = true, owner = OwnerLabel(target.Host), result = new { ok = true, fromDesktopId = process.Desktop.Id } };
            default:
                return new { ok = false, reason = desktop is null && process is null ? "not-found" : "unsupported" };
        }
    }

    private async Task<ProcessSnapshot?> FindProcessAsync(string? host, string processId) =>
        (await ListAsync(host).ConfigureAwait(false)).SelectMany(d => d.Processes).FirstOrDefault(p => p.Id == processId);

    /// <summary>A listed process as the row <c>desktop.addProcess</c> takes.</summary>
    private static object AsProcess(ProcessSnapshot p) => new
    {
        id = p.Id, name = p.Name, type = p.Type, command = p.Command, sourceKind = p.SourceKind, sourceUri = p.SourceUri,
        cwd = p.Cwd, state = p.State, daemonProcessId = p.DaemonProcessId, daemonInstanceId = p.DaemonInstanceId,
        sessionKey = p.SessionKey, args = p.Args, waiting = p.Waiting, nameSource = p.NameSource, place = p.Place,
    };

    public void Dispose()
    {
        lock (_liveGate)
        {
            if (_disposed) return;
            _disposed = true;
            _connections.Dispose();
            foreach (var (_, live) in _live) live.Tracker.Dispose();
            _live.Clear();
        }
        _courier?.Dispose();
    }

    /// <summary><see cref="Dispose"/>, and returns once nothing is being carried (<see cref="DeliveryCourier.DisposeAsync"/>).</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_courier is { } courier) await courier.DisposeAsync().ConfigureAwait(false); // none is made once disposed
    }
}
