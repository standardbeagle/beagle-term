using System.Collections.Concurrent;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Event args fired when a workspace connection is re-established after a drop.
/// </summary>
public sealed class WorkspaceReconnectedEventArgs : EventArgs
{
    public string Key { get; }
    public WorkspaceConnection NewConnection { get; }

    public WorkspaceReconnectedEventArgs(string key, WorkspaceConnection newConnection)
    {
        Key = key;
        NewConnection = newConnection;
    }
}

/// <summary>
/// Event args fired when all reconnect attempts have been exhausted.
/// </summary>
public sealed class WorkspaceReconnectFailedEventArgs : EventArgs
{
    public string Key { get; }
    public Exception LastException { get; }

    public WorkspaceReconnectFailedEventArgs(string key, Exception lastException)
    {
        Key = key;
        LastException = lastException;
    }
}

/// <summary>
/// Connection state values for the connection:stateChanged event.
/// Connecting is used during the initial bootstrap attempt (before Connected);
/// Reconnecting is used by the auto-reconnect loop after a drop.
/// </summary>
public enum ConnectionStateKind
{
    Connected,
    Connecting,
    Reconnecting,
    Disconnected,
    Failed
}

/// <summary>
/// Specific, actionable failure categories surfaced to the UI so the user
/// sees something better than a generic spinner or "connection failed".
/// </summary>
public enum ConnectionFailureReason
{
    Unknown,
    Timeout,
    Cancelled,
    AuthFailed,
    HostUnreachable,
    BootstrapFailed,
    ProbeFailed,
    UploadFailed,
    DeployFailed,
    DaemonStartFailed,
    BridgeFailed,
    Disconnected
}

/// <summary>
/// Thrown when <see cref="ConnectionTimeout.RunWithDeadlineAsync{T}"/> detects
/// that the bootstrap exceeded its hard deadline. Carries the connection key,
/// deadline, and optional stage name so the UI can render a specific, actionable
/// failure state (e.g. "Timed out waiting for daemon socket" rather than just a
/// generic "Connection to X timed out after 15s").
/// </summary>
public sealed class ConnectionTimeoutException : Exception
{
    public string ConnectionKey { get; }
    public TimeSpan Deadline { get; }
    public ConnectionFailureReason Reason => ConnectionFailureReason.Timeout;

    public ConnectionTimeoutException(string connectionKey, TimeSpan deadline)
        : base($"Connection to {connectionKey} timed out after {deadline.TotalSeconds:F1}s")
    {
        ConnectionKey = connectionKey;
        Deadline = deadline;
    }
}

/// <summary>
/// Thrown by transports when they can map a bootstrap error to a specific
/// <see cref="ConnectionFailureReason"/>. The reason flows through to the
/// connection:stateChanged event so the frontend can show a tailored message.
/// </summary>
/// <summary>
/// A classified connection failure. <see cref="Exception.Message"/> is composed HERE, from the
/// <see cref="Reason"/> (plus the stage and the host the client asked for), and is therefore safe
/// to forward to the frontend verbatim — which is why <c>ErrorSanitizer</c> allowlists the type.
/// Whatever the transport knew beyond that — the inner exception's text, a remote command line,
/// a deploy path, stderr — goes in <see cref="Detail"/> and reaches only the diagnostic log
/// (<see cref="ToString"/> includes it).
///
/// <para>
/// Before this the allowlist trusted the type while every construction site interpolated the raw
/// inner exception into the message, so a failed <c>sm:connect</c> replied with the daemon attach
/// command line and host. An allowlist by type is only sound when the TYPE controls the message;
/// this constructor is the one place that does.
/// </para>
/// </summary>
public sealed class ConnectionFailedException : Exception
{
    public ConnectionFailureReason Reason { get; }

    /// <summary>The bootstrap stage the failure happened in (e.g. <c>ssh:connect</c>), if known.</summary>
    public string? Stage { get; }

    /// <summary>
    /// Diagnostic text for the log: never part of <see cref="Exception.Message"/>, never sent to a
    /// client.
    /// </summary>
    public string? Detail { get; }

    /// <param name="reason">The classified reason; the message is derived from it.</param>
    /// <param name="detail">Log-only diagnostic text (inner exception text, stderr, command lines).</param>
    /// <param name="inner">The underlying exception, kept for the log.</param>
    /// <param name="stage">The bootstrap stage, named in the message.</param>
    /// <param name="host">The host the client asked to connect to, named in the message.</param>
    public ConnectionFailedException(
        ConnectionFailureReason reason,
        string? detail = null,
        Exception? inner = null,
        string? stage = null,
        string? host = null)
        : base(UserMessage(reason, stage, host), inner)
    {
        Reason = reason;
        Stage = stage;
        Detail = detail;
    }

