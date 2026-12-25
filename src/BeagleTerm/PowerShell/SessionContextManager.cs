using System.Collections.Concurrent;
using BeagleTerm.App;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell;

/// <summary>
/// A request named a session that is not registered. Distinct from
/// <see cref="InvalidOperationException"/> so a handler can answer it with an error reply
/// (the id is client-supplied and safe to echo) while still treating any other failure as
/// internal.
/// </summary>
public sealed class UnknownSessionException : InvalidOperationException
{
    public string SessionId { get; }

    public UnknownSessionException(string sessionId)
        : base($"Session '{sessionId}' is not registered.")
    {
        SessionId = sessionId;
    }
}

/// <summary>
/// The host does not know the session a request named: its session server was restarted or replaced, or
/// the session was closed. Nothing ran and nothing was answered in its place, so the caller may connect
/// again and ask again. The message is fixed text.
/// </summary>
public sealed class SessionEndedException : InvalidOperationException
{
    public const string Text = "This session has ended";

    public SessionEndedException() : base(Text) { }
}

/// <summary>
/// Manages session contexts for all sessions (local, WSL, SSH).
/// All sessions are routed through their respective <see cref="ISessionBridge"/>
/// implementations as <see cref="BridgeSessionContext"/> instances.
/// Local sessions use the local SessionServer bridge (required).
/// </summary>
public sealed class SessionContextManager : IDisposable
{
    private readonly ConcurrentDictionary<string, BridgeSessionContext> _bridgeSessions = new();

    /// <summary>
    /// session-manager id -> the session id its context is registered under.
    /// <para>
    /// Two id-spaces name the same session. Remote sessions converge them on purpose
    /// (<c>WorkspaceMessageHandler</c> registers under the sessionManagerId), but local sessions
    /// register under the id <c>createSession</c> minted while every GUI message names the session
    /// manager. So a lookup by sessionManagerId missed for local sessions and silently fell
    /// through to whatever default the caller had — how <c>/acp</c> ended up in the home
    /// directory. An alias, rather than a second registration, so the context has exactly one
    /// owner and is disposed exactly once.
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _sessionManagerAliases = new();
    private readonly BridgeManagerSet _bridges;
    private readonly LocalSessionBridgeManager? _localBridgeManager;
    private readonly HashSet<TaskCompletionSource> _contextWaiters = new();
    private volatile bool _disposed;

    // Held while a registration is looked up and changed together: an id is adopted once, and never after it was retired.
    private readonly object _registrationGate = new();

    /// <summary>
    /// The transport of a session manager this window is connected to, or null for one it is not. Set by
    /// <see cref="App.Handlers.SessionManagerRetirement.FollowRegistry"/>, which also takes the context away with the manager.
    /// <para>
    /// Only a PowerShell tab asks for its context by itself (<c>createSession</c>, <c>workspace:openTab</c>). A terminal
    /// tile connects its session manager and nothing more, so a file opened from one named a session nobody had
    /// registered and its viewer waited for a host that was there all along. A connected manager gets its context the
    /// first time something names it.
    /// </para>
    /// </summary>
    internal Func<string, TransportConfig?>? ConnectedManager { get; set; }

    public SessionContextManager(
        ISessionBridgeManager workspaceBridgeManager,
        ISessionBridgeManager wslBridgeManager,
        LocalSessionBridgeManager? localBridgeManager = null)
        : this(
            new BridgeManagerSet(workspaceBridgeManager, wslBridgeManager, localBridgeManager),
            localBridgeManager)
    {
    }

    public SessionContextManager(
        BridgeManagerSet bridges, LocalSessionBridgeManager? localBridgeManager)
    {
        _bridges = bridges ?? throw new ArgumentNullException(nameof(bridges));
        _localBridgeManager = localBridgeManager;
    }

    /// <summary>
    /// True when a local SessionServer bridge is available for routing local sessions.
    /// </summary>
    public bool HasLocalBridge => _localBridgeManager?.IsAvailable == true;

    public ISessionBridge? CurrentLocalBridge => _localBridgeManager?.CurrentBridge;

    /// <summary>
    /// Waits for the local bridge to finish initializing. Returns false if the bridge
    /// binary was not found. Throws if the bridge process failed to start.
    /// </summary>
    public Task<bool> TryInitializeLocalBridgeAsync(CancellationToken ct = default)
        => _localBridgeManager?.TryInitializeAsync(ct) ?? Task.FromResult(false);

