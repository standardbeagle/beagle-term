using System.Diagnostics;
using System.Reflection;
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
            // Cache it: Process.ExitCode throws once the handle is disposed, and the exit event
            // can be observed after teardown has begun.
            try { _exitCode = _process.ExitCode; } catch { _exitCode = -1; }
            ProcessExited?.Invoke(this, MakeExitedArgs(_exitCode));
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

    private static PtyExitedEventArgs MakeExitedArgs(int exitCode)
        => (PtyExitedEventArgs)ExitedArgsCtor.Invoke([exitCode]);

    public static PipeProcessConnection Spawn(
        string command, string[]? args, string? cwd, IDictionary<string, string>? environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            // Kept separate from stdout: the protocol stream must not have warnings and stack
            // traces interleaved into it. Drained to the log instead — see below.
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrEmpty(cwd) ? Environment.CurrentDirectory : cwd
        };

        foreach (var arg in args ?? [])
            psi.ArgumentList.Add(arg);

        if (environment is not null)
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start '{command}'");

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
                string? line;
                while ((line = await _process.StandardError.ReadLineAsync()) is not null)
                    ServerLog.Log($"pipe-process pid={SafePid} stderr: {line}");
            }
            catch (Exception ex)
            {
                ServerLog.Log($"pipe-process stderr drain ended: {ex.Message}");
            }
        });
    }

    public Stream ReaderStream => _process.StandardOutput.BaseStream;
    public Stream WriterStream => _process.StandardInput.BaseStream;

    public int Pid => SafePid;
    public int ExitCode => _exitCode;

    public event EventHandler<PtyExitedEventArgs>? ProcessExited;

    private int SafePid
    {
        // Id throws once the process object is disposed; a stale pid in a log line beats a crash
        // in a logging path.
        get { try { return _process.Id; } catch { return -1; } }
    }

    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);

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
