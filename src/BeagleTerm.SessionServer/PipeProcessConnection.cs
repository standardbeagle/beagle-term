using System.Diagnostics;
using System.Reflection;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A child process wired up over ordinary stdio PIPES, presented as an <see cref="IPtyConnection"/>
/// so everything downstream — <c>ManagedProcess</c>, the output ring, attach/detach — is unchanged.
///
/// <para>
/// Not every child wants a terminal. A CLI that speaks a line protocol (the Claude CLI's
/// <c>stream-json</c> over stdin/stdout) wants pipes, and giving it a PTY actively breaks it: with
/// a PTY its stdin IS a tty, so the CLI cannot tell that input is being piped to it and refuses to
/// start —
/// <c>"Input must be provided either through stdin or as a prompt argument when using --print"</c>.
/// Satisfying that by passing a prompt on the command line makes the CLI answer that prompt and
/// exit, which is one-shot behaviour, not a chat.
/// </para>
/// <para>
/// A PTY is for programs that draw: <c>/x</c>, htop, vim, a shell. Those need the terminal
/// semantics — a window size, a line discipline, an alternate screen. A JSONL protocol needs none
/// of it, and pays for it with a mangled stream (echo, CR translation, width-based wrapping).
/// </para>
/// <para>
/// <see cref="Resize"/> is therefore a no-op rather than an error: a caller holding an
/// <see cref="IPtyConnection"/> may resize it without knowing which kind it has, and a pipe simply
/// has no geometry to change.
/// </para>
/// </summary>
internal sealed class PipeProcessConnection : IPtyConnection
{
    private readonly Process _process;
    private int _exitCode;
    private bool _disposed;

