using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Shared registry mapping sessionManagerId -&gt; TransportConfig for active
/// session-manager connections. Populated by SmHandler on sm:connect success,
/// read by any handler that needs to route a request to the bridge that owns
/// a given session (e.g. ProcessHandler for process:spawn / process:list).
///
/// Tracks a LOCAL session manager ID as the "default" so legacy callers that do not pass
/// sessionManagerId can still route somewhere sensible. Only a local manager can be the default:
/// it used to be whichever registered first, of any kind, and was never re-elected — so a GUI
/// whose first tab was a WSL or SSH host sent every unnamed request there, and once that manager
/// disconnected, to nothing at all.
///
/// Also maintains a reverse index connectionKey -&gt; sessionManagerId[] so that
/// EventBridge can emit sm:state-changed when a connection's state changes.
/// </summary>
internal sealed class SessionTransportRegistry
{
    private readonly ConcurrentDictionary<string, TransportConfig> _configs = new();
    // Reverse index: connectionKey -> set of sessionManagerIds on that connection.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _byConnectionKey = new();
    private readonly object _defaultGate = new();
    private string? _defaultSessionManagerId;

    /// <summary>Which daemon instance last answered per connection key (see <see cref="DaemonInstanceLedger"/>).</summary>
    public DaemonInstanceLedger Daemons { get; } = new();

    /// <summary>Which daemons took over which by live upgrade (<see cref="DaemonLineage"/>).</summary>
    public DaemonLineage Lineage { get; init; } = DaemonLineage.Shared;

    /// <summary>
    /// This backend's own client id on each host's daemon (the <c>clientId</c> a <c>health</c> reply
    /// names), per connection key. After the link to a host comes back, the id recorded here is this
    /// window's PREVIOUS connection there, which the host may not yet know is dead — see
    /// <c>EventBridge</c>'s <c>client.supersede</c>. Same shape as <see cref="Daemons"/>.
    /// </summary>
    public DaemonInstanceLedger BridgeClients { get; } = new();

    /// <summary>
    /// The computer each connection key reaches, as the last connect named it
    /// (<c>TransportConfig.ComputerNameFor</c>), so <c>sm:active-list</c> names an adopted
    /// manager's host as <c>sm:connected</c> did. Same shape as <see cref="Daemons"/>.
    /// </summary>
    public DaemonInstanceLedger ComputerNames { get; } = new();

    /// <summary>
    /// The default session manager ID: a registered LOCAL manager (the earliest still registered),
    /// or null while none is. Never a remote one — an unnamed request must not reach another host.
    /// </summary>
    public string? DefaultSessionManagerId
    {
        get { lock (_defaultGate) return _defaultSessionManagerId; }
    }

    /// <summary>
    /// Raised after a session manager leaves the registry, with the config it had. Anything keyed
    /// by a session manager id that lives outside this class (port-forward watchers) hangs its
    /// cleanup here: once the id is gone the config can no longer be looked up, so a handler that
    /// tried to clean up later by id found nothing and kept its state forever.
    /// </summary>
    public event Action<string, TransportConfig>? Unregistered;

    /// <summary>
    /// A manager is about to be unregistered because its daemon was replaced: its id, then the id of the manager connected
    /// in its place. What a chat keeps outlives the daemon, so a route to it moves instead of going with the id.
    /// </summary>
    public event Action<string, string>? Replaced;

    /// <summary>
    /// Associates a session manager ID with the transport config used to reach
    /// its bridge. A local manager becomes the default when there is none. Also indexes by
    /// connection key for reverse lookup.
    /// </summary>
    public void Register(string sessionManagerId, TransportConfig config)
        => Register(sessionManagerId, config, sessionKey: null, daemonInstanceId: null);

