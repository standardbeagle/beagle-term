namespace BeagleTerm.Acp;

/// <summary>
/// Where an agent's <c>terminal/*</c> requests run (the ACP client terminal capability). The
/// <see cref="AcpService"/> advertises <c>clientCapabilities.terminal</c> only when it has one, so
/// an agent asks only a client that can actually run its commands where the user can see them.
///
/// <para>
/// The session server supplies it (<c>AcpTerminalHost</c>): each terminal is a daemon PTY process
/// on the chat's host, started in the agent's own directory, which the chat renders as a live
/// terminal block and which outlives a GUI reload like every other PTY. The GUI's in-process
/// fallback channel has none and so does not advertise the capability — a terminal there would die
/// with the GUI, which is the lifetime the bridge exists to avoid.
/// </para>
/// <para>
/// Every call names the chat it is for (<paramref name="chatId"/>, <see cref="AcpService"/>'s own
/// session id). A terminal id is answered only for the chat that created it: one agent cannot read,
/// kill or release another chat's terminals by guessing an id.
/// </para>
/// </summary>
public interface IAcpTerminalHost
{
    /// <summary>Starts the command and returns its terminal id at once (the command runs on).</summary>
    Task<string> CreateAsync(string chatId, AcpTerminalSpec spec, CancellationToken ct);

    /// <summary>The output so far (bounded by the terminal's byte limit), and the exit status once it has exited.</summary>
    AcpTerminalOutput Output(string chatId, string terminalId);

    /// <summary>Waits for the command to exit. Released terminals and a closed chat end the wait.</summary>
    Task<AcpTerminalExit> WaitForExitAsync(string chatId, string terminalId, CancellationToken ct);

    /// <summary>Ends the command. The terminal stays valid: its output and exit status remain readable.</summary>
    Task KillAsync(string chatId, string terminalId, CancellationToken ct);

    /// <summary>Ends the command if it still runs and forgets the id. What the chat shows of it stays.</summary>
    Task ReleaseAsync(string chatId, string terminalId, CancellationToken ct);

    /// <summary>
    /// Releases every terminal the chat still holds — its agent exited or the chat was closed, and
    /// nothing is left to release them. Never throws.
    /// </summary>
    Task ReleaseAllAsync(string chatId);

    /// <summary>Whether the chat has a terminal whose command is still running (the chat counts as working).</summary>
    bool HasRunning(string chatId);
}

/// <summary>A <c>terminal/create</c>, validated: what to run, where, with what, and how much output to keep.</summary>
public sealed record AcpTerminalSpec(
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env,
    string Cwd,
    long OutputByteLimit);

/// <summary>The <c>terminal/output</c> answer.</summary>
public sealed record AcpTerminalOutput(string Output, bool Truncated, AcpTerminalExit? ExitStatus);

/// <summary>How a terminal's command ended: a code, or the signal that ended it (either may be null).</summary>
public sealed record AcpTerminalExit(int? ExitCode, string? Signal);
