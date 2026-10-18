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
    /// Execute a command, streaming output/object/error callbacks. Returns the command's
    /// exit code: the real $LASTEXITCODE for a failed native command, 0 on success, -1 when
    /// cancelled. Callers that don't need the code can simply await and ignore the result.
    /// </summary>
    Task<int> ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel the currently running command.
    /// </summary>
    void Cancel();

    /// <summary>
    /// Get tab completions for the given input at cursor position.
    /// </summary>
    TabCompletionResult? GetCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken = default);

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
    /// Resolve the editor to use for /edit commands.
    /// Returns the editor executable name and any additional arguments.
    /// </summary>
    (string editor, string[] args) ResolveEditor();

    /// <summary>
    /// Gather environment info (user, hostname, cwd, git branch, etc.) for this session.
    /// </summary>
    Task<EnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken ct = default);

    /// <summary>
    /// Get children of a directory path (for tree expansion).
    /// </summary>
    List<ObjectData> GetChildren(string directoryPath);

    /// <summary>
    /// Get all environment variables from the session.
    /// </summary>
    Task<Dictionary<string, string>> GetEnvironmentVariablesAsync(CancellationToken ct = default);

    /// <summary>
    /// Set an environment variable in the session.
    /// </summary>
    Task<bool> SetEnvironmentVariableAsync(string name, string value, CancellationToken ct = default);

    /// <summary>
    /// Delete an environment variable from the session.
    /// </summary>
    Task<bool> DeleteEnvironmentVariableAsync(string name, CancellationToken ct = default);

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
    /// Probe a file for existence and size. Returns (exists, sizeInBytes, errorMessage).
    /// </summary>
    Task<(bool Exists, long Size, string? Error)> ProbeFileAsync(
        string path, CancellationToken ct = default);

    /// <summary>
    /// Read a text file's content, truncating at maxSize bytes if needed.
    /// Returns (content, truncated, totalSizeInBytes, errorMessage).
    /// </summary>
    Task<(string? Content, bool Truncated, long TotalSize, string? Error)> ReadFileContentAsync(
        string path, long maxSize, CancellationToken ct = default);

    /// <summary>
    /// Read a file for editing. If the file does not exist, returns empty content with isNew=true.
    /// The cwd parameter is used to resolve relative paths; the result names the absolute path it
    /// resolved to, its version, and its text representation (see <see cref="FileEditRead"/>).
    /// </summary>
    Task<FileEditRead> ReadFileAsync(
        string path, string? cwd, CancellationToken ct = default);

    /// <summary>
    /// Write a file for editing. Creates parent directories as needed. A request with an
    /// <see cref="FileEditWriteRequest.ExpectedVersion"/> is conditional and answers a
    /// <see cref="FileEditWrite.Conflict"/> instead of replacing a file that has changed.
    /// The cwd parameter is used to resolve relative paths.
    /// </summary>
    Task<FileEditWrite> WriteFileAsync(
        string path, string? cwd, FileEditWriteRequest request, CancellationToken ct = default);

    Task<(byte[]? Content, string? MimeType, string? Error)> ServeFileAsync(
        string path, CancellationToken ct = default)
        => throw new NotSupportedException("This session cannot serve files");

    Task<(bool Success, string? Path, string? Error)> WriteFileBytesAsync(
        string path, string? cwd, byte[] content, CancellationToken ct = default)
        => throw new NotSupportedException("This session cannot write binary files");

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
}
