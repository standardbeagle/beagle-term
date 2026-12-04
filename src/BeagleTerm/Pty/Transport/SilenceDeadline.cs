namespace BeagleTerm.Pty.Transport;

/// <summary>
/// A deadline on SILENCE, not on duration: its <see cref="Token"/> cancels once
/// <see cref="Silence"/> passes with no <see cref="Touch"/>, so a large transfer that keeps moving
/// is never cut off while one whose peer has stopped reading fails promptly. Linked to the
/// caller's token, which <see cref="Expired"/> tells apart from the deadline itself.
///
/// <para>
/// The SSH bootstrap upload (<c>WorkspaceConnection.RunUploadWithInactivityTimeoutAsync</c>) and
/// the SSH tree upload (<c>WorkspaceConnection.UploadTreeAsync</c>) both run under one. The tree
/// upload had no deadline at all: a host that stopped reading the tar stream parked the write on
/// the channel's flow-control window forever.
/// </para>
/// </summary>
internal sealed class SilenceDeadline : IDisposable
{
    private readonly CancellationTokenSource _timer;
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _caller;
    private TimeSpan _silence;

    /// <param name="time">The clock the silence is measured on; the system clock unless a test drives it.</param>
    public SilenceDeadline(TimeSpan silence, CancellationToken callerToken, TimeProvider? time = null)
    {
        _silence = silence;
        _caller = callerToken;
        _timer = new CancellationTokenSource(Timeout.InfiniteTimeSpan, time ?? TimeProvider.System);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _timer.Token);
        _timer.CancelAfter(silence);
    }

    /// <summary>Cancelled by the caller's token or by the silence elapsing.</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>The current silence budget.</summary>
    public TimeSpan Silence => _silence;

    /// <summary>Activity: restarts the silence budget. A no-op once the deadline has fired.</summary>
    public void Touch()
    {
        try
        {
            if (!_cts.IsCancellationRequested) _timer.CancelAfter(_silence);
        }
        catch (ObjectDisposedException)
        {
            // A late callback after the operation ended; nothing left to keep alive.
        }
    }

    /// <summary>Changes the budget for the next phase and restarts it.</summary>
    public void Rearm(TimeSpan silence)
    {
        _silence = silence;
        Touch();
    }

    /// <summary>
    /// True when the deadline — not the caller — ended the operation: the token fired while the
    /// caller's own token did not.
    /// </summary>
    public bool Expired => _cts.IsCancellationRequested && !_caller.IsCancellationRequested;

    public void Dispose()
    {
        _cts.Dispose();
        _timer.Dispose();
    }
}