    /// <summary>
    /// The user-facing message for a reason. Fixed phrases only: the stage and host are the two
    /// pieces of context the client itself supplied (it asked to connect to that host), nothing
    /// from the transport's internals is interpolated.
    /// </summary>
    public static string UserMessage(ConnectionFailureReason reason, string? stage = null, string? host = null)
    {
        var phrase = reason switch
        {
            ConnectionFailureReason.Timeout => "the connection timed out",
            ConnectionFailureReason.Cancelled => "the connection was cancelled",
            ConnectionFailureReason.AuthFailed => "authentication failed",
            ConnectionFailureReason.HostUnreachable => "the host could not be reached",
            ConnectionFailureReason.BootstrapFailed => "the session server could not be set up on the host",
            ConnectionFailureReason.ProbeFailed => "the host could not be inspected",
            ConnectionFailureReason.UploadFailed => "the session server could not be uploaded to the host",
            ConnectionFailureReason.DeployFailed => "the session server could not be deployed on the host",
            ConnectionFailureReason.DaemonStartFailed => "the session server did not start on the host",
            ConnectionFailureReason.BridgeFailed => "the session server did not answer over the bridge",
            ConnectionFailureReason.Disconnected => "the connection was lost",
            _ => "the connection failed",
        };

        var sb = new System.Text.StringBuilder("Connection");
        if (!string.IsNullOrEmpty(host)) sb.Append(" to ").Append(host);
        sb.Append(" failed");
        if (!string.IsNullOrEmpty(stage)) sb.Append(" during ").Append(stage);
        sb.Append(": ").Append(phrase).Append(". See the diagnostic log for details.");
        return sb.ToString();
    }

    /// <summary>Includes <see cref="Detail"/>, so a logged exception keeps what the message hides.</summary>
    public override string ToString()
        => string.IsNullOrEmpty(Detail)
            ? base.ToString()
            : $"{base.ToString()}{Environment.NewLine}Detail: {Detail}";
}

