using System.Runtime.InteropServices;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PtyHost;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty;

/// <summary>
/// Wraps an IPtyTransport to manage a single PTY session with async I/O.
/// Includes stream monitoring for automatic rich/raw mode detection.
/// </summary>
public sealed class PtySession : IDisposable
{
    private IPtyTransport? _transport;
    private CancellationTokenSource? _readCts;
    /// <summary>How long the output is still read once the program has ended. Set with the transport, before its exit can be told.</summary>
    private ExitDrain? _drain;
    private Task? _readTask;
    private int _disposed; // 0 = not disposed, 1 = disposed (for thread-safe atomic operations)
    private int _isRunning; // 0 = not running, 1 = running (for thread-safe atomic operations)
    private int _detached; // 0 = attached, 1 = detached (for thread-safe atomic operations)
    private int _transportDisconnected; // 1 = transport dropped (process still alive on server)
    private int _readLoopDrained; // 1 = read loop delivered its last output; Dispose need not wait on it
    private readonly TaskCompletionSource<int> _exitCodeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TerminalSocket? _terminalSocket;

    private readonly PtyStreamMonitor _monitor = new();

    /// <summary>
    /// Unique identifier for this PTY session
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Display name for this session (user-provided or auto-generated from command)
    /// </summary>
    public string Name { get; internal set; } = string.Empty;

    /// <summary>
    /// The command being executed in this PTY
    /// </summary>
    public string Command { get; private set; } = string.Empty;

    /// <summary>
    /// Host where the session is running (derived from transport, defaults to "local")
    /// </summary>
    public string Host => _transport?.Host ?? "local";

    /// <summary>
    /// Transport kind identifier (e.g., "local", "ssh", "docker", "wsl")
    /// </summary>
    public string TransportKind => _transport?.TransportKind ?? "local";

    /// <summary>
    /// Working directory the session was started in
    /// </summary>
    public string Cwd { get; private set; } = string.Empty;

    /// <summary>
    /// When this session was created
    /// </summary>
    public DateTime Created { get; } = DateTime.UtcNow;

    /// <summary>
    /// Process ID of the PTY process, or -1 if not started
    /// </summary>
    public int Pid => _transport?.Pid ?? -1;

    /// <summary>
    /// Whether the PTY process is currently running
    /// </summary>
    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;

    /// <summary>
    /// Whether this session has been detached (output forwarding stopped, process still alive)
    /// </summary>
    public bool IsDetached => Volatile.Read(ref _detached) == 1;

    /// <summary>
    /// Exit code of the process, or null if still running or not started
    /// </summary>
    public int? ExitCode { get; private set; }

    /// <summary>
    /// Current terminal rendering mode (Rich or Raw)
    /// </summary>
    public TerminalMode CurrentMode => _monitor.CurrentMode;

    /// <summary>
    /// The terminal socket for this session (if started), for inter-process communication.
    /// </summary>
    public TerminalSocket? Socket => _terminalSocket;

    /// <summary>
    /// Event fired when raw output is received (for xterm.js passthrough).
    /// This is the primary output event - all PTY output goes here.
    /// </summary>
    public event EventHandler<PtyOutputEventArgs>? OutputReceived;

    /// <summary>
    /// Event fired when terminal mode changes between Rich and Raw
    /// </summary>
    public event EventHandler<PtyModeChangedEventArgs>? ModeChanged;

    /// <summary>
    /// Event fired with stripped output for rich mode rendering
    /// </summary>
    public event EventHandler<PtyRichOutputEventArgs>? RichOutputReceived;

    /// <summary>
    /// Event fired when the PTY process exits
    /// </summary>
    public event EventHandler<PtyExitEventArgs>? Exited;

