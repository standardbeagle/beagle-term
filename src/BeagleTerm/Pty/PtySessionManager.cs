using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty;

/// <summary>
/// Manages multiple concurrent PTY sessions with lifecycle events
/// </summary>
public sealed class PtySessionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, PtySession> _sessions = new();
    private readonly ConcurrentDictionary<string, int> _nameCounters = new();
    private int _disposed; // 0 = not disposed, 1 = disposed (for thread-safe atomic operations)

    /// <summary>
    /// Event fired when a new session is created
    /// </summary>
    public event EventHandler<PtySessionCreatedEventArgs>? SessionCreated;

    /// <summary>
    /// Event fired when a session exits
    /// </summary>
    public event EventHandler<PtyExitEventArgs>? SessionExited;

    /// <summary>
    /// Event fired when a session could not be VERIFIED (refused re-attach, exhausted reconnect).
    /// Unlike <see cref="SessionExited"/> this does NOT remove or dispose the session: "could not
    /// verify" is not "dead", and the process may still be running on the daemon.
    /// </summary>
    public event EventHandler<PtyUnverifiedEventArgs>? SessionUnverified;

    /// <summary>
    /// Event fired when a session is detached
    /// </summary>
    public event EventHandler<PtySessionDetachedEventArgs>? SessionDetached;

    /// <summary>
    /// Event fired when raw output is received from any session (for xterm.js)
    /// </summary>
    public event EventHandler<PtyOutputEventArgs>? OutputReceived;

    /// <summary>
    /// Event fired when rich output is received from any session (for structured rendering)
    /// </summary>
    public event EventHandler<PtyRichOutputEventArgs>? RichOutputReceived;

    /// <summary>
    /// Event fired when a session's terminal mode changes
    /// </summary>
    public event EventHandler<PtyModeChangedEventArgs>? ModeChanged;

    /// <summary>
    /// Event fired when a socket client requests an iframe.
    /// </summary>
    public event EventHandler<IframeRequestEventArgs>? IframeRequested;

    /// <summary>
    /// Event fired when a socket client releases an iframe.
    /// </summary>
    public event EventHandler<IframeReleaseEventArgs>? IframeReleased;

    /// <summary>
    /// Event fired when a socket client sends a postMessage to the iframe.
    /// </summary>
    public event EventHandler<IframePostMessageEventArgs>? IframePostMessageReceived;

    /// <summary>
    /// Event fired when a socket client requests starting a background process.
    /// </summary>
    public event EventHandler<BackgroundStartRequestEventArgs>? BackgroundStartRequested;

    /// <summary>
    /// Creates a new PTY session and starts it with the given options
    /// </summary>
    /// <param name="options">Configuration for the PTY session</param>
    /// <param name="sessionId">Optional session ID (auto-generated if not provided)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The created and started PtySession</returns>
    /// <exception cref="ObjectDisposedException">If the manager has been disposed</exception>
    /// <exception cref="ArgumentException">If a session with the given ID already exists</exception>
    public async Task<PtySession> CreateSessionAsync(
        PtyOptions options,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var session = new PtySession(sessionId);
        session.Name = options.Name ?? GenerateSessionName(options.Command);

        // Try to add the session - fail if ID already exists
        if (!_sessions.TryAdd(session.Id, session))
        {
            session.Dispose();
            throw new ArgumentException($"A session with ID '{session.Id}' already exists", nameof(sessionId));
        }

        // Subscribe to session events before starting
        session.OutputReceived += OnSessionOutputReceived;
        session.RichOutputReceived += OnSessionRichOutputReceived;
        session.ModeChanged += OnSessionModeChanged;
        session.Exited += OnSessionExited;
        session.Unverified += OnSessionUnverified;

        try
        {
            await session.StartAsync(options, cancellationToken);

            // Wire socket events if the terminal socket was created
            if (session.Socket != null)
            {
                session.Socket.IframeRequested += OnSocketIframeRequested;
                session.Socket.IframeReleased += OnSocketIframeReleased;
                session.Socket.IframePostMessageReceived += OnSocketIframePostMessageReceived;
                session.Socket.BackgroundStartRequested += OnSocketBackgroundStartRequested;
            }

            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Pty))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_create", new
                {
                    sessionId = session.Id,
                    name = session.Name,
                    command = CommandLog.Name(options.Command, options.Args),
                    sessionPid = session.Pid,
                });
            }

            SessionCreated?.Invoke(this, new PtySessionCreatedEventArgs(session.Id, session.Command, session.Pid));
            return session;
        }
        catch
        {
            // Clean up on failure
            _sessions.TryRemove(session.Id, out _);
            UnsubscribeEvents(session);
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets a session by its ID
    /// </summary>
    /// <param name="sessionId">The session ID to look up</param>
    /// <returns>The session if found, null otherwise</returns>
    /// <remarks>
    /// Note: The returned session may be in the process of exiting. Check IsRunning before use.
    /// </remarks>
    public PtySession? GetSession(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        return _sessions.TryGetValue(sessionId, out var session) ? session : null;
    }

    /// <summary>
    /// Lists all active sessions
    /// </summary>
    /// <returns>A read-only list of all sessions</returns>
    /// <remarks>
    /// Returns a snapshot of sessions at the time of call. Some sessions may exit concurrently.
    /// </remarks>
    public IReadOnlyList<PtySession> ListSessions()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        return _sessions.Values.ToList();
    }

    /// <summary>
    /// Gets the count of active sessions
    /// </summary>
    public int SessionCount => _sessions.Count;

    /// <summary>Test seam: holds an unstarted session as if it had been created.</summary>
    internal void AdoptForTest(PtySession session) => _sessions.TryAdd(session.Id, session);

    /// <summary>
    /// Closes and disposes a specific session
    /// </summary>
    /// <param name="sessionId">The ID of the session to close</param>
    /// <returns>True if the session was found and closed, false otherwise</returns>
    /// <remarks>
    /// Thread-safe: If called concurrently with session exit, only one operation will succeed.
    /// </remarks>
    public bool CloseSession(string sessionId)
    {
        // TryRemove is atomic - if OnSessionExited is also trying to remove, only one will succeed
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            return false;
        }

        UnsubscribeAndDispose(session);
        RaiseSessionClosed(sessionId);
        return true;
    }

    /// <summary>
    /// Fired after <see cref="CloseSession"/> / <see cref="CloseAllSessions"/> removed a session.
    /// A close detaches the session's events BEFORE disposing it, so <see cref="SessionExited"/>
    /// never fires for it: anything keyed by session id that cleans up on exit (the
    /// <c>pty:created</c> marker in <c>PtyEventCoordinator</c>) must also clean up here, or it
    /// keeps one entry per closed session for the life of the window.
    /// </summary>
    public event Action<string>? SessionClosed;

    private void RaiseSessionClosed(string sessionId)
    {
        try { SessionClosed?.Invoke(sessionId); }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"Exception in SessionClosed handler for session {sessionId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Closes all sessions
    /// </summary>
    public void CloseAllSessions()
    {
        // Take a snapshot of all sessions to close
        var sessionsToClose = _sessions.Values.ToList();

        foreach (var session in sessionsToClose)
        {
            if (_sessions.TryRemove(session.Id, out _))
            {
                UnsubscribeAndDispose(session);
                RaiseSessionClosed(session.Id);
            }
        }
    }

    /// <summary>
    /// Detaches a session: stops output forwarding but keeps the process alive.
    /// The session remains in the dictionary for later reattachment.
    /// </summary>
    /// <param name="sessionId">The ID of the session to detach</param>
    /// <returns>True if the session was found and detached, false otherwise</returns>
    public bool DetachSession(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return false;

        if (session.IsDetached)
            return true;

        session.Detach();

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Pty))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_detach", new
            {
                sessionId,
                name = session.Name,
                sessionPid = session.Pid,
            });
        }

        try
        {
            SessionDetached?.Invoke(this, new PtySessionDetachedEventArgs(sessionId, session.Name, session.Pid));
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"Exception in SessionDetached handler for session {sessionId}: {ex.Message}");
        }

        return true;
    }

    /// <summary>
    /// Detaches all running sessions without killing them.
    /// Intended for clean app shutdown where sessions should persist.
    /// </summary>
    public void DetachAllSessions()
    {
        var sessionsToDetach = _sessions.Values.ToList();

        foreach (var session in sessionsToDetach)
        {
            if (!session.IsDetached && session.IsRunning)
            {
                session.Detach();

                try
                {
                    SessionDetached?.Invoke(this, new PtySessionDetachedEventArgs(session.Id, session.Name, session.Pid));
                }
                catch (Exception ex)
                {
                    BeagleTerm.App.DiagnosticLog.Log($"Exception in SessionDetached handler for session {session.Id}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Queries a remote workspace connection for its list of sessions.
    /// Returns session info including id, name, command, cwd, pid, running state, and attached state.
    /// </summary>
    public async Task<IReadOnlyList<RemoteSessionInfo>> ListRemoteSessionsAsync(
        Transport.ISessionBridge bridge,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var response = await bridge.SendRequestAsync("session.list", ct: cancellationToken);

        if (response.IsError)
            throw new InvalidOperationException(
                $"session.list failed: {response.Error!.Message} (code {response.Error.Code})");

        var result = response.Result!.Value;
        var sessions = new List<RemoteSessionInfo>();

        if (result.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in result.EnumerateArray())
            {
                sessions.Add(RemoteSessionInfo.FromJson(item));
            }
        }
        else if (result.TryGetProperty("sessions", out var sessionsElement) &&
                 sessionsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sessionsElement.EnumerateArray())
            {
                sessions.Add(RemoteSessionInfo.FromJson(item));
            }
        }

        return sessions;
    }

    /// <summary>
    /// Attaches to an existing remote session via a workspace connection.
    /// Creates a PtySession backed by WorkspacePtyTransport in attach mode,
    /// which works identically to a newly created session once connected.
    /// </summary>
    public async Task<PtySession> AttachRemoteSessionAsync(
        Transport.TransportConfig config,
        string remoteSessionId,
        int cols = 80,
        int rows = 24,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var session = new PtySession(sessionId);
        var hostLabel = config.HostLabel;
        session.Name = GenerateSessionName($"remote-{hostLabel}");

        if (!_sessions.TryAdd(session.Id, session))
        {
            session.Dispose();
            throw new ArgumentException($"A session with ID '{session.Id}' already exists", nameof(sessionId));
        }

        session.OutputReceived += OnSessionOutputReceived;
        session.RichOutputReceived += OnSessionRichOutputReceived;
        session.ModeChanged += OnSessionModeChanged;
        session.Exited += OnSessionExited;
        session.Unverified += OnSessionUnverified;

        try
        {
            await session.StartAttachedAsync(config, remoteSessionId, cols, rows, cancellationToken);

            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Pty))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_attach", new
                {
                    sessionId = session.Id,
                    remoteSessionId,
                    host = hostLabel,
                    sessionPid = session.Pid,
                });
            }

            SessionCreated?.Invoke(this, new PtySessionCreatedEventArgs(session.Id, session.Command, session.Pid));
            return session;
        }
        catch
        {
            _sessions.TryRemove(session.Id, out _);
            UnsubscribeEvents(session);
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Generates a unique session name from the command (e.g., "bash-1", "vim-2").
    /// Extracts the base command name and appends an incrementing counter.
    /// </summary>
    internal string GenerateSessionName(string command)
    {
        // Extract just the executable name from the full path
        var baseName = Path.GetFileNameWithoutExtension(command);
        if (string.IsNullOrEmpty(baseName))
            baseName = command;

        var counter = _nameCounters.AddOrUpdate(baseName, 1, (_, current) => current + 1);
        return $"{baseName}-{counter}";
    }

    private void OnSessionOutputReceived(object? sender, PtyOutputEventArgs e)
    {
        // Guard against exceptions in event handlers to prevent disrupting the output stream
        try
        {
            OutputReceived?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"Exception in OutputReceived handler for session {e.SessionId}: {ex.Message}");
        }
    }

    private void OnSessionRichOutputReceived(object? sender, PtyRichOutputEventArgs e)
    {
        try
        {
            RichOutputReceived?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"Exception in RichOutputReceived handler for session {e.SessionId}: {ex.Message}");
        }
    }

    private void OnSessionModeChanged(object? sender, PtyModeChangedEventArgs e)
    {
        try
        {
            ModeChanged?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"Exception in ModeChanged handler for session {e.SessionId}: {ex.Message}");
        }
    }

    private void OnSessionExited(object? sender, PtyExitEventArgs e)
    {
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Pty))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_exit", new
            {
                sessionId = e.SessionId,
                exitCode = e.ExitCode,
            });
        }

        // Forward the exit event - guard against exceptions in event handlers
        try
        {
            SessionExited?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"Exception in SessionExited handler for session {e.SessionId}: {ex.Message}");
        }

        // Remove the session from our collection (it's already exited)
        // TryRemove is atomic and will only succeed once, preventing double-dispose
        if (_sessions.TryRemove(e.SessionId, out var session))
        {
            // Unsubscribe from events and dispose
            UnsubscribeEvents(session);
            session.Dispose();
        }
    }

    /// <summary>
    /// Forwards "could not verify" WITHOUT reaping. Deliberately the opposite half of
    /// <see cref="OnSessionExited"/>, which removes and disposes: the session stays in
    /// <c>_sessions</c> so a later reattach can still find it, and the GUI shows it as an
    /// interruption rather than deleting the tile.
    /// </summary>
    private void OnSessionUnverified(object? sender, PtyUnverifiedEventArgs e)
    {
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Pty))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Pty, "pty_unverified", new
            {
                sessionId = e.SessionId,
                reason = e.Reason,
            });
        }

        try
        {
            SessionUnverified?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log(
                $"Exception in SessionUnverified handler for session {e.SessionId}: {ex.Message}");
        }
    }

    private void UnsubscribeAndDispose(PtySession session)
    {
        UnsubscribeEvents(session);
        session.Dispose();
    }

    private void OnSocketIframeRequested(object? sender, IframeRequestEventArgs e)
    {
        try { IframeRequested?.Invoke(this, e); }
        catch (Exception ex) { BeagleTerm.App.DiagnosticLog.Log($"Exception in IframeRequested handler: {ex.Message}"); }
    }

    private void OnSocketIframeReleased(object? sender, IframeReleaseEventArgs e)
    {
        try { IframeReleased?.Invoke(this, e); }
        catch (Exception ex) { BeagleTerm.App.DiagnosticLog.Log($"Exception in IframeReleased handler: {ex.Message}"); }
    }

    private void OnSocketIframePostMessageReceived(object? sender, IframePostMessageEventArgs e)
    {
        try { IframePostMessageReceived?.Invoke(this, e); }
        catch (Exception ex) { BeagleTerm.App.DiagnosticLog.Log($"Exception in IframePostMessageReceived handler: {ex.Message}"); }
    }

    private void OnSocketBackgroundStartRequested(object? sender, BackgroundStartRequestEventArgs e)
    {
        try { BackgroundStartRequested?.Invoke(this, e); }
        catch (Exception ex) { BeagleTerm.App.DiagnosticLog.Log($"Exception in BackgroundStartRequested handler: {ex.Message}"); }
    }

    private void UnsubscribeEvents(PtySession session)
    {
        session.OutputReceived -= OnSessionOutputReceived;
        session.RichOutputReceived -= OnSessionRichOutputReceived;
        session.ModeChanged -= OnSessionModeChanged;
        session.Exited -= OnSessionExited;
        session.Unverified -= OnSessionUnverified;

        // Unsubscribe socket events
        if (session.Socket != null)
        {
            session.Socket.IframeRequested -= OnSocketIframeRequested;
            session.Socket.IframeReleased -= OnSocketIframeReleased;
            session.Socket.IframePostMessageReceived -= OnSocketIframePostMessageReceived;
            session.Socket.BackgroundStartRequested -= OnSocketBackgroundStartRequested;
        }
    }

    /// <summary>
    /// Disposes of the manager and all active sessions
    /// </summary>
    public void Dispose()
    {
        // Thread-safe check-and-set using Interlocked
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Close all remaining sessions
        CloseAllSessions();
    }
}

