using BeagleTerm.Utilities;
using BeagleTerm.App;
using System.Text.Json;
using BeagleTerm.Store;

namespace BeagleTerm.Web.Push;

/// <summary>
/// Decides when a paired phone is pushed, from what the web host already relays to devices (DESIGN.md "Push (W6)").
/// It invents no classification of its own: the facts are the daemon's — a terminal's activity state and kept turn
/// outcome (<c>process:activity</c>, the <c>resolveActivityState</c> vocabulary: <c>needs-input</c>), an agent's open
/// question nobody has opened yet (<c>post:changed</c>, <see cref="PostNeedsYou"/>), and the session server's own
/// questions (<c>surface:changed</c> under <c>beagle-</c>: consent) — across this computer and every remote host the
/// web host watches (their frames carry <c>sessionId: "host:…"</c>).
///
/// <list type="bullet">
/// <item><b>One item per terminal.</b> Facts are grouped by the process they are about (a post with no terminal is
/// its own item); the item's kind is its most pressing fact (consent, ask, needs-input, turn-ended), and its Topic is
/// a hash of the process id, so a newer push replaces an undelivered older one at the push service.</item>
/// <item><b>10 s, cancelled by an answer.</b> An item that starts to need the user is pushed <see cref="Delay"/> later,
/// and only if it still does then — a question answered at the computer within it is never pushed.</item>
/// <item><b>Taken back when it is settled.</b> An item that WAS pushed and then stops needing the user (answered on
/// any client, dismissed, its terminal gone) is sent a <see cref="ClearKind"/> push under the same tag, so the phone
/// closes the notification instead of leaving a question that is already answered on its lock screen.</item>
/// <item><b>Once per change.</b> An item already pushed is not pushed again until it changes or is answered and
/// comes back. A host that drops and replays its state on reconnect does not re-notify what was already sent.</item>
/// <item><b>Catch-up, not a burst.</b> When state arrives in bulk — the web host starting, a remote host coming
/// online, this computer's session server restarting, the computer waking from sleep — the items that turn out to
/// need the user over the next <see cref="CatchUpWindow"/> go out as ONE push (<c>kind: "catch-up"</c>, with the
/// count), not one each.</item>
/// </list>
///
/// The payload is <c>{kind, ref, count}</c> and nothing from the screen; a device that opted in also gets the
/// terminal's <c>name</c>. Bounded: at most <see cref="MaxItems"/> items are remembered.
/// </summary>
internal sealed class PushNotifier : IDisposable
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CatchUpWindow = TimeSpan.FromSeconds(10);
    /// <summary>How often the clock is checked for a jump (the computer slept).</summary>
    public static readonly TimeSpan WakeCheckEvery = TimeSpan.FromSeconds(30);
    public const int MaxItems = 1024;
    public const int MaxNameLength = 60;
    public const string LocalRoute = "local";

    /// <summary>The kinds, most pressing first.</summary>
    public static readonly string[] Kinds = ["consent", "ask", "needs-input", "turn-ended"];

    /// <param name="Words">What a waiting terminal asks, as the daemon read it: <see cref="Waiting"/> compares them.</param>
    private sealed record Fact(string Kind, string Signature, string? Name, string? Words = null);

    private sealed class Item(string key)
    {
        public string Key { get; } = key;
        /// <summary>The <c>ref</c> a tap opens: <c>term:&lt;processId&gt;</c> or <c>post:&lt;postId&gt;</c>.</summary>
        public string Ref = "";
        public string Route = LocalRoute;
        public readonly Dictionary<string, Fact> Facts = new(StringComparer.Ordinal);
        public DateTimeOffset Since;
        /// <summary>Each fact the user was last told of, by its key; kept while a host is down so a replay does not re-notify.</summary>
        public readonly Dictionary<string, Fact> Notified = new(StringComparer.Ordinal);
        public ITimer? Timer;
        public long Touched;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);
    private readonly HashSet<string> _routesDown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _hostStates = new(StringComparer.Ordinal);
    private readonly SessionStore _store;
    private readonly PushSender _sender;
    private readonly TimeProvider _time;
    private readonly List<Task> _inflight = [];
    private readonly ITimer _wakeTimer;
    private readonly CallbackGuard _fireGuard;
    private ITimer? _catchUpTimer;
    private DateTimeOffset _lastWakeCheck;
    private long _touch;
    private bool _disposed;

    public PushNotifier(SessionStore store, PushSender sender, TimeProvider time)
    {
        _store = store;
        _sender = sender;
        _time = time;
        _lastWakeCheck = time.GetUtcNow();
        _fireGuard = new CallbackGuard("web push delay", m => DiagnosticLog.Log(m), time);
        _wakeTimer = time.CreateTimer(CallbackGuard.ForTimer("web push wake check", m => DiagnosticLog.Log(m), () => CheckForWake(_time.GetUtcNow()), time), null, WakeCheckEvery, WakeCheckEvery);
        // Starting is the first bulk arrival: the session server replays every terminal's activity to a new window.
        BeginCatchUp("start");
    }

    public PushSender Sender => _sender;

    /// <summary>Whether a catch-up window is open (tests).</summary>
    internal bool CatchingUp { get { lock (_lock) return _catchUpTimer is not null; } }

    /// <summary>How many items need the user now (the payload's <c>count</c>).</summary>
    internal int AttentionCount { get { lock (_lock) return _items.Values.Count(i => i.Facts.Count > 0); } }

    /// <summary>
    /// One frame the web host is about to send to devices (<see cref="DeviceSocketHub"/>'s observer). Cheap for
    /// frames it does not read, never throws.
    /// </summary>
    public void Observe(string type, string json)
    {
        if (type is not ("process:activity" or "process:exited" or "post:changed" or "post:removed"
            or "surface:changed" or "surface:removed" or "hosts:changed" or "sm:daemon-stopped")) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
            lock (_lock)
            {
                if (_disposed) return;
                Apply(type, p);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            DiagnosticLog.Log($"[WebPush] could not read a {type} frame: {ex.GetType().Name}");
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Is(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>The host a frame came from: a remote host's route id, else this computer.</summary>
    private static string RouteOf(JsonElement p) =>
        Str(p, "sessionId") is { } s && s.StartsWith("host:", StringComparison.Ordinal) ? s : LocalRoute;

    private static string? NameOf(string? title, string? agent)
    {
        var name = !string.IsNullOrWhiteSpace(title) ? title.Trim()
            : !string.IsNullOrWhiteSpace(agent) ? char.ToUpperInvariant(agent[0]) + agent[1..] : null;
        if (name is null) return null;
        name = new string(name.Where(c => !char.IsControl(c)).ToArray());
        return name.Length > MaxNameLength ? name[..MaxNameLength] + "…" : name;
    }

    private void Apply(string type, JsonElement p)
    {
        var route = RouteOf(p);
        switch (type)
        {
            case "process:activity":
            {
                if (Str(p, "processId") is not { Length: > 0 } pid) return;
                ArriveFrom(route);
                var state = Str(p, "state");
                var key = TermKey(route, pid);
                if (state is null or "unknown")
                {
                    Forget(key);
                    return;
                }
                Fact? fact = null;
                // The daemon's name for the terminal (TerminalNaming, docs/design/terminal-names.md) when it sent one:
                // the name every window and phone surface shows. An older daemon's `name` is a spawn name: its title then.
                var name = Str(p, "nameSource") is { Length: > 0 } && Str(p, "name") is { Length: > 0 } named
                    ? NameOf(named, null)
                    : NameOf(Str(p, "title"), Str(p, "agent"));
                // What the user cleared or ignored of it, as the daemon keeps it (WaitAttention): the state stays needs-input.
                var attention = p.TryGetProperty("attention", out var at0) && at0.ValueKind == JsonValueKind.Object ? at0 : default;
                if (Is(attention, "ignored")) fact = null;
                else if (state == "needs-input")
                    fact = Is(attention, "cleared") ? null
                        : new Fact("needs-input", attention.ValueKind == JsonValueKind.Object && attention.TryGetProperty("ask", out var ask) ? "n:" + ask : "n", name, Str(p, "evidence"));
                else if (state != "working" && p.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.Object)
                {
                    var at = o.TryGetProperty("at", out var a) ? a.ToString() : "";
                    // A turn that ended on a question asks the user; one that finished is news.
                    fact = Str(o, "kind") == "asked"
                        ? new Fact("needs-input", "o:" + at, name)
                        : new Fact("turn-ended", "o:" + at, name);
                }
                Set(key, "term:" + pid, route, "activity", fact);
                return;
            }
            case "process:exited":
                if (Str(p, "processId") is { Length: > 0 } gone) Forget(TermKey(route, gone));
                return;
            case "post:changed":
            {
                var post = p.TryGetProperty("post", out var x) && x.ValueKind == JsonValueKind.Object ? x : default;
                if (Str(post, "id") is not { Length: > 0 } id) return;
                ArriveFrom(route);
                var from = post.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
                var (key, itemRef) = PostItem(route, id, Str(from, "processId"));
                Set(key, itemRef, route, "post:" + id,
                    PostNeedsYou(post) ? new Fact("ask", "p:" + id, NameOf(Str(from, "name"), Str(from, "agent"))) : null);
                return;
            }
            case "post:removed":
                if (p.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                    foreach (var e in ids.EnumerateArray())
                        if (e.ValueKind == JsonValueKind.String) RemoveFactEverywhere(route, "post:" + e.GetString());
                return;
            case "surface:changed":
            {
                var s = p.TryGetProperty("surface", out var x) && x.ValueKind == JsonValueKind.Object ? x : default;
                if (Str(s, "id") is not { } id || Str(s, "ownerProcessId") is not { Length: > 0 } owner) return;
                // Only the session server's own questions: an agent's question reaches the inbox as a post.
                if (!id.StartsWith(DeviceGate.DaemonQuestionNamespace, StringComparison.Ordinal)) return;
                ArriveFrom(route);
                var kind = id.StartsWith(ConsentPrefix, StringComparison.Ordinal) ? "consent" : "ask";
                Set(TermKey(route, owner), "term:" + owner, route, "surface:" + id, new Fact(kind, "s:" + id, null));
                return;
            }
            case "surface:removed":
                if (Str(p, "ownerProcessId") is { } o2 && Str(p, "id") is { } sid)
                    Set(TermKey(route, o2), "term:" + o2, route, "surface:" + sid, null);
                return;
            case "hosts:changed":
                if (p.TryGetProperty("hosts", out var hosts) && hosts.ValueKind == JsonValueKind.Array)
                    foreach (var h in hosts.EnumerateArray())
                        if (Str(h, "sessionManagerId") is { } hostRoute && Str(h, "state") is { } st)
                        {
                            var was = _hostStates.GetValueOrDefault(hostRoute);
                            _hostStates[hostRoute] = st;
                            if (st == "online" && was != "online") BeginCatchUp("host online");
                            else if (st == "offline" && was != "offline") RouteDown(hostRoute);
                        }
                return;
            case "sm:daemon-stopped":
                RouteDown(LocalRoute);
                return;
        }
    }

    /// <summary>The prefix of the session server's consent questions (<c>UserConsent.IdPrefix</c>).</summary>
    internal const string ConsentPrefix = "beagle-consent-";

    /// <summary>
    /// A post waits on the user: open, not dismissed or resolved, it asks (a question, a surface it waits on, a round,
    /// or a reply in words), the daemon says it takes an answer now, and nobody has opened it. A message that takes a reply and asks
    /// nothing is not one: the daemon says so (<c>needsYou</c>; one from before it did leaves it out), and the inbox does not list it.
    /// The phone's inbox lists it longer, until it is dealt with (its <c>postNeedsYou</c>): opening takes the alarm off, not the question.
    /// </summary>
    internal static bool PostNeedsYou(JsonElement post)
    {
        if (Str(post, "state") != "open") return false;
        if (post.TryGetProperty("dismissedAt", out var d) && d.ValueKind != JsonValueKind.Null) return false;
        // Read is "seen or cleared", in any window or phone: a question the user knows of buzzes nobody.
        if (post.TryGetProperty("readAt", out var read) && read.ValueKind == JsonValueKind.String) return false;
        if (post.TryGetProperty("needsYou", out var needs) && needs.ValueKind == JsonValueKind.False) return false;
        // Put off: it buzzes when it comes back, not when its agent corrects it meanwhile.
        if (Str(post, "snoozedUntil") is not null) return false;
        if (post.TryGetProperty("resolved", out var r) && r.ValueKind == JsonValueKind.Object) return false;
        static bool Has(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Object;
        var asks = Has(post, "question") || Has(post, "surface") || Has(post, "round")
                   || (post.TryGetProperty("replyable", out var rp) && rp.ValueKind == JsonValueKind.True);
        return asks && post.TryGetProperty("answerable", out var a) && a.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// A waiting terminal, pushed once per ask. The daemon names a new ask at every key that may have answered the last, so
    /// one that follows at once with the same words is the prompt still being typed at: the push it had stands. A question
    /// that follows a cleared or finished wait is always news (<see cref="Set"/> forgot the last). An older daemon names no ask.
    /// </summary>
    private static bool SameNews(Fact a, Fact b) =>
        a.Kind == b.Kind && (a.Signature == b.Signature || (a.Words is not null && a.Words == b.Words));

    /// <summary>Whether an item has something the user was not told: one that only lost facts has not.</summary>
    private static bool HasNews(Item item) =>
        item.Facts.Any(f => !item.Notified.TryGetValue(f.Key, out var told) || !SameNews(told, f.Value));

    private static void Told(Item item)
    {
        item.Notified.Clear();
        foreach (var (key, fact) in item.Facts) item.Notified[key] = fact;
    }

    private static string TermKey(string route, string pid) => route + "|" + pid;

    private static (string Key, string Ref) PostItem(string route, string id, string? processId) =>
        processId is { Length: > 0 } pid ? (TermKey(route, pid), "term:" + pid) : (route + "|post:" + id, "post:" + id);

    /// <summary>Sets (or with null, clears) one fact of an item, and reschedules the item if what it shows changed.</summary>
    private void Set(string key, string itemRef, string route, string factKey, Fact? fact)
    {
        if (!_items.TryGetValue(key, out var item))
        {
            if (fact is null) return;
            item = new Item(key) { Ref = itemRef, Route = route, Since = _time.GetUtcNow() };
            _items[key] = item;
            Bound();
        }
        var last = item.Facts.GetValueOrDefault(factKey);
        var needed = item.Facts.Count > 0;
        var pushed = item.Notified.Count > 0;
        item.Ref = itemRef;
        item.Touched = ++_touch;
        if (fact is not null)
        {
            item.Facts[factKey] = fact;
            // The push it had stands, now for the ask as it is: a replay of this one is not news either.
            if (item.Notified.TryGetValue(factKey, out var told) && SameNews(told, fact)) item.Notified[factKey] = fact;
            if (last is not null && SameNews(last, fact)) return;
        }
        else if (!item.Facts.Remove(factKey) & !item.Notified.Remove(factKey)) return;

        if (item.Facts.Count == 0)
        {
            // Its host was away and has only begun to say what still holds.
            if (item.Notified.Count > 0) return;
            // Answered (or no longer needs anyone): nothing more is pushed, and a later need is news again. One that
            // WAS pushed is taken back off the phone's lock screen — answered at the computer, in another window or
            // on another phone — by a clear under the same tag (and Topic, so an undelivered push is replaced).
            Cancel(item);
            if (pushed) Clear(item);
            _items.Remove(key);
            return;
        }
        if (!needed) item.Since = _time.GetUtcNow();
        if (!HasNews(item)) { Cancel(item); return; }
        if (fact is not null) Schedule(item);   // what is left of one that lost a fact keeps its own delay
    }

    private void RemoveFactEverywhere(string route, string factKey)
    {
        foreach (var item in _items.Values.Where(i => i.Route == route && i.Facts.ContainsKey(factKey)).ToList())
            Set(item.Key, item.Ref, route, factKey, null);
    }

    /// <summary>The terminal is gone: its item goes, pushed or not; a pushed one is cleared off the phone.</summary>
    private void Forget(string key)
    {
        if (!_items.Remove(key, out var item)) return;
        Cancel(item);
        if (item.Notified.Count > 0 && item.Facts.Count > 0) Clear(item);
    }

    /// <summary>The kind of push that takes a shown notification back (the worker closes the item's tag).</summary>
    internal const string ClearKind = "clear";

    /// <summary>Takes an item's shown notification back on every device: a <see cref="ClearKind"/> push for its ref.</summary>
    private void Clear(Item item)
    {
        Dispatch(ClearKind, item.Ref, null, PushSender.TopicFor(item.Key.Split('|', 2)[1]));
    }

    private static Fact? Lead(Item item) =>
        item.Facts.Values.OrderBy(f => Array.IndexOf(Kinds, f.Kind)).FirstOrDefault();

    private void Schedule(Item item)
    {
        Cancel(item);
        if (_catchUpTimer is not null) return;   // the catch-up push will carry it
        var key = item.Key;
        item.Timer = _time.CreateTimer(_ => _fireGuard.Invoke(() => Fire(key)), null, Delay, Timeout.InfiniteTimeSpan);
    }

    private static void Cancel(Item item)
    {
        item.Timer?.Dispose();
        item.Timer = null;
    }

    /// <summary>An item's delay ran out: push it if it still needs the user and has not been pushed as it is.</summary>
    private void Fire(string key)
    {
        lock (_lock)
        {
            if (_disposed || !_items.TryGetValue(key, out var item)) return;
            Cancel(item);
            if (!HasNews(item) || _catchUpTimer is not null) return;
            Told(item);
            var lead = Lead(item)!;
            Dispatch(lead.Kind, item.Ref, lead.Name, PushSender.TopicFor(item.Key.Split('|', 2)[1]));
        }
    }

    // ---- catch-up --------------------------------------------------------------------------------------------

    /// <summary>
    /// State is about to arrive in bulk (start, a host online, the local daemon back, a wake): for
    /// <see cref="CatchUpWindow"/>, collect instead of pushing, then push once.
    /// </summary>
    internal void BeginCatchUp(string why)
    {
        lock (_lock)
        {
            if (_disposed || _catchUpTimer is not null) return;
            foreach (var item in _items.Values) Cancel(item);
            _catchUpTimer = _time.CreateTimer(_ => _fireGuard.Invoke(EndCatchUp), null, CatchUpWindow, Timeout.InfiniteTimeSpan);
            DiagnosticLog.Log($"[WebPush] catching up ({why})");
        }
    }

    private void EndCatchUp()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _catchUpTimer?.Dispose();
            _catchUpTimer = null;
            var fresh = _items.Values
                .Where(HasNews)
                .OrderBy(i => i.Since)
                .ToList();
            if (fresh.Count == 0) return;
            foreach (var item in fresh) Told(item);
            if (fresh.Count == 1)
            {
                var only = fresh[0];
                var lead = Lead(only)!;
                Dispatch(lead.Kind, only.Ref, lead.Name, PushSender.TopicFor(only.Key.Split('|', 2)[1]));
            }
            else Dispatch("catch-up", fresh[0].Ref, null, CatchUpTopic);
        }
    }

    internal const string CatchUpTopic = "catch-up";

    /// <summary>A host went away: its items are dropped (nobody can answer them there), their pushed marks kept aside.</summary>
    private void RouteDown(string route)
    {
        _routesDown.Add(route);
        foreach (var item in _items.Values.Where(i => i.Route == route).ToList())
        {
            Cancel(item);
            item.Facts.Clear();   // kept, empty, with Notified: a replay of the same state is not news
        }
    }

    /// <summary>The first frame from a host that went away: it is replaying its state, so catch up.</summary>
    private void ArriveFrom(string route)
    {
        if (_routesDown.Remove(route)) BeginCatchUp(route == LocalRoute ? "session server back" : "host back");
    }

    /// <summary>A clock that jumped past the check interval: the computer slept, and its links will replay.</summary>
    internal void CheckForWake(DateTimeOffset now)
    {
        var gap = now - _lastWakeCheck;
        _lastWakeCheck = now;
        if (gap > WakeCheckEvery * 3) BeginCatchUp("wake");
    }

    /// <summary>Keeps at most <see cref="MaxItems"/>: the least recently touched empty ones go first, then any.</summary>
    private void Bound()
    {
        if (_items.Count <= MaxItems) return;
        var victim = _items.Values.OrderBy(i => i.Facts.Count > 0).ThenBy(i => i.Touched).First();
        Cancel(victim);
        _items.Remove(victim.Key);
    }

    // ---- sending ---------------------------------------------------------------------------------------------

    /// <summary>The payload a device is pushed; <c>name</c> only for a device that opted in.</summary>
    internal static string Payload(string kind, string? itemRef, int count, string? name) =>
        JsonSerializer.Serialize(name is null
            ? new Dictionary<string, object?> { ["kind"] = kind, ["ref"] = itemRef, ["count"] = count }
            : new Dictionary<string, object?> { ["kind"] = kind, ["ref"] = itemRef, ["count"] = count, ["name"] = name });

    private void Dispatch(string kind, string itemRef, string? name, string topic)
    {
        var count = _items.Values.Count(i => i.Facts.Count > 0);
        var task = Task.Run(() => SendToAllAsync(kind, itemRef, count, name, topic));
        lock (_inflight)
        {
            _inflight.RemoveAll(t => t.IsCompleted);
            _inflight.Add(task);
        }
    }

    private async Task SendToAllAsync(string kind, string itemRef, int count, string? name, string topic)
    {
        try
        {
            var subscriptions = _store.ListWebPushSubscriptions();
            var sends = new List<Task>();
            foreach (var s in subscriptions)
            {
                if (_store.GetWebDevice(s.DeviceId) is not { IsActive: true } device || !device.Scopes.Contains(DeviceGate.Observe)) continue;
                var payload = Payload(kind, itemRef, count, s.IncludeName ? name : null);
                sends.Add(_sender.SendAsync(s, payload, topic, CancellationToken.None));
            }
            await Task.WhenAll(sends).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebPush] send failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Settings' "Send a test push": now, to one device, no delay.</summary>
    public async Task<(PushOutcome? Outcome, int? Status)> SendTestAsync(string deviceId, CancellationToken ct)
    {
        if (_store.GetWebDevice(deviceId) is not { IsActive: true } || _store.GetWebPushSubscription(deviceId) is not { } s)
            return (null, null);
        var (outcome, status) = await _sender.SendAsync(s, Payload("test", null, 0, null), "test", ct, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        return (outcome, status);
    }

    /// <summary>Waits for every send started so far (tests).</summary>
    internal async Task DrainAsync()
    {
        Task[] pending;
        lock (_inflight) pending = [.. _inflight];
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _wakeTimer.Dispose();
            _catchUpTimer?.Dispose();
            foreach (var item in _items.Values) Cancel(item);
        }
    }
}
