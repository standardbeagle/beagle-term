using BeagleTerm.App.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Finds the runtime proxy for the session manager a request names: the bridge of the host that
/// manager lives on, addressed by the manager's id. A handler that answers about a manager's state
/// (its jobs, its modules) must ask THAT manager's host — answering from a GUI-side stand-in is how
/// a job could be shown yet not stopped.
///
/// <para>
/// This is also the ONE place that decides which bridge manager serves a session manager or a
/// transport config (<see cref="RouteFor"/>, <see cref="ManagerFor"/>). That decision — "a
/// registered non-local transport goes through its own manager, anything else through the local
/// one" — used to be written out in <c>SmHandler</c> (twice), <c>ProcessHandler</c> (twice),
/// <c>DesktopShutdown</c> and here, each copy described in its comment as mirroring another, and
/// they had drifted on what an unknown id means. A route now states what it found
/// (<see cref="SessionRoute.IsKnown"/>, <see cref="SessionRoute.HasBridgeManager"/>); what to do
/// about an unknown id is the caller's policy, written once per caller instead of implied by
/// which copy of the lookup it happened to have.
/// </para>
/// </summary>
internal sealed class SessionManagerBridgeResolver
{
    private readonly ISessionBridgeManager _localBridgeManager;
    private readonly ITransportResolver? _transportResolver;
    private readonly SessionTransportRegistry _registry;

    public SessionManagerBridgeResolver(
        ISessionBridgeManager localBridgeManager,
        ITransportResolver? transportResolver,
        SessionTransportRegistry registry)
    {
        _localBridgeManager = localBridgeManager;
        _transportResolver = transportResolver;
        _registry = registry;
    }

    /// <summary>
    /// The bridge manager for a transport config: the local one for a local config, the
    /// transport's own for one with a session server, and null for a transport that has none
    /// (raw <c>ssh://</c>, <c>docker://</c>).
    /// </summary>
    public ISessionBridgeManager? ManagerFor(TransportConfig config)
        => config.ServedByLocalDaemon ? _localBridgeManager : _transportResolver?.GetBridgeManager(config);

    /// <summary>
    /// Where a request naming <paramref name="sessionManagerId"/> is sent. Always yields a usable
    /// manager and config: an id this backend never registered, and a registered transport with no
    /// bridge manager, both come back as the LOCAL route with the corresponding flag cleared.
    ///
    /// <para>
    /// The local fallback for an unknown id is load-bearing, not a convenience: the registry is in
    /// memory, the local daemon is not, so after a backend restart a page's local session
    /// managers are unregistered here and alive there — and the daemon is the judge of whether it
    /// holds one. What the fallback cannot do is speak for a REMOTE host, which is why callers
    /// whose answer would be read as proof (a "not found") must check <see cref="SessionRoute.IsKnown"/>.
    /// </para>
    /// </summary>
    public SessionRoute RouteFor(string? sessionManagerId)
    {
        var named = !string.IsNullOrEmpty(sessionManagerId);
        if (named && _registry.TryGet(sessionManagerId!, out var config))
        {
            if (config.ServedByLocalDaemon)
                return new SessionRoute(_localBridgeManager, config, IsLocal: true, IsKnown: true, HasBridgeManager: true);
            if (ManagerFor(config) is { } remote)
                return new SessionRoute(remote, config, IsLocal: false, IsKnown: true, HasBridgeManager: true);
            return new SessionRoute(_localBridgeManager, new LocalTransportConfig(),
                IsLocal: true, IsKnown: true, HasBridgeManager: false);
        }

        // A host's own route is the connection that is up, or nothing: never this computer's daemon in its place, and
        // never a reason to connect.
        if (named && sessionManagerId!.StartsWith(SessionTransportRegistry.HostLinkPrefix, StringComparison.Ordinal))
            return _registry.TryGetHostLink(sessionManagerId, out var link)
                ? new SessionRoute(new LinkedHostBridge(link.Bridge), link.Config, IsLocal: link.Config.ServedByLocalDaemon, IsKnown: true,
                    HasBridgeManager: true, IsHostLink: true)
                : new SessionRoute(new LinkedHostBridge(null), new LocalTransportConfig(), IsLocal: false, IsKnown: false,
                    HasBridgeManager: true, IsHostLink: true);

        // A named id this backend retired because its daemon was replaced is not "unknown": the
        // route says so, and every caller answers it the same way (the processes are gone) instead
        // of one refusing it as unknown while another asks the local daemon about it.
        _registry.TryGetRetirement(sessionManagerId, out var retired);
        return new SessionRoute(_localBridgeManager, new LocalTransportConfig(),
            IsLocal: true, IsKnown: !named, HasBridgeManager: true, RetiredWithDaemon: named ? retired : null);
    }

