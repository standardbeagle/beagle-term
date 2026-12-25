using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The one "which session does this request mean" lambda for the capability handlers (git, db,
/// filetree, process watch). Each wrote it out by hand, identically: no id is the local session, a
/// named id is that session or nothing — never the local one in its place. Callers pass
/// <see cref="RequestIds.RoutingSessionId"/>, so a request that names its session under either
/// spelling is routed to it; reading one spelling and ignoring the other is how env, history, the
/// file tree and process watches answered for the local session when a remote tab asked.
/// </summary>
internal static class SessionContextResolution
{
    /// <summary>
    /// The bridge context for <paramref name="routingSessionId"/>: the local one when it is null,
    /// that session's when it is registered, null when it is not. Throws when no id is given and
    /// no local session exists yet, as <see cref="SessionContextManager.GetLocalContext"/> does.
    /// </summary>
    public static BridgeSessionContext? Resolve(SessionContextManager sessions, string? routingSessionId)
        => (routingSessionId is null
            ? sessions.GetLocalContext()
            : sessions.TryGetContext(routingSessionId)) as BridgeSessionContext;

    /// <summary>
    /// The bridge of <see cref="Resolve"/>'s context for work on its host, or null when there is none.
    /// </summary>
    /// <exception cref="HostWorkUnavailableException">The session's server is not on its host.</exception>
    public static async Task<ISessionBridge?> ResolveBridgeAsync(SessionContextManager sessions,
        string? routingSessionId)
        => Resolve(sessions, routingSessionId) is { } context
            ? await context.GetHostBridgeAsync().ConfigureAwait(false)
            : null;
}
