using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Shared registry mapping sessionManagerId -&gt; TransportConfig for active
/// session-manager connections. Populated by SmHandler on sm:connect success,
/// read by any handler that needs to route a request to the bridge that owns
/// a given session (e.g. ProcessHandler for process:spawn / process:list).
///
/// Tracks the first-registered local session manager ID as the "default" so
/// legacy callers that do not pass sessionManagerId can still route somewhere
/// sensible.
///
/// Also maintains a reverse index connectionKey -&gt; sessionManagerId[] so that
/// EventBridge can emit sm:state-changed when a connection's state changes.
/// </summary>
internal sealed class SessionTransportRegistry
{
    private readonly ConcurrentDictionary<string, TransportConfig> _configs = new();
    // Reverse index: connectionKey -> set of sessionManagerIds on that connection.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _byConnectionKey = new();
    private volatile string? _defaultSessionManagerId;

    /// <summary>
    /// The default session manager ID, set to the first registered ID.
    /// Null until a session manager has registered.
    /// </summary>
    public string? DefaultSessionManagerId => _defaultSessionManagerId;

    /// <summary>
    /// Raised after a session manager leaves the registry, with the config it had. Anything keyed
    /// by a session manager id that lives outside this class (port-forward watchers) hangs its
    /// cleanup here: once the id is gone the config can no longer be looked up, so a handler that
    /// tried to clean up later by id found nothing and kept its state forever.
    /// </summary>
    public event Action<string, TransportConfig>? Unregistered;

    /// <summary>
    /// Associates a session manager ID with the transport config used to reach
    /// its bridge. If this is the first registration, the ID also becomes the
    /// default. Also indexes by connection key for reverse lookup.
    /// </summary>
    public void Register(string sessionManagerId, TransportConfig config)
    {
        _configs[sessionManagerId] = config;
        _defaultSessionManagerId ??= sessionManagerId;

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
    /// Removes a session manager ID from the registry. If the removed ID was
    /// the default, the default is cleared; a future Register call will set a
    /// new default.
    /// </summary>
    public void Unregister(string sessionManagerId)
    {
        var removed = _configs.TryRemove(sessionManagerId, out var config);
        if (removed)
        {
            var key = GetConnectionKey(config!);
            if (key is not null && _byConnectionKey.TryGetValue(key, out var set))
            {
                set.TryRemove(sessionManagerId, out _);
            }
        }
        if (_defaultSessionManagerId == sessionManagerId)
        {
            _defaultSessionManagerId = null;
        }
        if (removed) Unregistered?.Invoke(sessionManagerId, config!);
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
    internal static (string Kind, string? Uri) GetKindAndUri(TransportConfig config) => config switch
    {
        WslTransportConfig wsl =>
            ("wsl", wsl.Distro is not null ? $"wsl://{wsl.Distro}" : "wsl://"),
        WorkspaceTransportConfig ws =>
            ("workspace", BuildConnectionUri("workspace", ws.Username, ws.Hostname, ws.Port)),
        SshTransportConfig ssh =>
            ("ssh", BuildConnectionUri("ssh", ssh.Username, ssh.Hostname, ssh.Port)),
        _ => ("local", null)
    };

    private static string BuildConnectionUri(string scheme, string? username, string hostname, int port)
    {
        var userPart = username is not null ? $"{username}@" : "";
        return $"{scheme}://{userPart}{hostname}:{port}";
    }

    /// <summary>
    /// Derives the connection key for a transport config, matching the key used
    /// by <see cref="WorkspaceConnectionManager"/> and <see cref="WslConnectionManager"/>
    /// when firing <see cref="ConnectionStateChangedEventArgs.ConnectionKey"/>.
    /// Returns null for local transports (which have no connection key).
    /// </summary>
    internal static string? GetConnectionKey(TransportConfig config) => config switch
    {
        WslTransportConfig wsl => wsl.Distro ?? "default",
        WorkspaceTransportConfig ws =>
            $"{ws.Username ?? Environment.UserName}@{ws.Hostname}:{ws.Port}",
        _ => null
    };
}