    /// <summary>
    /// Creates a new PTY session with the specified ID
    /// </summary>
    public PtySession(string? id = null)
    {
        Id = id ?? Guid.NewGuid().ToString("N");

        // Wire up monitor events
        // Note: We don't subscribe to RawOutput - raw output is always emitted directly
        // from the read loop via OnRawOutputAlways, so xterm.js always gets data.
        // The monitor is only used for mode detection and rich output emission.
        _monitor.ModeChanged += OnMonitorModeChanged;
        _monitor.RichOutput += OnMonitorRichOutput;
    }

    /// <summary>
    /// Starts the PTY process with the given options
    /// </summary>
    /// <param name="options">Configuration for the PTY session</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="InvalidOperationException">If the session is already started</exception>
    public async Task StartAsync(PtyOptions options, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_transport != null)
        {
            throw new InvalidOperationException("PTY session is already started");
        }

        Command = options.Command;
        Cwd = options.Cwd ?? string.Empty;

        // Build environment — inherit the full parent process environment as a base,
        // then overlay caller-provided and terminal-specific vars. Porta.Pty (ConPTY on
        // Windows) passes Environment as the ENTIRE block to CreateProcessW, so a sparse
        // dict would strip critical vars like APPDATA, SystemRoot, TEMP, PATHEXT, etc.
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                environment[key] = value;
        }

        // Overlay any caller-provided vars (from frontend payload)
        if (options.Environment != null)
        {
            foreach (var kvp in options.Environment)
                environment[kvp.Key] = kvp.Value;
        }

        // Ensure terminal-specific variables are set
        environment.TryAdd("TERM", "xterm-256color");
        environment.TryAdd("COLORTERM", "truecolor");
        environment.TryAdd("LANG", "en_US.UTF-8");

        // On Windows, ensure Git's bin directories are on PATH. Git for Windows only
        // adds cmd/ to the system PATH, but tools like Claude CLI need bash.exe from
        // bin/ and usr/bin/. PowerShell profiles often add these, but the BeagleTerm
        // process itself may not have them.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var gitDir = FindGitInstallation();
            if (gitDir != null)
            {
                var path = environment.TryGetValue("PATH", out var existing) ? existing : "";
                var gitBin = Path.Combine(gitDir, "bin");
                var gitUsrBin = Path.Combine(gitDir, "usr", "bin");
                var missing = new List<string>(2);
                if (!path.Contains(gitBin, StringComparison.OrdinalIgnoreCase))
                    missing.Add(gitBin);
                if (!path.Contains(gitUsrBin, StringComparison.OrdinalIgnoreCase))
                    missing.Add(gitUsrBin);
                if (missing.Count > 0)
                    environment["PATH"] = path + ";" + string.Join(";", missing);
            }
        }

        // Set COLUMNS and LINES for apps that check environment instead of ioctl
        environment["COLUMNS"] = options.Cols.ToString();
        environment["LINES"] = options.Rows.ToString();

        // Terminal socket only for local transports (remote processes can't reach local sockets).
        // WSL now runs through workspace server (not local Porta.Pty), so no socket.
        var transportKind = options.Transport?.Kind ?? LocalTransportConfig.LocalKind;

        if (transportKind == LocalTransportConfig.LocalKind)
        {
            _terminalSocket = new TerminalSocket(Id);
            await _terminalSocket.StartAsync();
            TerminalSocketEnvironment.Apply(environment, _terminalSocket.SocketPath, _terminalSocket.AuthKey, Id);

            // Propagate control socket env vars so child processes can reach the app-level control socket
            var controlSocket = Environment.GetEnvironmentVariable("BEAGLE_CONTROL_SOCKET");
            var controlKey = Environment.GetEnvironmentVariable("BEAGLE_CONTROL_KEY");
            if (!string.IsNullOrEmpty(controlSocket))
                environment["BEAGLE_CONTROL_SOCKET"] = controlSocket;
            if (!string.IsNullOrEmpty(controlKey))
                environment["BEAGLE_CONTROL_KEY"] = controlKey;
        }

        // Create transport via factory and start it
        _transport = TransportFactory.Create(options.Transport);
        _drain = DrainOf(_transport);
        _transport.ProcessExited += OnTransportProcessExited;
        _transport.Disconnected += OnTransportDisconnected;
        SubscribeUnverified();

        var startOptions = new TransportStartOptions
        {
            Command = options.Command,
            Args = options.Args,
            Cwd = options.Cwd,  // Pass null through — remote transports omit it so the daemon resolves its own default
            Cols = options.Cols,
            Rows = options.Rows,
            Environment = environment
        };

        await _transport.StartAsync(startOptions, cancellationToken);
        Volatile.Write(ref _isRunning, 1);

        StartReading();
    }

    private static ExitDrain DrainOf(IPtyTransport transport) => new(TimeProvider.System, mayFlood: !transport.OutputEndsWithProgram);

    private void StartReading()
    {
        // A CTS that we control, not linked to the start cancellation token
        _readCts = new CancellationTokenSource();
        _readTask = ReadOutputAsync(_readCts.Token);
    }

    /// <summary>
    /// Starts this session by attaching to an existing remote session via WorkspacePtyTransport.
    /// The transport sends session.attach instead of session.create, then works identically.
    /// </summary>
    internal async Task StartAttachedAsync(
        TransportConfig config,
        string remoteSessionId,
        int cols,
        int rows,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_transport != null)
            throw new InvalidOperationException("PTY session is already started");

        // Create transport via factory (produces WorkspacePtyTransport for WorkspaceTransportConfig)
        _transport = TransportOverrideForTest?.Invoke(config) ?? TransportFactory.Create(config); // override: tests only
        _drain = DrainOf(_transport);
        _transport.ProcessExited += OnTransportProcessExited;
        _transport.Disconnected += OnTransportDisconnected;
        SubscribeUnverified();

        var startOptions = new TransportStartOptions
        {
            Command = "attached",
            Cols = cols,
            Rows = rows,
            RemoteSessionId = remoteSessionId
        };

        await _transport.StartAsync(startOptions, cancellationToken);

        // After attach, update session metadata from the transport
        Command = "attached";
        Cwd = string.Empty;
        Volatile.Write(ref _isRunning, 1);

        StartReading();
    }

    /// <summary>
    /// Test-only transport factory override, consulted ONLY by <see cref="StartAttachedAsync"/>.
    /// When set, the attach path uses the returned transport instead of <see cref="TransportFactory"/>,
    /// letting unit tests drive the detach / process-exit lifecycle deterministically without a real
    /// PTY process. Null (the default) preserves production behaviour. Reset it after each test.
    /// </summary>
    internal static Func<TransportConfig, IPtyTransport>? TransportOverrideForTest;

    /// <summary>
    /// Test-only accessor for the read-loop task so tests can await its unwind after detach/exit.
    /// </summary>
    internal Task? ReadLoopTask => _readTask;

    /// <summary>
    /// Continuously reads output from the PTY and fires OutputReceived events
    /// </summary>
    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        if (_transport == null) return;

        var buffer = new byte[4096];
        // Persistent decoder retains partial multibyte state across chunk boundaries.
        // A stateless GetString() would split a CJK/emoji/box-drawing char straddling a
        // 4KB read boundary into two U+FFFD replacement chars, corrupting all TUI output.
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuffer = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        // Bare ReaderStream.ReadAsync ignores ct on Porta.Pty's blocking FileStream (dotnet/runtime#85560);
        // CancellablePtyRead bounds the await. Dispose() Kills+disposes the transport, closing the master fd so the
        // orphaned read unblocks.
        Func<CancellationToken, ValueTask<int>> read = ct => new(BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(_transport.ReaderStream, buffer, ct));

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead;
                try
                {
                    bytesRead = await _drain!.ReadAsync(read, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // Stream closed, process likely exited (Porta.Pty 2.x reports an exit as a read of 0 instead)
                    break;
                }

                if (bytesRead == 0)
                {
                    // End of stream
                    break;
                }

                int charCount = decoder.GetChars(buffer, 0, bytesRead, charBuffer, 0, flush: false);
                if (charCount == 0)
                {
                    // Entire chunk was a partial multibyte sequence; wait for the rest.
                    continue;
                }
                var data = new string(charBuffer, 0, charCount);

                // ALWAYS emit raw output first for xterm.js consumers
                // This ensures PtyTerminal always receives data regardless of mode
                OnRawOutputAlways(data);

                // Then route through the stream monitor for mode detection
                // The monitor will fire RichOutput events for rich mode consumers
                _monitor.ProcessOutput(data);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Log unexpected errors but don't crash - the process may have exited
            BeagleTerm.App.DiagnosticLog.Log($"PTY read error for session {Id}: {ex.Message}");
        }

        // Flush any remaining buffered content
        _monitor.Flush();

        // The read loop may exit (via EIO/EOF) before OnTransportProcessExited fires —
        // the PTY slave closes before Porta.Pty delivers the exit event.
        // Wait for the exit event using the cancellation token.
        // If cancelled before the exit code arrives, use null (unknown) rather than
        // inventing a fake exit code that misrepresents the process outcome.
        int? exitCode;
        if (_exitCodeTcs.Task.IsCompleted)
        {
            exitCode = _exitCodeTcs.Task.Result;
        }
        else if (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                exitCode = await _exitCodeTcs.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                exitCode = _exitCodeTcs.Task.IsCompleted ? _exitCodeTcs.Task.Result : null;
            }
        }
        else
        {
            // Disposed/cancelled -- null if exit code never arrived
            exitCode = _exitCodeTcs.Task.IsCompleted ? _exitCodeTcs.Task.Result : null;
        }

        // A detached session must NEVER be reaped by the drain tail. Detach() cancelled the read
        // loop so this path runs, but the session is being kept alive for reattach (tmux model).
        // Firing Exited here would make OnSessionExited remove+dispose the session (losing reattach)
        // and emit a bogus null-code pty:exited. If the process later dies WHILE detached, the
        // genuine exit is delivered directly by OnTransportProcessExited — so this guard is
        // unconditional (independent of _exitCodeTcs) to also avoid double-firing that exit.
        if (Volatile.Read(ref _detached) == 1)
        {
            Volatile.Write(ref _isRunning, 0);
            _monitor.Reset();
            return;
        }

        // If the read loop ended because the transport dropped (not a genuine process exit), the
        // process is still alive on the server and the session stays reattachable. Do NOT fire
        // Exited — that would reap a still-running session. The Disconnected event (already raised
        // in OnTransportDisconnected) is the correct signal for this case. A real exit code arriving
        // concurrently (via OnTransportProcessExited) still completes _exitCodeTcs and takes the
        // normal path below.
        if (Volatile.Read(ref _transportDisconnected) == 1 && !_exitCodeTcs.Task.IsCompleted)
        {
            Volatile.Write(ref _isRunning, 0);
            _monitor.Reset();
            return;
        }

        // Fire exit AFTER all output has been drained and flushed —
        // this guarantees consumers receive all output before the exit event.
        ExitCode = exitCode;
        Volatile.Write(ref _isRunning, 0);
        _monitor.Reset();
        // Everything this loop will ever produce has been delivered. Dispose (reachable
        // synchronously from the Exited handler below) reads this to skip waiting on the task
        // that is running it.
        Volatile.Write(ref _readLoopDrained, 1);
        Exited?.Invoke(this, new PtyExitEventArgs(Id, exitCode));
    }

    private void OnMonitorModeChanged(TerminalMode mode, TerminalModeReason reason)
    {
        ModeChanged?.Invoke(this, new PtyModeChangedEventArgs(Id, mode, reason));
    }

    private void OnMonitorRichOutput(string data)
    {
        RichOutputReceived?.Invoke(this, new PtyRichOutputEventArgs(Id, data));
    }

    /// <summary>
    /// Called directly when output is received, BEFORE mode detection.
    /// This ensures xterm.js always gets raw output regardless of mode.
    /// </summary>
    private void OnRawOutputAlways(string data)
    {
        OutputReceived?.Invoke(this, new PtyOutputEventArgs(Id, data));
    }

    /// <summary>
    /// Writes input to the PTY
    /// </summary>
    /// <param name="input">The input string to write</param>
    public void Write(string input)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_transport == null || !IsRunning)
        {
            throw new InvalidOperationException("PTY session is not running");
        }

        var bytes = Encoding.UTF8.GetBytes(input);
        _transport.WriterStream.Write(bytes);
        _transport.WriterStream.Flush();
    }

    /// <summary>
    /// Writes input to the PTY asynchronously
    /// </summary>
    /// <param name="input">The input string to write</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task WriteAsync(string input, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_transport == null || !IsRunning)
        {
            throw new InvalidOperationException("PTY session is not running");
        }

        var bytes = Encoding.UTF8.GetBytes(input);
        await _transport.WriterStream.WriteAsync(bytes, cancellationToken);
        await _transport.WriterStream.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Resizes the PTY terminal
    /// </summary>
    /// <param name="cols">Number of columns</param>
    /// <param name="rows">Number of rows</param>
    public void Resize(int cols, int rows)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_transport == null || !IsRunning)
        {
            throw new InvalidOperationException("PTY session is not running");
        }

        if (cols <= 0 || rows <= 0)
        {
            throw new ArgumentException("Columns and rows must be positive");
        }

        _transport.Resize(cols, rows);
    }

    /// <summary>
    /// Kills the PTY process
    /// </summary>
    public void Kill()
    {
        if (_transport != null && IsRunning)
        {
            _transport.Kill();
        }
    }

    /// <summary>
    /// Detaches the session: stops output forwarding and event subscriptions
    /// without killing the underlying process. The session server daemon holds
    /// the actual PTY file descriptors, so detaching on the GUI side means
    /// stopping the read loop and clearing event handlers.
    /// </summary>
    public void Detach()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (Interlocked.Exchange(ref _detached, 1) == 1) return;

        // Stop the read loop so output is no longer forwarded
        _readCts?.Cancel();

        // Clear the GUI-facing rendering handlers so a detached session forwards no more output.
        // Do NOT clear Exited: it is the session manager's lifecycle hook (OnSessionExited removes
        // and disposes the session). If we cleared it, a process that dies while detached would
        // never be reaped — pty:list would report a phantom forever and Kill() would no-op. The
        // read loop is cancelled above, so OnTransportProcessExited fires Exited directly instead.
        OutputReceived = null;
        ModeChanged = null;
        RichOutputReceived = null;

        // Unsubscribe from monitor events
        _monitor.ModeChanged -= OnMonitorModeChanged;
        _monitor.RichOutput -= OnMonitorRichOutput;
    }

    /// <summary>
    /// Creates a SessionInfo record from this session's current state for persistence.
    /// </summary>
    public SessionInfo ToSessionInfo()
    {
        var state = IsDetached ? SessionState.Detached
            : IsRunning ? SessionState.Running
            : SessionState.Exited;

        return new SessionInfo
        {
            Id = Id,
            Name = Name,
            Command = Command,
            Cwd = Cwd,
            Host = Host,
            TransportKind = TransportKind,
            Pid = Pid,
            State = state,
            Created = Created,
            LastAttached = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Gets the default shell for the current operating system
    /// </summary>
    /// <returns>Path to the default shell</returns>
    public static string GetDefaultShell() => Utilities.ShellResolver.GetDefaultShell();

    /// <summary>
    /// Finds an executable in the system PATH
    /// </summary>
    private static string? FindExecutableInPath(string executable)
        => Utilities.ShellResolver.FindExecutableInPath(executable);

    /// <summary>
    /// Locates the Git for Windows installation directory by checking git.exe on PATH,
    /// then common install locations.
    /// </summary>
    private static string? FindGitInstallation()
    {
        // Check if git.exe is on PATH — its parent is the cmd/ dir, parent of that is the install root
        var gitExe = FindExecutableInPath("git.exe");
        if (gitExe != null)
        {
            var cmdDir = Path.GetDirectoryName(gitExe);
            var installDir = cmdDir != null ? Path.GetDirectoryName(cmdDir) : null;
            if (installDir != null && Directory.Exists(Path.Combine(installDir, "bin")))
                return installDir;
        }

        // Fallback: check common install locations
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
            @"C:\Program Files\Git"
        ];
        foreach (var dir in candidates)
        {
            if (Directory.Exists(Path.Combine(dir, "bin")))
                return dir;
        }

        return null;
    }

    /// <summary>
    /// Event fired when the transport connection is lost (for remote transports).
    /// </summary>
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// The transport could not VERIFY this session (refused/errored re-attach, or reconnect
    /// exhausted). Deliberately NOT <see cref="Exited"/>: an exit reaps and disposes the session
    /// record, and "we could not check" is not "it died" — the process may well still be running
    /// on the daemon, waiting for the next attach.
    /// </summary>
    public event EventHandler<PtyUnverifiedEventArgs>? Unverified;

    /// <summary>
    /// Subscribes the transport's unverified signal, when it has one. Paired <c>-=</c> in
    /// <see cref="Dispose"/>; the transport is owned by this session, so the lifetimes match
    /// (same shape as the ProcessExited/Disconnected subscriptions beside it).
    /// </summary>
    private void SubscribeUnverified()
    {
        if (_transport is ISessionVerifyingTransport verifying)
            verifying.SessionUnverified += OnTransportSessionUnverified;
    }

    /// <summary>
    /// True when this session's transport can be asked to re-verify itself — i.e. it speaks to a
    /// daemon. A local PTY owns its child directly and has nothing to re-attach to.
    /// </summary>
    internal bool SupportsReattach => _transport is ISessionVerifyingTransport;

    /// <summary>
    /// User-driven Retry for a session frozen by <see cref="Unverified"/>: re-runs the transport's
    /// <c>session.attach</c> and, only if the daemon hands the session back, restores this session
    /// to live and restarts the read loop.
    ///
    /// <para>The read loop is stopped and awaited BEFORE the attach, not after: the transport
    /// replaces its output pipe on a successful re-attach, and a loop still reading the old,
    /// completed one would see EOF and unwind — or worse, consume bytes from the NEW one and then
    /// be cancelled, dropping them. Stopping first also means the tail runs while
    /// <c>_transportDisconnected</c> is still 1, which is what stops it firing a bogus
    /// <c>Exited</c> and reaping a session we are in the middle of recovering.</para>
    /// </summary>
    internal async Task<bool> TryReattachAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_transport is not ISessionVerifyingTransport verifying)
            return false;

        // BEFORE the cancel, unconditionally: the read loop's tail fires Exited for any loop that
        // ends without this flag, and Exited REAPS the session — so a Retry on a session that was
        // never unverified (an impatient user, a retry that raced the freeze) would delete the very
        // session it was recovering. The flag says "not live in THIS client right now", which is
        // exactly true from here until the attach answers.
        var previousRead = _readTask;
        Volatile.Write(ref _transportDisconnected, 1);
        _readCts?.Cancel();
        if (previousRead is not null)
        {
            try
            {
                await previousRead.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Best effort: a loop that will not unwind must not block the retry. It exits on
                // its own cancelled token and its tail is a no-op while _transportDisconnected is 1.
            }
        }

        // Refused because the program has ended: the read is started all the same, to pass on what is left and tell of the end.
        var live = await verifying.TryReattachAsync(cancellationToken);
        if (Volatile.Read(ref _disposed) == 1) return false;
        if (!live && !_exitCodeTcs.Task.IsCompleted)
            return false;

        Volatile.Write(ref _transportDisconnected, 0);
        Volatile.Write(ref _isRunning, 1);

        var stopped = _readCts;
        StartReading();
        stopped?.Dispose();
        return live;
    }

    private void OnTransportSessionUnverified(object? sender, TransportDisconnectedEventArgs e)
    {
        // Release, not close. Mark the transport as down so the read loop does not paint this as
        // an exit, then surface it — the session record stays in the manager for a later reattach.
        Volatile.Write(ref _transportDisconnected, 1);
        Unverified?.Invoke(this, new PtyUnverifiedEventArgs(Id, e.Reason));
        _readCts?.CancelAfter(TimeSpan.FromSeconds(1));
    }

    private void OnTransportProcessExited(object? sender, int exitCode)
    {
        _exitCodeTcs.TrySetResult(exitCode);

        // Detached: the read loop was already cancelled by Detach(), so it will not drain-and-fire
        // Exited. Fire directly so the session manager still reaps a process that dies while
        // detached (otherwise the session lingers as a zombie).
        if (IsDetached)
        {
            ExitCode = exitCode;
            Exited?.Invoke(this, new PtyExitEventArgs(Id, exitCode));
            return;
        }

        // Attached: don't fire Exited here — ReadOutputAsync will fire it after
        // draining all remaining output from the transport stream.
        // The PTY master may not EOF until Dispose(), so from now on the output's silence ends it too.
        _drain?.Known();
    }

    private void OnTransportDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        // The transport dropped (e.g. a VPN blip on a remote PTY) — the process is STILL RUNNING on
        // the session server. Do NOT invent a fake exit code or fire Exited: that would make the GUI
        // reap the session record and lose the ability to reattach, contradicting the tmux
        // architecture (and the exit-code comment in ReadOutputAsync that rejects fake codes).
        // Surface Disconnected so the GUI can show a detached state. Where the transport attaches again by itself the
        // same stream goes on, so its reader is left alone: stopped here, the terminal stayed without output for good.
        // OnTransportSessionUnverified stops it if the attach fails. Otherwise mark the disconnect, so that
        // ReadOutputAsync skips the Exited fire, and stop the read loop.
        if (!e.ComesBack) Volatile.Write(ref _transportDisconnected, 1);
        Disconnected?.Invoke(this, e);
        if (!e.ComesBack) _readCts?.CancelAfter(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Disposes of the PTY session and releases all resources
    /// </summary>
    public void Dispose()
    {
        // Thread-safe check-and-set using Interlocked
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Unsubscribe from monitor events
        _monitor.ModeChanged -= OnMonitorModeChanged;
        _monitor.RichOutput -= OnMonitorRichOutput;

        // Cancel the read task
        _readCts?.Cancel();

        // Unsubscribe from transport events
        if (_transport != null)
        {
            _transport.ProcessExited -= OnTransportProcessExited;
            _transport.Disconnected -= OnTransportDisconnected;
            if (_transport is ISessionVerifyingTransport verifying)
                verifying.SessionUnverified -= OnTransportSessionUnverified;
        }

        // Kill the process if still running, unless detached (process stays alive).
        // Kill first (so the read stream EOFs), THEN wait for the read loop to finish,
        // and only THEN WaitForExit. WaitForExit can call GetExitCodeAsync which sets
        // Tmds.Ssh's _skippingStdout — running it while a read is still in flight
        // reintroduces the "stdout is being skipped" error this ordering avoids.
        var shouldStop = _transport != null && IsRunning && !IsDetached;
        if (shouldStop)
        {
            try { _transport!.Kill(); }
            catch { /* process may have already exited */ }
        }

        // Wait for the read task to complete (the cancel above + Kill make it unwind) — unless
        // this Dispose is running INSIDE that task. A natural exit reaches here synchronously
        // from ReadOutputAsync's Exited event (PtySessionManager.OnSessionExited disposes the
        // session on the same call stack), and waiting on the task that is currently executing
        // us can only time out: a thread-second burned on every exit. The read loop has already
        // drained everything by then (the flag is set after the flush, before Exited fires), so
        // there is nothing left to wait for.
        if (Volatile.Read(ref _readLoopDrained) == 0)
        {
            try
            {
                _readTask?.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Ignore errors during cleanup
            }
        }

        if (shouldStop)
        {
            try { _transport!.WaitForExit(1000); }
            catch { /* best effort */ }
        }

        // Dispose terminal socket
        if (_terminalSocket != null)
        {
            try
            {
                _terminalSocket.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore errors during cleanup
            }
        }

        // Dispose resources. The transport's Dispose is guarded: a remote transport whose bridge
        // has dropped must not be able to abort this cleanup, or the session stays marked running
        // (IsRunning) with no process behind it.
        _readCts?.Dispose();
        _drain?.Dispose();
        try
        {
            _transport?.Dispose();
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log($"PTY transport dispose failed for session {Id}: {ex.Message}");
        }

        Volatile.Write(ref _isRunning, 0);
    }
}

