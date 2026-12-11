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

    /// <summary>
    /// The same question, with the answer's provenance: a person approved, a person declined, or
    /// nobody answered at all (the prompt timed out, no UI was wired, the connect was cancelled).
    /// Both non-approvals keep the running daemon, but they are different facts — a timeout
    /// recorded as "declined by user" told the user (and the log) they had chosen an older build
    /// they were never shown, so nothing offered to replace it later. The default derives the
    /// answer from <see cref="ConfirmReplaceAsync"/>, for a confirmer that cannot tell.
    /// </summary>
    async Task<ServerReplacementAnswer> AskReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct)
        => await ConfirmReplaceAsync(connectionKey, context, ct).ConfigureAwait(false)
            ? ServerReplacementAnswer.Approved
            : ServerReplacementAnswer.Declined;

    /// <summary>
    /// Whether a connect that finds a SERVING session server on an older build may skip the question and attach first,
    /// leaving its manager to upgrade it live when the daemon's preview says nothing would be cut off
    /// (<see cref="LiveUpgradePolicy"/>), and to ask — this confirmer, with <see cref="ServerReplacementQuestion.UpgradeImpact"/>
    /// — when something would. True only for a confirmer that can put that question to a person (the GUI's); every
    /// other one keeps its historical answer: a headless auto-approve replaces in the connect, a refusal keeps the server.
    /// </summary>
    bool AutoUpgradesLive => false;

    /// <summary>
    /// The connect that asked has now REPLACED the server on <paramref name="connectionKey"/>: an
    /// approval for <paramref name="question"/> was spent. A confirmer that remembers answers must
    /// forget its approvals for the key here.
    ///
    /// <para>
    /// Two GUIs on different builds sharing a host (and an instance) each see only the OTHER's build
    /// there — their own is a no-op — so a remembered "yes, replace build B" stayed valid from this
    /// side for as long as the cache lived, and the two windows replaced each other's daemon every
    /// few seconds, each time covered by an answer given once. Forgetting only on a version change
    /// could not catch it: from either side the version never changed. Spending the approval on the
    /// replacement does: the next time the other build is back, someone is asked.
    /// </para>
    /// </summary>
    void ReplacementPerformed(string connectionKey, ServerReplacementQuestion question) { }
}

/// <summary>
/// A connection that kept a running session server on a build OTHER than the one this GUI
/// ships (it was not replaced, because nobody approved). Reported to the user with an offer to
/// replace it later, which is a user act, so it is approved for that one connect.
/// </summary>
/// <param name="LocalVersion">The build this GUI would have deployed.</param>
/// <param name="RemoteVersion">The build the kept daemon runs, when known.</param>
/// <param name="Answer">Why it was kept: <see cref="ServerReplacementAnswer.Declined"/> or <see cref="ServerReplacementAnswer.Unanswered"/>;
/// <see cref="ServerReplacementAnswer.Approved"/> when the replacement was approved but the upgrade failed.</param>
/// <param name="UpgradeFailure">
/// Set when the server was kept because the UPGRADE failed (no room to stage it, a payload that did
/// not unpack or did not run, a swap that was rolled back): a user-facing phrase built from fixed
/// text and checked numbers (<c>StagedDeploy.Report.UserPhrase</c>), never host output. The
/// previous server is running; replacing it later retries the upgrade.
/// </param>
/// <param name="LiveUpgradeRefused">
/// The upgrade was to be live only (nothing may be cut off) and the daemon refused the handover at swap time, so the
/// install was put back and the server kept SERVING rather than restarted. The window asks before restarting it.
/// </param>
public sealed record OlderServerNotice(
    string? LocalVersion, string? RemoteVersion, ServerReplacementAnswer Answer, string? UpgradeFailure = null,
    bool LiveUpgradeRefused = false);

/// <summary>Who decided a replace-the-server question, and what.</summary>
public enum ServerReplacementAnswer
{
    /// <summary>A person (or a headless opt-in on the record) approved the replacement.</summary>
    Approved = 0,

