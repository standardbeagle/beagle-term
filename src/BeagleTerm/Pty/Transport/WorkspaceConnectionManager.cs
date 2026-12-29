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
    Disconnected,
    /// <summary>The local SSH config uses something this client cannot apply.</summary>
    ConfigInvalid,
    /// <summary>
    /// An attach-only connect (<see cref="RemoteConnectPolicy.AttachOnly"/>) found no session server
    /// running for this instance, and is not allowed to start one.
    /// </summary>
    DaemonNotRunning,
    /// <summary>
    /// The host's session database was written by a newer BeagleTerm than this one, so this build's
    /// session server cannot start there. Retrying or replacing the server will not help; updating
    /// this app will.
    /// </summary>
    ServerDataNewer,
    /// <summary>
    /// The user disconnected this host and has not come back to it. A connect nobody asked for —
    /// a tab's rebind after its daemon went away, a retry — is refused rather than quietly
    /// bringing the connection back; Reconnect, or the user opening something there, lifts it.
    /// </summary>
    DetachedByUser,
    /// <summary>WSL is not installed or not enabled on this computer.</summary>
    WslNotInstalled,
    /// <summary><c>wsl.exe</c> did not answer: the WSL service is hung (see <see cref="BeagleTerm.Utilities.WslHealth"/>).</summary>
    WslNotResponding,
    /// <summary><c>wsl.exe</c> answered with a WSL error code.</summary>
    WslServiceError,
    /// <summary>The WSL distribution the tab names is not installed.</summary>
    WslDistroMissing,
    /// <summary>The host answered the TCP connect with a refusal: nothing listens on that port.</summary>
    ConnectionRefused,
    /// <summary>The host name did not resolve.</summary>
    HostNotFound,
    /// <summary>The host's key is not one this computer trusts — it changed, or was never accepted.</summary>
    HostKeyNotTrusted,
    /// <summary>
    /// The host answers, and lacks something the session server needs to run
    /// (<see cref="ConnectionFailedException.Setup"/> says what, and the command that fixes it).
    /// </summary>
    HostSetupNeeded,
    /// <summary>
    /// The session server cannot open its database on the host: another program holds it, or its folder or disk refuses
    /// writes. It passes when that is cleared there, so the connect is tried again like any other.
    /// </summary>
    ServerDataUnavailable,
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
        string? host = null,
        string? hint = null)
        : this(UserMessage(reason, stage, host, hint), reason, detail, inner, stage)
    {
    }

    /// <summary>What the host needs, for <see cref="ConnectionFailureReason.HostSetupNeeded"/>; null otherwise.</summary>
    public HostSetupProblem? Setup { get; private init; }

    /// <summary>The host answers and cannot run the session server: says what is missing and the exact way out.</summary>
    public static ConnectionFailedException HostSetupNeeded(
        HostSetupProblem setup, string? detail, string? stage = null, string? host = null) =>
        new(setup.Sentence(string.IsNullOrEmpty(host) ? "The host" : host), ConnectionFailureReason.HostSetupNeeded,
            detail, inner: null, stage) { Setup = setup };

    private ConnectionFailedException(string message, ConnectionFailureReason reason, string? detail,
        Exception? inner, string? stage)
        : base(message, inner)
    {
        Reason = reason;
        Stage = stage;
        Detail = detail;
    }

    /// <summary>
    /// The local SSH config uses a directive this client cannot apply. The message names the
    /// directive and the file — the two things the user has to change — and nothing else, and both
    /// are checked before they go in: the directive must be a bare keyword, the file a rooted local
    /// path (the user's own config on this machine, never anything from a host). Either one that
    /// fails the check is left out rather than echoed.
    /// </summary>
    public static ConnectionFailedException SshConfigUnsupported(
        string? directive, string? file, Exception? inner = null, string? stage = null, string? host = null)
    {
        var safeDirective = directive is { Length: > 0 and <= 40 }
            && System.Text.RegularExpressions.Regex.IsMatch(directive, "^[A-Za-z][A-Za-z0-9]*$")
            ? directive : null;
        var safeFile = file is { Length: > 0 and <= 400 } && Path.IsPathRooted(file)
            && file.IndexOfAny(['\r', '\n', '\0']) < 0
            ? file : null;

        var phrase = "the SSH config uses "
            + (safeDirective is null ? "a directive" : $"'{safeDirective}'")
            + (safeFile is null ? "" : $" in {safeFile}")
            + " that BeagleTerm cannot apply";
        return new ConnectionFailedException(
            Compose(phrase, stage, host), ConnectionFailureReason.ConfigInvalid,
            detail: $"Unsupported SSH config ({directive ?? "?"} in {file ?? "?"}): {inner?.Message}",
            inner, stage);
    }

    /// <summary>
    /// Recognises a session server that would not start because the host's session database is
    /// from a newer BeagleTerm (<see cref="BeagleTerm.Store.SessionStoreSchemaTooNewException"/>
    /// in its startup output, anywhere in <paramref name="ex"/>'s chain), and says so: which
    /// versions, and that updating this app is the fix. Null for any other failure.
    /// </summary>
    /// <remarks>
    /// Without this the failure read "the session server did not start on the host", which sent
    /// the user to Replace — the one action that cannot work, since it starts this same build.
    /// Only the two parsed integers reach the message; the startup output stays in the detail.
    /// </remarks>
    public static ConnectionFailedException? ServerDataNewer(
        Exception ex, string? stage = null, string? host = null)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is BeagleTerm.Store.SessionStoreSchemaTooNewException typed)
                return ServerDataNewer(typed.StoredVersion, typed.SupportedVersion, ex, stage, host);
            if (BeagleTerm.Store.SessionStoreSchemaTooNewException.TryParse(e.Message, out var stored, out var supported))
                return ServerDataNewer(stored, supported, ex, stage, host);
        }
        return null;
    }

    private static ConnectionFailedException ServerDataNewer(
        int stored, int supported, Exception inner, string? stage, string? host)
    {
        var on = string.IsNullOrEmpty(host) ? "the host" : host;
        var message =
            $"{on} has session data from a newer BeagleTerm (database version {stored}; this app " +
            $"supports {supported}), so this app's session server cannot run there. Update BeagleTerm " +
            "on this computer to connect.";
        return new ConnectionFailedException(message, ConnectionFailureReason.ServerDataNewer,
            detail: $"Session server refused the host's database (schema {stored} > {supported}): {inner.Message}",
            inner, stage);
    }

    /// <summary>
    /// What a session server that would not start said about its database on the host: from a newer build
    /// (<see cref="ServerDataNewer(Exception, string?, string?)"/>), or not to be opened now. Null for any other failure. Only
    /// the named cause is taken from the host's text.
    /// </summary>
    public static ConnectionFailedException? ServerData(Exception ex, string? stage = null, string? host = null)
    {
        if (ServerDataNewer(ex, stage, host) is { } newer) return newer;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (!BeagleTerm.Store.StoreUnavailableException.TryParse(e.Message, out var cause)) continue;
            var on = string.IsNullOrEmpty(host) ? "the host" : host;
            var why = cause switch
            {
                BeagleTerm.Store.StoreFaultCause.Locked => "another program there is using the file with your desktops. Close that program; "
                    + "backup, sync and security programs are the usual ones",
                BeagleTerm.Store.StoreFaultCause.NotWritable => "your user may not write to the folder your desktops are kept in. Allow that on the host",
                BeagleTerm.Store.StoreFaultCause.DiskFull => "the disk your desktops are kept on is full. Free some space on the host",
                BeagleTerm.Store.StoreFaultCause.Damaged => "the file with your desktops is damaged and another BeagleTerm there still uses it. Close that one",
                _ => "the file with your desktops can't be read. The session server's log on the host says why",
            };
            return new ConnectionFailedException($"BeagleTerm can't start on {on}: {why}. Nothing in the file was changed.",
                ConnectionFailureReason.ServerDataUnavailable, detail: $"Session server can't open the host's database ({cause}): {ex.Message}", ex, stage);
        }
        return null;
    }

    /// <summary>
    /// A connect that ran into an unusable WSL: the message is <see cref="BeagleTerm.Utilities.WslHealthReport.UserMessage"/>
    /// — composed from the state, a validated code and the distro the client named — so it is as safe to forward as
    /// every other message of this type. Null for a usable report.
    /// </summary>
    public static ConnectionFailedException? ForWsl(BeagleTerm.Utilities.WslHealthReport report, string? stage = null,
        string? host = null, Exception? inner = null)
    {
        if (report.IsUsable || report.UserMessage is not { } sentence) return null;
        var reason = report.State switch
        {
            BeagleTerm.Utilities.WslHealthState.NotInstalled => ConnectionFailureReason.WslNotInstalled,
            BeagleTerm.Utilities.WslHealthState.NotResponding => ConnectionFailureReason.WslNotResponding,
            BeagleTerm.Utilities.WslHealthState.DistroMissing => ConnectionFailureReason.WslDistroMissing,
            BeagleTerm.Utilities.WslHealthState.NoDistros => ConnectionFailureReason.WslDistroMissing,
            _ => ConnectionFailureReason.WslServiceError,
        };
        // The host is not repeated: every surface already shows which host the message is about.
        return new ConnectionFailedException(sentence, reason,
            detail: $"WSL {report.Wire} ({host ?? "default"}) after {report.Elapsed.TotalSeconds:0.0}s: {report.Detail}", inner, stage);
    }

    /// <summary>
    /// The user-facing message for a reason. Fixed phrases only: the stage and host are the two
    /// pieces of context the client itself supplied (it asked to connect to that host), nothing
    /// from the transport's internals is interpolated.
    /// </summary>
    public static string UserMessage(ConnectionFailureReason reason, string? stage = null, string? host = null, string? hint = null)
    {
        var phrase = reason switch
        {
            ConnectionFailureReason.Timeout => "the connection timed out",
            ConnectionFailureReason.Cancelled => "the connection was cancelled",
            ConnectionFailureReason.AuthFailed => "authentication failed",
            ConnectionFailureReason.HostUnreachable => "the host could not be reached (no answer: it is down, or the network or VPN that reaches it is)",
            ConnectionFailureReason.BootstrapFailed => "the session server could not be set up on the host",
            ConnectionFailureReason.ProbeFailed => "the host could not be inspected",
            ConnectionFailureReason.UploadFailed => "the session server could not be uploaded to the host",
            ConnectionFailureReason.DeployFailed => "the session server could not be deployed on the host",
            ConnectionFailureReason.DaemonStartFailed => "the session server did not start on the host",
            ConnectionFailureReason.BridgeFailed => "the session server did not answer over the bridge",
            ConnectionFailureReason.Disconnected => "the connection was lost",
            ConnectionFailureReason.ConfigInvalid => "the SSH config could not be applied",
            ConnectionFailureReason.DaemonNotRunning => "no session server is running on the host",
            ConnectionFailureReason.ServerDataNewer => "the host has session data from a newer BeagleTerm; update this app",
            ConnectionFailureReason.ServerDataUnavailable => "the session server can't open the file with your desktops on the host",
            ConnectionFailureReason.DetachedByUser => "you disconnected this host; reconnect it to use it again",
            ConnectionFailureReason.WslNotInstalled => "WSL is not installed on this computer",
            ConnectionFailureReason.WslNotResponding => "WSL isn't responding (wsl.exe did not answer); restart the WSL service or reboot",
            ConnectionFailureReason.WslServiceError => "WSL reported a service error; run 'wsl --status' to see it",
            ConnectionFailureReason.WslDistroMissing => "that WSL distribution is not installed",
            ConnectionFailureReason.ConnectionRefused => "the host refused the connection (nothing is listening on that port — check the port, or that sshd is running)",
            ConnectionFailureReason.HostNotFound => "the host name could not be resolved (check the name, DNS, or the VPN that reaches it)",
            ConnectionFailureReason.HostKeyNotTrusted => "the host's key is not trusted — it changed or was never accepted; verify it, then update known_hosts",
            ConnectionFailureReason.HostSetupNeeded => "the host lacks something the session server needs",
            _ => "the connection failed",
        };

        if (!string.IsNullOrEmpty(hint)) phrase += " (" + hint + ")";
        return Compose(phrase, stage, host);
    }

    private static string Compose(string phrase, string? stage, string? host)
    {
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
            EmitFailure(onState, connectionKey, ex,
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
            EmitFailure(onState, connectionKey, ex,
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
        bool callerCancelled)
    {
        var reason = ClassifyException(ex, callerCancelled);
        // The state event is forwarded to the frontend as-is (EventBridge), so the error text
        // is bound by the same allowlist as a reply: a raw transport message here carried
        // command lines and paths around the scrub.
        onState(new ConnectionStateChangedEventArgs(
            connectionKey, ConnectionStateKind.Failed,
            error: App.ErrorSanitizer.ForClient(ex),
            failureReason: reason,
            setup: (ex as ConnectionFailedException)?.Setup));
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

    /// <summary>What the host needs, when <see cref="FailureReason"/> is <see cref="ConnectionFailureReason.HostSetupNeeded"/>.</summary>
    public HostSetupProblem? Setup { get; }

    /// <summary>
    /// The host outlasted the reconnect ramp and is being probed until it is back (<see cref="ConnectionStateKind.Reconnecting"/>
    /// only). <see cref="FailureReason"/> then says why the last probe did not connect.
    /// </summary>
    public bool Away { get; }

    /// <summary>When the connection dropped, for an <see cref="Away"/> host; null when not known.</summary>
    public DateTimeOffset? LastSeen { get; }

    /// <summary>The user's own disconnect this reports (<see cref="ISessionBridgeManager.Disconnect"/>); null for any other state.</summary>
    public string? DisconnectId { get; }

    public ConnectionStateChangedEventArgs(
        string connectionKey,
        ConnectionStateKind state,
        int? attempt = null,
        int? maxAttempts = null,
        string? error = null,
        ConnectionFailureReason? failureReason = null,
        string? stage = null,
        string? stageMessage = null,
        HostSetupProblem? setup = null,
        bool away = false,
        DateTimeOffset? lastSeen = null,
        string? disconnectId = null)
    {
        DisconnectId = disconnectId;
        Away = away;
        LastSeen = lastSeen;
        Setup = setup;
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

    // The reconnect loop's cancel registry (CancelReconnect, Disconnect) lives in the base and
    // serves both transports. What stays SSH-only is the manual RESTART (TriggerReconnect).

    // SSH-only: TriggerReconnect can be invoked for a key whose connection is already gone,
    // so the last-known-good config has to be remembered.
    private readonly ConcurrentDictionary<string, WorkspaceTransportConfig> _lastConfigs = new();

    /// <summary>
    /// Gets the singleton instance.
    /// </summary>
    public static WorkspaceConnectionManager Default => Instance.Value;

    /// <summary>
    /// Set this to provide passwords for SSH connections requiring interactive auth: given a
    /// connection's host, it returns that connection's provider, so every question it asks names
    /// the host (<see cref="CredentialHost"/>). The token is the connection's credential-prompt
    /// budget, so an expired prompt is dismissed, not abandoned. SSH-only: WSL has no interactive
    /// auth step.
    /// </summary>
    public Func<CredentialHost, Func<string, CancellationToken, Task<string>>>? PasswordProviderFor { get; set; }

    /// <summary>
    /// The per-host prompt that can offer "Remember this password" (<see cref="SshLoginPasswords"/>).
    /// Set beside <see cref="PasswordProviderFor"/> by the window; null offers nothing to remember.
    /// </summary>
    internal Func<CredentialHost, Func<CredentialQuestion, CancellationToken, Task<CredentialAnswer>>>? QuestionProviderFor { get; set; }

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

    // --- Base hooks: identity + construction --------------------------------

    protected override string BuildKey(WorkspaceTransportConfig config) => config.ConnectionKey!;

    /// <summary>One for all SSH hosts: the setting is the window's.</summary>
    internal CompressedOutputWish CompressedOutput { get; } = new();

    protected override WorkspaceConnection CreateConnection(string key, WorkspaceTransportConfig config)
    {
        var connection = new WorkspaceConnection(config) { CompressedOutput = CompressedOutput };
        connection.ReplacementConfirmer = EffectiveReplacementConfirmer;
        var provider = PasswordProviderFor?.Invoke(new CredentialHost(key, config.HostLabel));
        connection.CancellablePasswordProvider = provider is null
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
                return await provider(host, ct).ConfigureAwait(false);
            };
        connection.QuestionProvider = QuestionProviderFor?.Invoke(new CredentialHost(key, config.HostLabel));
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
        => HostForTest is { } host ? connection.ConnectForTestAsync(() => host(connection, ct), progress) : connection.ConnectAsync(ct, progress);

    /// <summary>Test seam: what a host does with a connect, in place of dialling one. Null in the product.</summary>
    internal Func<WorkspaceConnection, CancellationToken, Task>? HostForTest { get; set; }

    /// <summary>Test seam: whether <see cref="TriggerReconnect"/> would restart <paramref name="key"/> by itself.</summary>
    internal bool RemembersConfig(string key) => _lastConfigs.ContainsKey(key);

    protected override bool IsConnected(WorkspaceConnection connection)
        => connection.State == WorkspaceConnectionState.Connected;

    protected override WorkspaceTransportConfig GetConfig(WorkspaceConnection connection)
        => connection.Config;

    /// <summary>
    /// A request that names a policy (key file, password-only) is served only by a connection made
    /// under that policy. A request that names none — the default agent with no identity files, as
    /// a bare URI parses — states no preference and joins whatever is open. The key-file/password
    /// pair from the same user and host used to share one connection, the second silently running
    /// on the first's credentials.
    /// </summary>
    protected override string? FindReuseConflict(WorkspaceTransportConfig live, WorkspaceTransportConfig requested)
        => AuthPolicyConflict(live, requested);

    internal static string? AuthPolicyConflict(WorkspaceTransportConfig live, WorkspaceTransportConfig requested)
    {
        if (requested.AuthMethod == SshAuthMethod.Agent && requested.IdentityFiles is not { Count: > 0 })
            return null;

        static HashSet<string> Files(WorkspaceTransportConfig c)
            => new(c.IdentityFiles ?? [], StringComparer.OrdinalIgnoreCase);

        if (requested.AuthMethod == live.AuthMethod && Files(requested).SetEquals(Files(live)))
            return null;

        static string Describe(WorkspaceTransportConfig c) => c.AuthMethod switch
        {
            SshAuthMethod.KeyFile => "a key file",
            SshAuthMethod.Password => "password authentication",
            _ => "the SSH agent",
        };

        return $"A connection to {requested.HostLabel} is already open using {Describe(live)}; " +
               $"disconnect it before connecting with {Describe(requested)}.";
    }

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
            RaiseConnectionStateChanged(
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
        RaiseConnectionStateChanged(e);
    }

    protected override void OnConnectionEstablished(string key, WorkspaceTransportConfig config,
        WorkspaceConnection connection)
        => _lastConfigs[key] = config;

    protected override void OnBootstrapFailed(string key, WorkspaceTransportConfig config, Exception ex)
        => BootstrapFailed?.Invoke(this, new WorkspaceBootstrapFailedEventArgs(key, config, ex));

    // --- Public API ---------------------------------------------------------

    /// <summary>
    /// Tries to get an existing connected connection by key, without creating a new one.
    /// Returns true if a connected connection exists for the key. "Connected" is the base's
    /// <c>IsUsable</c>, the same test every
    /// other hand-out applies: on the state enum alone, a bridge that closed an instant before the
    /// state transition was handed to a caller whose next request then threw.
    /// </summary>
    public bool TryGetConnection(string connectionKey,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkspaceConnection? connection)
    {
        if (Connections.TryGetValue(connectionKey, out var existing) && IsUsable(existing))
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

    /// <summary>A disconnect forgets how the host was reached, so nothing can restart its loop behind the user.</summary>
    protected override void OnDisconnectedByUser(string connectionKey) => _lastConfigs.TryRemove(connectionKey, out _);

    protected override bool ReportsDisconnectOfAnyKey => true;

    // CancelReconnect and Disconnect are the base's: they serve WSL as well.

    /// <summary>
    /// Triggers a manual reconnect for the given connection key.
    /// Cancels any existing reconnect loop, resets backoff, and starts a fresh attempt.
    /// Returns false if no config is known for the key.
    /// </summary>
    public override bool TriggerReconnect(string connectionKey)
    {
        if (IsDisposed) return false;

        // The user's Reconnect is what lifts their Disconnect (see IsDetachedByUser).
        ReleaseUserDetach(connectionKey);

        if (!_lastConfigs.TryGetValue(connectionKey, out var config) || config is null)
        {
            // Nothing can replace the loop, so cancelling it is giving up — terminal for its
            // waiters, and reported as such.
            CancelReconnectLoop(connectionKey, LoopCancel.GaveUp);
            return false;
        }

        // Remove stale connection if present
        if (Connections.TryRemove(connectionKey, out var stale))
        {
            stale.Disconnected -= OnConnectionDisconnected;
            stale.Dispose();
        }

        // A fresh loop REPLACES whatever is running: the old one is SUPERSEDED, not failed — the
        // new one owns this key's outcome, and a Failed from the old one reported every terminal
        // on the host as lost while this reconnect went on to succeed. Through StartReconnect, the
        // one place a loop is published and made cancellable: building the loop here by hand let
        // a drop-started loop survive beside this one with only one of them cancellable.
        return StartReconnect(connectionKey, config, supersede: true);
    }

    // --- Base hooks: disconnect → reconnect ---------------------------------

    // OnConnectionDropped is NOT overridden: disposing a dropped connection is the base class's
    // default now, because no transport wants anything else and WSL silently inherited a no-op
    // for as long as this was an SSH-only override. See RemoteConnectionManagerBase for the
    // hang-forever consequence.

    protected override void OnBeforeReconnect(string key, WorkspaceConnection connection)
        => RaiseConnectionStateChanged(
            new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Disconnected));

    // CreateReconnectCts / OnReconnectLoopEnded / IsReconnectSuperseded / IsReconnectAbandoned are
    // the base's: the loop's cancel registry serves both transports.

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

    protected override ConnectionStateChangedEventArgs? MapReconnectAttemptState(
        ConnectionStateChangedEventArgs e, string key, int attempt)
        => RemapReconnectAttemptState(e, key, attempt);

    protected override void OnReconnectAttemptPublished(
        string key, WorkspaceTransportConfig config, WorkspaceConnection connection)
        => _lastConfigs[key] = config;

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
    /// SSH's per-attempt state remap for the reconnect loop. Deliberately NOT the base default:
    /// WSL stays lean and reports nothing per attempt beyond the loop's own events.
    ///
    /// Returns null when the event must be swallowed (Connected — the loop fires that itself,
    /// alongside Reconnected/BridgeReconnected), a Reconnecting rewrite when the attempt failed
    /// (so the UI shows "attempt N of 30 failed" rather than a terminal Failed), and the original
    /// event otherwise.
    /// </summary>
    internal static ConnectionStateChangedEventArgs? RemapReconnectAttemptState(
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
    }
}
