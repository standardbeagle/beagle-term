namespace BeagleTerm.Sessions;

/// <summary>
/// Connection transport for a session manager.
/// </summary>
public enum ConnectionKind
{
    Local,
    Ssh,
    Wsl,
    Docker,
    /// <summary>
    /// A PowerShell console whose runspace is on another host, held open over PSRP by this daemon
    /// (<c>psremote://</c>; <c>PsRemoteTransportConfig</c>).
    /// </summary>
    PsRemote,
    /// <summary>Terminals on a host with a stock <c>mosh-server</c>, and nothing else there (<c>mosh://</c>; <c>MoshTransportConfig</c>).</summary>
    Mosh
}

public static class ConnectionKinds
{
    /// <summary>
    /// The session is this daemon's, and what it works on is another computer: its folder, its terminals and its shell are not
    /// here. (A WSL or SSH host has a daemon of its own, for which its sessions are local.)
    /// </summary>
    public static bool IsOnAnotherComputer(this ConnectionKind kind) => kind is ConnectionKind.PsRemote or ConnectionKind.Mosh;

    /// <summary>The same of a kind as a record spells it.</summary>
    public static bool IsOnAnotherComputer(string? kind) =>
        Enum.TryParse<ConnectionKind>(kind, ignoreCase: true, out var known) && known.IsOnAnotherComputer();
}

/// <summary>
/// Lifecycle state of a session manager connection.
/// </summary>
public enum SessionManagerState
{
    Connected,
    Reconnecting,
    Disconnected,
    Failed
}

/// <summary>
/// The kind of process within a session manager.
/// </summary>
public enum ProcessKind
{
    Pty,
    Job,
    Console
}

/// <summary>
/// Lifecycle state of a process. Exited is terminal and irreversible.
/// </summary>
public enum ProcessModelState
{
    Running,
    Backgrounded,
    Exited,
    Detached
}

/// <summary>
/// The kind of data in a history entry.
/// </summary>
public enum HistoryEntryKind
{
    Output,
    Object,
    Error,
    Snapshot,
    System,
    /// <summary>An execution started: <c>Data</c> is the command line as the user typed it.</summary>
    Command,
    /// <summary>An execution finished: <c>Data</c> is its exit code.</summary>
    Complete,
    /// <summary>
    /// A program of an execution was given a terminal (<c>sm.terminal</c>): <c>Data</c> is <c>{ processId }</c>, the
    /// terminal's process. Its output goes to that terminal, never to the timeline, so this entry is what lets a rebuilt
    /// transcript show the terminal inside the command's block while it runs; its last screen is appended as an Output
    /// entry when the terminal's process exits.
    /// </summary>
    Terminal,
    /// <summary>
    /// An execution produced more output rows than the timeline keeps for one execution: <c>Data</c> is
    /// <c>{ kept, dropped? }</c>. Written when the first row is refused (no <c>dropped</c> yet — the command is
    /// still running) and again, with the count, just before its Complete.
    /// </summary>
    Truncated
}

/// <summary>
/// Shell environment configuration extracted once at session manager creation.
/// Contains the detected login shell, PATH from the login shell, and locale.
/// </summary>
public sealed class ShellConfig
{
    /// <summary>
    /// The user's login shell (from $SHELL or /etc/passwd on Unix, resolved executable on Windows).
    /// </summary>
    public required string LoginShell { get; init; }

    /// <summary>
    /// PATH the user's interactive login shell reported (<see cref="BeagleTerm.Utilities.UserShellEnvironment"/>).
    /// Null on Windows or when the shell has not reported; the process PATH is used either way.
    /// </summary>
    public string? ExtractedPath { get; init; }

    /// <summary>
    /// Whether the user's shell reported its environment by the time this session was built.
    /// False on Windows, or while the probe is still running or has failed.
    /// </summary>
    public bool ProfileSourced { get; init; }

    /// <summary>Where the user-shell probe stood when this session was built.</summary>
    public BeagleTerm.Utilities.UserShellEnvironment.Status ShellEnvironmentStatus { get; init; }

    /// <summary>Why the probe failed (fixed text and numbers), when <see cref="ShellEnvironmentStatus"/> is Failed.</summary>
    public string? ShellEnvironmentFailure { get; init; }

    /// <summary>
    /// The $LANG locale from the server environment, or null if not set.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>
    /// Shell version string (e.g., "5.1.16" for bash, "5.9" for zsh).
    /// Null if version detection failed.
    /// </summary>
    public string? ShellVersion { get; init; }
}

