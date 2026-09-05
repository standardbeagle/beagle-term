namespace BeagleTerm.Utilities;

/// <summary>
/// Asked before a connect replaces a session server that is currently SERVING.
///
/// <para>
/// A redeploy restarts the daemon, and everything the daemon holds lives only in its memory:
/// live PTY sessions, running agent chats, the processes behind them. Restarting it ends all of
/// that. The connect path cannot tell whether the user would rather keep what is running than
/// have the newer build, so it has to ask instead of deciding.
/// </para>
/// <para>
/// Note the asymmetry with a daemon that is merely DOWN: that one can be replaced freely, and is
/// not routed through here at all. The question exists for
/// <see cref="DeploymentDecision.ReplacesRunningServer"/> alone.
/// </para>
/// </summary>
public interface IServerReplacementConfirmer
{
    /// <summary>
    /// Whether to restart the running server on <paramref name="connectionKey"/> onto a new build.
    /// Returning false leaves the running daemon alone; the caller then attaches to it as-is,
    /// which means talking to the OLDER build rather than failing the connect.
    /// </summary>
    Task<bool> ConfirmReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct);
}

/// <summary>
/// Which question is being asked. Three different ones reach
/// <see cref="IServerReplacementConfirmer.ConfirmReplaceAsync"/>, and an answer to one is NOT an
/// answer to another: a confirmer that remembers answers must key on this as well as the
/// connection key. Approving a version upgrade for a host silently pre-approved killing that
/// host's daemon on any unrecognised health reply for as long as the answer was cached — the
/// destructive act the second gate exists to guard — and a "no" to the upgrade silently answered
/// the health question, so a wedged daemon was never offered for restart.
/// </summary>
public enum ServerReplacementQuestion
{
    /// <summary>"A newer build exists — may I replace the running server?"</summary>
    VersionMismatch = 0,

    /// <summary>
    /// "The daemon answered with a health shape I do not recognise — may I kill it by PID?"
    /// </summary>
    UnrecognizedHealth = 1,

    /// <summary>
    /// "The daemon's socket answers but our relay to it keeps dying — may I restart it?"
    ///
    /// <para>Its own question, not a variant of the other two: the daemon is alive and its version
    /// may be the one we want, so neither of those gates fires, yet nothing can be done with it.
    /// Folding it into either would mean an answer given about a version upgrade decided whether a
    /// working daemon gets killed for a transport fault.</para>
    /// </summary>
    UnreachableRelay = 2,
}

/// <summary>What the user needs in order to answer the question.</summary>
/// <param name="LocalVersion">Version hash of the build that would be deployed.</param>
/// <param name="RemoteVersion">Version hash the running daemon was started from, if known.</param>
/// <param name="Question">
/// Which confirmation this is. Defaults to <see cref="ServerReplacementQuestion.VersionMismatch"/>,
/// the deploy question that owns the version fields.
/// </param>
public readonly record struct ServerReplacementContext(
    string? LocalVersion,
    string? RemoteVersion,
    ServerReplacementQuestion Question = ServerReplacementQuestion.VersionMismatch);

/// <summary>
/// The default when nobody has wired a UI to ask through.
///
/// <para>
/// Refuses, so the running daemon is kept and the caller attaches to it as-is. An unanswerable
/// question must not default to destroying sessions — a default of "yes" in front of a real user
/// is exactly the silent restart this whole path exists to prevent. Headless callers that WANT
/// the historical auto-approve (a fixture that must always run the newest build) assign
/// <see cref="AllowServerReplacement.Instance"/> explicitly, which is a decision on the record
/// rather than a default nobody chose.
/// </para>
/// </summary>
public sealed class RefuseServerReplacement : IServerReplacementConfirmer
{
    public static readonly RefuseServerReplacement Instance = new();

    /// <summary>
    /// Always NO: the running daemon is kept and the caller attaches to it as-is. This is what a
    /// connection manager hands out when nobody has wired a confirmer — the GUI assigns one that
    /// asks — because an unanswerable question must not default to destroying sessions.
    /// </summary>
    public Task<bool> ConfirmReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct)
        => Task.FromResult(false);
}

public sealed class AllowServerReplacement : IServerReplacementConfirmer
{
    public static readonly AllowServerReplacement Instance = new();

    public Task<bool> ConfirmReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct)
        => Task.FromResult(true);
}
