namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE decision behind the command bar's "Last cd failed. Start it here anyway?" question: a program is being
/// started from the bar (a line the daemon routed to a terminal — <c>claude</c>, <c>agy</c>, <c>vim</c> — or an agent
/// chat's launch) right after a folder change that left the shell where it was. The user who typed
/// <c>cd ../personal/story</c> (a wrong path), missed the error and then typed <c>claude</c> got an agent in the wrong
/// project; the bar now asks first.
///
/// <para>One instance per session manager (<see cref="SessionManagerInstance.LaunchGuard"/>). It holds the latest
/// command started on the session and, when that command was a failed folder change
/// (<see cref="CommandFailureVerdict.FailedFolderChange"/>), where the shell still is. Anything that starts on the
/// session afterwards — another command, a launch — ends it, the same rule as the bar's warning (it clears when the
/// next command starts). A question the user cancels starts nothing, so it keeps it and the next launch asks again.</para>
///
/// <para>Only right after a failed folder change, never otherwise: a plain failed command, a cancel, a <c>cd</c> that
/// moved, or a launch with nothing before it asks nothing. The answer is not blocking — the window's default is Start
/// — and a launch the user confirmed (<c>launchConfirmed</c>) is never asked again.</para>
/// </summary>
internal sealed class LaunchAfterFailedCd
{
    /// <summary>A failed folder change: the verb typed (<c>cd</c>, <c>Set-Location</c>, …) and where the shell still is.</summary>
    internal sealed record FailedFolderChange(string ExecutionId, string Verb, string Cwd);

    private readonly object _gate = new();
    private string? _latest;
    private FailedFolderChange? _failed;

    /// <summary>The failed folder change the next launch is asked about, or null.</summary>
    public FailedFolderChange? Current
    {
        get { lock (_gate) return _failed; }
    }

    /// <summary>
    /// A command was accepted on the session (<paramref name="executionId"/>), or a program was launched from the bar
    /// (null: it has no execution here). Either is the session's latest command, so what came before is no longer
    /// "right before" anything.
    /// </summary>
    public void Started(string? executionId)
    {
        lock (_gate)
        {
            _latest = executionId;
            _failed = null;
        }
    }

    /// <summary>
    /// A command settled. Kept only when it is still the session's latest command and it was a failed folder change
    /// (<paramref name="verb"/> non-null); a command typed after it has already started, so its late verdict is not
    /// what the next launch follows.
    /// </summary>
    public void Settled(string executionId, string? verb, string? cwd)
    {
        lock (_gate)
        {
            if (!string.Equals(_latest, executionId, StringComparison.Ordinal)) return;
            _failed = verb is not null && !string.IsNullOrEmpty(cwd) ? new FailedFolderChange(executionId, verb, cwd) : null;
        }
    }

    /// <summary>
    /// What a launch's reply carries as <c>confirm</c> when the user must be asked first, else null:
    /// <c>{ reason: "after-failed-cd", verb, cwd }</c>. No command text (the secrets SPEC): the window names the program
    /// from the line it already shows.
    /// </summary>
    public static object? Decide(FailedFolderChange? last, bool confirmed)
        => confirmed || last is null ? null : new { reason = Reason, verb = last.Verb, cwd = last.Cwd };

    /// <summary>The only reason a launch is asked about today.</summary>
    internal const string Reason = "after-failed-cd";
}
