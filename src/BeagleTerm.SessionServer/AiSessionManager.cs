using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Long-running AI CLI sessions driven over plain stdio pipes. Each session wraps a Process
/// reading stdin and writing stdout/stderr, line by line;
/// <see cref="AiRpcHandler"/> turns that into <c>ai.output</c> / <c>ai.exited</c> notifications.
///
/// <para>
/// <b>Nothing in the app reaches this today.</b> The docstring here used to claim it manages
/// "Claude, Copilot" sessions; it manages neither. <c>/acp</c> goes through
/// <see cref="AcpRpcHandler"/>. <c>/claude</c> goes through
/// <c>process.spawn</c> and runs on a PTY, because the CLI needs a terminal — see
/// <c>ClaudeChat.svelte</c>, which speaks <c>process:spawned</c> and <c>processStore.sendInput</c>
/// and never sends an <c>ai:*</c> message. The whole <c>ai.*</c> surface has no production
/// caller: only tests. (The GUI-side passthroughs that would have carried it,
/// <c>BridgeSessionContext.CreateAiSessionAsync</c> and its input/close siblings, were deleted as
/// dead when the session's agents became the <c>ISessionAgents</c> sub-context.)
/// </para>
/// <para>
/// It is kept, and kept correct, because a pipe-driven agent is a reasonable thing for this
/// daemon to offer and the RPC contract is already tested. But do not read it as documentation
/// of how Claude works in this app, and do not "fix" <c>ClaudeChat</c> to use it without first
/// solving why it needs a PTY.
/// </para>
/// <para>
/// Lifetime: a session lives until it is closed or its process exits. A client disconnect only
/// releases OWNERSHIP — that separation lives in <see cref="AgentSessionJournal"/>, not here;
/// this class has no notion of clients at all.
/// </para>
/// </summary>
internal sealed class AiSessionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, AiSession> _sessions = new();
    private int _disposed;

    /// <summary>
    /// Fired when an AI session produces output. The parameters are
    /// (sessionId, data) where data is a line of text from stdout or stderr.
    /// </summary>
    public event Action<string, string>? OutputReceived;

    /// <summary>
    /// Fired when an AI session process exits. The parameters are
    /// (sessionId, exitCode).
    /// </summary>
    public event Action<string, int>? SessionExited;

    /// <summary>
    /// Creates and starts a new AI session.
    /// </summary>
    /// <param name="sessionId">Unique session identifier.</param>
    /// <param name="command">Executable to run (e.g. "claude").</param>
    /// <param name="args">Command-line arguments.</param>
    /// <param name="cwd">Working directory for the process.</param>
    /// <returns>The process ID of the spawned session.</returns>
    public int Create(string sessionId, string command, string[] args, string? cwd)
    {
        ObjectDisposedException.ThrowIf(_disposed == 1, this);

        if (string.IsNullOrEmpty(sessionId))
            throw new ArgumentException("sessionId is required", nameof(sessionId));
        if (string.IsNullOrEmpty(command))
            throw new ArgumentException("command is required", nameof(command));

        var session = new AiSession(sessionId, command, args, cwd);
        if (!_sessions.TryAdd(sessionId, session))
        {
            session.Dispose();
            throw new ArgumentException($"Session '{sessionId}' already exists", nameof(sessionId));
        }

        session.OutputReceived += OnSessionOutput;
        session.Exited += OnSessionExited;
        session.Start();

        return session.Pid;
    }

    /// <summary>
    /// Sends text to an AI session's stdin.
    /// </summary>
    public void Input(string sessionId, string text)
    {
        ObjectDisposedException.ThrowIf(_disposed == 1, this);

        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new KeyNotFoundException($"AI session '{sessionId}' not found");

        session.Write(text);
    }

    /// <summary>
    /// Closes and removes an AI session, killing the process.
    /// </summary>
    /// <returns>True if the session was found and closed, false if not found.</returns>
    public bool Close(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
            return false;

        session.OutputReceived -= OnSessionOutput;
        session.Exited -= OnSessionExited;
        session.Dispose();
        return true;
    }

    /// <summary>
    /// Returns whether a session with the given ID exists.
    /// </summary>
    public bool HasSession(string sessionId) => _sessions.ContainsKey(sessionId);

    /// <summary>
    /// Returns the number of active sessions.
    /// </summary>
    public int Count => _sessions.Count;

    private void OnSessionOutput(string sessionId, string data)
    {
        OutputReceived?.Invoke(sessionId, data);
    }

    private void OnSessionExited(string sessionId, int exitCode)
    {
        _sessions.TryRemove(sessionId, out _);
        SessionExited?.Invoke(sessionId, exitCode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        foreach (var (_, session) in _sessions)
        {
            session.OutputReceived -= OnSessionOutput;
            session.Exited -= OnSessionExited;
            session.Dispose();
        }
        _sessions.Clear();
    }
}

