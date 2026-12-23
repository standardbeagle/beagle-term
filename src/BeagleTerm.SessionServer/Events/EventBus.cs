using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Events;

/// <summary>What an event is about. Null fields are unknown or do not apply.</summary>
internal sealed record EventSubject(string? ProcessId = null, string? PaneId = null, string? SessionManagerId = null,
    string? DesktopId = null, IReadOnlyList<string>? Tags = null)
{
    public static readonly EventSubject None = new();
}

/// <summary>Present when a rule's action produced the event (docs/design/process-model §4.6).</summary>
internal sealed record EventCause(string? RuleId, string? EventId, int Hop);

/// <summary>One event, v1 of the schema in docs/features/events.md. Immutable once emitted.</summary>
internal sealed record BeagleEvent(string Id, long Seq, long At, string Type, EventSubject Subject, object? Data,
    EventCause? Cause)
{
    /// <summary>
    /// Data fields that hold free text in this type of event: a reason somebody typed, a name that can be a command line.
    /// Subscribers get them in full; the log on disk keeps their length (<see cref="EventLog"/>).
    /// </summary>
    public IReadOnlyList<string> FreeText { get; init; } = [];

    public object Wire() => new
    {
        v = 1,
        id = Id,
        at = At,
        source = new { daemonInstanceId = SessionServer.InstanceId, machine = Environment.MachineName },
        type = Type,
        subject = new
        {
            processId = Subject.ProcessId,
            paneId = Subject.PaneId,
            sessionManagerId = Subject.SessionManagerId,
            desktopId = Subject.DesktopId,
            // The process's tags as they stood when it happened: a tag: selector matches an exit too.
            tags = Subject.Tags is { Count: > 0 } t ? t : null,
        },
        data = Data,
        cause = Cause is null ? null : new { ruleId = Cause.RuleId, eventId = Cause.EventId, hop = Cause.Hop },
    };
}

/// <summary>
/// Marks a const that names an event type a component of the daemon emits besides the core's own
/// (<see cref="EventTypes.All"/>); <see cref="EventTypes.Catalog"/> lists it. The core never names a component's
/// types: this is the in-process form of a plugin declaring its events (docs/design/plugin-architecture.md).
/// </summary>
[AttributeUsage(AttributeTargets.Field)]
internal sealed class DaemonEventTypeAttribute : Attribute;

