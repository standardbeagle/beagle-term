using BeagleTerm.Utilities;
using System.Diagnostics;
using System.Text;
using Porta.Pty;

namespace BeagleTerm.PtyHost;

/// <summary>
/// A child over plain stdio pipes (<c>spawn {stdio: true}</c>), presented as the <see cref="IPtyConnection"/> a
/// <see cref="HostSession"/> serves: stdout is the output, stdin takes the input, stderr goes line by line to
/// <see cref="StartStderr"/>'s sink. A line-protocol agent (the Claude CLI's <c>stream-json</c>) refuses a terminal
/// — its stdin would be a tty — so it gets pipes, and in the host they outlive the session server as a terminal does.
/// </summary>
internal sealed class StdioChild : IPtyConnection
{
    /// <summary>The most characters of one stderr line kept; the rest is counted.</summary>
    internal const int MaxStderrLineChars = 8 * 1024;

    private readonly Process _process;
    private readonly object _exitLock = new();
    private EventHandler<PtyExitedEventArgs>? _processExited;
    private bool _hasExited;
    private int _exitCode;
    private int _disposed;

    private readonly Action<string> _say;

    private StdioChild(Process process, Action<string> say)
    {
        _process = process;
        _say = say;
        Pid = process.Id;
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => MarkExited();
        if (_process.HasExited) MarkExited();
    }

    public static StdioChild Start(string app, IEnumerable<string> args, string? cwd, IReadOnlyDictionary<string, string> environment, bool inheritEnvironment, Action<string> say)
    {
        var psi = new ProcessStartInfo
        {
            FileName = app,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrEmpty(cwd) ? Environment.CurrentDirectory : cwd,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (!inheritEnvironment) psi.Environment.Clear();
        foreach (var (k, v) in environment) psi.Environment[k] = v;
        var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new InvalidOperationException($"failed to start {BeagleTerm.Utilities.CommandLog.Program(app)}");
        return new StdioChild(process, say);
    }

    public Stream ReaderStream => _process.StandardOutput.BaseStream;
    public Stream WriterStream => _process.StandardInput.BaseStream;
    public int Pid { get; }
    public int ExitCode { get { lock (_exitLock) return _exitCode; } }
    public bool HasExited { get { lock (_exitLock) return _hasExited; } }

    /// <summary>Raised once at exit, also to a handler added after it. The args are null: the session reads <see cref="ExitCode"/>.</summary>
    public event EventHandler<PtyExitedEventArgs>? ProcessExited
    {
        add
        {
            if (value is null) return;
            lock (_exitLock)
            {
                if (!_hasExited) { _processExited += value; return; }
            }
            ThreadPool.QueueUserWorkItem(_ => CallbackGuard.Run("stdio child exit", _say, () => value(this, null!)));
        }
        remove { lock (_exitLock) _processExited -= value; }
    }

    private void MarkExited()
    {
        EventHandler<PtyExitedEventArgs>? handlers;
        lock (_exitLock)
        {
            if (_hasExited) return;
            try { _exitCode = _process.ExitCode; } catch { _exitCode = -1; }
            _hasExited = true;
            handlers = _processExited;
            _processExited = null;
        }
        // Also the runtime's own event thread: what escapes here ends the host and every terminal in it.
        CallbackGuard.Run("stdio child exit", _say, () => handlers?.Invoke(this, null!));
    }

    /// <summary>
    /// Drains stderr into <paramref name="onLine"/>, bounded per line. Never optional: a child whose stderr pipe fills
    /// blocks on the write and stops producing on stdout — an agent frozen mid-turn.
    /// </summary>
    public void StartStderr(Action<string> onLine) => _ = Task.Run(async () =>
    {
        try
        {
            var reader = _process.StandardError;
            var buffer = new char[4096];
            var line = new StringBuilder();
            long dropped = 0;
            void Emit()
            {
                if (line.Length > 0 && line[^1] == '\r') line.Length--;
                onLine(dropped > 0 ? $"{line} [beagleterm: {dropped} more characters dropped]" : line.ToString());
                line.Clear();
                dropped = 0;
            }
            void Append(ReadOnlySpan<char> chunk)
            {
                var take = Math.Min(Math.Max(0, MaxStderrLineChars - line.Length), chunk.Length);
                line.Append(chunk[..take]);
                dropped += chunk.Length - take;
            }
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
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
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The child is gone and its pipe with it.
        }
    });

    public bool WaitForExit(int milliseconds)
    {
        if (!_process.WaitForExit(milliseconds)) return false;
        MarkExited();
        return true;
    }

    /// <summary>A pipe has no geometry.</summary>
    public void Resize(int cols, int rows) { }

    /// <summary>Ends the child and every process under it, as a direct pipes spawn's kill does.</summary>
    public void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    /// <summary>The same kill whatever <paramref name="entireProcessTree"/> says: a pipes child's helpers die with it.</summary>
    public async Task KillAsync(bool entireProcessTree = true, TimeSpan? grace = null)
    {
        Kill();
        using var cts = new CancellationTokenSource(grace ?? TimeSpan.FromSeconds(5));
        try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
        if (_process.HasExited) MarkExited();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Kill();
        try { _process.Dispose(); } catch { }
    }
}
