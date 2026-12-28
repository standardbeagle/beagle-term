using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

/// <summary>
/// Turns an exception into a message safe to send to the frontend.
///
/// <para>
/// The dispatcher used to forward <c>ex.Message</c> verbatim from any handler that threw, which
/// is the one place every internal detail — paths, host names, socket addresses, inner RPC
/// text — could reach the wire without anyone choosing to send it. The client gets a stable,
/// generic message plus the exception type (enough to recognise a class of failure in a bug
/// report); the detail goes to the diagnostic log, where it belongs.
/// </para>
///
/// <para>
/// Handlers that catch their own exceptions are bound by the same rule (AGENTS.md security
/// requirement 3), so every <c>Reply</c>/<c>ReplyError</c>/<c>SendError</c>/<c>Send</c> that
/// reports a caught exception goes through <see cref="ForClient"/> rather than
/// <c>ex.Message</c>. <c>HandlerErrorLeakInvariantTests</c> fails the gate on a raw
/// <c>ex.Message</c> inside any of those calls.
/// </para>
///
/// <para>
/// <b>The allowlist is by exception TYPE, not by message.</b> A handful of exceptions exist
/// precisely to carry a message composed for the user — an id the client itself supplied, a
/// connection outcome the transport already classified — and hiding those would turn an
/// actionable failure ("Session 'x' is not registered") into a generic one. Add a type here only
/// when its constructor, not its thrower, controls the message; an <c>InvalidOperationException</c>
/// or <c>IOException</c> can say anything, which is the whole problem.
/// </para>
/// </summary>
internal static class ErrorSanitizer
{
    /// <summary>
    /// Exception types whose <c>Message</c> is composed for the user and safe to forward verbatim.
    /// </summary>
    private static readonly Type[] UserFacingExceptionTypes =
    {
        // Message is "Session '<client-supplied id>' is not registered." — echoes the request.
        typeof(UnknownSessionException),
        // One fixed sentence: the host no longer knows the session the request named.
        typeof(SessionEndedException),
        // Message is "Connection to <connectionKey> timed out after Ns" — the key is the one the
        // client asked to connect to.
        typeof(ConnectionTimeoutException),
        // The config's own sentence: which host the tab reaches for commands only, and what to do instead.
        typeof(HostWorkUnavailableException),
        // Transports raise this only when they have mapped a bootstrap failure to a
        // ConnectionFailureReason and written a user-facing message for it.
        typeof(ConnectionFailedException),
        // What a Claude account switch cannot do, composed by the switcher, or the window's own words
        // for the reason a host names (ClaudeAccountReasons).
        typeof(Capabilities.ClaudeAccountsException),
        // "A connection to <host> is already open using <policy>; ..." — host label and policy
        // names only, composed by the connection manager.
        typeof(ConnectionPolicyConflictException),
        // Composed for the user by the ACP layer on either side of the bridge: the agent's own
        // authentication instructions, the command the user typed and could not be found, a
        // turn already in progress. See the type's remarks for what its message may contain.
        typeof(BeagleTerm.Acp.AcpUserFacingException),
        // The daemon's "session '<id>' not found" — the id is the one the client sent.
        typeof(BeagleTerm.Acp.AgentSessionGoneException),
        // "No session is connected" / "Unknown session" / "Session bridge not available" — fixed
        // strings thrown only by SessionManagerBridgeResolver.
        typeof(BeagleTerm.App.Handlers.SessionRuntimeUnavailableException),
        // Two fixed sentences chosen by the constructor: an imported profile cannot be edited or
        // deleted here, and where to make the change instead.
        typeof(BeagleTerm.Store.ReadOnlyProfileException),
        // Composed by the constructor from a pid and a Windows session number: which local session server holds the
        // socket and why this process will not use it (elevated / unidentifiable). No path, no command line.
        typeof(LocalDaemonHeldElsewhereException),
        typeof(BeagleTerm.Utilities.UnsafeDaemonSocketException),
        // One fixed sentence: BeagleTerm is not running on this computer yet (the attach-only web host waits for it).
        typeof(LocalDaemonNotRunningException),
        // Fixed sentences chosen by LocalServerUnavailableException.From: which part of starting this computer's
        // session server failed and what to do. Only a pid and an exit code (integers) are interpolated.
        typeof(LocalServerUnavailableException),
        // One fixed sentence per TreeDownloadFailure, composed by the constructor from the reason
        // and integers (a limit, a byte count). Never a host's output, never a path.
        typeof(TreeDownloadException),
        // The same for one file: a fixed sentence per FileDownloadFailure with byte counts, or the daemon's own allowlisted
        // refusal. Its constructor is private, so nothing else can be put in it.
        typeof(Transfers.FileDownloadException),
        // The same for a file sent to a host.
        typeof(Transfers.FileUploadException),
        // One fixed sentence: PowerShell came up without its file system, so no session was opened.
        typeof(BuiltInProvidersMissingException),
    };

    /// <summary>
    /// Generic message used for a cancelled or timed-out operation. The framework's own text
    /// ("The operation was canceled.") is safe, but a caller may have thrown one with detail.
    /// </summary>
    private const string CancelledMessage = "The request was cancelled or timed out.";

    public static string ForClient(Exception ex)
    {
        if (IsUserFacing(ex)) return ex.Message;
        if (ex is OperationCanceledException) return CancelledMessage;
        return $"The request failed on the backend ({ex.GetType().Name}). See the diagnostic log for details.";
    }

    /// <summary>
    /// True when <paramref name="ex"/>'s message may be forwarded to the client verbatim.
    /// Exposed so a handler that wants a different generic text can still honour the allowlist.
    /// </summary>
    public static bool IsUserFacing(Exception ex)
    {
        var type = ex.GetType();
        // A plain ArgumentException is how the services reject the CLIENT's own input
        // ("Invalid TransportKind 'x'", "Profile name is required") — the text describes the
        // request, not the host. Exact type only: the derived ArgumentNull/OutOfRange variants
        // name a parameter of OUR code, which is developer-facing and says nothing to a user.
        if (type == typeof(ArgumentException)) return true;
        foreach (var allowed in UserFacingExceptionTypes)
            if (allowed.IsAssignableFrom(type)) return true;
        return false;
    }
}