    /// <summary>
    /// Register a session routed through a session bridge (local, workspace, or WSL).
    /// Creates and caches a <see cref="BridgeSessionContext"/> for the session.
    /// </summary>
    /// <param name="daemonListedId">
    /// The id the host's daemon lists this session under, when that is not
    /// <paramref name="sessionId"/>: an attached PTY is registered under the GUI's own PTY id, and
    /// the daemon knows it by the <c>session.*</c> id it was attached from. Null means the two
    /// agree (a PowerShell session registered under its session-manager id).
    /// </param>
    public void RegisterBridgeSession(string sessionId, TransportConfig config, string? daemonListedId = null)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var bridgeManager = ResolveBridgeManager(config);

        lock (_registrationGate)
        {
            // Two GUI processes can share one sessionManagerId (the restore loop reuses an
            // existing SM for same-host processes), so workspace:openTab may register the
            // same sessionId twice. Make this idempotent rather than blindly overwriting
            // _bridgeSessions[sessionId]: a bare overwrite drops the prior
            // BridgeSessionContext WITHOUT disposing it, leaking its execution queue and
            // bridge-reconnect subscription.
            if (_bridgeSessions.TryGetValue(sessionId, out var existing))
            {
                if (existing.ConnectionKey == BridgeSessionContext.ComputeConnectionKey(config))
                {
                    existing.OnDemand = false;
                    DiagnosticLog.Log($"RegisterBridgeSession: '{sessionId}' already registered for the same connection — reusing existing context.");
                    return;
                }
                // Same id, different transport (should not happen for a shared sessionManagerId,
                // but guard anyway): dispose the stale context before replacing it.
                DiagnosticLog.Log($"RegisterBridgeSession: '{sessionId}' re-registered with a different transport — disposing prior context.");
                existing.Dispose();
            }

            // Remote registrations pass the sessionManagerId as `sessionId` on purpose (see
            // WorkspaceMessageHandler), so here the two id-spaces already coincide.
            var context = new BridgeSessionContext(bridgeManager, config, sessionId)
            {
                SessionManagerId = sessionId,
                DaemonListedId = string.IsNullOrEmpty(daemonListedId) ? sessionId : daemonListedId,
            };
            _bridgeSessions[sessionId] = context;
        }
        WakeContextWaiters();
    }

    /// <summary>
    /// Register a local session to be routed through the local SessionServer bridge.
    /// Only call this when the local bridge is available.
    /// </summary>
    /// <param name="sessionId">The id this registration is known by (minted by <c>createSession</c>).</param>
    /// <param name="sessionManagerId">
    /// The id the GUI knows this session by. Registered as an alias so a lookup by either id
    /// finds the same context — see <see cref="_sessionManagerAliases"/>.
    /// </param>
    public void RegisterLocalBridgeSession(string sessionId, string? sessionManagerId = null)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_localBridgeManager is null || !_localBridgeManager.IsAvailable)
            throw new InvalidOperationException("Local bridge is not available");

        lock (_registrationGate)
        {
            // Something named this manager between its connect and now, so it has its context (Find). That one stays: a
            // request may be using it, and disposing it would fail that request. It takes the session's id, which its
            // replies carry and the page knows the session by, so from here on it is registered like any other.
            if (!string.IsNullOrEmpty(sessionManagerId) && _bridgeSessions.TryGetValue(sessionManagerId, out var made)
                && made.OnDemand)
            {
                made.OnDemand = false;
                if (sessionManagerId != sessionId)
                {
                    made.TakeId(sessionId);
                    _bridgeSessions[sessionId] = made;
                    _sessionManagerAliases[sessionManagerId] = sessionId;
                    _bridgeSessions.TryRemove(sessionManagerId, out _);
                }
            }
            else RegisterLocalContext(_localBridgeManager, sessionId, sessionManagerId);
        }

        // After BOTH the context and its alias are in place, so a waiter on the session-manager
        // id that wakes here finds it.
        WakeContextWaiters();
    }

    private void RegisterLocalContext(LocalSessionBridgeManager localBridgeManager, string sessionId, string? sessionManagerId)
    {
        var config = new LocalTransportConfig();
        var context = new BridgeSessionContext(localBridgeManager, config, sessionId)
        {
            // Local is the case where the two ids genuinely differ: the context is keyed by the
            // id createSession minted while the server keys its sm.* state by the manager id. Record
            // the canonical one so callers never have to work out which they were handed.
            // Falling back to sessionId keeps a caller that omits it addressable rather than
            // silently unresolvable.
            SessionManagerId = string.IsNullOrEmpty(sessionManagerId) ? sessionId : sessionManagerId,
        };
        _bridgeSessions[sessionId] = context;

        if (!string.IsNullOrEmpty(sessionManagerId) && sessionManagerId != sessionId)
            _sessionManagerAliases[sessionManagerId] = sessionId;
    }

    /// <summary>
    /// The context an id names, in either id-space: a registered one, else one made now for a session manager this window
    /// is connected to (<see cref="ConnectedManager"/>). Null for an id that is neither.
    /// </summary>
    private BridgeSessionContext? Find(string id)
    {
        if (_bridgeSessions.TryGetValue(ResolveSessionKey(id), out var registered)) return registered;
        if (ConnectedManager is not { } connected) return null;

        lock (_registrationGate)
        {
            // Asked again inside the gate: a retirement leaves the registry first and then takes the gate, so an id
            // still connected here is retired after this, with the context it gets now.
            if (_disposed) return null;
            if (_bridgeSessions.TryGetValue(ResolveSessionKey(id), out registered)) return registered;
            if (connected(id) is not { } config || _bridges.ManagerFor(config) is not { } manager) return null;
            return _bridgeSessions[id] = new BridgeSessionContext(manager, config, id) { SessionManagerId = id, DaemonListedId = id, OnDemand = true };
        }
    }

    private void RemoveAliasesOf(string key)
    {
        foreach (var alias in _sessionManagerAliases.Where(kv => kv.Value == key).Select(kv => kv.Key).ToList())
            _sessionManagerAliases.TryRemove(alias, out _);
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for <paramref name="sessionId"/> (either id-space)
    /// to name a live context, and returns it — or null on timeout, cancellation, or disposal.
    /// <para>
    /// For the requests that establish a session's host (agent create / attach / list): a reload
    /// restore sends <c>createSession</c>, which registers the context after an await on the
    /// bridge, and the agent request back to back, and the dispatcher runs them concurrently. This
    /// replaced a 50ms polling loop in each agent handler: a registration now wakes its waiter
    /// at once, and a waiter costs nothing while it waits.
    /// </para>
    /// </summary>
    public async Task<BridgeSessionContext?> WaitForContextAsync(
        string sessionId, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        if (TryGetLiveContext(sessionId) is { } ready) return ready;
        if (timeout <= TimeSpan.Zero) return null;

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            // Enlist BEFORE checking: a registration that lands between the check and the
            // enlistment would otherwise complete nobody and the waiter would sleep the full
            // timeout on a context that already exists.
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_contextWaiters) _contextWaiters.Add(signal);
            try
            {
                if (_disposed) return null;
                if (TryGetLiveContext(sessionId) is { } ctx) return ctx;

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return null;
                try
                {
                    await signal.Task.WaitAsync(remaining, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return TryGetLiveContext(sessionId);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                // Woken by SOME registration — loop and re-check whether it was ours.
            }
            finally
            {
                lock (_contextWaiters) _contextWaiters.Remove(signal);
            }
        }
    }

    /// <summary>Waiters currently enlisted by <see cref="WaitForContextAsync"/>. For tests.</summary>
    internal int PendingContextWaiters
    {
        get { lock (_contextWaiters) return _contextWaiters.Count; }
    }

    private BridgeSessionContext? TryGetLiveContext(string sessionId)
        => TryGetContext(sessionId) is BridgeSessionContext { IsDisposed: false } ctx ? ctx : null;

    /// <summary>
    /// Wakes every waiter so each re-checks its own id. Registrations are rare (one per
    /// connect) and waiters few (a restore burst), so a broadcast is simpler than per-id
    /// bookkeeping across two id-spaces and costs nothing that matters.
    /// </summary>
    private void WakeContextWaiters()
    {
        TaskCompletionSource[] waiters;
        lock (_contextWaiters)
        {
            if (_contextWaiters.Count == 0) return;
            waiters = _contextWaiters.ToArray();
        }
        foreach (var waiter in waiters) waiter.TrySetResult();
    }

    /// <summary>
    /// Maps either id-space onto the key <see cref="_bridgeSessions"/> is actually keyed by.
    /// </summary>
    private string ResolveSessionKey(string id)
        => _bridgeSessions.ContainsKey(id) ? id
            : _sessionManagerAliases.TryGetValue(id, out var aliased) ? aliased
            : id;

    /// <summary>
    /// The session id a session-manager id currently aliases, when it names a live
    /// registration. Lets createSession replace a stale registration instead of orphaning it.
    /// </summary>
    public bool TryGetAliasedSessionId(string sessionManagerId, out string sessionId)
        => _sessionManagerAliases.TryGetValue(sessionManagerId, out sessionId!);

    /// <summary>
    /// Every registered session's server-side id paired with the bridge it is CURRENTLY bound
    /// to. Contexts without a bound bridge are excluded: acquiring one would connect it, which
    /// a teardown path must not do. Used by closeAllSessions to stop the daemon-side session
    /// managers before the GUI state that can address them is cleared.
    /// </summary>
    public IReadOnlyList<(string SessionManagerId, ISessionBridge Bridge)> GetBoundSessions()
        => _bridgeSessions.Values
            .Where(ctx => !string.IsNullOrEmpty(ctx.SessionManagerId) && ctx.BoundBridge is not null)
            .Select(ctx => (ctx.SessionManagerId, ctx.BoundBridge!))
            .ToList();

    /// <summary>Every registered session, each once (aliases are not separate sessions).</summary>
    public IReadOnlyList<BridgeSessionContext> ListSessions() => _bridgeSessions.Values.ToList();

    /// <summary>How many session contexts are registered (diagnostics: <c>perf:snapshot</c>).</summary>
    public int Count => _bridgeSessions.Count;

    /// <summary>How many session-manager aliases are registered (diagnostics).</summary>
    public int AliasCount => _sessionManagerAliases.Count;

    /// <summary>
    /// Unregister a session (called on session close). Disposes the bridge context if present.
    /// </summary>
    public void UnregisterSession(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        BridgeSessionContext? context;
        lock (_registrationGate)
        {
            var key = ResolveSessionKey(sessionId);

            // Drop every alias pointing at this context first, so a late lookup by session-manager id
            // resolves to nothing rather than to a disposed context.
            RemoveAliasesOf(key);
            _bridgeSessions.TryRemove(key, out context);
        }
        context?.Dispose();
    }

    /// <summary>
    /// Get the context for a specific session by ID. Throws if not registered.
    /// All sessions (local, WSL, SSH) are registered as bridge contexts
    /// routed through their respective session bridges.
    /// </summary>
    public ISessionContext GetContext(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Find(sessionId) is { } context)
            return context;

        throw new InvalidOperationException(
            $"Session '{sessionId}' is not registered. All sessions must be routed through a session bridge.");
    }

    /// <summary>
    /// Try to get the context for a session, returning null if it is neither registered nor connected.
    /// Use this when the caller can gracefully handle a missing session.
    /// </summary>
    public ISessionContext? TryGetContext(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        if (_disposed) return null;

        return Find(sessionId);
    }

    /// <summary>
    /// The one resolver for handlers that receive an OPTIONAL session id.
    /// <list type="bullet">
    /// <item>null / blank — the request named no session, so it means the local one.</item>
    /// <item>a registered id (either id-space), or a connected session manager — that session's context.</item>
    /// <item>an unknown id — <see cref="UnknownSessionException"/>, never the local context.</item>
    /// </list>
    /// <para>
    /// The last case used to fall through to local. A request that NAMES a session and gets a
    /// different one is the worst outcome available: <c>file:read</c> reads the GUI machine's
    /// disk when the user asked for the WSL session's, and every reply looks successful. An
    /// unknown id is an error the handler turns into an error reply, which is what a caller that
    /// is racing session teardown needs to see.
    /// </para>
    /// </summary>
    public ISessionContext GetContextForSession(string? sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(sessionId))
            return GetLocalContext();

        return Find(sessionId) ?? throw new UnknownSessionException(sessionId);
    }

    /// <summary>
    /// Get the local session context. Returns the first registered session with
    /// connectionKey "local". Throws if no local session is registered.
    /// </summary>
    public ISessionContext GetLocalContext()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var local = _bridgeSessions.Values.FirstOrDefault(ctx => !ctx.OnDemand && ctx.ConnectionKey == "local");
        if (local != null)
            return local;

        throw new InvalidOperationException(
            "No local session is registered. Create a session before executing commands.");
    }

    /// <summary>
    /// Get the sessions opened here for a given connection key (e.g., "user@host:22", "local").
    /// Used for post-reconnect session reconciliation.
    /// </summary>
    public IReadOnlyList<BridgeSessionContext> GetSessionsByConnectionKey(string connectionKey)
    {
        ArgumentNullException.ThrowIfNull(connectionKey);
        return _bridgeSessions.Values
            .Where(ctx => !ctx.OnDemand && ctx.ConnectionKey == connectionKey)
            .ToList();
    }

    /// <summary>
    /// Check if a session is registered in the context manager.
    /// </summary>
    public bool IsRegistered(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return _bridgeSessions.ContainsKey(ResolveSessionKey(sessionId));
    }

    /// <summary>
    /// Unregister all remote sessions. Called on page refresh to clean up stale sessions.
    /// </summary>
    public void UnregisterAll()
    {
        List<BridgeSessionContext> contexts;
        lock (_registrationGate)
        {
            contexts = [.. _bridgeSessions.Values];
            _bridgeSessions.Clear();
            _sessionManagerAliases.Clear();
        }
        foreach (var context in contexts) context.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_registrationGate) _disposed = true;   // Find makes no context after this
        UnregisterAll();

        // Release anyone waiting on a registration that can no longer happen.
        WakeContextWaiters();
    }

    private ISessionBridgeManager ResolveBridgeManager(TransportConfig config)
        => _bridges.ManagerFor(config)
           ?? throw new InvalidOperationException(config is LocalTransportConfig
               ? "Local bridge manager not configured"
               : $"A {config.Kind} connection has no session server");
}