/// <summary>
/// A single AI CLI session wrapping a long-running Process.
/// </summary>
internal sealed class AiSession : IDisposable
{
    /// <summary>
    /// Ceiling on one line of CLI output. <c>BeginOutputReadLine</c> buffers a newline-less
    /// stream without limit, so a CLI that never ends its line would grow until the daemon OOMs
    /// and takes every live PTY with it (the reason <c>ServerClient.ReadLineAsync</c> frames by
    /// hand). A longer line is delivered as its first <see cref="MaxLineChars"/> characters.
    /// </summary>
    internal const int MaxLineChars = 16 * 1024 * 1024;

    private Process? _process;
    private StreamWriter? _stdin;
    private readonly object _lock = new();
    private int _disposed;

    public string Id { get; }
    public string Command { get; }
    public string[] Args { get; }
    public string? Cwd { get; }
    public int Pid => _process?.Id ?? 0;
    public bool IsRunning => _process != null && !_process.HasExited;

    /// <summary>
    /// Fired for each line of stdout or stderr output.
    /// Parameters: (sessionId, data).
    /// </summary>
    public event Action<string, string>? OutputReceived;

    /// <summary>
    /// Fired when the process exits. Parameters: (sessionId, exitCode).
    /// </summary>
    public event Action<string, int>? Exited;

    public AiSession(string id, string command, string[] args, string? cwd)
    {
        Id = id;
        Command = command;
        Args = args;
        Cwd = cwd;
    }

    public void Start()
    {
        if (_process != null)
            throw new InvalidOperationException("Session already started");

        var startInfo = new ProcessStartInfo
        {
            FileName = BeagleTerm.Utilities.LaunchDirectory.Program(Command),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = BeagleTerm.Utilities.ProcessRunner.StdinEncoding,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };

        foreach (var arg in Args)
            startInfo.ArgumentList.Add(arg);

        startInfo.WorkingDirectory = string.IsNullOrEmpty(Cwd) ? BeagleTerm.Utilities.LaunchDirectory.ForChildren() : Cwd;

        // Clear Claude Code's nested-session guard so the server can spawn claude
        // as a subprocess even when running inside Claude Code.
        startInfo.Environment["CLAUDECODE"] = "";
        startInfo.Environment["CLAUDE_CODE_ENTRYPOINT"] = "";

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.Exited += OnProcessExited;
        try { _process.Start(); }
        // Its message quotes the file name it was given, which can be a whole command line, and the caller logs it.
        catch (Exception ex) when (CommandLog.StartFault(Command, Args, ex) is { } fault) { throw fault; }

        _stdin = _process.StandardInput;
        _ = PumpAsync(_process.StandardOutput);
        _ = PumpAsync(_process.StandardError);
    }

    private async Task PumpAsync(TextReader reader)
    {
        try
        {
            await PumpLinesAsync(reader, MaxLineChars, line =>
            {
                if (Volatile.Read(ref _disposed) == 0) OutputReceived?.Invoke(Id, line);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The process ended or the session was disposed under the read.
            ServerLog.Log($"AI session {Id}: output read ended: {ex.GetType().Name}");
        }
    }

    /// <summary>Delivers each line of <paramref name="reader"/>, none longer than <paramref name="maxLineChars"/>.</summary>
    internal static async Task PumpLinesAsync(TextReader reader, int maxLineChars, Action<string> onLine)
    {
        var lines = new BoundedLineReader(reader, maxLineChars);
        while (await lines.ReadLineAsync().ConfigureAwait(false) is { } line)
            onLine(line.Text);
    }

    public void Write(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed == 1, this);

        lock (_lock)
        {
            if (_stdin == null || _process == null || _process.HasExited)
                throw new InvalidOperationException("AI session process is not running");

            _stdin.Write(text);
            _stdin.Flush();
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        CallbackGuard.Run("AI session exit", m => ServerLog.Log(m), () =>
        {
            var exitCode = _process?.ExitCode ?? -1;
            Exited?.Invoke(Id, exitCode);
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        lock (_lock)
        {
            _stdin?.Dispose();
            _stdin = null;

            if (_process != null)
            {
                _process.Exited -= OnProcessExited;

                try
                {
                    if (!_process.HasExited)
                        _process.Kill(entireProcessTree: true);
                }
                catch { }

                _process.Dispose();
                _process = null;
            }
        }
    }
}
