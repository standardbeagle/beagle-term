using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>browser.watch</c> / <c>browser.unwatch</c> / <c>browser.telemetry</c> (docs/features/browser-watch.md):
/// a push subscription to one browser panel's console output, uncaught errors, network requests and
/// navigations, as <c>browser.watchEvent</c> notifications, one JSON object each.
///
/// <para>
/// <b>Where the data comes from.</b> The panel lives in the window, so the window collects and this
/// daemon subscribes and fans out. A watch asks the window (through <c>window.call {domain:"browser",
/// cmd:"watch"}</c>, the path every other browser verb takes) to stream that panel to this daemon, and
/// keeps asking every <see cref="RenewEvery"/> as a lease: a window that forgets (a reload) answers that it
/// was not watching, and the watchers get a <c>resync</c>; a window that stops hearing renewals stops
/// sending after <see cref="LeaseMs"/>. The window sends what it collected as <c>browser.telemetry</c>
/// batches; one panel watched by several clients is streamed once. Only the window that answered the
/// watch may feed its panel — anyone else's <c>browser.telemetry</c> is refused.
/// </para>
///
/// <para>
/// <b>Who may watch</b> is who may read a panel's console and network: any authenticated client, through
/// the same window call as <c>beaglectl browser console</c>. The caller is who its token proves; its
/// process id goes to the window as the call's caller and nothing it claims is read.
/// </para>
///
/// <para>
/// <b>What is sent</b> is decided by <see cref="BrowserTelemetry.Sanitize"/>, per watcher: no headers and
/// no bodies unless that watcher asked for <c>bodies</c>, and credentials redacted even then.
/// </para>
/// </summary>
internal sealed class BrowserWatchRpcHandler : RpcHandlerBase
{
    internal const int MaxWatchesPerClient = 16;
    internal const int MaxWatches = 128;
    internal const int MaxEventsPerBatch = 500;
    internal const int MaxPanelIdChars = 128;
    internal const int LeaseMs = 60_000;
    internal static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    private readonly WindowCallRpcHandler _windows;
    private readonly object _gate = new();
    // (window client id, panel id) -> hub
    private readonly Dictionary<(string Window, string Panel), BrowserPanelHub> _hubs = new();
    // watchId -> hub key, for unwatch and cleanup
    private readonly Dictionary<string, (string ClientId, (string, string) Hub)> _watches = new(StringComparer.Ordinal);

    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Test seam: the watcher queue capacity new watchers get.</summary>
    internal int QueueCapacityForTest { get; set; } = BrowserWatcher.QueueCapacity;

    internal int WatchCount { get { lock (_gate) return _watches.Count; } }
    internal int HubCount { get { lock (_gate) return _hubs.Count; } }

    internal BrowserWatcher? WatcherForTest(string watchId)
    {
        lock (_gate)
            return _watches.TryGetValue(watchId, out var w) && _hubs.TryGetValue(w.Hub, out var hub)
                ? hub.Watchers.FirstOrDefault(x => x.Id == watchId) : null;
    }