/// <summary>The closed set of v1 types. A new type is a schema version bump.</summary>
internal static class EventTypes
{
    public const string ProcessStarted = "process.started";
    public const string ProcessState = "process.state";
    public const string ProcessExited = "process.exited";
    public const string ProcessTurnEnded = "process.turnEnded";
    public const string ProcessNotify = "process.notify";
    /// <summary>The user pressed one of a terminal's status badges (<c>process.pressBadge</c>); the subject is that terminal.</summary>
    public const string ProcessBadgeClicked = "process.badgeClicked";
    public const string MessageReceived = "message.received";
    public const string OperationFinished = "operation.finished";
    public const string DesktopChanged = "desktop.changed";
    public const string PaneOpened = "pane.opened";
    public const string PaneClosed = "pane.closed";
    public const string Custom = "custom";
    /// <summary>A build, test or lint run began (docs/features/checks.md).</summary>
    public const string CheckStarted = "check.started";
    /// <summary>A running check found more (throttled).</summary>
    public const string CheckUpdated = "check.updated";
    /// <summary>A check ended: passed, failed or cancelled.</summary>
    public const string CheckFinished = "check.finished";
    /// <summary>A fleet lease was granted (<c>Fleet/FleetRpcHandler</c>; only the lease-owning local daemon emits these).</summary>
    public const string FleetLeased = "fleet.leased";
    /// <summary>A fleet lease ended: released, its holder exited, it expired, or the user released it.</summary>
    public const string FleetReleased = "fleet.released";
    /// <summary>A fleet lease is waiting its turn.</summary>
    public const string FleetQueued = "fleet.queued";
    /// <summary>A tman hold this daemon started (a reservation or an agent slot) is waiting in its queue (<c>Fleet/FleetAllocations</c>).</summary>
    public const string FleetWaiting = "fleet.waiting";
    /// <summary>tman admitted such a hold.</summary>
    public const string FleetAdmitted = "fleet.admitted";
    /// <summary>Such a hold ended: released, cancelled, its holder exited, it expired, or tman ended it.</summary>
    public const string FleetEnded = "fleet.ended";
    /// <summary>A tman run or hold on some machine was cancelled through <c>fleet.cancel</c>.</summary>
    public const string FleetCancelled = "fleet.cancelled";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        ProcessStarted, ProcessState, ProcessExited, ProcessTurnEnded, ProcessNotify, ProcessBadgeClicked, MessageReceived,
        OperationFinished, DesktopChanged, PaneOpened, PaneClosed, Custom, FleetLeased, FleetReleased, FleetQueued,
        CheckStarted, CheckUpdated, CheckFinished,
        FleetWaiting, FleetAdmitted, FleetEnded, FleetCancelled,
    };

    /// <summary>
    /// Every type this daemon can emit: <see cref="All"/> and each type a component declares with
    /// <see cref="DaemonEventTypeAttribute"/>. The schema lists exactly these.
    /// </summary>
    public static IReadOnlySet<string> Catalog => s_catalog.Value;

    private static readonly Lazy<IReadOnlySet<string>> s_catalog = new(() => new HashSet<string>(
        All.Concat(typeof(EventTypes).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.IsDefined(typeof(DaemonEventTypeAttribute), inherit: false))
            .Select(f => (string)f.GetRawConstantValue()!)),
        StringComparer.Ordinal));

    /// <summary>A text field bounded for the event stream and log: one line, at most <paramref name="max"/> chars.</summary>
    public static string? Bound(string? text, int max = 512)
    {
        if (text is null) return null;
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= max ? line : line[..max];
    }
}

/// <summary>
/// Which events a subscriber or query wants: any of <c>selectors</c> (subjects) and any of <c>types</c>.
/// An empty list matches everything on that axis.
/// </summary>
internal sealed class EventFilter
{
    private readonly (string Kind, string Value)[] _selectors;
    private readonly string[] _types;

    private EventFilter((string, string)[] selectors, string[] types)
    {
        _selectors = selectors;
        _types = types;
    }

    public static readonly EventFilter Everything = new([], []);

    internal const int MaxTerms = 32;
    private static readonly Regex TypePattern = new(@"^(?:\*|[a-z]+(?:\.[A-Za-z]+)*(?:\.\*)?)$", RegexOptions.CultureInvariant);

    /// <summary>Parses a filter, or says why it is not one.</summary>
    public static (EventFilter? Filter, string? Error) Parse(IReadOnlyList<string> selectors, IReadOnlyList<string> types)
    {
        if (selectors.Count > MaxTerms || types.Count > MaxTerms) return (null, $"At most {MaxTerms} selectors and {MaxTerms} types");
        var parsed = new List<(string, string)>();
        foreach (var raw in selectors)
        {
            var s = raw.Trim();
            if (s == "*") { parsed.Clear(); parsed.Add(("*", "")); break; }
            var colon = s.IndexOf(':');
            if (colon <= 0 || colon == s.Length - 1 || s.Length > 256) return (null, $"Not a selector: '{EventTypes.Bound(s, 64)}'");
            var kind = s[..colon];
            if (kind is not ("process" or "pane" or "desktop" or "sm" or "tag"))
                return (null, kind == "role" || kind == "address" || kind == "host"
                    ? $"Selector '{kind}:' is not supported by this daemon yet"
                    : $"Not a selector: '{EventTypes.Bound(s, 64)}' (process:, pane:, desktop:, sm:, tag: or *)");
            parsed.Add((kind, s[(colon + 1)..]));
        }
        foreach (var t in types)
            if (!TypePattern.IsMatch(t) || t.Length > 64) return (null, $"Not an event type: '{EventTypes.Bound(t, 64)}'");
        return (new EventFilter(parsed.ToArray(), types.Where(t => t != "*").ToArray()), null);
    }

