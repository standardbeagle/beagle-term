using BeagleTerm.App;
using BeagleTerm.PtyHost;
using BeagleTerm.Utilities;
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
    private int _exitRaised;

    public int Pid => _connection?.Pid ?? -1;
    public Stream ReaderStream => _connection?.ReaderStream ?? throw new InvalidOperationException("Transport not started");
    public Stream WriterStream => _connection?.WriterStream ?? throw new InvalidOperationException("Transport not started");
    public string TransportKind => "local";
    public string Host => "local";

    public event EventHandler<int>? ProcessExited;
#pragma warning disable CS0067 // Interface-required event; local transport never disconnects unexpectedly
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
#pragma warning restore CS0067

    /// <summary>
    /// Where a local PTY starts when the caller could not name a directory.
    ///
    /// <para>
    /// Home, never <c>Environment.CurrentDirectory</c>. The session server states this rule for
    /// its own PTYs (<c>SessionRpcHandler.HandleSessionCreate</c>: "then $HOME. Never use
    /// Environment.CurrentDirectory") and this is the same decision on the GUI side. The process
    /// cwd is wherever the app happened to be launched from — <c>C:\Windows\System32</c> for an
    /// elevated or shell-activated start — so a local terminal whose session could not report a
    /// directory opened there. An unresolved cwd is not a reason to pick a system directory; home
    /// is the answer a shell would give.
    /// </para>
    /// <para>
    /// Empty counts as absent, not as a directory: the caller's cwd arrives as a string and an
    /// unresolved one has historically been <c>""</c>, which <c>??</c> would have passed straight
    /// through to the spawn.
    /// </para>
    /// </summary>
    internal static string ResolveStartDirectory(string? requested)
        => string.IsNullOrEmpty(requested)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : requested;

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        // Written as a Windows command line by the real argv rules (WindowsCommandLine.ForPortaPty):
        // Porta.Pty's own joining split and merged arguments with quotes and trailing backslashes.
        var (commandLine, verbatim) = WindowsCommandLine.ForPortaPty(options.Args, OperatingSystem.IsWindows());
        var portaOptions = new Porta.Pty.PtyOptions
        {
            App = options.Command,
            CommandLine = commandLine,
            VerbatimCommandLine = verbatim,
            Cols = options.Cols,
            Rows = options.Rows,
            Cwd = ResolveStartDirectory(options.Cwd),
            Name = $"beagle-term-{Guid.NewGuid():N}",
            Environment = options.Environment,
            // Unix: the non-blocking controller, so disposing releases the master even under a parked read (PtyAsyncIo).
            UseAsyncIo = !OperatingSystem.IsWindows() && PtyAsyncIo.Enabled,
        };

        IPtyConnection connection;
        try { connection = await PtyProvider.SpawnAsync(portaOptions, ct); }
        // Its message quotes the whole command line, and every caller logs what it catches.
        catch (Exception ex) when (CommandLog.StartFault(options.Command, options.Args, ex) is { } fault) { throw fault; }
        Listen(connection);
    }

    /// <summary>Takes the connection and hears of its program's end, whenever that was.</summary>
    internal void Listen(IPtyConnection connection)
    {
        _connection = connection;
        _connection.ProcessExited += OnProcessExited;
        // A program that ended before this line raised its event to nobody, and on Windows its output never ends either.
        // Subscribed first, then asked: whichever hears of the exit tells it, once.
        if (UnheardExit.Of(_connection) is { } code) RaiseExited(code);
    }

    public void Resize(int cols, int rows)
    {
        if (_connection == null) throw new InvalidOperationException("Transport not started");
        // Porta.Pty (2.2.6 too) resizes by the raw fd number even after Dispose (tomlm/Porta.Pty#38): never after ours.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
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

    private void OnProcessExited(object? sender, PtyExitedEventArgs e) => RaiseExited(UnheardExit.Of(e));

    private void RaiseExited(int exitCode)
    {
        if (Interlocked.Exchange(ref _exitRaised, 1) != 0) return;
        // The PTY library's thread: what escapes here ends the app.
        CallbackGuard.Run("local pty exit", m => DiagnosticLog.Log(m), () => ProcessExited?.Invoke(this, exitCode));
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