    /// <summary>
    /// <see cref="Register(string, TransportConfig)"/>, also recording what the connect reply said
    /// about the manager: the session key it was connected under and the daemon instance that
    /// answered. That is what <see cref="Supersession"/> needs to tell a manager a reconnect
    /// REPLACED from one that merely shares its host.
    /// </summary>
    public void Register(string sessionManagerId, TransportConfig config, string? sessionKey, string? daemonInstanceId)
    {
        lock (_defaultGate)
        {
            if (_configs.TryGetValue(sessionManagerId, out var previous))
                ForgetConnectionKey(sessionManagerId, previous);
            _configs[sessionManagerId] = config;
            _identities[sessionManagerId] = new Identity(
                string.IsNullOrEmpty(sessionKey) ? null : sessionKey,
                string.IsNullOrEmpty(daemonInstanceId) ? null : daemonInstanceId);
            _order[sessionManagerId] = Interlocked.Increment(ref _sequence);
            _retiredWithDaemon.TryRemove(sessionManagerId, out _);
            if (config is LocalTransportConfig)
                _defaultSessionManagerId ??= sessionManagerId;
            else if (_defaultSessionManagerId == sessionManagerId)
                _defaultSessionManagerId = ElectDefaultLocked();
        }

        var key = GetConnectionKey(config);
        if (key is not null)
        {
            var set = _byConnectionKey.GetOrAdd(key, _ => new ConcurrentDictionary<string, byte>());
            set[sessionManagerId] = 0;
        }
    }

    /// <summary>
    /// Attempts to resolve the transport config for a given session manager ID.
    /// </summary>
    public bool TryGet(string sessionManagerId, out TransportConfig config)
    {
        return _configs.TryGetValue(sessionManagerId, out config!);
    }

    /// <summary>
    /// The live session manager connected under <paramref name="sessionKey"/> on <paramref name="connectionKey"/> — the
    /// successor of one retired with a replaced daemon, once its page has reconnected it (the most recent if several).
    /// </summary>
    public string? FindBySessionKey(string connectionKey, string sessionKey)
    {
        string? best = null;
        long bestOrder = long.MinValue;
        // Over every registered manager, by its own config's key: a LOCAL manager is not indexed by connection key
        // (GetConnectionKey), and its successor after a local replace must be found all the same.
        foreach (var (id, config) in _configs)
        {
            if (config.ConnectionKey != connectionKey) continue;
            if (!_identities.TryGetValue(id, out var identity) || identity.SessionKey != sessionKey) continue;
            var order = _order.TryGetValue(id, out var o) ? o : 0;
            if (order > bestOrder) (best, bestOrder) = (id, order);
        }
        return best;
    }

    /// <summary>
    /// Returns all session manager IDs registered against the given connection key.
    /// Used by EventBridge to fan-out sm:state-changed when a connection transitions.
    /// </summary>
    public IReadOnlyList<string> GetSessionManagerIdsForConnectionKey(string connectionKey)
    {
        if (_byConnectionKey.TryGetValue(connectionKey, out var set))
            return [.. set.Keys];
        return [];
    }

    /// <summary>
    /// Removes a session manager ID from the registry. If the removed ID was the default, the
    /// earliest remaining LOCAL manager takes over; with none left the default is null.
    /// </summary>
    public void Unregister(string sessionManagerId)
    {
        bool removed;
        TransportConfig? config;
        lock (_defaultGate)
        {
            removed = _configs.TryRemove(sessionManagerId, out config);
            _order.TryRemove(sessionManagerId, out _);
            _identities.TryRemove(sessionManagerId, out _);
            if (removed) ForgetConnectionKey(sessionManagerId, config!);
            if (_defaultSessionManagerId == sessionManagerId)
                _defaultSessionManagerId = ElectDefaultLocked();
        }
        if (removed) Unregistered?.Invoke(sessionManagerId, config!);
    }

    /// <summary>
    /// Unregisters a manager whose daemon was REPLACED (<see cref="Supersession"/>'s retired grade)
    /// and remembers that it was, with the host it lived on. The id stays meaningful after it leaves
    /// the registry: a pane that still names it is showing a process that died with that daemon, and
    /// that is proof, not an unknown. Without this record the id read exactly like a stale one after
    /// a backend restart, so its keystrokes were refused as "unknown session manager" and dropped,
    /// and its reattach was asked of the LOCAL daemon (the replaced host's terminals sat live-looking
    /// and dead after the user's "Replace now").
    /// </summary>
    /// <param name="sessionManagerId">The manager whose daemon was replaced.</param>
    /// <param name="successor">The manager connected in its place, where one is known (<see cref="Replaced"/>).</param>
    /// <returns>What was recorded, or null when the id was not registered.</returns>
    public RetiredWithDaemon? RetireWithDaemon(string sessionManagerId, string? successor = null)
    {
        if (!_configs.TryGetValue(sessionManagerId, out var config)) return null;
        _identities.TryGetValue(sessionManagerId, out var identity);
        var retirement = new RetiredWithDaemon(config.ConnectionKey, identity?.DaemonInstanceId,
            Interlocked.Increment(ref _sequence)) { SessionKey = identity?.SessionKey };
        if (successor is not null) Replaced?.Invoke(sessionManagerId, successor);
        Unregister(sessionManagerId);
        _retiredWithDaemon[sessionManagerId] = retirement;
        // Bounded: a long-lived window across many replacements keeps the most recent ones only.
        while (_retiredWithDaemon.Count > MaxRetiredRemembered)
        {
            var oldest = _retiredWithDaemon.OrderBy(kv => kv.Value.Sequence).First().Key;
            _retiredWithDaemon.TryRemove(oldest, out _);
        }
        return retirement;
    }