    /// <summary>A person chose to keep the running server.</summary>
    Declined = 1,

    /// <summary>
    /// Nobody answered: the question timed out, could not be shown, or the connect was cancelled
    /// while it was up. The running server is kept, as for a decline, but it is not the user's
    /// choice and must not be reported as one — the connection says it is on an OLDER build and
    /// offers to replace it later.
    /// </summary>
    Unanswered = 2,

    /// <summary>
    /// "Replace when idle": keep the running server for now — attach to it — and have its daemon replace it once no
    /// terminal on it is working or waiting for input. Never cuts work short.
    /// </summary>
    ReplaceWhenIdle = 3,

    /// <summary>
    /// "Replace now": attach first, then the daemon warns every terminal, lists them in the window with a countdown the
    /// user can still cancel, and proceeds after its grace. A connect never ends a serving daemon's work unannounced.
    /// </summary>
    ReplaceAfterWarning = 4,

    /// <summary>
    /// Nobody was asked: the confirmer upgrades live automatically (<see cref="IServerReplacementConfirmer.AutoUpgradesLive"/>).
    /// The connect attaches to the running server; its manager then reads the daemon's upgrade preview and upgrades
    /// live, silently, when nothing would be cut off — and asks (<see cref="ServerReplacementQuestion.UpgradeImpact"/>)
    /// when something would.
    /// </summary>
    UpgradeLiveIfNoImpact = 5,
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

    /// <summary>
    /// "Upgrading this server would cut off what is listed — upgrade now, or later?" Asked after the connect attached,
    /// with the daemon's own account of what would restart (<see cref="ServerReplacementContext.Impact"/>): an upgrade
    /// that would cut nothing off is never asked about. Also asked, with <see cref="ServerReplacementContext.Detail"/>,
    /// when a live-only upgrade was refused at swap time and the server was kept running instead of restarted.
    /// </summary>
    UpgradeImpact = 3,
}

/// <summary>What the user needs in order to answer the question.</summary>
/// <param name="LocalVersion">Version hash of the build that would be deployed.</param>
/// <param name="RemoteVersion">Version hash the running daemon was started from, if known.</param>
/// <param name="Question">
/// Which confirmation this is. Defaults to <see cref="ServerReplacementQuestion.VersionMismatch"/>,
/// the deploy question that owns the version fields.
/// </param>
/// <param name="HostLabel">
/// The host's display name, so the question can name it beside its connection key. Not part of
/// what a remembered answer is keyed on: it describes the host, it does not change the question.
/// </param>
/// <param name="Impact">For <see cref="ServerReplacementQuestion.UpgradeImpact"/>: one line per kind of thing the upgrade cuts off (<see cref="UpgradeImpact.Phrases"/>).</param>
/// <param name="RecommendLater">For <see cref="ServerReplacementQuestion.UpgradeImpact"/>: what is cut off is busy, so Later is the recommended answer.</param>
/// <param name="Detail">For <see cref="ServerReplacementQuestion.UpgradeImpact"/>: why the live upgrade did not happen, when it was refused.</param>
public readonly record struct ServerReplacementContext(
    string? LocalVersion,
    string? RemoteVersion,
    ServerReplacementQuestion Question = ServerReplacementQuestion.VersionMismatch,
    string? HostLabel = null,
    IReadOnlyList<string>? Impact = null,
    bool RecommendLater = false,
    string? Detail = null);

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

    /// <summary>Nobody was asked, so nobody declined: <see cref="ServerReplacementAnswer.Unanswered"/>.</summary>
    public Task<ServerReplacementAnswer> AskReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct)
        => Task.FromResult(ServerReplacementAnswer.Unanswered);
}

public sealed class AllowServerReplacement : IServerReplacementConfirmer
{
    public static readonly AllowServerReplacement Instance = new();

    public Task<bool> ConfirmReplaceAsync(
        string connectionKey, ServerReplacementContext context, CancellationToken ct)
        => Task.FromResult(true);
}