/// <summary>
/// Event arguments for session creation events
/// </summary>
public class PtySessionCreatedEventArgs : EventArgs
{
    /// <summary>
    /// The ID of the created session
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// The command being executed in the session
    /// </summary>
    public string Command { get; }

    /// <summary>
    /// The process ID of the session
    /// </summary>
    public int Pid { get; }

    public PtySessionCreatedEventArgs(string sessionId, string command, int pid)
    {
        SessionId = sessionId;
        Command = command;
        Pid = pid;
    }
}

/// <summary>
/// Event arguments for session detach events
/// </summary>
public class PtySessionDetachedEventArgs : EventArgs
{
    /// <summary>
    /// The ID of the detached session
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// The display name of the detached session
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The OS process ID of the detached session's backing PTY process.
    /// Populated at raise site so EventBridge doesn't need to look up the
    /// session (which may have already been removed by the time the handler
    /// fires).
    /// </summary>
    public int Pid { get; }

    public PtySessionDetachedEventArgs(string sessionId, string name, int pid)
    {
        SessionId = sessionId;
        Name = name;
        Pid = pid;
    }
}

/// <summary>
/// Information about a session on a remote workspace server.
/// </summary>
public sealed record RemoteSessionInfo
{
    public required string Id { get; init; }
    public string Type { get; init; } = "pty";
    public string Name { get; init; } = string.Empty;
    public string Command { get; init; } = string.Empty;
    public string Cwd { get; init; } = string.Empty;
    public int Pid { get; init; } = -1;
    public bool Running { get; init; }
    public bool Attached { get; init; }
    public int? ExitCode { get; init; }

    internal static RemoteSessionInfo FromJson(JsonElement element)
    {
        var type = element.TryGetProperty("type", out var t) ? t.GetString() ?? "pty" : "pty";
        // Absent is not false. A PowerShell session manager is listed only while it is live, and
        // daemons before the field was added sent no `running` for a `ps` entry at all — a remote
        // host keeps such a build until it is redeployed. Reading the gap as "not running" made
        // every surviving PowerShell session come back from an SSH reconnect reported as exited.
        var running = element.TryGetProperty("running", out var r)
            ? r.ValueKind == JsonValueKind.True
            : type == "ps";
        return new RemoteSessionInfo
        {
            Id = element.TryGetProperty("sessionId", out var sid) ? sid.GetString() ?? "" :
                 element.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
            Type = type,
            Name = element.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            Command = element.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "",
            Cwd = element.TryGetProperty("cwd", out var cwd) ? cwd.GetString() ?? "" : "",
            Pid = element.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : -1,
            Running = running,
            Attached = element.TryGetProperty("attached", out var a) && a.ValueKind == JsonValueKind.True,
            ExitCode = element.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : null
        };
    }
}