/// <summary>
/// Helper that wraps an async bootstrap operation with a hard deadline and
/// emits state transitions (Connecting → Connected or Failed) via the given
/// callback. Pure function surface — no SSH / WSL / static state required —
/// so this is directly unit-testable.
/// </summary>
public static class ConnectionTimeout
{
    /// <summary>
    /// Runs <paramref name="bootstrap"/> with a <paramref name="deadline"/>.
    /// Emits Connecting before starting; Connected on success; Failed on any
    /// failure (including timeout and cancellation). Returns the bootstrap
    /// result on success; throws on failure.
    /// </summary>
    public static async Task<T> RunWithDeadlineAsync<T>(
        string connectionKey,
        TimeSpan deadline,
        Func<CancellationToken, Task<T>> bootstrap,
        Action<ConnectionStateChangedEventArgs> onState,
        CancellationToken ct)
    {
        using var connectDeadline = new ConnectDeadline(deadline);
        return await RunWithDeadlineAsync(connectionKey, connectDeadline, bootstrap, onState, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// As <see cref="RunWithDeadlineAsync{T}(string,TimeSpan,Func{CancellationToken,Task{T}},Action{ConnectionStateChangedEventArgs},CancellationToken)"/>,
    /// against a caller-owned <see cref="ConnectDeadline"/>. The caller keeps the handle so the
    /// bootstrap can suspend the clock while it waits on a person; the caller disposes it.
    /// </summary>
    public static async Task<T> RunWithDeadlineAsync<T>(
        string connectionKey,
        ConnectDeadline deadline,
        Func<CancellationToken, Task<T>> bootstrap,
        Action<ConnectionStateChangedEventArgs> onState,
        CancellationToken ct)
    {
        onState(new ConnectionStateChangedEventArgs(
            connectionKey, ConnectionStateKind.Connecting));

        using var linkedCts =
            CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        Task<T> bootstrapTask;
        try
        {
            bootstrapTask = bootstrap(linkedCts.Token);
        }
        catch (Exception ex)
        {
            EmitFailure(onState, connectionKey, ex, deadline.Budget,
                callerCancelled: ct.IsCancellationRequested);
            throw;
        }

        try
        {
            var result = await bootstrapTask.ConfigureAwait(false);
            onState(new ConnectionStateChangedEventArgs(
                connectionKey, ConnectionStateKind.Connected));
            return result;
        }
        catch (OperationCanceledException)
        {
            // Only the CALLER's token means a cancellation. Everything else that cancels is a
            // deadline expiring somewhere, and reporting it as "cancelled" tells the user they
            // did something they did not do.
            //
            // This used to key off the deadline instead — `deadline fired && caller didn't` was
            // Timeout, and EVERY other cancellation fell through to Cancelled. That made
            // Cancelled the default for any cancellation this method did not itself cause,
            // including an inner stage deadline. Connecting to a routable-but-black-holed host
            // (a VPN dropping mid-connect, the common case here) fails on the SSH stage budget
            // at ~15s, long before this method's own 30s deadline, so it surfaced as
            // Failed(Cancelled) beside a workspace:error reading "timed out after 30s" — the
            // two channels describing one failure in contradictory terms.
            //
            // `ClassifyException` below already encodes the correct rule for the same question
            // (callerCancelled ? Cancelled : Timeout). These two disagreed; now they do not.
            if (ct.IsCancellationRequested)
            {
                onState(new ConnectionStateChangedEventArgs(
                    connectionKey, ConnectionStateKind.Failed,
                    error: "Connection cancelled",
                    failureReason: ConnectionFailureReason.Cancelled));
                throw;
            }

            if (deadline.IsExpired)
            {
                var timeoutEx = new ConnectionTimeoutException(connectionKey, deadline.Budget);
                onState(new ConnectionStateChangedEventArgs(
                    connectionKey, ConnectionStateKind.Failed,
                    error: timeoutEx.Message,
                    failureReason: ConnectionFailureReason.Timeout));
                throw timeoutEx;
            }

            // An inner deadline (a per-stage budget) beat both. It is still a timeout, but the
            // original exception is rethrown rather than restated as this method's deadline —
            // saying "timed out after 30s" when a 15s stage budget fired is how the misleading
            // duration got onto the wire in the first place.
            // No duration in the message: the stage that expired owns that number, and this
            // method only knows its own. Raw OperationCanceledException text ("A task was
            // canceled.") is worse than useless to a user staring at a dead connection.
            onState(new ConnectionStateChangedEventArgs(
                connectionKey, ConnectionStateKind.Failed,
                error: $"Connection to {connectionKey} timed out while connecting",
                failureReason: ConnectionFailureReason.Timeout));
            throw;
        }
        catch (Exception ex)
        {
            EmitFailure(onState, connectionKey, ex, deadline.Budget,
                callerCancelled: ct.IsCancellationRequested);
            throw;
        }
    }

    /// <summary>
    /// Non-generic overload for bootstraps that return no value.
    /// </summary>
    public static Task RunWithDeadlineAsync(
        string connectionKey,
        TimeSpan deadline,
        Func<CancellationToken, Task> bootstrap,
        Action<ConnectionStateChangedEventArgs> onState,
        CancellationToken ct)
        => RunWithDeadlineAsync<object?>(
            connectionKey, deadline,
            async c => { await bootstrap(c).ConfigureAwait(false); return null; },
            onState, ct);

    /// <summary>
    /// Non-generic overload against a caller-owned <see cref="ConnectDeadline"/>.
    /// </summary>
    public static Task RunWithDeadlineAsync(
        string connectionKey,
        ConnectDeadline deadline,
        Func<CancellationToken, Task> bootstrap,
        Action<ConnectionStateChangedEventArgs> onState,
        CancellationToken ct)
        => RunWithDeadlineAsync<object?>(
            connectionKey, deadline,
            async c => { await bootstrap(c).ConfigureAwait(false); return null; },
            onState, ct);

    private static void EmitFailure(
        Action<ConnectionStateChangedEventArgs> onState,
        string connectionKey,
        Exception ex,
        TimeSpan deadline,
        bool callerCancelled)
    {
        var reason = ClassifyException(ex, callerCancelled);
        // The state event is forwarded to the frontend as-is (EventBridge), so the error text
        // is bound by the same allowlist as a reply: a raw transport message here carried
        // command lines and paths around the scrub.
        onState(new ConnectionStateChangedEventArgs(
            connectionKey, ConnectionStateKind.Failed,
            error: App.ErrorSanitizer.ForClient(ex),
            failureReason: reason));
    }

    internal static ConnectionFailureReason ClassifyException(
        Exception ex, bool callerCancelled)
    {
        if (ex is ConnectionTimeoutException) return ConnectionFailureReason.Timeout;
        if (ex is ConnectionFailedException cfx) return cfx.Reason;
        if (ex is OperationCanceledException)
            return callerCancelled
                ? ConnectionFailureReason.Cancelled
                : ConnectionFailureReason.Timeout;
        return ConnectionFailureReason.Unknown;
    }
}

/// <summary>
/// Event args fired on every connection state transition (disconnected, reconnecting, connected, failed).
/// </summary>
public sealed class ConnectionStateChangedEventArgs : EventArgs
{
    public string ConnectionKey { get; }
    public ConnectionStateKind State { get; }
    public int? Attempt { get; }
    public int? MaxAttempts { get; }
    public string? Error { get; }

    /// <summary>
    /// Specific failure category. Only meaningful when <see cref="State"/>
    /// is <see cref="ConnectionStateKind.Failed"/>.
    /// </summary>
    public ConnectionFailureReason? FailureReason { get; }

    /// <summary>
    /// Bootstrap stage currently in progress (e.g. "bootstrap:upload", "bootstrap:probe",
    /// "bridge:connect"). Only populated during <see cref="ConnectionStateKind.Reconnecting"/>
    /// or <see cref="ConnectionStateKind.Connecting"/> progress reports;
    /// null for simple state transitions.
    /// </summary>
    public string? Stage { get; }

    /// <summary>
    /// Human-readable progress message for the current stage (e.g.
    /// "Uploading session server... 42MB / 130MB (32%)"). Only populated
    /// during per-chunk progress reports; null for simple state transitions.
    /// </summary>
    public string? StageMessage { get; }

    public ConnectionStateChangedEventArgs(
        string connectionKey,
        ConnectionStateKind state,
        int? attempt = null,
        int? maxAttempts = null,
        string? error = null,
        ConnectionFailureReason? failureReason = null,
        string? stage = null,
        string? stageMessage = null)
    {
        ConnectionKey = connectionKey;
        State = state;
        Attempt = attempt;
        MaxAttempts = maxAttempts;
        Error = error;
        FailureReason = failureReason;
        Stage = stage;
        StageMessage = stageMessage;
    }
}

/// <summary>
/// Event args fired when the initial bootstrap of a workspace connection fails.
/// Carries the connection key and config so subscribers can run diagnostics.
/// </summary>
public sealed class WorkspaceBootstrapFailedEventArgs : EventArgs
{
    public string Key { get; }
    public WorkspaceTransportConfig Config { get; }
    public Exception Exception { get; }

    public WorkspaceBootstrapFailedEventArgs(string key, WorkspaceTransportConfig config, Exception exception)
    {
        Key = key;
        Config = config;
        Exception = exception;
    }
}

/// <summary>
/// Singleton manager for workspace connections. Returns a shared connection per host,
/// creating and bootstrapping on first access. Automatically reconnects on transient
/// SSH drops with exponential backoff.
///
/// The registries, connect-lock discipline, backoff schedule, attempt ceiling, and reconnect
/// event ordering live in <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. Everything
/// below is the SSH transport's genuine surplus over WSL — tracing, the bootstrap-failure
/// diagnostics event, interactive auth, the publish-under-the-connect-lock race guard, and the
/// manual reconnect controls — reached through that base's hooks.
/// </summary>
public sealed class WorkspaceConnectionManager
    : RemoteConnectionManagerBase<WorkspaceConnection, WorkspaceTransportConfig>
{
    /// <summary>
    /// Hard deadline for the initial bootstrap of a new workspace connection.
    /// Raised to 120s so per-stage timeouts (probe 10s, deploy 30s, daemon-start 35s,
    /// bridge-verify 5s) can each produce a meaningful stage-specific error before this
    /// outer deadline fires. The former 15s ceiling caused the inner per-stage context
    /// ("timed out during daemon-start stage") to be discarded in favour of a generic
    /// "timed out after 15s" message. Exceeding this raises
    /// <see cref="ConnectionTimeoutException"/> and emits a Failed(Timeout) state transition.
    /// Configurable for tests; also honours the <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c>
    /// env var so E2E runners can shorten the deadline without recompiling.
    ///
    /// Deliberately shorter than <see cref="WslConnectionManager.ConnectTimeout"/> (180s):
    /// an SSH host is already booted, a stopped WSL2 distro is not.
    /// </summary>
    public override TimeSpan ConnectTimeout { get; set; }
        = ReadConnectTimeoutEnv(TimeSpan.FromSeconds(120));

    protected override string LogPrefix => nameof(WorkspaceConnectionManager);

    protected override string ReconnectFailedMessage => "Reconnect failed";

    private static readonly Lazy<WorkspaceConnectionManager> Instance = new(
        () => new WorkspaceConnectionManager(), LazyThreadSafetyMode.ExecutionAndPublication);

    // SSH-only: the reconnect loop is manually cancellable/restartable (CancelReconnect,
    // TriggerReconnect, Disconnect), which needs a per-key CTS registry. WSL has no such
    // controls and therefore no such registry.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

    /// <summary>Why a reconnect loop was cancelled, which decides what its exit may raise.</summary>
    private enum LoopCancel
    {
        /// <summary>"Cancel reconnect": nothing takes over, so the loop reports the failure.</summary>
        GaveUp,
        /// <summary>"Reconnect now": a replacement loop owns the key's outcome; this one is silent.</summary>
        Superseded,
        /// <summary>The user disconnected the host: waiters are released, no failure is shown.</summary>
        Disconnected,
    }

    // Loops cancelled for a reason other than giving up (see LoopCancel). Keyed by the loop's own
    // CTS, not by connection key: the key belongs to a successor by the time the old loop reads this.
    private readonly ConcurrentDictionary<CancellationTokenSource, LoopCancel> _cancelVerdicts = new();

    // SSH-only: TriggerReconnect can be invoked for a key whose connection is already gone,
    // so the last-known-good config has to be remembered.
    private readonly ConcurrentDictionary<string, WorkspaceTransportConfig> _lastConfigs = new();

    /// <summary>
    /// Gets the singleton instance.
    /// </summary>
    public static WorkspaceConnectionManager Default => Instance.Value;

    /// <summary>
    /// Set this to provide passwords for SSH connections requiring interactive auth.
    /// SSH-only: WSL has no interactive auth step.
    /// </summary>
    public Func<string, Task<string>>? PasswordProvider { get; set; }

    /// <summary>
    /// Cancellable form of <see cref="PasswordProvider"/>, preferred when set: the token is the
    /// connection's credential-prompt budget, so an expired prompt is dismissed, not abandoned.
    /// </summary>
    public Func<string, CancellationToken, Task<string>>? CancellablePasswordProvider { get; set; }

    /// <summary>
    /// Fired when a connection is re-established after a transient drop.
    /// </summary>
    public event EventHandler<WorkspaceReconnectedEventArgs>? Reconnected;

    /// <summary>
    /// Fired when all reconnect attempts are exhausted for a connection.
    /// </summary>
    public event EventHandler<WorkspaceReconnectFailedEventArgs>? ReconnectFailed;

    /// <summary>
    /// Fired when the initial bootstrap of a new connection fails (not reconnect attempts).
    /// Subscribers can run diagnostics in the background. SSH-only.
    /// </summary>
    public event EventHandler<WorkspaceBootstrapFailedEventArgs>? BootstrapFailed;

    /// <summary>
    /// Fired on every connection state transition: disconnected, reconnecting, connected, failed.
    /// </summary>
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

    // --- Base hooks: identity + construction --------------------------------

    protected override string BuildKey(WorkspaceTransportConfig config)
    {
        var user = config.Username ?? Environment.UserName;
        return $"{user}@{config.Hostname}:{config.Port}";
    }

    protected override WorkspaceConnection CreateConnection(string key, WorkspaceTransportConfig config)
    {
        var connection = new WorkspaceConnection(config);
        connection.ReplacementConfirmer = EffectiveReplacementConfirmer;
        connection.PasswordProvider = PasswordProvider is null
            ? null
            : async host =>
            {
                if (BeagleTrace.IsEnabled(BeagleTrace.Category.Auth))
                {
                    BeagleTrace.Emit(BeagleTrace.Category.Auth, "auth_prompt", new
                    {
                        connectionKey = key,
                        host,
                    });
                }
                return await PasswordProvider(host).ConfigureAwait(false);
            };
        connection.CancellablePasswordProvider = CancellablePasswordProvider is null
            ? null
            : async (host, ct) =>
            {
                if (BeagleTrace.IsEnabled(BeagleTrace.Category.Auth))
                {
                    BeagleTrace.Emit(BeagleTrace.Category.Auth, "auth_prompt", new
                    {
                        connectionKey = key,
                        host,
                    });
                }
                return await CancellablePasswordProvider(host, ct).ConfigureAwait(false);
            };
        connection.Disconnected += OnConnectionDisconnected;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "bridge_create", new
            {
                connectionKey = key,
                hostname = config.Hostname,
                port = config.Port,
            });
        }

        return connection;
    }