/// <summary>
/// A session manager owns a shell connection and its processes.
/// Maps to a single connection (local, SSH, WSL, Docker).
/// </summary>
public sealed class SessionManagerModel
{
    public required string Id { get; init; }
    public required ConnectionKind ConnectionKind { get; init; }
    public string? ConnectionUri { get; init; }
    public required string Cwd { get; set; }
    public Dictionary<string, string> Env { get; init; } = new();
    public required string ShellPath { get; init; }
    public SessionManagerState State { get; set; } = SessionManagerState.Connected;
}

/// <summary>
/// A process running within a session manager (PTY, background job, or console).
/// </summary>
public sealed class ProcessModel
{
    public required string Id { get; init; }
    public required string SessionManagerId { get; init; }
    public int? Pid { get; set; }
    public required ProcessKind Kind { get; init; }
    public required string Command { get; init; }

    /// <summary>
    /// The arguments it was started with, as given (before any env prefix is applied). A window
    /// told of a process it did not spawn — a tmux pane — records them, so a restart after the
    /// daemon's runs the command that was running, not its bare program name.
    /// </summary>
    public IReadOnlyList<string> Args { get; init; } = [];
    public required string Name { get; set; }
    public ProcessModelState State { get; set; } = ProcessModelState.Running;
    public int? ExitCode { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public List<HistoryEntryModel> History { get; init; } = new();
    public required DateTime StartedAt { get; init; }
    public DateTime? ExitedAt { get; set; }
}

/// <summary>
/// A single entry in a process's output timeline.
/// </summary>
public sealed class HistoryEntryModel
{
    public required string Id { get; init; }
    public required long Seq { get; init; }
    public required DateTime Timestamp { get; init; }
    public required HistoryEntryKind Kind { get; init; }
    public object? Data { get; init; }

    /// <summary>
    /// The execution this entry belongs to, when it belongs to one. What lets a client rebuild
    /// the TRANSCRIPT — commands with their outputs grouped under them — rather than a flat
    /// stream of output nobody can attribute. Null for entries outside any execution (job
    /// output, system messages).
    /// </summary>
    public string? ExecutionId { get; init; }

    /// <summary>
    /// On a Command entry run for a CLI (docs/features/cli.md): its place in the CLI's one cross-machine order, as
    /// the desktop owner's daemon handed it out (<c>desktop.consoleAccept</c>), and the accept id it was accepted
    /// under. Opaque here: this daemon stores and returns them, so a reload sorts the CLI's list by the same order
    /// on every machine. Null for every other entry.
    /// </summary>
    public long? ConsoleSeq { get; init; }
    public string? AcceptId { get; init; }

    /// <summary>On a Command entry whose line opened a view or ran another command instead (docs/features/enhanced-commands.md): its title.</summary>
    public string? Enhanced { get; init; }
}

/// <summary>
/// Validates and applies ProcessModelState transitions.
/// </summary>
public static class ProcessModelStateTransitions
{
    private static readonly HashSet<(ProcessModelState From, ProcessModelState To)> ValidTransitions = new()
    {
        (ProcessModelState.Running, ProcessModelState.Backgrounded),
        (ProcessModelState.Running, ProcessModelState.Exited),
        (ProcessModelState.Running, ProcessModelState.Detached),
        (ProcessModelState.Backgrounded, ProcessModelState.Running),
        (ProcessModelState.Backgrounded, ProcessModelState.Exited),
        (ProcessModelState.Backgrounded, ProcessModelState.Detached),
        (ProcessModelState.Detached, ProcessModelState.Running),
        (ProcessModelState.Detached, ProcessModelState.Exited),
    };

    /// <summary>
    /// Returns true if the transition from one state to another is valid.
    /// </summary>
    public static bool IsValid(ProcessModelState from, ProcessModelState to)
    {
        return ValidTransitions.Contains((from, to));
    }

    /// <summary>
    /// Attempts to transition the process to the given state.
    /// Returns true and updates state if valid; returns false and leaves state unchanged if not.
    /// Sets ExitedAt when transitioning to Exited.
    /// </summary>
    public static bool TryTransition(ProcessModel process, ProcessModelState to)
    {
        if (!IsValid(process.State, to))
            return false;

        process.State = to;
        if (to == ProcessModelState.Exited)
            process.ExitedAt = DateTime.UtcNow;

        return true;
    }
}