    private PipeProcessConnection(Process process)
    {
        _process = process;

        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) =>
        {
            EventHandler<PtyExitedEventArgs>? handlers;
            lock (_exitLock)
            {
                CaptureExitCodeLocked();
                _hasExited = true;
                handlers = _processExited;
                _processExited = null;
            }
            // The runtime's own event thread: what escapes here ends the daemon.
            CallbackGuard.Run("pipe process exit", m => ServerLog.Log(m), () => handlers?.Invoke(this, MakeExitedArgs(_exitCode)));
        };
    }

    /// <summary>
    /// Builds the library's exit event args.
    ///
    /// <para>
    /// Reflection, reluctantly: <c>PtyExitedEventArgs</c> has exactly one constructor and it is
    /// internal to Porta.Pty, which never anticipated an <see cref="IPtyConnection"/> implemented
    /// outside the library. The alternative — raising the event with null, as the test fake does —
    /// would NullReference in <c>ManagedProcess.OnProcessExited</c>, which reads
    /// <c>e.ExitCode</c> to record how the process ended.
    /// </para>
    /// <para>
    /// Resolved once and cached. If a future Porta.Pty changes the signature this throws at
    /// startup of the first pipe process rather than silently reporting the wrong exit code.
    /// </para>
    /// </summary>
    private static readonly ConstructorInfo ExitedArgsCtor =
        typeof(PtyExitedEventArgs).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, types: [typeof(int)], modifiers: null)
        ?? throw new InvalidOperationException(
            "Porta.Pty.PtyExitedEventArgs(int) not found — the library's exit event args changed shape.");

    internal static PtyExitedEventArgs MakeExitedArgs(int exitCode)
        => (PtyExitedEventArgs)ExitedArgsCtor.Invoke([exitCode]);

    /// <summary>
    /// The daemon's pipes spawn. In the PTY host when this daemon uses one and the host runs pipes children
    /// (<see cref="BeagleTerm.PtyHost.Protocol.PtyHostProtocol.Features.Stdio"/>): the child then outlives this process
    /// and a live upgrade hands it on like a terminal (docs/design/live-upgrade.md §10). Anything the host cannot do is
    /// done here instead — a refused spawn is retried directly, so a missing program fails with the direct spawn's own
    /// exception, as before. Never one Windows blocked (<see cref="ProgramBlockedException"/>), nor one the host was asked for and did not answer
    /// (<see cref="PtyHost.PtyHostSpawnUnsureException"/>): it may have started it.
    /// </summary>
    public static async Task<IPtyConnection> SpawnAsync(
        string command, string[]? args, string? cwd, IDictionary<string, string>? environment, CancellationToken ct)
    {
        if (PtyHost.PtyHostRouting.Enabled && await PtyHost.PtyHostRouting.GetAsync(ct).ConfigureAwait(false) is { } host
            && host.Has(BeagleTerm.PtyHost.Protocol.PtyHostProtocol.Features.Stdio))
        {
            try { return await host.SpawnStdioAsync(command, args ?? [], cwd, environment, ct).ConfigureAwait(false); }
            catch (PtyHost.PtyHostRequestException ex) when (ProgramBlockedException.From(command, ex) is { } blocked) { throw blocked; }
            catch (Exception ex) when (ex is PtyHost.PtyHostRequestException or PtyHost.PtyHostNotAskedException)
            {
                ServerLog.Log($"ptyhost: pipes spawn of {CommandLog.Program(command)} not taken by the host ({ex.GetType().Name}); spawning directly");
            }
        }
        return Spawn(command, args, cwd, environment);
    }

    public static PipeProcessConnection Spawn(
        string command, string[]? args, string? cwd, IDictionary<string, string>? environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = BeagleTerm.Utilities.LaunchDirectory.Program(command),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            // Kept separate from stdout: the protocol stream must not have warnings and stack
            // traces interleaved into it. Drained to the log instead — see below.
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Home when none was named, never the daemon's own working directory (LaunchDirectory.ForDaemon: /).
            WorkingDirectory = string.IsNullOrEmpty(cwd) ? BeagleTerm.Utilities.LaunchDirectory.ForChildren() : cwd
        };

        foreach (var arg in args ?? [])
            psi.ArgumentList.Add(arg);

        if (environment is not null)
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;

        var process = new Process { StartInfo = psi };
        bool started;
        try { started = process.Start(); }
        // Its message quotes the file name it was given, which can be a whole command line, and callers log it.
        catch (Exception ex) when (CommandLog.StartFault(command, args, ex) is { } fault) { throw fault; }
        if (!started)
            throw new InvalidOperationException($"Failed to start {CommandLog.Name(command, args)}");

        var connection = new PipeProcessConnection(process);
        connection.DrainStandardError();
        return connection;
    }

    /// <summary>
    /// Reads stderr to the log, on its own task.
    ///
    /// <para>
    /// Draining is not optional even though nothing consumes the text: a child whose stderr pipe
    /// fills up blocks on the write and stops producing on stdout, which presents as an agent that
    /// has silently frozen mid-turn. Logging it also means a CLI that refuses to start says why
    /// somewhere findable, rather than the daemon reporting only an exit code.
    /// </para>
    /// </summary>
    private void DrainStandardError()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await DrainLinesAsync(_process.StandardError, MaxStderrLineChars,
                    line => ServerLog.Log($"pipe-process pid={SafePid} stderr: {line}"));
            }
            catch (Exception ex)
            {
                ServerLog.Log($"pipe-process stderr drain ended: {ex.Message}");
            }
        });
    }

    /// <summary>The most characters of one stderr line that reach the log.</summary>
    internal const int MaxStderrLineChars = 8 * 1024;

    /// <summary>
    /// Reads <paramref name="reader"/> to its end, handing each line to <paramref name="onLine"/>
    /// with at most <paramref name="maxLineChars"/> characters kept per line.
    ///
    /// <para>
    /// <c>ReadLineAsync</c> accumulates until it sees a newline, however far away that is: a child
    /// that wrote megabytes of stderr with no newline (a progress bar redrawn with <c>\r</c>, a
    /// binary dump, a minified bundle in a stack trace) grew one string without bound in the daemon
    /// — the process every live PTY session depends on. The same reasoning as
    /// <c>ServerClient.ReadLineAsync</c>'s frame cap. The excess is counted, not kept, and the
    /// logged line says how much was dropped.
    /// </para>
    /// </summary>
    internal static async Task DrainLinesAsync(TextReader reader, int maxLineChars, Action<string> onLine)
    {
        var buffer = new char[4096];
        var line = new System.Text.StringBuilder();
        long dropped = 0;

        void Emit()
        {
            if (line.Length > 0 && line[^1] == '\r') line.Length--;
            onLine(dropped > 0 ? $"{line} [beagleterm: {dropped} more characters dropped]" : line.ToString());
            line.Clear();
            dropped = 0;
        }

        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != '\n') continue;
                Append(buffer.AsSpan(start, i - start));
                Emit();
                start = i + 1;
            }
            Append(buffer.AsSpan(start, read - start));
        }

        if (line.Length > 0 || dropped > 0) Emit();

        void Append(ReadOnlySpan<char> chunk)
        {
            var room = Math.Max(0, maxLineChars - line.Length);
            var take = Math.Min(room, chunk.Length);
            line.Append(chunk[..take]);
            dropped += chunk.Length - take;
        }
    }

    public Stream ReaderStream => _process.StandardOutput.BaseStream;
    public Stream WriterStream => _process.StandardInput.BaseStream;

    public int Pid => SafePid;
    public int ExitCode
    {
        get { lock (_exitLock) return _exitCode; }
    }

    private readonly object _exitLock = new();
    private EventHandler<PtyExitedEventArgs>? _processExited;
    private bool _hasExited;
    private bool _exitCodeCaptured;

    /// <summary>
    /// Under <see cref="_exitLock"/>: records the child's code, once. Cached because
    /// <c>Process.ExitCode</c> throws once the handle is disposed, and the exit can be observed
    /// after teardown has begun.
    /// </summary>
    private void CaptureExitCodeLocked()
    {
        if (_exitCodeCaptured) return;
        try { _exitCode = _process.ExitCode; } catch { _exitCode = -1; }
        _exitCodeCaptured = true;
    }

    /// <summary>
    /// Raised once, when the process exits — also for a handler added AFTER it exited. Every subscriber
    /// adds its handler after <see cref="Spawn"/> has returned, and a process that exits at once (a
    /// command that is not there, an <c>exit 3</c>) used to raise the event to nobody: its
    /// <see cref="ManagedProcess"/> never heard and the process stayed "running" for good. A late handler
    /// is called on the thread pool, as the exit event itself is, never inside the caller's
    /// <c>+=</c> (which is in a constructor).
    /// </summary>
    public event EventHandler<PtyExitedEventArgs>? ProcessExited
    {
        add
        {
            if (value is null) return;
            lock (_exitLock)
            {
                if (!_hasExited)
                {
                    _processExited += value;
                    return;
                }
            }
            var args = MakeExitedArgs(_exitCode);
            ThreadPool.QueueUserWorkItem(_ => CallbackGuard.Run("pipe process exit", m => ServerLog.Log(m), () => value(this, args)));
        }
        remove
        {
            lock (_exitLock) _processExited -= value;
        }
    }

    private int SafePid
    {
        // Id throws once the process object is disposed; a stale pid in a log line beats a crash
        // in a logging path.
        get { try { return _process.Id; } catch { return -1; } }
    }

    /// <summary>
    /// True once the child has exited — and then <see cref="ExitCode"/> is its real code. The OS
    /// reports the exit (this wait) before <c>Process.Exited</c> runs on the thread pool, and the
    /// code used to be recorded only there, so a reader that saw "exited" here could read 0 for a
    /// child that exited 42: <see cref="PtyExitTracker"/> takes the connection's code exactly
    /// this way when the read loop ends before the exit event arrives.
    /// </summary>
    public bool WaitForExit(int milliseconds)
    {
        if (!_process.WaitForExit(milliseconds)) return false;
        lock (_exitLock) CaptureExitCodeLocked();
        return true;
    }

    /// <summary>No geometry to change. See the class remarks.</summary>
    public void Resize(int cols, int rows) { }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"pipe-process kill failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Kill();
        try { _process.Dispose(); } catch { /* best effort */ }
    }
}
