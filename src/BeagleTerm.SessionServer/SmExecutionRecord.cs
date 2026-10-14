namespace BeagleTerm.SessionServer;

/// <summary>
/// One accepted <c>sm.exec</c> (queued or running), bound to the manager it was submitted to so a
/// targeted <c>sm.cancel</c> can be checked against the manager the caller names.
///
/// <para>
/// It carries the two decisions that must each be made exactly once, because two parties race to
/// make them:
/// </para>
/// <list type="bullet">
/// <item><b>Start or never.</b> The drain loop starting the command and <c>sm.cancel</c> cancelling
/// it while queued. Whoever wins decides; a cancel that wins means the command will never touch
/// the runspace, so the cancel can report it finished at once.</item>
/// <item><b>Settle once.</b> The execution's ONE terminal report (its <c>sm.complete</c> and the
/// transcript's Complete entry). The command finishing, a queued cancel, and the cancel watchdog
/// that gives up on a pipeline that will not stop can each produce it; only the first does, so a
/// client never sees two completions for one execution — and never zero.</item>
/// </list>
/// </summary>
internal sealed class SmExecutionRecord(string sessionId, CancellationTokenSource cts)
{
    private const int Queued = 0, Running = 1, CancelledWhileQueued = 2;
    private int _phase = Queued;
    private int _settled;

    public string SessionId { get; } = sessionId;

    public CancellationTokenSource Cts { get; } = cts;

    /// <summary>The drain loop is about to run it. False: it was cancelled first and must not run.</summary>
    public bool TryStart() => Interlocked.CompareExchange(ref _phase, Running, Queued) == Queued;

    /// <summary><c>sm.cancel</c> on a command that has not started. True: it now never will.</summary>
    public bool TryCancelQueued() =>
        Interlocked.CompareExchange(ref _phase, CancelledWhileQueued, Queued) == Queued;

    public bool IsRunning => Volatile.Read(ref _phase) == Running;

    public bool IsSettled => Volatile.Read(ref _settled) == 1;

    /// <summary>Claims the one terminal report. False: someone already made it.</summary>
    public bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;
}
