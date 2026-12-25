using BeagleTerm.App;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Abstraction over a session that can execute commands and provide environment info.
/// Implemented by BridgeSessionContext via session bridges.
/// </summary>
public interface ISessionContext : IDisposable
{
    /// <summary>
    /// Unique session identifier.
    /// </summary>
    string Id { get; }

    /// <summary>
    /// Hostname label for the session (e.g., "devbox", "Ubuntu", "remote").
    /// </summary>
    string? Host { get; }

    /// <summary>
    /// The other computer this session's paths are on; null when they are this one's. A path of another host names
    /// nothing here, or worse, a different file.
    /// </summary>
    string? OtherComputer => null;

    /// <summary>
    /// Execute a command, streaming output/object/error callbacks. Returns the command's
    /// exit code: the real $LASTEXITCODE for a failed native command, 0 on success, -1 when
    /// cancelled (which is also reported through <paramref name="onError"/>). Callers that don't need the code can simply await and ignore the result.
    /// </summary>
    Task<int> ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel the command this context is running (<see cref="ExecuteAsync"/>); with none running, does
    /// nothing. With <paramref name="executionId"/>, cancels that terminal execution (<c>sm.exec</c>) of the
    /// session instead. Either way the command is named to the daemon, so a cancel that arrives late stops
    /// nothing rather than the command after it.
    /// </summary>
    void Cancel(string? executionId = null);

    // No GetCurrentDirectory(). A working directory is not something a client can hold: it lives
    // in the session's runspace on the session's host and moves whenever a command runs there.
    // Ask the session — BridgeSessionContext.GetSessionLocationAsync, or SessionCwd.ResolveAsync,
    // which expands the answer in that host's own path dialect. The synchronous accessor this
    // replaced handed callers a raw string that could be empty, or the alias "~", and several of
    // them passed it straight to a process start.

    // The bridge-backed reads below are asynchronous and must stay so. Each one acquires the
    // session's bridge (serialised, and slow for the whole of a reconnect) and then waits on a
    // daemon round trip. Their synchronous predecessors blocked on that with
    // GetAwaiter().GetResult(), so every message handler that reached one parked a pool thread for
    // the full wait — 46s observed during a reconnect — and enough of them starved the pool that
    // the transport read loop and the request heartbeats stalled behind them.

    /// <summary>
    /// Get command history entries.
    /// </summary>
    Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(CancellationToken ct = default);

    /// <summary>
    /// PTY routing decision plus, when the typed command was an alias or thin wrapper
    /// function, the command line it expands to.
    ///
    /// A PTY spawns an executable directly — there is no shell to expand aliases — so a
    /// caller routing an alias to a PTY must launch <c>ResolvedCommand</c> rather than the
    /// token the user typed, or the spawn fails with "could not start terminal process".
    ///
    /// <paramref name="sessionManagerId"/> selects the runspace the decision is made in. It
    /// must be the one the command will EXECUTE in: routing is a Get-Command lookup, and a
    /// different runspace holds none of the user's profile aliases or functions, so every one
    /// of them resolves as "unknown".
    /// </summary>
    Task<(bool UsePty, string? ResolvedCommand)> ResolvePtyAsync(
        string command, string? sessionManagerId = null, CancellationToken ct = default);

    /// <summary>
    /// The argv a terminal started from <paramref name="command"/> runs, expanded by the host that
    /// will run it (<c>ps.resolveLaunch</c>): aliases, wrapper functions, <c>~</c>, <c>$VAR</c>,
    /// globs against <paramref name="cwd"/> (or the session's directory). Null when the host cannot
    /// say — the line needs a shell, or the daemon predates the method.
    /// </summary>
    Task<string[]?> ResolveLaunchAsync(
        string command, string? sessionManagerId = null, string? cwd = null, CancellationToken ct = default)
        => Task.FromResult<string[]?>(null);


    /// <summary>
    /// Gather environment info (user, hostname, cwd, git branch, etc.) for this session.
    /// </summary>
    Task<EnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken ct = default);

    /// <summary>
    /// The session's files, on its own host. A sub-context rather than members here: the bridge
    /// context used to forward each file call by hand to its file context.
    /// </summary>
    ISessionFiles Files { get; }

    /// <summary>The session's environment variables (see <see cref="Files"/> for why a sub-context).</summary>
    ISessionEnvironmentVariables EnvironmentVariables { get; }

    /// <summary>
    /// The agent chats (ACP) the session's host runs for it (see <see cref="Files"/> for
    /// why a sub-context). The default says the context cannot host agents — the honest answer for
    /// a test stub; every bridge-backed context can.
    /// </summary>
    ISessionAgents Agents => throw new NotSupportedException("This session cannot host agent chats");

    /// <summary>
    /// Attempt to transpile a bash command to PowerShell.
    /// Returns the transpiled command if successful, or null if the input is not valid bash.
    /// </summary>
    string? TranspileBash(string command);

    /// <summary>
    /// Clear the screen object registry for this session.
    /// </summary>
    void ClearScreen();

    /// <summary>
    /// Run a process and capture its output. Returns (stdout, stderr, exitCode).
    /// Used to execute CLI tools (e.g., git) in the correct environment
    /// (local or remote via session bridge).
    /// </summary>
    Task<(string Stdout, string Stderr, int ExitCode)> RunProcessAsync(
        string command, string arguments, string? workingDirectory = null,
        CancellationToken ct = default);

    /// <summary>
    /// Places files and directory trees from the GUI machine inside <paramref name="remoteDir"/>
    /// on this session's host, by whatever mechanism the session's transport does that best
    /// (see <see cref="Pty.Transport.ITreeUploader"/>). The default says the context cannot,
    /// which is the honest answer for a test stub; every bridge-backed context can.
    /// </summary>
    Task<Pty.Transport.TreeUploadResult> UploadTreeAsync(
        IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<Pty.Transport.TreeUploadProgress>? progress, CancellationToken ct = default)
        => throw new NotSupportedException("This session cannot receive uploaded trees");

    /// <summary>
    /// Copies the folder <paramref name="remotePath"/> on this session's host into
    /// <see cref="Pty.Transport.TreeDownloadTarget.StagingDir"/> on the GUI machine, by whatever
    /// mechanism the session's transport does that best (see <see cref="Pty.Transport.ITreeDownloader"/>).
    /// The default says the context cannot.
    /// </summary>
    Task<Pty.Transport.TreeDownloadResult> DownloadTreeAsync(
        string remotePath, Pty.Transport.TreeDownloadTarget target,
        IProgress<Pty.Transport.TreeDownloadProgress>? progress, CancellationToken ct = default)
        => throw new Pty.Transport.TreeDownloadException(Pty.Transport.TreeDownloadFailure.Unsupported);
}