    protected override Task BootstrapAsync(WorkspaceConnection connection, CancellationToken ct,
        IProgress<ConnectionProgress>? progress)
        => connection.ConnectAsync(ct, progress);

    protected override bool IsConnected(WorkspaceConnection connection)
        => connection.State == WorkspaceConnectionState.Connected;

    protected override WorkspaceTransportConfig GetConfig(WorkspaceConnection connection)
        => connection.Config;

    protected override void RaiseConnectionStateChanged(ConnectionStateChangedEventArgs e)
        => ConnectionStateChanged?.Invoke(this, e);

    // --- Base hooks: initial bootstrap extras -------------------------------

    /// <summary>
    /// Wraps the caller's progress so the frontend overlay also sees per-stage messages during
    /// the initial bootstrap. Covers every workspace connect path, since SmHandler and
    /// WorkspaceMessageHandler both funnel their progress reporters through GetOrCreateAsync.
    /// </summary>
    protected override IProgress<ConnectionProgress>? WrapConnectProgress(
        string key, IProgress<ConnectionProgress>? progress)
        => new SyncProgress<ConnectionProgress>(report =>
        {
            progress?.Report(report);
            ConnectionStateChanged?.Invoke(this,
                new ConnectionStateChangedEventArgs(
                    key, ConnectionStateKind.Connecting,
                    stage: report.Stage,
                    stageMessage: report.Message));
        });