    public bool NeedsDesktop => _selectors.Any(s => s.Kind == "desktop");

    public bool Matches(BeagleEvent e, Func<string, string?>? desktopOf = null)
    {
        if (_types.Length > 0 && !_types.Any(t => TypeMatches(t, e.Type))) return false;
        if (_selectors.Length == 0) return true;
        foreach (var (kind, value) in _selectors)
        {
            switch (kind)
            {
                case "*": return true;
                case "process" when e.Subject.ProcessId == value: return true;
                case "pane" when e.Subject.PaneId == value: return true;
                case "sm" when e.Subject.SessionManagerId == value: return true;
                case "tag" when e.Subject.Tags is { } tags && tags.Contains(value): return true;
                case "desktop":
                    var desktop = e.Subject.DesktopId ?? (e.Subject.ProcessId is { } pid ? desktopOf?.Invoke(pid) : null);
                    if (desktop == value) return true;
                    break;
            }
        }
        return false;
    }

    private static bool TypeMatches(string pattern, string type) =>
        pattern.EndsWith(".*", StringComparison.Ordinal)
            ? type.StartsWith(pattern[..^1], StringComparison.Ordinal)
            : pattern == type;
}

/// <summary>
/// The daemon's event bus (docs/design/process-model §4): every producer emits here, a bounded ring
/// keeps the recent past for <c>sinceId</c> catch-up and queries, and each subscription has its own
/// bounded queue drained by one writer task, so a slow client never blocks a producer. A producer
/// is a PTY read loop, the activity tick or an RPC handler: <see cref="Emit"/> never awaits and
/// never throws.
///
/// <para>
/// Output is not an event: nothing here carries a terminal's bytes, only facts about it.
/// </para>
/// </summary>
internal sealed class EventBus
{
    internal const int RingCapacity = 4096;
    internal const int MaxSubscriptionsPerClient = 32;
    internal const int MaxSubscriptions = 512;
    internal const int SubscriberQueue = 1024;

    private readonly object _lock = new();
    private readonly BeagleEvent?[] _ring;
    private long _seq;
    private readonly string _prefix;
    private readonly TimeProvider _time;
    private readonly Dictionary<(string Client, string Sub), Subscription> _subs = new();

    /// <summary>Process id → the desktop that records it, for <c>desktop:</c> selectors. Set by the server.</summary>
    public Func<string, string?>? DesktopOf { get; set; }

    /// <summary>Every emitted event, after the ring and before fan-out: the event log (§4.8). Must not block.</summary>
    public Action<BeagleEvent>? Sink { get; set; }

    /// <summary>Events a full subscriber queue could not take, since start (health).</summary>
    public long Dropped => Interlocked.Read(ref _dropped);
    private long _dropped;

    public EventBus(TimeProvider? time = null, int ringCapacity = RingCapacity)
    {
        _time = time ?? TimeProvider.System;
        _ring = new BeagleEvent?[ringCapacity];
        _prefix = "e-" + SessionServer.InstanceId.Replace("-", "")[..8] + "-";
    }

    public int SubscriptionCount { get { lock (_lock) return _subs.Count; } }

