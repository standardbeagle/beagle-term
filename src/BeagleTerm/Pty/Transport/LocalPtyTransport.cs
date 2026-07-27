using Porta.Pty;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Local PTY transport using Porta.Pty. Drop-in replacement for the previous
/// direct IPtyConnection usage in PtySession.
/// </summary>
public sealed class LocalPtyTransport : IPtyTransport
{
    private IPtyConnection? _connection;
    private int _disposed;

    public int Pid => _connection?.Pid ?? -1;
    public Stream ReaderStream => _connection?.ReaderStream ?? throw new InvalidOperationException("Transport not started");
    public Stream WriterStream => _connection?.WriterStream ?? throw new InvalidOperationException("Transport not started");
    public string TransportKind => "local";
    public string Host => "local";

    public event EventHandler<int>? ProcessExited;
#pragma warning disable CS0067 // Interface-required event; local transport never disconnects unexpectedly
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
#pragma warning restore CS0067

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        var portaOptions = new Porta.Pty.PtyOptions
        {
            App = options.Command,
            CommandLine = options.Args,
            Cols = options.Cols,
            Rows = options.Rows,
            Cwd = options.Cwd ?? Environment.CurrentDirectory,
            Name = $"beagle-term-{Guid.NewGuid():N}",
            Environment = options.Environment
        };

        _connection = await PtyProvider.SpawnAsync(portaOptions, ct);
        // Porta.Pty leaves the master fd inheritable; mark it CLOEXEC so it does
        // not leak into shells forked by future sessions (see PtyCloexec).
        BeagleTerm.Utilities.PtyCloexec.TryMarkCloexec(_connection.ReaderStream);
        _connection.ProcessExited += OnProcessExited;
    }

    public void Resize(int cols, int rows)
    {
        if (_connection == null) throw new InvalidOperationException("Transport not started");
        _connection.Resize(cols, rows);
    }

    public void Kill()
    {
        _connection?.Kill();
    }

    public bool WaitForExit(int timeoutMs)
    {
        return _connection?.WaitForExit(timeoutMs) ?? true;
    }

    private void OnProcessExited(object? sender, PtyExitedEventArgs e)
    {
        ProcessExited?.Invoke(this, e.ExitCode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        if (_connection != null)
        {
            _connection.ProcessExited -= OnProcessExited;
            _connection.Dispose();
        }
    }
}