    protected override void OnBootstrapStateChanged(ConnectionStateChangedEventArgs e)
    {
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
            {
                connectionKey = e.ConnectionKey,
                state = e.State.ToString(),
                attempt = e.Attempt,
                error = e.Error,
                failureReason = e.FailureReason?.ToString(),
            });
        }
        ConnectionStateChanged?.Invoke(this, e);
    }

    protected override void OnConnectionEstablished(string key, WorkspaceTransportConfig config,
        WorkspaceConnection connection)
        => _lastConfigs[key] = config;

    protected override void OnBootstrapFailed(string key, WorkspaceTransportConfig config, Exception ex)
        => BootstrapFailed?.Invoke(this, new WorkspaceBootstrapFailedEventArgs(key, config, ex));

    // --- Public API ---------------------------------------------------------

    /// <summary>
    /// Tries to get an existing connected connection by key, without creating a new one.
    /// Returns true if a connected connection exists for the key.
    /// </summary>
    public bool TryGetConnection(string connectionKey,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkspaceConnection? connection)
    {
        if (Connections.TryGetValue(connectionKey, out var existing) && IsConnected(existing))
        {
            connection = existing;
            return true;
        }

        connection = null;
        return false;
    }

    /// <summary>
    /// Removes and disposes the connection for the given config, if one exists.
    /// </summary>
    public override void Remove(WorkspaceTransportConfig config)
    {
        var key = BuildKey(config);
        RemoveConnection(key, beforeDispose: () =>
        {
            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Transport, "bridge_dispose", new
                {
                    connectionKey = key,
                    reason = "remove",
                });
            }
        });
    }

    /// <summary>
    /// Gracefully disconnects a connection by key. Cancels any in-progress reconnect,
    /// removes the connection from cache, disposes it, and fires Disconnected state.
    /// Does NOT trigger auto-reconnect (intentional disconnect).
    ///
    /// <para>Disconnected is the ONLY state this raises, reconnect loop or not. A loop it cancels
    /// ends as abandoned (<see cref="IsReconnectAbandoned"/>): BridgeReconnectFailed still
    /// releases whatever was waiting on the key, but neither Failed nor
    /// <see cref="ReconnectFailed"/> is raised — the user asked to leave, nothing failed.</para>
    /// </summary>
    public void Disconnect(string connectionKey)
    {
        if (IsDisposed) return;

        // Cancel any in-progress reconnect first
        CancelReconnectLoop(connectionKey, LoopCancel.Disconnected);

        RemoveConnection(connectionKey, beforeDispose: () =>
        {
            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Transport, "bridge_dispose", new
                {
                    connectionKey,
                    reason = "disconnect",
                });
            }
        });

        // Remove cached config so reconnect cannot be triggered for this key
        _lastConfigs.TryRemove(connectionKey, out _);

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
            {
                connectionKey,
                state = nameof(ConnectionStateKind.Disconnected),
                source = "disconnect",
            });
        }

        // Fire disconnected state so frontend knows
        ConnectionStateChanged?.Invoke(this,
            new ConnectionStateChangedEventArgs(connectionKey, ConnectionStateKind.Disconnected));

        Console.Error.WriteLine(
            $"[{LogPrefix}] Intentionally disconnected {connectionKey}");
    }

    /// <summary>
    /// Cancels an in-progress reconnect loop for the given connection key and fires the Failed state.
    /// Nothing takes over from a loop cancelled this way, so the failure events are its terminal
    /// answer to everything waiting on the key (PTY transports, an owed session.close).
    /// </summary>
    public void CancelReconnect(string connectionKey) => CancelReconnectLoop(connectionKey, LoopCancel.GaveUp);

    /// <param name="why">
    /// What the cancelled loop's exit may raise. <see cref="LoopCancel.Superseded"/> (the caller
    /// is about to start a replacement loop): nothing — see <see cref="IsReconnectSuperseded"/>.
    /// <see cref="LoopCancel.Disconnected"/>: BridgeReconnectFailed only — see
    /// <see cref="IsReconnectAbandoned"/>. <see cref="LoopCancel.GaveUp"/>: the full failure.
    /// Recorded BEFORE the cancel, because cancelling can run the loop's exit inline on this thread.
    /// </param>
    private void CancelReconnectLoop(string connectionKey, LoopCancel why)
    {
        if (_reconnectCts.TryRemove(connectionKey, out var cts))
        {
            if (why != LoopCancel.GaveUp) _cancelVerdicts[cts] = why;
            cts.Cancel();
            cts.Dispose();
        }
    }

    /// <summary>
    /// Triggers a manual reconnect for the given connection key.
    /// Cancels any existing reconnect loop, resets backoff, and starts a fresh attempt.
    /// Returns false if no config is known for the key.
    /// </summary>
    public bool TriggerReconnect(string connectionKey)
    {
        if (IsDisposed) return false;

        var hasConfig = _lastConfigs.TryGetValue(connectionKey, out var config);

        // Cancel any existing reconnect loop first. The old task is not awaited — it drains
        // in the background after cancellation. When a replacement is about to start, the old
        // loop is SUPERSEDED, not failed: the new one owns this key's outcome, and a Failed from
        // the old one reported every terminal on the host as lost while this reconnect went on
        // to succeed. With no config there is no replacement, so that cancel stays a failure.
        CancelReconnectLoop(connectionKey, hasConfig ? LoopCancel.Superseded : LoopCancel.GaveUp);
        ReconnectTasks.TryRemove(connectionKey, out _);

        if (!hasConfig || config is null)
            return false;

        // Remove stale connection if present
        if (Connections.TryRemove(connectionKey, out var stale))
        {
            stale.Disconnected -= OnConnectionDisconnected;
            stale.Dispose();
        }

        // Start fresh reconnect with a new CTS
        ReconnectTasks[connectionKey] =
            ReconnectAsync(connectionKey, config, CreateReconnectCts(connectionKey));
        return true;
    }

    // --- Base hooks: disconnect → reconnect ---------------------------------

    // OnConnectionDropped is NOT overridden: disposing a dropped connection is the base class's
    // default now, because no transport wants anything else and WSL silently inherited a no-op
    // for as long as this was an SSH-only override. See RemoteConnectionManagerBase for the
    // hang-forever consequence.

    protected override void OnBeforeReconnect(string key, WorkspaceConnection connection)
        => ConnectionStateChanged?.Invoke(this,
            new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Disconnected));

    protected override CancellationTokenSource CreateReconnectCts(string key)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(DisposeToken);
        _reconnectCts[key] = cts;
        return cts;
    }

    protected override void OnReconnectAttemptStarting(string key, int attempt)
    {
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
            {
                connectionKey = key,
                state = nameof(ConnectionStateKind.Reconnecting),
                attempt,
            });
        }
    }

    protected override async Task<WorkspaceConnection?> TryReconnectAttemptAsync(
        string key, WorkspaceTransportConfig config, int attempt, CancellationToken ct)
    {
        // The per-key connect lock is held across the WHOLE attempt, exactly as WSL's is — not
        // just around the publish, which is all this used to take.
        //
        // The bootstrap it wraps is not a passive dial: it probes, asks the user whether a SERVING
        // daemon may be replaced, kills that daemon by PID and deploys over it. Running it outside
        // the lock let a user-initiated GetOrCreateAsync bootstrap the SAME host concurrently with
        // the reconnect loop — two confirmation dialogs for one host, two kills racing one
        // deploy, and a publish that could only discover the collision after both had already
        // acted on it. The lock scope is not one of SSH's deliberate asymmetries (the connect and
        // verify BUDGETS are); it was the omission that made the race reachable.
        var connectLock = GetConnectLock(key);
        await connectLock.WaitAsync(ct).ConfigureAwait(false);

        WorkspaceConnection? newConnection = null;
        ConnectDeadline? reconnectDeadlineForRegistry = null;
        var published = false;
        try
        {
            // If someone called GetOrCreateAsync during reconnect, a new connection may already
            // be in place. Adopt it instead of reconnecting.
            if (Connections.TryGetValue(key, out var current) && IsConnected(current))
            {
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Connection for {key} " +
                    "already re-established externally, skipping reconnect");
                return current;
            }

            newConnection = new WorkspaceConnection(config);
            newConnection.PasswordProvider = PasswordProvider;
            newConnection.CancellablePasswordProvider = CancellablePasswordProvider;
            newConnection.ReplacementConfirmer = EffectiveReplacementConfirmer;
            newConnection.Disconnected += OnConnectionDisconnected;

            // The same machine-time budget the initial connect gets, handed to the connection
            // for the same reason: a reconnect can hit a hash mismatch (the GUI was upgraded
            // while the link was down) and ask the user, and the question must not run the
            // connect clock. The TimeSpan overload used here before never set ConnectDeadline,
            // so the prompt on a reconnect ran under an unsuspended deadline.
            using var reconnectDeadline = new ConnectDeadline(ConnectTimeout);
            newConnection.ConnectDeadline = reconnectDeadline;
            // Registered as well as handed over: IsAwaitingUser reads the registry, and without
            // this a prompt raised by a RECONNECT attempt was invisible to it — a workspace
            // connect queued behind this attempt's connect lock had its silence deadline run out
            // while the question was still on screen. WSL gets this from RunReconnectAttemptAsync.
            RegisterActiveDeadline(key, reconnectDeadline);
            reconnectDeadlineForRegistry = reconnectDeadline;

            // Forward per-stage progress reports to the frontend so the reconnect overlay shows
            // which phase (ssh:auth, bootstrap:probe, bootstrap:upload, bootstrap:deploy,
            // bridge:connect, bridge:verify) is in progress, including per-chunk upload messages.
            var reconnectAttempt = attempt;
            var reconnectProgress = new SyncProgress<ConnectionProgress>(report =>
            {
                // A cancelled loop has stopped speaking for this key (see onState below).
                if (ct.IsCancellationRequested) return;
                ConnectionStateChanged?.Invoke(this,
                    new ConnectionStateChangedEventArgs(
                        key, ConnectionStateKind.Reconnecting,
                        attempt: reconnectAttempt, maxAttempts: MaxReconnectAttempts,
                        stage: report.Stage,
                        stageMessage: report.Message));
            });

            await ConnectionTimeout.RunWithDeadlineAsync(
                connectionKey: key,
                deadline: reconnectDeadline,
                bootstrap: c => newConnection.ConnectAsync(c, reconnectProgress),
                onState: e =>
                {
                    // Once the loop is cancelled its attempt no longer reports state: the wrapper
                    // turns the cancel into Failed(Cancelled), which the remap below rewrites to
                    // Reconnecting — raised AFTER a deliberate disconnect's Disconnected, that
                    // left the host showing "reconnecting" with nothing reconnecting it. Whoever
                    // cancelled owns the key's state now (the disconnect, the successor loop, or
                    // this loop's own exit for a plain cancel).
                    if (ct.IsCancellationRequested) return;
                    var forwarded = MapReconnectAttemptState(e, key, attempt);
                    if (forwarded is null) return;
                    ConnectionStateChanged?.Invoke(this, forwarded);
                },
                ct: ct).ConfigureAwait(false);

            // A bootstrap that completed in the same instant the loop was cancelled must not be
            // published: a deliberate disconnect has already evicted this key (it cancels first,
            // then removes), and a connection published after that would come back connected —
            // and be announced as a reconnect — on a host the user just left. The finally below
            // releases it.
            ct.ThrowIfCancellationRequested();

            // The publish happens under the same lock that has been held since before the
            // bootstrap, so nothing can have established a connection for this key in the
            // meantime. The check stays as a cheap assertion of that invariant rather than as the
            // race guard it used to be — if it ever fires, the lock scope has been narrowed again.
            if (Connections.TryGetValue(key, out var concurrent) && IsConnected(concurrent))
                return concurrent;

            Connections[key] = newConnection;
            _lastConfigs[key] = config;
            published = true;
            return newConnection;
        }
        finally
        {
            connectLock.Release();

            // The deadline is disposed with this attempt; a published connection must not keep
            // pointing at it.
            if (newConnection is not null)
                newConnection.ConnectDeadline = null;
            if (reconnectDeadlineForRegistry is not null)
                UnregisterActiveDeadline(key, reconnectDeadlineForRegistry);

            // A failed/cancelled/lost-the-race attempt must not leak its half-built connection
            // (SSH socket, spawned processes, event subscription). A full retry ramp otherwise
            // leaks one per attempt.
            if (newConnection is not null && !published)
            {
                newConnection.Disconnected -= OnConnectionDisconnected;
                newConnection.Dispose();
            }
        }
    }

    /// <summary>
    /// SSH records more than "it failed": a per-attempt deadline is reported as a timeout with
    /// the deadline in the message. WSL's leaner default just logs the message.
    /// </summary>
    protected override Exception? ClassifyAttemptFailure(string key, int attempt, Exception ex)
    {
        switch (ex)
        {
            case ConnectionTimeoutException:
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnect attempt {attempt} " +
                    $"timed out for {key} after {ConnectTimeout.TotalSeconds:F1}s, continuing");
                return ex;

            case OperationCanceledException:
                // Per-attempt deadline fired via RunWithDeadlineAsync's internal CTS — this
                // branch should not be reached (RunWithDeadlineAsync converts it to
                // ConnectionTimeoutException), but guard just in case. Caller cancellation is
                // already handled by the base loop's ct.IsCancellationRequested filter.
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnect attempt {attempt} " +
                    $"timed out for {key}, continuing");
                return new ConnectionTimeoutException(key, ConnectTimeout);

            default:
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnect attempt {attempt} " +
                    $"failed for {key}: {ex.Message}");
                return ex;
        }
    }

    protected override void OnReconnected(string key, WorkspaceConnection connection)
        => Reconnected?.Invoke(this, new WorkspaceReconnectedEventArgs(key, connection));

    protected override void OnReconnectFailed(string key, Exception lastException)
        => ReconnectFailed?.Invoke(this, new WorkspaceReconnectFailedEventArgs(key, lastException));

    /// <summary>
    /// Only tear down OUR OWN bookkeeping. A concurrent TriggerReconnect may have already
    /// cancelled us and installed a fresh cts/task for this key; removing "whatever is in the
    /// dict" would strip the new loop's entries and dispose its live CTS, making it burn every
    /// attempt instantly and report failure on a reachable host.
    /// </summary>
    protected override void OnReconnectLoopEnded(string key, CancellationTokenSource cts)
    {
        if (_reconnectCts.TryGetValue(key, out var currentCts) && ReferenceEquals(currentCts, cts))
        {
            _reconnectCts.TryRemove(key, out _);
            ReconnectTasks.TryRemove(key, out _);
        }
        _cancelVerdicts.TryRemove(cts, out _);
        cts.Dispose();
    }

    protected override bool IsReconnectSuperseded(string key, CancellationTokenSource cts)
        => _cancelVerdicts.TryGetValue(cts, out var why) && why == LoopCancel.Superseded;

    protected override bool IsReconnectAbandoned(string key, CancellationTokenSource cts)
        => _cancelVerdicts.TryGetValue(cts, out var why) && why == LoopCancel.Disconnected;

    /// <summary>
    /// SSH-only per-attempt state remap for the reconnect loop. Deliberately NOT shared with
    /// <see cref="WslConnectionManager"/>: only the SSH path runs its reconnect attempts through
    /// <see cref="ConnectionTimeout.RunWithDeadlineAsync{T}"/>, so only it has a per-attempt
    /// Connected/Failed stream that has to be reshaped before reaching the frontend.
    ///
    /// Returns null when the event must be swallowed (Connected — the loop fires that itself,
    /// alongside Reconnected/BridgeReconnected), a Reconnecting rewrite when the attempt failed
    /// (so the UI shows "attempt N of 30 failed" rather than a terminal Failed), and the original
    /// event otherwise.
    /// </summary>
    internal static ConnectionStateChangedEventArgs? MapReconnectAttemptState(
        ConnectionStateChangedEventArgs e, string key, int attempt)
    {
        if (e.State == ConnectionStateKind.Connected) return null;

        return e.State == ConnectionStateKind.Failed
            ? new ConnectionStateChangedEventArgs(
                key, ConnectionStateKind.Reconnecting,
                attempt: attempt, maxAttempts: MaxReconnectAttempts,
                error: e.Error, failureReason: e.FailureReason)
            : e;
    }

    protected override void OnDisposing()
    {
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "manager_dispose", new
            {
                connectionCount = Connections.Count,
            });
        }

        foreach (var (_, cts) in _reconnectCts)
            cts.Dispose();
        _reconnectCts.Clear();
    }
}
