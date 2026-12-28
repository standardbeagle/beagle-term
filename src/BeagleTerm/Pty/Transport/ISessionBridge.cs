using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Abstraction over a JSON-RPC channel to a remote workspace/session server.
/// Implemented by both SSH-based WorkspaceConnection and Process-based WslConnection.
/// </summary>
public interface ISessionBridge : IDisposable
{
    /// <summary>Display identifier for the connection (e.g., "user@host", "WSL:Ubuntu").</summary>
    string Host { get; }

    /// <summary>
    /// The id the daemon assigned to this connection's <c>ServerClient</c>, learned from the
    /// <c>health</c> reply; null until the first health round trip. A session holder is recorded
    /// under this id, so it is what an owner names in <c>takeover</c> when it re-attaches its own
    /// session from a replacement bridge after the old one died.
    /// </summary>
    string? ClientId => null;

    /// <summary>Sends a JSON-RPC request and waits for the response.</summary>
    Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default);

    /// <summary>Sends a JSON-RPC notification (fire-and-forget).</summary>
    Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default);

    /// <summary>Fired when a notification arrives from the session server.</summary>
    event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;

    /// <summary>Fired when the bridge connection is lost.</summary>
    event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// Fired once when the bridge is disposed, deliberately or not. Distinct from
    /// <see cref="Disconnected"/>, which reports a LOST link and is deliberately not raised for a
    /// teardown (the connection unsubscribes its own read loop before closing). Anything that keeps
    /// per-bridge state must release it on this too, or every deliberate disconnect leaves an entry
    /// behind. The default, for a bridge that never reports it, raises nothing.
    /// </summary>
    event EventHandler? Closed { add { } remove { } }

    /// <summary>
    /// True once no request can be answered any more. <see cref="Disconnected"/> is raised once and not again for a
    /// listener that comes later, so whoever takes a new bridge asks this after it listens. The default is for a bridge
    /// that cannot tell.
    /// </summary>
    bool IsClosed => false;
}

