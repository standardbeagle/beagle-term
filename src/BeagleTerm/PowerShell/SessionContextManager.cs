using System.Collections.Concurrent;
using BeagleTerm.App;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Manages session contexts for all sessions (local, WSL, SSH).
/// All sessions are routed through their respective <see cref="ISessionBridge"/>
/// implementations as <see cref="BridgeSessionContext"/> instances.
/// Local sessions use the local SessionServer bridge (required).
/// </summary>
public sealed class SessionContextManager : IDisposable
{
    private readonly ConcurrentDictionary<string, BridgeSessionContext> _bridgeSessions = new();
    private readonly SessionManager _sessionManager;
    private readonly ISessionBridgeManager _workspaceBridgeManager;
    private readonly ISessionBridgeManager _wslBridgeManager;
    private readonly LocalSessionBridgeManager? _localBridgeManager;
    private bool _disposed;

    public SessionContextManager(
        SessionManager sessionManager,
        ISessionBridgeManager workspaceBridgeManager,
        ISessionBridgeManager wslBridgeManager,
        LocalSessionBridgeManager? localBridgeManager = null)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _workspaceBridgeManager = workspaceBridgeManager ?? throw new ArgumentNullException(nameof(workspaceBridgeManager));
        _wslBridgeManager = wslBridgeManager ?? throw new ArgumentNullException(nameof(wslBridgeManager));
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
    public void RegisterBridgeSession(string sessionId, TransportConfig config)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var bridgeManager = ResolveBridgeManager(config);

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
                DiagnosticLog.Log($"RegisterBridgeSession: '{sessionId}' already registered for the same connection — reusing existing context.");
                return;
            }
            // Same id, different transport (should not happen for a shared sessionManagerId,
            // but guard anyway): dispose the stale context before replacing it.
            DiagnosticLog.Log($"RegisterBridgeSession: '{sessionId}' re-registered with a different transport — disposing prior context.");
            existing.Dispose();
        }

        var context = new BridgeSessionContext(bridgeManager, config, sessionId);
        _bridgeSessions[sessionId] = context;
    }

    /// <summary>
    /// Register a local session to be routed through the local SessionServer bridge.
    /// Only call this when the local bridge is available.
    /// </summary>
    public void RegisterLocalBridgeSession(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_localBridgeManager is null || !_localBridgeManager.IsAvailable)
            throw new InvalidOperationException("Local bridge is not available");

        var config = new LocalTransportConfig();
        var context = new BridgeSessionContext(_localBridgeManager, config, sessionId);
        _bridgeSessions[sessionId] = context;
    }

    /// <summary>
    /// Unregister a session (called on session close). Disposes the bridge context if present.
    /// </summary>
    public void UnregisterSession(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);

        if (_bridgeSessions.TryRemove(sessionId, out var context))
            context.Dispose();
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

        if (_bridgeSessions.TryGetValue(sessionId, out var remote))
            return remote;

        throw new InvalidOperationException(
            $"Session '{sessionId}' is not registered. All sessions must be routed through a session bridge.");
    }

    /// <summary>
    /// Try to get the context for a session, returning null if not registered.
    /// Use this when the caller can gracefully handle a missing session.
    /// </summary>
    public ISessionContext? TryGetContext(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        if (_disposed) return null;

        return _bridgeSessions.TryGetValue(sessionId, out var remote) ? remote : null;
    }

    /// <summary>
    /// Get the context for a specific session, falling back to the local context
    /// when <paramref name="sessionId"/> is null or not registered.
    /// This is the primary entry point for handlers that receive an optional sessionId.
    /// </summary>
    public ISessionContext GetContextForSession(string? sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (sessionId != null && _bridgeSessions.TryGetValue(sessionId, out var ctx))
            return ctx;

        return GetLocalContext();
    }

    /// <summary>
    /// Get the local session context. Returns the first registered session with
    /// connectionKey "local". Throws if no local session is registered.
    /// </summary>
    public ISessionContext GetLocalContext()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var local = _bridgeSessions.Values.FirstOrDefault(ctx => ctx.ConnectionKey == "local");
        if (local != null)
            return local;

        throw new InvalidOperationException(
            "No local session is registered. Create a session before executing commands.");
    }

    /// <summary>
    /// Get all sessions for a given connection key (e.g., "user@host:22", "local").
    /// Used for post-reconnect session reconciliation.
    /// </summary>
    public IReadOnlyList<BridgeSessionContext> GetSessionsByConnectionKey(string connectionKey)
    {
        ArgumentNullException.ThrowIfNull(connectionKey);
        return _bridgeSessions.Values
            .Where(ctx => ctx.ConnectionKey == connectionKey)
            .ToList();
    }

    /// <summary>
    /// Check if a session is registered in the context manager.
    /// </summary>
    public bool IsRegistered(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return _bridgeSessions.ContainsKey(sessionId);
    }

    /// <summary>
    /// Unregister all remote sessions. Called on page refresh to clean up stale sessions.
    /// </summary>
    public void UnregisterAll()
    {
        foreach (var context in _bridgeSessions.Values)
            context.Dispose();
        _bridgeSessions.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var context in _bridgeSessions.Values)
            context.Dispose();
        _bridgeSessions.Clear();
    }

    private ISessionBridgeManager ResolveBridgeManager(TransportConfig config)
    {
        return config switch
        {
            LocalTransportConfig => _localBridgeManager
                ?? throw new InvalidOperationException("Local bridge manager not configured"),
            WslTransportConfig => _wslBridgeManager,
            WorkspaceTransportConfig => _workspaceBridgeManager,
            _ => _workspaceBridgeManager
        };
    }
}
