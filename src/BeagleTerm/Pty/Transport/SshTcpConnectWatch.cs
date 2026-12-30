using Microsoft.Extensions.Logging;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Bounds the TCP connect inside a Tmds.Ssh <c>ConnectAsync</c> on its own, shorter budget, so a
/// host that silently drops packets fails in seconds instead of running out the whole
/// handshake-and-auth budget.
///
/// <para>
/// A host that is down, or reached through a VPN that is down, does not refuse a connection — it
/// never answers. Tmds.Ssh has one timeout for TCP + handshake + auth, so an unanswered SYN used to
/// sit out the full 15s <see cref="WorkspaceConnection.SshAuthTimeoutMs"/> machine budget — 15.0s
/// to Failed for a blackholed host (192.0.2.1, 198.51.100.x) — and every "is the VPN up?" moment
/// cost the user that long. Fifteen seconds is right for a slow handshake or a slow auth
/// server; it is far too long to learn that nothing is listening, and the two cannot be told apart
/// while one clock covers both.
/// </para>
///
/// <para>
/// Tmds.Ssh exposes no public seam for the connect phase: <see cref="Tmds.Ssh.Proxy"/> is abstract
/// over internal types, and the session's connection info is internal. What it does expose is the
/// <see cref="ILoggerFactory"/> every client (and every ProxyJump client it creates) logs through,
/// and it logs <c>HostConnect</c> immediately before each socket connect and its next event
/// (<c>LocalVersion</c>, or <c>CouldNotConnect</c>) only after the socket connect returns. This
/// factory watches that window: <c>HostConnect</c> arms the budget, any later event disarms it.
/// A pre-connect probe was the alternative and was rejected: it dials what the URI says, while
/// Tmds.Ssh dials what <c>~/.ssh/config</c> says — through a ProxyJump bastion, a direct probe
/// would fail a host that is perfectly reachable.
/// </para>
///
/// <para>
/// The socket connect is <see cref="SshAddressDial"/>'s, which logs the same <c>HostConnect</c>
/// first: the budget covers the name lookup and every address of the host together.
/// </para>
///
/// <para>
/// Library drift fails SAFE in both directions that matter: if <c>HostConnect</c> is renamed the
/// watch never arms and the connect falls back to the stage budget, exactly as before; if an event
/// is added between it and the socket connect, the window closes early, same result. Only a
/// library that stopped logging after the TCP connect could cut a working connect short, and
/// <c>SshTcpConnectWatchTests</c> pins that against a real Tmds.Ssh client.
/// </para>
/// </summary>
internal sealed class SshTcpConnectWatch : ILoggerFactory
{
    /// <summary>The Tmds.Ssh event logged immediately before a socket connect.</summary>
    internal const string HostConnectEventName = "HostConnect";

    private readonly CancellationTokenSource _expired;
    private readonly TaskCompletionSource _tcpConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private bool _armed;
    private bool _stopped;
    private int _connectAttempts;

    /// <param name="budget">How long one socket connect may go unanswered.</param>
    /// <param name="timeProvider">Clock source; tests inject a fake one.</param>
    public SshTcpConnectWatch(TimeSpan budget, TimeProvider? timeProvider = null)
    {
        Budget = budget;
        _expired = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider ?? TimeProvider.System);
    }

    /// <summary>How long one socket connect may go unanswered.</summary>
    public TimeSpan Budget { get; }

    /// <summary>Cancelled when a socket connect has gone unanswered for <see cref="Budget"/>.</summary>
    public CancellationToken Expired => _expired.Token;

    public bool HasExpired => _expired.IsCancellationRequested;

    /// <summary>Socket connects seen starting (one per hop: a ProxyJump connect counts its bastion).</summary>
    public int ConnectAttempts
    {
        get { lock (_gate) return _connectAttempts; }
    }

    /// <summary>
    /// Completes the first time an armed window is closed by a later event — the socket connect
    /// returned. Diagnostic and test evidence that the watch saw a whole TCP phase.
    /// </summary>
    public Task TcpConnectReturned => _tcpConnected.Task;

    /// <summary>
    /// Stops watching. Called once the SSH connect is over: the client keeps this factory for its
    /// lifetime, and a disarmed watch must not be re-armed by anything it logs later.
    /// </summary>
    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            Disarm();
        }
    }

    internal void Observe(EventId eventId)
    {
        lock (_gate)
        {
            if (_stopped || _expired.IsCancellationRequested) return;

            if (string.Equals(eventId.Name, HostConnectEventName, StringComparison.Ordinal))
            {
                _connectAttempts++;
                _armed = true;
                _expired.CancelAfter(Budget);
                return;
            }

            if (_armed)
            {
                Disarm();
                _tcpConnected.TrySetResult();
            }
        }
    }

    private void Disarm()
    {
        if (!_armed) return;
        _armed = false;
        if (!_expired.IsCancellationRequested)
            _expired.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    // Information and above only: everything this watch reads is logged at Information or Error,
    // and enabling Trace would make Tmds.Ssh format every packet it sends for nobody.
    private bool IsWatching(LogLevel level)
    {
        if (level < LogLevel.Information) return false;
        lock (_gate) return !_stopped;
    }

    public ILogger CreateLogger(string categoryName) => new WatchLogger(this);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
        Stop();
        _expired.Dispose();
    }

    private sealed class WatchLogger(SshTcpConnectWatch owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => owner.IsWatching(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (owner.IsWatching(logLevel))
                owner.Observe(eventId);
        }
    }
}