/// <summary>
/// Event arguments for PTY output events
/// </summary>
public class PtyOutputEventArgs : EventArgs
{
    /// <summary>
    /// The session ID that produced this output
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// The output data from the PTY
    /// </summary>
    public string Data { get; }

    public PtyOutputEventArgs(string sessionId, string data)
    {
        SessionId = sessionId;
        Data = data;
    }
}

/// <summary>
/// Event arguments for PTY exit events
/// </summary>
public class PtyExitEventArgs : EventArgs
{
    /// <summary>
    /// The session ID that exited
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// The exit code of the process, or null if the exit code could not be determined
    /// </summary>
    public int? ExitCode { get; }

    public PtyExitEventArgs(string sessionId, int? exitCode)
    {
        SessionId = sessionId;
        ExitCode = exitCode;
    }
}

/// <summary>
/// Event arguments for "the session could not be VERIFIED" — the sibling of
/// <see cref="PtyExitEventArgs"/> that must never be mistaken for it. An exit deletes the session;
/// this one keeps it, because a refused attach or an exhausted reconnect says nothing about
/// whether the process is still running on the daemon.
/// </summary>
public class PtyUnverifiedEventArgs : EventArgs
{
    /// <summary>The session that could not be verified. It is still in the manager's list.</summary>
    public string SessionId { get; }