    public BrowserWatchRpcHandler(WindowCallRpcHandler windows)
    {
        _windows = windows;
        Register("browser.watch", RpcWork.Plumbing, HandleWatch);
        // The opt-in a client cannot learn from the method's name: `bodies: true` adds headers and text
        // bodies, credential headers and keys still redacted (BrowserTelemetry.Sanitize).
        Feature("browser.watch.bodies");
        Register("browser.unwatch", RpcWork.Plumbing, HandleUnwatch);
        Register("browser.telemetry", RpcWork.Plumbing, HandleTelemetry);
    }

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string reason, string message, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);

    /// <summary>The <c>types</c> a watch selects: an array or a comma list of groups; all of them when absent.</summary>
    internal static (HashSet<string>? Types, string? Bad) ParseTypes(JsonElement? raw)
    {
        var all = new HashSet<string>(BrowserTelemetry.Groups.Keys, StringComparer.Ordinal);
        IEnumerable<string?> names = raw switch
        {
            null or { ValueKind: JsonValueKind.Null } => [],
            { ValueKind: JsonValueKind.String } s => s.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null),
            _ => [null],
        };
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in names)
        {
            if (n is null || !all.Contains(n)) return (null, n ?? "(not a string)");
            set.Add(n);
        }
        return (set.Count == 0 ? all : set, null);
    }

    /// <summary>
    /// <c>browser.watch {panelId?, types?, bodies?, callerToken?}</c> → <c>{watchId, panelId, url, title,
    /// loadState, types, bodies, daemonInstanceId}</c>; then <c>browser.watchEvent {watchId, event}</c>,
    /// beginning with <c>start</c>.
    /// </summary>
    private async Task HandleWatch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var (types, bad) = ParseTypes(request.GetParam("types"));
        if (types is null)
        {
            await Refuse(client, request, "bad-params",
                $"Unknown type '{bad}': use {string.Join(", ", BrowserTelemetry.Groups.Keys)}", ct);
            return;
        }
        var panelId = request.GetStringParam("panelId") ?? request.GetStringParam("panel");
        if (panelId is { Length: 0 }) panelId = null;
        if (panelId is { Length: > MaxPanelIdChars })
        {
            await Refuse(client, request, "bad-params", "Invalid 'panelId'", ct);
            return;
        }
        var bodies = request.GetParam("bodies") is { ValueKind: JsonValueKind.True };
        if (LimitReached(client.Id) is { } full)
        {
            await Refuse(client, request, "limit", full, ct);
            return;
        }

        // Only the token proves a process; a claimed id is not read at all.
        var caller = CallerIdentity.Of(client, request).ProcessId;
        bool anyBodies;
        lock (_gate)
            anyBodies = bodies || _hubs.Values.Any(h => h.PanelId == panelId && h.AnyBodies);
        var answer = await _windows.CallWindowAsync("browser", "watch",
            new { panelId, bodies = anyBodies, leaseMs = LeaseMs }, null, caller, CallTimeout, ct).ConfigureAwait(false);
        var resolved = answer.Ok && answer.Result is { ValueKind: JsonValueKind.Object } r0
            && r0.TryGetProperty("panelId", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null;
        if (answer.Window is null || resolved is not { Length: > 0 and <= MaxPanelIdChars })
        {
            var reason = answer.Ok ? "failed" : WindowCallContract.ReasonOrFailed(answer.Reason);
            object data = WindowCallContract.ScrubDetail(reason, answer.Detail) is { } detail ? new { reason, detail } : new { reason };
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, WindowCallContract.Reasons[reason], data, ct);
            return;
        }
        var result = answer.Result!.Value;

        var watchId = "bw-" + Guid.NewGuid().ToString("N")[..12];
        var watcher = new BrowserWatcher(watchId, client.Id, types, bodies,
            line => client.WriteLineAsync(line, CancellationToken.None), Clock, QueueCapacityForTest);
        BrowserPanelHub hub;
        string? refused;
        lock (_gate)
        {
            refused = LimitReachedLocked(client.Id);
            var key = (answer.Window, resolved);
            if (!_hubs.TryGetValue(key, out hub!))
            {
                hub = new BrowserPanelHub(answer.Window, resolved);
                if (refused is null)
                {
                    _hubs[key] = hub;
                    hub.Renew = Clock.CreateTimer(_ => _ = RenewAsync(key), null, RenewEvery, RenewEvery);
                }
            }
            if (refused is null)
            {
                Learn(hub, result);
                // The start line is queued before the watcher joins the hub, so it is first whatever the
                // window sends next; nothing is written until the reply has gone (Start, below).
                var state = hub.State();
                var start = new JsonObject
                {
                    ["type"] = "start",
                    ["panelId"] = resolved,
                    ["types"] = new JsonArray(types.Order(StringComparer.Ordinal).Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                    ["bodies"] = bodies,
                };
                foreach (var (k, v) in state) start[k] = v?.DeepClone();
                watcher.Offer(start, () => state);
                hub.Watchers.Add(watcher);
                _watches[watchId] = (client.Id, key);
            }
        }
        if (refused is not null)
        {
            await Refuse(client, request, "limit", refused, ct);
            return;
        }

        string url, loadState;
        string? title;
        lock (_gate) (url, title, loadState) = (hub.Url, hub.Title, hub.LoadState);
        // The reply first, then the start line: a client reads its watchId before the first line that names it.
        await client.WriteResponseAsync(request.Id, new
        {
            watchId,
            panelId = resolved,
            url,
            title,
            loadState,
            types = types.Order(StringComparer.Ordinal).ToArray(),
            bodies,
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
        watcher.Start();
    }

    private string? LimitReached(string clientId) { lock (_gate) return LimitReachedLocked(clientId); }

    private string? LimitReachedLocked(string clientId)
    {
        if (_watches.Values.Count(w => w.ClientId == clientId) >= MaxWatchesPerClient) return "Too many browser watches on this connection";
        if (_watches.Count >= MaxWatches) return "The daemon has too many browser watches";
        return null;
    }

    /// <summary>The window's answer to a watch: where the panel is (redacted like any URL the stream carries).</summary>
    private static void Learn(BrowserPanelHub hub, JsonElement result)
    {
        if (result.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String) hub.Url = BrowserTelemetry.RedactUrl(u.GetString()!);
        if (result.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String)
        {
            var title = t.GetString()!;
            hub.Title = title.Length > BrowserTelemetry.MaxTitleChars ? title[..BrowserTelemetry.MaxTitleChars] : title;
        }
        if (result.TryGetProperty("loadState", out var l) && l.GetString() is "loading" or "interactive" or "complete")
            hub.LoadState = l.GetString()!;
    }

    /// <summary><c>browser.unwatch {watchId}</c> → <c>{unwatched}</c>. Only the client that started a watch ends it.</summary>
    private async Task HandleUnwatch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var watchId = request.GetStringParam("watchId");
        var removed = false;
        if (!string.IsNullOrEmpty(watchId))
        {
            BrowserPanelHub? emptied = null;
            lock (_gate)
            {
                if (_watches.TryGetValue(watchId, out var w) && w.ClientId == client.Id)
                    (removed, emptied) = RemoveLocked(watchId);
            }
            if (emptied is not null) StopWindow(emptied);
        }
        if (!request.IsNotification) await client.ReplyAsync(request, new { unwatched = removed }, ct);
    }

    /// <summary>Under the gate. Returns the hub when this was its last watcher (it is dropped).</summary>
    private (bool Removed, BrowserPanelHub? Emptied) RemoveLocked(string watchId)
    {
        if (!_watches.Remove(watchId, out var w) || !_hubs.TryGetValue(w.Hub, out var hub)) return (false, null);
        var watcher = hub.Watchers.FirstOrDefault(x => x.Id == watchId);
        if (watcher is null) return (false, null);
        hub.Watchers.Remove(watcher);
        watcher.Abort();
        if (hub.Watchers.Count > 0) return (true, null);
        DropHubLocked(hub);
        return (true, hub);
    }

    private void DropHubLocked(BrowserPanelHub hub)
    {
        hub.Ended = true;
        hub.Renew?.Dispose();
        _hubs.Remove((hub.WindowClientId, hub.PanelId));
    }

    /// <summary>Nobody here watches the panel any more: the window may stop streaming it to this daemon.</summary>
    private void StopWindow(BrowserPanelHub hub) =>
        _ = _windows.CallWindowAsync("browser", "unwatch", new { panelId = hub.PanelId }, hub.WindowClientId, null,
            CallTimeout, CancellationToken.None);

    /// <summary>Ends every watcher of a hub with <c>closed {reason}</c>.</summary>
    private void CloseHub((string, string) key, string reason)
    {
        BrowserPanelHub? hub;
        List<BrowserWatcher> watchers;
        JsonObject state;
        lock (_gate)
        {
            if (!_hubs.TryGetValue(key, out hub)) return;
            DropHubLocked(hub);
            watchers = hub.Watchers.ToList();
            foreach (var w in watchers) _watches.Remove(w.Id);
            hub.Watchers.Clear();
            state = hub.State();
        }
        foreach (var w in watchers) w.Close(reason, state);
    }

    /// <summary>
    /// The lease, renewed. A window that answers it was not watching has lost what happened in between
    /// (it reloaded): a <c>resync</c>. A panel that is gone, or a window that is, ends the stream.
    /// </summary>
    internal async Task RenewAsync((string Window, string Panel) key)
    {
        bool bodies;
        lock (_gate)
        {
            if (!_hubs.TryGetValue(key, out var hub)) return;
            bodies = hub.AnyBodies;
        }
        WindowRequests.Answer answer;
        try
        {
            answer = await _windows.CallWindowAsync("browser", "watch", new { panelId = key.Panel, bodies, leaseMs = LeaseMs },
                key.Window, null, CallTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"browser.watch renew {key.Panel}: {ex.GetType().Name}");
            return;
        }
        if (answer.Ok && answer.Window == key.Window)
        {
            List<BrowserWatcher> again = [];
            JsonObject state;
            lock (_gate)
            {
                if (!_hubs.TryGetValue(key, out var hub)) return;
                if (answer.Result is { ValueKind: JsonValueKind.Object } r)
                {
                    Learn(hub, r);
                    if (r.TryGetProperty("watching", out var was) && was.ValueKind == JsonValueKind.False) again = hub.Watchers.ToList();
                }
                state = hub.State();
            }
            foreach (var w in again) w.OfferResync("restarted", 0, state);
            return;
        }
        if (answer.Ok)
        {
            // Another window answered: ours is gone, and the one that answered must not stream to nobody.
            _ = _windows.CallWindowAsync("browser", "unwatch", new { panelId = key.Panel }, answer.Window, null,
                CallTimeout, CancellationToken.None);
            CloseHub(key, "window-gone");
            return;
        }
        switch (answer.Reason)
        {
            case "not-found": CloseHub(key, "panel-closed"); break;
            case "no-window" or "window-gone": CloseHub(key, "window-gone"); break;
            // timeout, busy: try again at the next renewal.
        }
    }

    /// <summary>
    /// <c>browser.telemetry {panelId, events, dropped?}</c> → <c>{accepted, watched}</c>, from the window that
    /// holds the panel. <c>dropped</c> counts events the window could not send; each watcher is told with a
    /// <c>resync</c>. A <c>closed</c> event ends the panel's watches. <c>watched: false</c> tells the window
    /// nobody here watches that panel, so it can stop.
    /// </summary>
    private async Task HandleTelemetry(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!client.IsLocalWindow || !_windows.IsLocalWindow(client.Id))
        {
            if (!request.IsNotification)
                await Refuse(client, request, "not-window", "Only the BeagleTerm window that holds a panel may report its telemetry", ct);
            return;
        }
        var panelId = request.GetStringParam("panelId");
        var key = (client.Id, panelId ?? "");
        BrowserPanelHub? hub;
        lock (_gate) _hubs.TryGetValue(key, out hub);
        if (hub is null || panelId is null)
        {
            if (!request.IsNotification) await client.ReplyAsync(request, new { accepted = 0, watched = false }, ct);
            return;
        }

        var dropped = request.GetParam("dropped") is { ValueKind: JsonValueKind.Number } dn && dn.TryGetInt64(out var dv) && dv > 0 ? dv : 0;
        var accepted = 0;
        string? closedReason = null;
        if (request.GetParam("events") is { ValueKind: JsonValueKind.Array } events)
        {
            List<BrowserWatcher> watchers;
            JsonObject state;
            lock (_gate) { watchers = hub.Watchers.ToList(); state = hub.State(); }
            if (dropped > 0)
                foreach (var w in watchers) w.OfferResync("source", dropped, state);

            var n = 0;
            foreach (var raw in events.EnumerateArray())
            {
                if (++n > MaxEventsPerBatch)
                {
                    var over = events.GetArrayLength() - MaxEventsPerBatch;
                    lock (_gate) state = hub.State();
                    foreach (var w in watchers) w.OfferResync("source", over, state);
                    break;
                }
                // One sanitized copy per kind of watcher: without bodies (most), and with.
                var plain = BrowserTelemetry.Sanitize(raw, bodies: false);
                if (plain is null) continue;
                var type = (string)plain["type"]!;
                if (type == "closed") { closedReason = (string?)plain["reason"]; break; }
                accepted++;
                lock (_gate) { hub.Learn(plain); state = hub.State(); }
                JsonObject? full = null;
                var snapshot = state;
                foreach (var w in watchers)
                {
                    if (!BrowserTelemetry.Wants(w.Types, type)) continue;
                    var ev = w.Bodies ? full ??= BrowserTelemetry.Sanitize(raw, bodies: true)! : plain;
                    w.Offer(ev, () => snapshot);
                }
            }
        }
        if (closedReason is not null) CloseHub(key, closedReason);
        if (!request.IsNotification) await client.ReplyAsync(request, new { accepted, watched = closedReason is null }, ct);
    }

    /// <summary>
    /// A client went away: its watches end with it; a window that went away ends the streams of the
    /// panels it held (<c>closed {reason:"window-gone"}</c>).
    /// </summary>
    public void CleanupClient(string clientId)
    {
        List<BrowserPanelHub> emptied = [];
        List<(string, string)> windowGone;
        lock (_gate)
        {
            foreach (var watchId in _watches.Where(kv => kv.Value.ClientId == clientId).Select(kv => kv.Key).ToList())
                if (RemoveLocked(watchId) is { Emptied: { } h }) emptied.Add(h);
            windowGone = _hubs.Keys.Where(k => k.Window == clientId).ToList();
        }
        foreach (var h in emptied)
            if (h.WindowClientId != clientId) StopWindow(h);
        foreach (var k in windowGone) CloseHub(k, "window-gone");
    }

    /// <summary>The daemon is stopping: every stream ends without a word.</summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            foreach (var hub in _hubs.Values.ToList())
            {
                foreach (var w in hub.Watchers) w.Abort();
                DropHubLocked(hub);
            }
            _watches.Clear();
        }
    }
}