    /// <summary>
    /// Whether <paramref name="sessionManagerId"/> left the registry because its daemon was replaced
    /// (<see cref="RetireWithDaemon"/>). False for an id this backend never knew — that one is truly
    /// unknown (a backend restart), and nothing may be concluded about its processes.
    /// </summary>
    public bool TryGetRetirement(string? sessionManagerId, out RetiredWithDaemon retirement)
    {
        if (!string.IsNullOrEmpty(sessionManagerId) && _retiredWithDaemon.TryGetValue(sessionManagerId, out retirement!))
            return true;
        retirement = null!;
        return false;
    }

    internal const int MaxRetiredRemembered = 256;
    private readonly ConcurrentDictionary<string, RetiredWithDaemon> _retiredWithDaemon = new();

    /// <summary>What every <see cref="HostLink"/>'s id starts with. A daemon-minted session manager id never does.</summary>
    internal const string HostLinkPrefix = "host:";

    // Beside the managers and never among them: a link is no reason to keep probing a host that went away, is nobody's
    // default, and no desktop's.
    private readonly ConcurrentDictionary<string, HostLink> _hostLinks = new(StringComparer.Ordinal);

    /// <summary>The hosts this window is connected to (<see cref="Handlers.HostLinks"/> keeps them).</summary>
    public IReadOnlyCollection<HostLink> HostLinks => [.. _hostLinks.Values];
    public bool TryGetHostLink(string id, out HostLink link) => _hostLinks.TryGetValue(id, out link!);
    internal void SetHostLink(HostLink link) => _hostLinks[link.Id] = link;
    internal void RemoveHostLink(HostLink link) => ((ICollection<KeyValuePair<string, HostLink>>)_hostLinks).Remove(new(link.Id, link));

    /// <summary>How many session managers are registered (diagnostics: <c>perf:snapshot</c>).</summary>
    public int Count => _configs.Count;

    /// <summary>
    /// The registered managers that the just-registered <paramref name="sessionManagerId"/> has
    /// replaced, in two grades of evidence.
    ///
    /// <para>
    /// <b>Retired</b> — same connection, recorded under a DIFFERENT, known daemon instance. A
    /// connection key resolves to one daemon, and a daemon holds its managers in memory, so a new
    /// instance answering proves every manager the old one held is gone. Nothing else ever retires
    /// these ids: a remote daemon restart is followed by a reconnect that mints a fresh id, the
    /// frontend rebinds to it, and nothing sends <c>sm:disconnect</c> for the old one.
    /// </para>
    /// <para>
    /// <b>Suspects</b> — same connection, same session key, same daemon instance, different id. The
    /// daemon reattaches a key to the manager that holds it, so a different id under the same key
    /// usually means the old manager was closed or swept — but "usually" proves nothing, so the
    /// caller must ask the daemon (<c>sm.reconcile</c>) before retiring one.
    /// </para>
    /// <para>
    /// Unknown on either side proves neither (the <see cref="SessionReconciler"/> rule), so a
    /// manager with no recorded instance is in neither list. A manager SHARED by several tiles is
    /// one id, never a supersession of itself.
    /// </para>
    /// </summary>
    public (IReadOnlyList<string> Retired, IReadOnlyList<string> Suspects) Supersession(string sessionManagerId)
    {
        if (!_configs.TryGetValue(sessionManagerId, out var config)
            || !_identities.TryGetValue(sessionManagerId, out var mine)
            || mine.DaemonInstanceId is null
            || config.ConnectionKey is not { } key)
            return ([], []);

        var retired = new List<string>();
        var suspects = new List<string>();
        foreach (var (otherId, otherConfig) in _configs)
        {
            if (otherId == sessionManagerId || otherConfig.ConnectionKey != key) continue;
            if (!_identities.TryGetValue(otherId, out var other) || other.DaemonInstanceId is null) continue;
            switch (SessionReconciler.ChangeSince(other.DaemonInstanceId, mine.DaemonInstanceId, Lineage))
            {
                case DaemonChange.Restarted:
                    retired.Add(otherId);
                    break;
                case DaemonChange.Upgraded:
                    // A live upgrade rebuilt every manager that owned a terminal under its old id, so this one is
                    // most likely alive on the successor — but one that owned no terminal (a PowerShell tab's
                    // runspace) did not move. Not proof either way: ask (sm.reconcile), and re-stamp it if it is held.
                    suspects.Add(otherId);
                    break;
                case DaemonChange.Same when mine.SessionKey is not null && other.SessionKey == mine.SessionKey:
                    suspects.Add(otherId);
                    break;
            }
        }
        return (retired, suspects);
    }

