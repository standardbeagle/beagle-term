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
    internal sealed record Need(string? Words, DateTime At);

    /// <summary>The agent's own word and a program's are kept apart: neither ends the other.</summary>
    /// <param name="Record">The id of the status record a program's need is in ("" is the root record).</param>
    internal sealed record Needs(Need? Agent, Need? Program = null, string? Record = null)
    {
        internal Need? First => Agent ?? Program;
    }

    private static readonly Needs None = new(null);

    /// <summary>All that is needed now.</summary>
    internal Needs All { get; private set; } = None;

    /// <summary>What is needed now, or null.</summary>
    internal Need? Now => All.First;

    /// <summary>When the user last began a turn at the prompt; null: not that this daemon has seen.</summary>
    internal DateTime? UserPromptAt { get; private set; }

    /// <summary>The last line sent since something was said, or since the last prompt, is the user's.</summary>
    private bool _usersLine;

    /// <summary>
    /// The agent said itself that it needs the user. It has no word that takes this back: hooks may report its working and idle in the same way.
    /// </summary>
    internal void Said(string? words, DateTime at)
    {
        All = All with { Agent = new(Clip(words), at) };
        _usersLine = false;
    }

    /// <summary>
    /// A program's status record changed. The agent's own records follow what it shows on its screen, dialogs included, and make no hold.
    /// </summary>
    /// <param name="app">Whose record it is; for a <c>clear</c>, whose the record of the need was until now.</param>
    internal void Reported(ProgramStatusProtocol.Report report, string? app, DateTime at)
    {
        if (AgentStatusApps.IsAgents(app)) return;
        if (report.State == ProgramStatusProtocol.Blocked)
        {
            All = All with { Program = new(Clip(report.Msg ?? report.Title), at), Record = report.Id ?? "" };
            _usersLine = false;
        }
        else if (All.Record is { } record && (record == (report.Id ?? "") || report.State == ProgramStatusProtocol.Clear && ProgramStatusSet.IsUnder(record, report.Id)))
            All = new(All.Agent);
    }

    private static string? Clip(string? words) =>
        words is { Length: > ManagedProcess.MaxReportedEvidenceChars } ? words[..ManagedProcess.MaxReportedEvidenceChars] : words;

    /// <summary>A line was sent at the prompt, or something typed there by another than the user. Not into a dialog.</summary>
    internal void Typed(bool byUser) => _usersLine = byUser;

    /// <summary>
    /// A prompt began a turn. It is the user's when the last line was: the agent may also go on by itself, or for something typed by the daemon.
    /// </summary>
    internal void Prompted(DateTime at)
    {
        if (_usersLine)
        {
            UserPromptAt = at;
            All = new(Left(All.Agent), Left(All.Program), Left(All.Program) is null ? null : All.Record);
        }
        _usersLine = false;

        Need? Left(Need? need) => need is not null && at < need.At ? need : null; // a hook that lands late
    }

    /// <summary>The agent is gone, or its conversation is.</summary>
    internal void Gone() => All = None;

    /// <summary>As a live upgrade's donor had it.</summary>
    internal void Restore(Needs? needs) => All = needs is null ? None
        : needs with { Agent = Clipped(needs.Agent), Program = Clipped(needs.Program) };

    private static Need? Clipped(Need? need) => need is null ? null : need with { Words = Clip(need.Words) };
}
