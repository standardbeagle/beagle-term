using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Manages long-running AI CLI sessions (Claude, Copilot) on the server side.
/// Each session wraps a Process that reads from stdin and writes to stdout/stderr.
/// Output is streamed to clients via JSON-RPC notifications.
/// Sessions persist across GUI disconnect/reconnect.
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
            FileName = Command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };

        foreach (var arg in Args)
            startInfo.ArgumentList.Add(arg);

        if (!string.IsNullOrEmpty(Cwd))
            startInfo.WorkingDirectory = Cwd;

        // Clear Claude Code's nested-session guard so the server can spawn claude
        // as a subprocess even when running inside Claude Code.
        startInfo.Environment["CLAUDECODE"] = "";
        startInfo.Environment["CLAUDE_CODE_ENTRYPOINT"] = "";

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.OutputDataReceived += OnDataReceived;
        _process.ErrorDataReceived += OnDataReceived;
        _process.Exited += OnProcessExited;
        _process.Start();

        _stdin = _process.StandardInput;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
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

    private void OnDataReceived(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        OutputReceived?.Invoke(Id, e.Data);
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        var exitCode = _process?.ExitCode ?? -1;
        Exited?.Invoke(Id, exitCode);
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
                _process.OutputDataReceived -= OnDataReceived;
                _process.ErrorDataReceived -= OnDataReceived;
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
