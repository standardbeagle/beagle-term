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
    /// Associates a session manager ID with the transport config used to reach
    /// its bridge. A local manager becomes the default when there is none. Also indexes by
    /// connection key for reverse lookup.
    /// </summary>
    public void Register(string sessionManagerId, TransportConfig config)
    {
        lock (_defaultGate)
        {
            if (_configs.TryGetValue(sessionManagerId, out var previous))
                ForgetConnectionKey(sessionManagerId, previous);
            _configs[sessionManagerId] = config;
            _order[sessionManagerId] = Interlocked.Increment(ref _sequence);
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
    /// The transport config of a session manager registered on <paramref name="connectionKey"/> —
    /// how a by-key request (the attach dialog's list/attach) finds its host without asking which
    /// transport the key belongs to.
    /// </summary>
    public bool TryGetConfigForConnectionKey(string connectionKey, out TransportConfig config)
    {
        foreach (var id in GetSessionManagerIdsForConnectionKey(connectionKey))
        {
            if (_configs.TryGetValue(id, out config!)) return true;
        }
        config = null!;
        return false;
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
            if (removed) ForgetConnectionKey(sessionManagerId, config!);
            if (_defaultSessionManagerId == sessionManagerId)
                _defaultSessionManagerId = ElectDefaultLocked();
        }
        if (removed) Unregistered?.Invoke(sessionManagerId, config!);
    }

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