    /// <summary>
    /// Records that <paramref name="daemonInstanceId"/> holds <paramref name="sessionManagerId"/> now — a manager a
    /// live upgrade carried to a successor, confirmed by the successor's own <c>sm.reconcile</c>. Later comparisons
    /// then read the current daemon, not the one it was first connected under.
    /// </summary>
    public void Restamp(string sessionManagerId, string? daemonInstanceId)
    {
        if (string.IsNullOrEmpty(daemonInstanceId)) return;
        lock (_defaultGate)
        {
            if (_identities.TryGetValue(sessionManagerId, out var identity) && _configs.ContainsKey(sessionManagerId))
                _identities[sessionManagerId] = identity with { DaemonInstanceId = daemonInstanceId };
        }
    }

    private sealed record Identity(string? SessionKey, string? DaemonInstanceId);
    private readonly ConcurrentDictionary<string, Identity> _identities = new();

    // Registration order, so a re-election picks the longest-lived local manager rather than
    // whichever the dictionary happens to enumerate first.
    private readonly ConcurrentDictionary<string, long> _order = new();
    private long _sequence;

    private string? ElectDefaultLocked() => _configs
        .Where(kv => kv.Value is LocalTransportConfig)
        .OrderBy(kv => _order.TryGetValue(kv.Key, out var n) ? n : long.MaxValue)
        .Select(kv => kv.Key)
        .FirstOrDefault();

    private void ForgetConnectionKey(string sessionManagerId, TransportConfig config)
    {
        var key = GetConnectionKey(config);
        if (key is not null && _byConnectionKey.TryGetValue(key, out var set))
            set.TryRemove(sessionManagerId, out _);
    }

    /// <summary>
    /// Returns all registered session manager IDs and their transport configs.
    /// Used by sm:list-active to let the frontend re-adopt known session managers
    /// after a page refresh without re-bootstrapping the connection.
    /// </summary>
    public IReadOnlyList<(string SessionManagerId, TransportConfig Config)> GetAll()
    {
        return _configs.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>
    /// Derives the connectionKind string and connectionUri for a transport config,
    /// using the same URI format the frontend uses when calling sm:connect.
    /// </summary>
    internal static (string Kind, string? Uri) GetKindAndUri(TransportConfig config) => (config.Kind, config.Uri);

    /// <summary>
    /// The key a REMOTE session manager's connection reports its state under
    /// (<see cref="TransportConfig.ConnectionKey"/>), and null for a local one.
    ///
    /// <para>
    /// Local is deliberately left out of this registry's reverse index, and that is the only thing
    /// this method adds to the config's own answer: its callers are the reconnect controls and the
    /// port-forward watchers, neither of which applies to the local daemon. The local bridge does
    /// report state under <see cref="TransportConfig.LocalConnectionKey"/>
    /// (<c>connection:stateChanged</c>), which the frontend acts on by key.
    /// </para>
    /// </summary>
    internal static string? GetConnectionKey(TransportConfig config)
        => config is LocalTransportConfig ? null : config.ConnectionKey;
}

/// <summary>
/// A session manager that left the registry because the daemon holding it was replaced: the host
/// it lived on and the daemon instance that held it. Every process it ran is gone with that daemon.
/// </summary>
internal sealed record RetiredWithDaemon(string? ConnectionKey, string? DaemonInstanceId, long Sequence)
{
    /// <summary>The session key the retired manager was connected under: how its successor on the new daemon is found.</summary>
    public string? SessionKey { get; init; }
}
