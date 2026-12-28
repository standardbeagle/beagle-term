using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

/// <summary>
/// Resolves host URIs into transport configurations and bridge managers.
/// Centralizes transport parsing that was previously duplicated across handlers.
/// </summary>
internal interface ITransportResolver
{
    /// <summary>
    /// Parse a host URI into a <see cref="TransportConfig"/>.
    /// Returns false when the URI is invalid, with <paramref name="config"/> set to null.
    /// </summary>
    bool TryParse(string? host, out TransportConfig? config);

    /// <summary>
    /// Resolve the appropriate <see cref="ISessionBridgeManager"/> for a transport config.
    /// Returns null for transport kinds that do not have a bridge manager (e.g., SSH, Docker, local).
    /// </summary>
    ISessionBridgeManager? GetBridgeManager(TransportConfig? config);

    /// <summary>
    /// The manager whose daemon SERVES this config — including the local one for a config the
    /// local daemon serves itself (<see cref="TransportConfig.ServedByLocalDaemon"/>: a
    /// <c>psremote://</c> runspace is opened and owned by the local daemon). Null for a transport
    /// with no session server. Use it where a tab is opened on a config; keep
    /// <see cref="GetBridgeManager"/> where "is this a REMOTE daemon" is the question.
    /// </summary>
    ISessionBridgeManager? GetServingManager(TransportConfig? config) => GetBridgeManager(config);

    /// <summary>
    /// Returns true when the transport config represents a remote daemon
    /// (workspace or WSL session server).
    /// </summary>
    bool IsRemoteDaemon(TransportConfig? config);

    /// <summary>
    /// Triggers a manual reconnect for the given connection key.
    /// Cancels any in-progress auto-reconnect loop first and starts a fresh attempt.
    /// Returns false if the connection key is unknown or reconnect is not supported
    /// for the manager that owns this key.
    /// </summary>
    bool TriggerReconnect(string connectionKey);

    /// <summary>
    /// Cancels an in-progress connect or reconnect for the given connection key.
    /// Returns true if a bootstrap or reconnect loop was in flight and was cancelled.
    /// </summary>
    bool CancelConnect(string connectionKey);

    /// <summary><see cref="ISessionBridgeManager.SetInstallAllowed"/>, on whichever manager has the host.</summary>
    bool SetInstallAllowed(string connectionKey, bool allowed) => false;

    /// <summary><see cref="ISessionBridgeManager.PlainTerminal"/>, from whichever manager has the host.</summary>
    IReadOnlyList<string>? PlainTerminal(string connectionKey) => null;

    /// <summary>Gives up on a reconnect loop for the key, on whichever manager runs one.</summary>
    void CancelReconnect(string connectionKey) { }

    /// <summary>A deliberate disconnect of the key, with no reconnect to follow.</summary>
    void Disconnect(string connectionKey, string? disconnectId = null) { }

    /// <summary>Every host the user disconnected (<see cref="ISessionBridgeManager.DisconnectedByUser"/>), over all managers.</summary>
    IReadOnlyDictionary<string, string> DisconnectedByUser => new Dictionary<string, string>();

    /// <summary>Every connected host that keeps an early build (<see cref="ISessionBridgeManager.EarlyBuilds"/>), over all managers.</summary>
    IReadOnlyDictionary<string, BeagleTerm.Utilities.EarlyBuildMark> EarlyBuilds => new Dictionary<string, BeagleTerm.Utilities.EarlyBuildMark>();

    /// <summary><see cref="ISessionBridgeManager.ConnectAgain"/>, on whichever manager served the key.</summary>
    bool ConnectAgain(string connectionKey) => false;

    /// <summary>
    /// The user's "replace it now" for a key attached to an older session server
    /// (<see cref="ISessionBridgeManager.ReplaceOlderServer"/>), on whichever manager owns it.
    /// </summary>
    bool ReplaceOlderServer(string connectionKey, ServerReplaceMode mode = ServerReplaceMode.Warned) => false;

    /// <summary>Takes back a waiting replace (<see cref="ISessionBridgeManager.CancelPendingReplace"/>).</summary>
    bool CancelPendingReplace(string connectionKey, string? planId = null) => false;

    /// <summary>What replacing the key's server would end (<see cref="ISessionBridgeManager.PreviewReplaceAsync"/>).</summary>
    Task<System.Text.Json.JsonElement?> PreviewReplaceAsync(string connectionKey, CancellationToken ct)
        => Task.FromResult<System.Text.Json.JsonElement?>(null);
}