/// <summary>
/// Manages shared connections to session servers. One connection per host/distro key.
/// </summary>
public interface ISessionBridgeManager
{
    /// <summary>Gets or creates a bridge for the given config.</summary>
    Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null);

    /// <summary>Removes and disposes the bridge for the given config.</summary>
    void RemoveBridge(TransportConfig config);

    /// <summary>
    /// Replaces the live bridge for <paramref name="config"/> with a freshly bootstrapped one,
    /// telling everything attached to the old one, as a reconnect would: the old connection
    /// raises <c>Disconnected</c> and the new one is announced with <see cref="BridgeReconnected"/>.
    /// What a deliberate restart (the connection doctor's redeploy / restart-daemon) must use —
    /// <see cref="RemoveBridge"/> followed by a connect strands every session on the old bridge.
    /// The default, for a manager with no reconnect machinery, is exactly that pair.
    /// </summary>
    async Task<ISessionBridge> ReplaceBridgeAsync(TransportConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
    {
        RemoveBridge(config);
        return await GetOrCreateBridgeAsync(config, ct, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// True when <see cref="TryGetConnectedBridge"/> answers authoritatively for this manager —
    /// i.e. a null from it really means "not connected right now". The real managers do; a
    /// manager that does not track connection state (test doubles) keeps the default, and callers
    /// then fall back to <see cref="GetOrCreateBridgeAsync"/>.
    /// </summary>
    bool CanReportConnectedBridge => false;

    /// <summary>
    /// What a connect through this manager may do to its host (<see cref="RemoteConnectPolicy"/>). The remote
    /// managers report their own (<see cref="RemoteConnectionManagerBase{TConn,TConfig}.ConnectPolicy"/>); every
    /// other manager is <see cref="RemoteConnectPolicy.Full"/>, so a caller that may only attach (the web host's
    /// remote-host watch) refuses it rather than assume.
    /// </summary>
    RemoteConnectPolicy ConnectPolicy => RemoteConnectPolicy.Full;

    /// <summary>
    /// The live bridge for <paramref name="config"/> WITHOUT initiating a connect, or null when
    /// there is none. For paths that must never trigger a (re)connect — keystrokes, resizes, and
    /// the "did the reconnect already land?" probe — because while a host is down every such call
    /// would otherwise run a full bootstrap (up to the connect deadline) serially.
    /// </summary>
    ISessionBridge? TryGetConnectedBridge(TransportConfig config) => null;

    /// <summary>
    /// True while a connect (initial or reconnect) for <paramref name="config"/> is waiting on a
    /// PERSON — a credential prompt or a replace-the-running-server confirmation. Callers that run
    /// their own silence deadline around a connect must not count that time: the manager's own
    /// budget is already suspended for it (<see cref="ConnectDeadline.Suspend"/>), and a caller
    /// that kept counting cancelled the connect while the dialog was still on screen.
    /// </summary>
    bool IsAwaitingUser(TransportConfig config) => false;

    // -- Connection state and controls, by connection key ------------------------------------
    //
    // Everything below is addressed by TransportConfig.ConnectionKey and answered by whichever
    // manager owns the key; one that does not own it does nothing and says so. That is what lets
    // a caller treat the managers as a set instead of naming each transport: the same
    // `connection:stateChanged` forwarder, the same reconnect and cancel, for all of them. A
    // manager with nothing to add keeps the defaults.

    /// <summary>Fired on every connection state transition of a connection this manager owns.</summary>
    event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged { add { } remove { } }

    /// <summary>
    /// Who is asked before a connect replaces a session server that is serving. A manager whose
    /// connects never replace one (the local daemon is this app's own) ignores it.
    /// </summary>
    Utilities.IServerReplacementConfirmer? ReplacementConfirmer { get => null; set { } }

    /// <summary>
    /// Records whether the session server may be sent to the key's host, which has none
    /// (<see cref="HostSetupKind.FirstInstall"/>). A yes holds until a connect to the host succeeds, the user
    /// disconnects it, or it is taken back; afterwards the installed server is what answers the question.
    /// False when this manager has no such host.
    /// </summary>
    bool SetInstallAllowed(string connectionKey, bool allowed) => false;

    /// <summary>The command line of the key's host in a plain <c>ssh</c>, or null when this manager has none for it.</summary>
    IReadOnlyList<string>? PlainTerminal(string connectionKey) => null;

    /// <summary>Lets every connect of this manager install without asking: for a backend nobody sits at (tests).</summary>
    bool InstallWithoutAsking { get => false; set { } }

    /// <summary>Cancels an in-progress connect for the key. True when one was in flight.</summary>
    bool CancelConnect(string connectionKey) => false;

    /// <summary>
    /// A user-requested reconnect. True when this manager owns the key and restarted the
    /// connection itself; false leaves acquiring the bridge to the caller.
    /// </summary>
    bool TriggerReconnect(string connectionKey) => false;

    /// <summary>
    /// A person is connecting to the key (opening a tab, not a background request). A host that is away is
    /// otherwise only probed, and a connect joining that probe could never start its session server: this
    /// restarts the key's reconnect with full attempts, which the connect then joins. False when there was
    /// nothing to restart.
    /// </summary>
    bool AskedFor(string connectionKey) => false;

    /// <summary>
    /// Whether a desktop or terminal still uses the host of a connection key: how long a manager goes on
    /// probing a host that is away. Assigned once, by the composition root.
    /// </summary>
    Func<string, bool>? HostNeeded { get => null; set { } }

    /// <summary>Gives up on a reconnect loop for the key, if this manager runs one.</summary>
    void CancelReconnect(string connectionKey) { }

    /// <summary>
    /// A deliberate disconnect of the key, with no reconnect to follow. The key is held: every connect to it is
    /// refused until <see cref="TriggerReconnect"/> or <see cref="OpenedByUser"/>. <paramref name="disconnectId"/>
    /// names this press (minted when null); the newest press is the one that holds.
    /// </summary>
    void Disconnect(string connectionKey, string? disconnectId = null) { }

    /// <summary>
    /// The user opened something on the key's host (a terminal, a desktop, a chat, a profile), in a window that had
    /// heard of <paramref name="seenDisconnects"/> when they did. A hold is lifted only when its own id is among
    /// them: an open that was already on its way when the user disconnected cannot name that disconnect, so it is
    /// refused like any background connect, however late it is handled. True when a hold was lifted.
    /// </summary>
    bool OpenedByUser(string connectionKey, IReadOnlyCollection<string> seenDisconnects) => false;

    /// <summary>
    /// Told the connection key of every host the user opens something on (<see cref="OpenedByUser"/>), whether or not a
    /// disconnect held it. Must not block. Assigned once, by the composition root.
    /// </summary>
    Action<string>? HostOpened { get => null; set { } }

    /// <summary>The hosts the user disconnected and has not come back to: connection key → the id of the disconnect.</summary>
    IReadOnlyDictionary<string, string> DisconnectedByUser => System.Collections.Immutable.ImmutableDictionary<string, string>.Empty;

    /// <summary>
    /// Connects a host this manager has served before, in the background, for a Reconnect that names only the key and
    /// found nothing to restart. The outcome arrives as ordinary connection state. False when the key is not its own.
    /// </summary>
    bool ConnectAgain(string connectionKey) => false;

    /// <summary>
    /// Fired when a connection comes up attached to a session server on an OLDER build than this
    /// GUI ships, because nobody approved replacing it (declined, or the question went
    /// unanswered). Raised after the connection's <c>Connected</c> state, so a subscriber can show
    /// it until the key's next state change.
    /// </summary>
    event EventHandler<OlderServerAttachedEventArgs>? OlderServerAttached { add { } remove { } }

    /// <summary>
    /// Fired when a connection comes up on a host that serves an early build it is marked to keep for now
    /// (<see cref="Utilities.EarlyBuildMark"/>). Raised after the connection's <c>Connected</c> state; it holds until the
    /// key's next state change. A status for the host's tag, never a message.
    /// </summary>
    event EventHandler<EarlyBuildAttachedEventArgs>? EarlyBuildAttached { add { } remove { } }

    /// <summary>The connected hosts that keep an early build, by key: what <see cref="EarlyBuildAttached"/> said, for a page that was not there to hear it.</summary>
    IReadOnlyDictionary<string, Utilities.EarlyBuildMark> EarlyBuilds => System.Collections.Immutable.ImmutableDictionary<string, Utilities.EarlyBuildMark>.Empty;

    /// <summary>
    /// The user's replace for a connection that kept an older server: reconnects the key as a
    /// replacement with the version question approved for that one connect — the click IS the
    /// approval, so it is not asked again. WHEN is the daemon's (<see cref="ServerReplaceMode"/>):
    /// after its warning and grace, or once no terminal on it is working or waiting for input.
    /// Runs in the background; the outcome arrives as ordinary connection state. False when this
    /// manager does not own the key or the key is not on an older server.
    /// </summary>
    bool ReplaceOlderServer(string connectionKey, ServerReplaceMode mode = ServerReplaceMode.Warned) => false;

    /// <summary>
    /// Takes back a replace that is waiting (<see cref="ServerReplaceMode.WhenIdle"/>): the wait
    /// ends, the daemon's plan is cancelled, and the key is reported on its older server again.
    /// False when this manager does not own the key.
    /// </summary>
    /// <param name="planId">The plan the user was shown: no other one that waits there is cancelled. Null: whichever waits.</param>
    bool CancelPendingReplace(string connectionKey, string? planId = null) => false;

    /// <summary>
    /// What replacing the key's server would end, from its daemon (<c>server.shutdownPreview</c>):
    /// every live terminal with its activity state, and the counts. Null when this manager does not
    /// own the key, the key is not connected, or the daemon could not say.
    /// </summary>
    Task<System.Text.Json.JsonElement?> PreviewReplaceAsync(string connectionKey, CancellationToken ct)
        => Task.FromResult<System.Text.Json.JsonElement?>(null);

    /// <summary>
    /// Fired when a replace of an older server stops waiting and starts: the daemon gave the
    /// go-ahead (its grace ran out, every terminal went idle, or the user said now).
    /// </summary>
    event EventHandler<OlderServerAttachedEventArgs>? OlderServerReplacing { add { } remove { } }

    /// <summary>
    /// An automatic live upgrade of a key's session server moved: started, done, or did not happen. What the window's
    /// connection badge shows — a status, never a message (<see cref="LiveUpgradeStatusEventArgs"/>).
    /// </summary>
    event EventHandler<LiveUpgradeStatusEventArgs>? LiveUpgradeStatusChanged { add { } remove { } }

    /// <summary>Fired when a connection is re-established after a drop.</summary>
    event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;

    /// <summary>
    /// Fired for every connection this manager has made, the first and each one after a drop, once
    /// <see cref="TryGetConnectedBridge"/> hands it out.
    /// </summary>
    event EventHandler<SessionBridgeConnectedEventArgs>? BridgeConnected { add { } remove { } }

    /// <summary>
    /// The terminal answer for everything waiting on a key's reconnect: fired once when a
    /// reconnect loop ends with no bridge and nothing taking over. That is (1) its attempts were
    /// exhausted, (2) the user cancelled the reconnect, or (3) the user disconnected the host
    /// while it was reconnecting — in which case <see cref="SessionBridgeReconnectFailedEventArgs.LastException"/>
    /// is a <see cref="ReconnectAbandonedException"/>, no Failed connection state accompanies it,
    /// and a subscriber must release quietly rather than report a lost link.
    ///
    /// <para>NOT fired for a loop that a newer reconnect superseded (its successor answers), nor
    /// for one cut short by the manager's disposal, nor for a disconnect of a host that was
    /// connected (no loop was running, so nobody was waiting).</para>
    /// </summary>
    event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

    /// <summary>
    /// A host whose connect failed with <see cref="ConnectionFailureReason.HostSetupNeeded"/> can run the
    /// session server now (its connection key): connecting again will work (<see cref="HostSetupWatch"/>).
    /// </summary>
    event EventHandler<string>? HostSetupResolved { add { } remove { } }
}

/// <summary>When a replace of an older session server happens (<see cref="ISessionBridgeManager.ReplaceOlderServer"/>).</summary>
public enum ServerReplaceMode
{
    /// <summary>"Replace now": the daemon warns every terminal and proceeds after its grace (or at once when nothing runs).</summary>
    Warned = 0,

    /// <summary>"Replace when idle": the daemon waits, with no deadline, until no terminal is working or waiting for input.</summary>
    WhenIdle = 1,

    /// <summary>No warning and no wait — the force behaviour, for a caller that already has the user's consent to cut work short.</summary>
    Immediately = 2,
}

/// <summary>A connection that came up on an older session server (<see cref="ISessionBridgeManager.OlderServerAttached"/>).</summary>
/// <summary>Where an automatic live upgrade is (<see cref="ISessionBridgeManager.LiveUpgradeStatusChanged"/>).</summary>
public enum LiveUpgradePhase
{
    /// <summary>The upgrade is running: the badge says "upgrading".</summary>
    Upgrading,

    /// <summary>It is done and nothing was cut off: the badge says so briefly, then settles.</summary>
    Upgraded,

    /// <summary>It did not happen (the old server kept serving). The error path and, when it needs one, the question say why.</summary>
    Failed,

    /// <summary>
    /// It waits for agent chats to finish their turns (<see cref="Utilities.LiveUpgradePolicy.Defers"/>): the badge says
    /// "upgrade pending" and the detail what it waits for. Ended by Upgrading, or by Failed when it did not go ahead.
    /// </summary>
    Pending,

    /// <summary>
    /// The server refused it because something could not be saved (the detail says what), and it is tried again by itself once that
    /// works. Said again every <see cref="AutoLiveUpgrade.SavePoll"/> while it lasts. Ended by Upgrading, Pending or Failed.
    /// </summary>
    WaitingForSave,
}

/// <summary>An automatic live upgrade's progress for one key, with the version change for the badge's tooltip.</summary>
public sealed class LiveUpgradeStatusEventArgs(string connectionKey, LiveUpgradePhase phase, string? fromVersion, string? toVersion,
    string? detail = null) : EventArgs
{
    public string ConnectionKey { get; } = connectionKey;
    public LiveUpgradePhase Phase { get; } = phase;
    public string? FromVersion { get; } = fromVersion;
    public string? ToVersion { get; } = toVersion;

    /// <summary>For <see cref="LiveUpgradePhase.Failed"/>: why, as a fixed user-facing phrase (never host output).</summary>
    public string? Detail { get; } = detail;

    public string PhaseWord => Phase switch
    {
        LiveUpgradePhase.Upgrading => "upgrading",
        LiveUpgradePhase.Upgraded => "upgraded",
        LiveUpgradePhase.Pending => "pending",
        LiveUpgradePhase.WaitingForSave => "waitingForSave",
        _ => "failed",
    };
}

public sealed class OlderServerAttachedEventArgs(string connectionKey, Utilities.OlderServerNotice notice) : EventArgs
{
    public string ConnectionKey { get; } = connectionKey;
    public Utilities.OlderServerNotice Notice { get; } = notice;
}

/// <summary>A connection that came up on a host keeping an early build (<see cref="ISessionBridgeManager.EarlyBuildAttached"/>).</summary>
public sealed class EarlyBuildAttachedEventArgs(string connectionKey, Utilities.EarlyBuildMark mark) : EventArgs
{
    public string ConnectionKey { get; } = connectionKey;
    public Utilities.EarlyBuildMark Mark { get; } = mark;
}

/// <summary>A connection was made (<see cref="ISessionBridgeManager.BridgeConnected"/>).</summary>
public sealed class SessionBridgeConnectedEventArgs(TransportConfig config, ISessionBridge bridge) : EventArgs
{
    public TransportConfig Config { get; } = config;
    public ISessionBridge Bridge { get; } = bridge;
}

/// <summary>Event args for bridge reconnection.</summary>
public sealed class SessionBridgeReconnectedEventArgs : EventArgs
{
    public string Key { get; }
    public ISessionBridge NewBridge { get; }

    public SessionBridgeReconnectedEventArgs(string key, ISessionBridge newBridge)
    {
        Key = key;
        NewBridge = newBridge;
    }
}

/// <summary>Event args for bridge reconnection failure.</summary>
public sealed class SessionBridgeReconnectFailedEventArgs : EventArgs
{
    public string Key { get; }
    public Exception LastException { get; }

    public SessionBridgeReconnectFailedEventArgs(string key, Exception lastException)
    {
        Key = key;
        LastException = lastException;
    }
}

/// <summary>
/// Event args for a live bridge being LOST, before any reconnect is attempted. Distinct from
/// <see cref="SessionBridgeReconnectFailedEventArgs"/>: a drop is the start of recovery, not its
/// verdict, and the frontend needs it to tell a reconnect from a first connect.
/// </summary>
public sealed class SessionBridgeDroppedEventArgs : EventArgs
{
    public string Key { get; }
    public Exception? Cause { get; }

    public SessionBridgeDroppedEventArgs(string key, Exception? cause)
    {
        Key = key;
        Cause = cause;
    }
}
