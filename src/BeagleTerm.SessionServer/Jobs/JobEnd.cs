using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Jobs;

/// <summary>
/// The facts of how a command, a terminal's program or an operation ended, and the one rule that reads the outcome
/// (<see cref="RunOutcome"/>) from them. Whoever saw the end states what it saw; nobody else decides what it means.
/// </summary>
internal sealed record JobEnd(string? Command)
{
    /// <summary>The program's exit code; null when nobody learned it (<see cref="UnknownExit"/> says why).</summary>
    public int? ExitCode { get; init; }

    /// <summary>Why this server did not see it end (it ignored its cancel, its record was evicted, a server before this one cut it off); null when it did.</summary>
    public string? Unseen { get; init; }

    /// <summary>Its owner cancelled it.</summary>
    public bool Cancelled { get; init; }

    /// <summary>It went with the PTY host that held it.</summary>
    public bool LostWithHost { get; init; }

    /// <summary>Its program never started (<see cref="ProgramNeverRan"/>): an exit code is not a program's.</summary>
    public bool NeverRan { get; init; }

    /// <summary>The session server ended it, though not through a cancel (its terminal was closed, or its parent left).</summary>
    public bool Stopped { get; init; }

    /// <summary>Why <see cref="ExitCode"/> is not known, where there is more to say than that (<see cref="ManagedProcess.UnknownExitCause"/>).</summary>
    public string? UnknownExit { get; init; }

    /// <summary>
    /// It ran under tman, which leaves with 75, 124, 125, 126 or 127 itself where it gave up waiting, ended the run at a limit or could
    /// not start it. The program can leave with each of them too, and the number does not say whose it is.
    /// </summary>
    public bool UnderTman { get; init; }

    /// <summary>Whether a program as it was started is tman, with the command behind it.</summary>
    public static bool IsTman(string? program) => string.Equals(ActivityClassifier.ProgramName(program), "tman", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What nobody saw is not known; a cancel is its owner's; what was lost with its PTY host, or never started, is the
    /// machinery's fault; otherwise its exit decides.
    /// </summary>
    public RunOutcome Outcome => this switch
    {
        { Unseen: { } why } => new(RunOutcome.Unknown, why),
        { Cancelled: true } => new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner),
        { LostWithHost: true } => new(RunOutcome.InfraFailed, "lost"),
        { NeverRan: true } => new(RunOutcome.InfraFailed, ProgramNeverRan.Cause),
        { ExitCode: null } => new(RunOutcome.Unknown, UnknownExit ?? RunOutcome.ExitUnknown),
        { UnderTman: true, ExitCode: 75 or (>= 124 and <= 127) } => new(RunOutcome.Unknown, $"exit-{ExitCode}"),
        { Stopped: true } => RunOutcome.FromStoppedExit(ExitCode, Command),
        _ => RunOutcome.FromExit(ExitCode, Command),
    };
}