    /// <summary>
    /// The bridge of a session manager this backend registered (<see cref="SessionRoute.IsKnown"/>)
    /// on a transport with a session server; null for anything else, never the local route in place
    /// of an unknown id. For capabilities whose request must run on the named manager's host.
    /// </summary>
    /// <exception cref="HostWorkUnavailableException">The manager's server is not on its host.</exception>
    public async Task<ISessionBridge?> TryKnownBridgeAsync(string sessionManagerId, CancellationToken ct = default)
    {
        var route = RouteFor(sessionManagerId);
        if (!route.IsKnown || !route.HasBridgeManager || string.IsNullOrEmpty(sessionManagerId)) return null;
        HostWorkUnavailableException.ThrowIfRefused(route.Config);
        return await route.Manager.GetOrCreateBridgeAsync(route.Config, ct).ConfigureAwait(false);
    }

    /// <summary>The manager a request addresses: the one it names, else the default.</summary>
    public string? Resolve(RequestIds ids) => ids.RoutingSessionId ?? _registry.DefaultSessionManagerId;

    /// <summary>Every session manager this GUI has connected to.</summary>
    public IReadOnlyList<string> AllManagerIds() => [.. _registry.GetAll().Select(e => e.SessionManagerId)];

    /// <summary>
    /// The proxy for <paramref name="sessionManagerId"/>. Throws <see cref="SessionRuntimeUnavailableException"/>
    /// with a client-safe message when there is no such manager or its bridge is unavailable.
    /// </summary>
    public async Task<SessionRuntimeProxy> GetProxyAsync(string? sessionManagerId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionManagerId))
            throw new SessionRuntimeUnavailableException("No session is connected");

        // This caller's policy: an id that was never registered is NOT silently replaced by
        // another manager (the sessionId/sessionManagerId rule) — a job or module answer from the
        // wrong host is worse than none.
        var route = RouteFor(sessionManagerId);
        if (!route.IsKnown)
            throw new SessionRuntimeUnavailableException("Unknown session");
        if (!route.HasBridgeManager)
            throw new SessionRuntimeUnavailableException("Session bridge not available");

        try
        {
            var bridge = await route.Manager.GetOrCreateBridgeAsync(route.Config, ct).ConfigureAwait(false);
            return new SessionRuntimeProxy(bridge, sessionManagerId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[SessionManagerBridgeResolver] bridge unavailable for {sessionManagerId}: {ex}");
            throw new SessionRuntimeUnavailableException("Session bridge not available", ex);
        }
    }
}

/// <summary>
/// Which bridge manager and config serve a session manager, and what the lookup found.
/// </summary>
/// <param name="Manager">The manager to ask for the bridge. Never null.</param>
/// <param name="Config">The config to ask it with.</param>
/// <param name="IsLocal">True when <paramref name="Manager"/> is the local bridge manager.</param>
/// <param name="IsKnown">
/// False when the request NAMED a session manager this backend never registered, and the local
/// route is a fallback rather than an answer.
/// </param>
/// <param name="HasBridgeManager">
/// False when the id is registered against a transport that has no session server; the local
/// route is then, again, a fallback.
/// </param>
/// <param name="RetiredWithDaemon">
/// Set only for a named id that is not known because this backend RETIRED it when its daemon was
/// replaced (<see cref="SessionTransportRegistry.RetireWithDaemon"/>): proof that every process it
/// ran is gone. Never set for an id that is merely unregistered (a backend restart proves nothing).
/// </param>
internal readonly record struct SessionRoute(
    ISessionBridgeManager Manager, TransportConfig Config, bool IsLocal, bool IsKnown, bool HasBridgeManager,
    RetiredWithDaemon? RetiredWithDaemon = null, bool IsHostLink = false)
{
    /// <summary>The id whose notifications the route's bridge carries: none for this computer's, nor for a host's own route.</summary>
    public string? WireId(string? sessionManagerId) => IsLocal || IsHostLink ? null : sessionManagerId;
}

/// <summary>
/// The session manager a request names cannot be reached. Its message is one of a few fixed,
/// client-safe strings written above, so <see cref="ErrorSanitizer"/> forwards it verbatim.
/// </summary>
internal sealed class SessionRuntimeUnavailableException : Exception
{
    public SessionRuntimeUnavailableException(string message) : base(message) { }
    public SessionRuntimeUnavailableException(string message, Exception inner) : base(message, inner) { }
}