    /// <summary>
    /// Emits one event. Safe from any thread; never blocks and never throws. Sequence, ring, sink and
    /// fan-out happen in one critical section, so every subscriber and the log see events in sequence
    /// order (a client resuming from the last id it saw must not skip one that overtook it). What can be
    /// slow — finding the process's desktop — is done before it, and only when a subscriber asks by desktop.
    /// </summary>
    public BeagleEvent? Emit(string type, EventSubject subject, object? data = null, EventCause? cause = null,
        IReadOnlyList<string>? freeText = null)
    {
        try
        {
            if (subject.DesktopId is null && subject.ProcessId is { } pid && Volatile.Read(ref _desktopSubscribers) > 0
                && DesktopOf is { } desktopOf)
                subject = subject with { DesktopId = desktopOf(pid) };
            lock (_lock)
            {
                var seq = ++_seq;
                var e = new BeagleEvent(_prefix + seq, seq, _time.GetUtcNow().ToUnixTimeMilliseconds(), type, subject, data, cause)
                    { FreeText = freeText ?? [] };
                _ring[seq % _ring.Length] = e;
                try { Sink?.Invoke(e); }
                catch (Exception ex) { ServerLog.Log($"events: sink failed: {ex.GetType().Name}"); }
                foreach (var sub in _subs.Values)
                    if (sub.Filter.Matches(e)) sub.Offer(e, ref _dropped);
                foreach (var w in _watchers)
                    if (w.Match(e)) w.Wake();
                return e;
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"events: emit {type} failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private int _desktopSubscribers;

    /// <summary>The ring's events after <paramref name="afterSeq"/> that match, oldest first, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<BeagleEvent> Recent(EventFilter filter, long afterSeq = 0, long? sinceMs = null,
        long? untilMs = null, int limit = 1000)
    {
        List<BeagleEvent> held;
        lock (_lock)
        {
            held = new List<BeagleEvent>();
            var oldest = Math.Max(1, _seq - _ring.Length + 1);
            for (var s = Math.Max(oldest, afterSeq + 1); s <= _seq; s++)
                if (_ring[s % _ring.Length] is { } e && e.Seq == s) held.Add(e);
        }
        // Outside the lock: a desktop selector may look the process's desktop up.
        var list = held.Where(e => (sinceMs is not { } since || e.At >= since) && (untilMs is not { } until || e.At <= until)
            && filter.Matches(e, DesktopOf)).ToList();
        return list.Count <= limit ? list : list.Skip(list.Count - limit).ToList();
    }

    private readonly List<Watcher> _watchers = new();

    private sealed record Watcher(Func<BeagleEvent, bool> Match, Action Wake);

    /// <summary>
    /// An in-daemon listener: <paramref name="wake"/> runs (under the bus lock, so it must only signal) for
    /// each event <paramref name="match"/> accepts, until disposed. For waits that would otherwise poll.
    /// </summary>
    public IDisposable Watch(Func<BeagleEvent, bool> match, Action wake)
    {
        var w = new Watcher(match, wake);
        lock (_lock) _watchers.Add(w);
        return new Unwatch(this, w);
    }

    private sealed class Unwatch(EventBus bus, Watcher w) : IDisposable
    {
        public void Dispose() { lock (bus._lock) bus._watchers.Remove(w); }
    }

    internal enum SinceVerdict { None, Ok, Gap }

    /// <summary>
    /// Reads a <c>sinceId</c>: an id of THIS daemon that is still in the ring is <c>Ok</c> (replay after it);
    /// anything else — evicted, another daemon's (a restart), malformed — is a <c>Gap</c>, replayed from the
    /// oldest event held, with the gap reported so the client knows it missed some.
    /// </summary>
    internal (SinceVerdict Verdict, long AfterSeq) ReadSince(string? sinceId)
    {
        if (string.IsNullOrEmpty(sinceId)) return (SinceVerdict.None, long.MaxValue);
        lock (_lock)
        {
            var oldest = Math.Max(1, _seq - _ring.Length + 1);
            if (sinceId.StartsWith(_prefix, StringComparison.Ordinal)
                && long.TryParse(sinceId.AsSpan(_prefix.Length), out var seq) && seq <= _seq && seq >= oldest - 1)
                return (SinceVerdict.Ok, seq);
            return (SinceVerdict.Gap, oldest - 1);
        }
    }

    internal enum SubscribeResult { Ok, ClientLimit, ServerLimit }

    /// <summary>
    /// Registers a subscription and queues its catch-up (events after <paramref name="afterSeq"/>) in the same
    /// critical section as the registration, so nothing emitted in between is missed or doubled.
    /// <paramref name="afterSeq"/> = <see cref="long.MaxValue"/> means "only from now".
    /// </summary>
    public SubscribeResult Subscribe(string clientId, string subscriptionId, EventFilter filter, long afterSeq,
        Func<string, Task> write, string? gapNotice)
    {
        Subscription sub;
        lock (_lock)
        {
            var key = (clientId, subscriptionId);
            if (!_subs.ContainsKey(key))
            {
                if (_subs.Keys.Count(k => k.Client == clientId) >= MaxSubscriptionsPerClient) return SubscribeResult.ClientLimit;
                if (_subs.Count >= MaxSubscriptions) return SubscribeResult.ServerLimit;
            }
            else Remove(key);
            sub = new Subscription(subscriptionId, filter, write);
            if (gapNotice is not null) sub.OfferRaw(gapNotice);
            if (afterSeq != long.MaxValue)
            {
                var oldest = Math.Max(1, _seq - _ring.Length + 1);
                for (var s = Math.Max(oldest, afterSeq + 1); s <= _seq; s++)
                    if (_ring[s % _ring.Length] is { } e && e.Seq == s && filter.Matches(e)) sub.Offer(e, ref _dropped);
            }
            _subs[key] = sub;
            if (filter.NeedsDesktop) _desktopSubscribers++;
        }
        sub.Start();
        return SubscribeResult.Ok;
    }

    public bool Unsubscribe(string clientId, string subscriptionId)
    {
        lock (_lock)
        {
            return Remove((clientId, subscriptionId));
        }
    }

    /// <summary>A disconnecting client's subscriptions end with it.</summary>
    public void CleanupClient(string clientId)
    {
        lock (_lock)
        {
            foreach (var key in _subs.Keys.Where(k => k.Client == clientId).ToList()) Remove(key);
        }
    }

    /// <summary>Under <see cref="_lock"/>.</summary>
    private bool Remove((string, string) key)
    {
        if (!_subs.Remove(key, out var sub)) return false;
        if (sub.Filter.NeedsDesktop) _desktopSubscribers--;
        sub.Close();
        return true;
    }

    private sealed class Subscription(string id, EventFilter filter, Func<string, Task> write)
    {
        public EventFilter Filter { get; } = filter;
        // Wait, not a Drop mode: those answer true for the event they drop, and the loss was never told.
        private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(SubscriberQueue)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
        });
        private readonly object _offering = new();
        /// <summary>Events lost since the queue filled. Until the subscriber is told, later ones are lost with them: one hole, said where it is.</summary>
        private long _lost;
        private string? _firstLostId;

        private volatile bool _closed;

        public void Offer(BeagleEvent e, ref long dropped)
        {
            if (_closed) return;
            lock (_offering)
            {
                if (_lost == 0 && _queue.Writer.TryWrite(JsonRpcProtocol.SerializeNotification("events.event",
                        new { subscriptionId = id, @event = e.Wire() }))) return;
                if (_lost++ == 0) _firstLostId = e.Id;
            }
            Interlocked.Increment(ref dropped);
        }

        public void OfferRaw(string line) => _queue.Writer.TryWrite(line);

        public void Start() => _ = Task.Run(DrainAsync);

        public void Close() { _closed = true; _queue.Writer.TryComplete(); }

        private async Task DrainAsync()
        {
            try
            {
                while (await _queue.Reader.WaitToReadAsync())
                {
                    while (_queue.Reader.TryRead(out var line)) await write(line);
                    // Everything before the loss is written, so this is where it is: the client re-queries from here.
                    long lost;
                    string? from;
                    lock (_offering) (lost, from, _lost, _firstLostId) = (_lost, _firstLostId, 0, null);
                    if (lost > 0)
                        await write(JsonRpcProtocol.SerializeNotification("events.gap",
                            new { subscriptionId = id, fromId = from, lost, reason = "overflow" }));
                }
            }
            catch (Exception ex)
            {
                // The client went away mid-write; CleanupClient removes the registration.
                ServerLog.Log($"events: subscription {id} writer stopped: {ex.GetType().Name}");
            }
        }
    }
}