    /// <summary>Why verification failed, for display beside the tombstone/interruption.</summary>
    public string Reason { get; }

    public PtyUnverifiedEventArgs(string sessionId, string reason)
    {
        SessionId = sessionId;
        Reason = reason;
    }
}

/// <summary>
/// Event arguments for terminal mode change events
/// </summary>
public class PtyModeChangedEventArgs : EventArgs
{
    /// <summary>
    /// The session ID whose mode changed
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// The new terminal mode
    /// </summary>
    public TerminalMode Mode { get; }

    /// <summary>
    /// The reason for the mode change
    /// </summary>
    public TerminalModeReason Reason { get; }

    public PtyModeChangedEventArgs(string sessionId, TerminalMode mode, TerminalModeReason reason)
    {
        SessionId = sessionId;
        Mode = mode;
        Reason = reason;
    }
}

/// <summary>
/// Event arguments for rich mode output events
/// </summary>
public class PtyRichOutputEventArgs : EventArgs
{
    /// <summary>
    /// The session ID that produced this output
    /// </summary>
    public string SessionId { get; }

    /// <summary>
    /// The stripped/processed output data for rich mode rendering
    /// </summary>
    public string Data { get; }

    public PtyRichOutputEventArgs(string sessionId, string data)
    {
        SessionId = sessionId;
        Data = data;
    }
}
