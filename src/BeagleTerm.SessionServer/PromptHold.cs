namespace BeagleTerm.SessionServer;

/// <summary>
/// The word of a terminal's agent that it needs something only the user can do at its prompt: its own <c>needs-input</c> report, or a
/// <c>blocked</c> status (OSC 7501) of a program it ran. The activity state shows such a report until the next output or hook; this stands
/// over the end of the turn, until the user's own next prompt. What the daemon types there (a ping, an answer to a card), an agent's keys and
/// the hooks that tell of a permission dialog neither make one nor end it. It is for whoever would end the terminal
/// (<see cref="Backlog.BacklogCloseRule"/>); the activity state does not read it. Not thread safe: <see cref="ManagedProcess"/> guards it.
/// </summary>
internal sealed class PromptHold
{
    /// <param name="Words">What the user is asked to do, as it was said; null when nothing was.</param>
    /// <param name="Program">The status record that made it, which alone takes it back; null for the agent's own report.</param>
    internal sealed record Need(string? Words, DateTime At, StatusName? Program = null);

    /// <summary>Whose status record it is.</summary>
    internal sealed record StatusName(string Id, string? App);

    /// <summary>What is needed now, or null.</summary>
    internal Need? Now { get; private set; }

    /// <summary>The last answering keys since it was said, or since the last prompt, are the user's.</summary>
    private bool _usersKeys;

    /// <summary>The agent reported its state itself: needs-input makes the hold, any other state takes it back.</summary>
    internal void Reported(string state, string? words, DateTime at)
    {
        if (state == ActivityClassifier.NeedsInput) Begin(new(words, at));
        else Now = null;
    }

    /// <summary>
    /// A program's status record changed. The agent's own records follow what it shows on its screen, dialogs included, and make no hold.
    /// </summary>
    internal void Reported(ProgramStatusProtocol.Report report, string? app, DateTime at)
    {
        if (AgentStatusApps.IsAgents(app)) return;
        var name = new StatusName(report.Id ?? "", app);
        if (report.State == ProgramStatusProtocol.Blocked) Begin(new(report.Msg ?? report.Title, at, name));
        else if (Now?.Program == name) Now = null;
    }

    private void Begin(Need need)
    {
        const int most = ManagedProcess.MaxReportedEvidenceChars;
        (Now, _usersKeys) = (need.Words is { Length: > most } words ? need with { Words = words[..most] } : need, false);
    }

    /// <summary>Keys that can answer or send something were typed at the prompt, not into a dialog.</summary>
    internal void Typed(bool byUser) => _usersKeys = byUser;

    /// <summary>
    /// A prompt began a turn. It is the user's when the last keys were: the agent may also go on by itself, or for something typed by the daemon.
    /// </summary>
    internal void Prompted(DateTime at)
    {
        if (_usersKeys && at >= Now?.At) Now = null;
        _usersKeys = false;
    }

    /// <summary>The agent is gone, or its conversation is.</summary>
    internal void Gone() => Now = null;

    /// <summary>As a live upgrade's donor had it.</summary>
    internal void Restore(Need? need) => Now = need;
}
