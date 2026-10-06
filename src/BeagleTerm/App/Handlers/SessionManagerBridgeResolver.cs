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
/// Same lookup as <c>SmHandler</c>'s: a registered non-local transport routes through its own bridge
/// manager, anything else through the local one. An id that was never registered is NOT silently
/// replaced by another manager (the sessionId/sessionManagerId rule): it is an error.
/// </para>
/// </summary>
internal sealed class SessionManagerBridgeResolver
{
    private readonly ISessionBridgeManager _localBridgeManager;
    private readonly ITransportResolver _transportResolver;
    private readonly SessionTransportRegistry _registry;

    public SessionManagerBridgeResolver(
        ISessionBridgeManager localBridgeManager,
        ITransportResolver transportResolver,
        SessionTransportRegistry registry)
    {
        _localBridgeManager = localBridgeManager;
        _transportResolver = transportResolver;
        _registry = registry;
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

        if (!_registry.TryGet(sessionManagerId, out var config))
            throw new SessionRuntimeUnavailableException("Unknown session");

        var manager = config is LocalTransportConfig
            ? _localBridgeManager
            : _transportResolver.GetBridgeManager(config)
              ?? throw new SessionRuntimeUnavailableException("Session bridge not available");

        try
        {
            var bridge = await manager.GetOrCreateBridgeAsync(config, ct).ConfigureAwait(false);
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
/// The session manager a request names cannot be reached. Its message is one of a few fixed,
/// client-safe strings written above, so <see cref="ErrorSanitizer"/> forwards it verbatim.
/// </summary>
internal sealed class SessionRuntimeUnavailableException : Exception
{
    public SessionRuntimeUnavailableException(string message) : base(message) { }
    public SessionRuntimeUnavailableException(string message, Exception inner) : base(message, inner) { }
}
