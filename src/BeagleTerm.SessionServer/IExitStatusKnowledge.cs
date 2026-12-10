namespace BeagleTerm.SessionServer;

/// <summary>
/// A terminal connection that can end without its exit status being learnable: a terminal adopted in a
/// live upgrade (this daemon is not the child's parent, so <c>waitpid</c> answers <c>ECHILD</c>), or a
/// pty host that vanished before reporting. Its <see cref="Porta.Pty.IPtyConnection.ExitCode"/> is then a
/// placeholder (-1), and <c>process.exited</c> says so with <c>exitCodeKnown: false</c> rather than passing
/// the placeholder off as the program's code. A connection that is not one of these always knows.
/// </summary>
internal interface IExitStatusKnowledge
{
    /// <summary>False when the exit code reported is a placeholder, not the program's own.</summary>
    bool ExitCodeKnown { get; }
}
