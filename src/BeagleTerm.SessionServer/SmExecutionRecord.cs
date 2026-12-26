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

    /// <summary>The command as typed (what a re-run after a server replace runs again). Never logged.</summary>
    public string? Command { get; init; }

    /// <summary>What a rule runs instead of <see cref="Command"/> (<see cref="Enhanced.EnhancedCommands"/>), or null.</summary>
    public Enhanced.EnhancedMatch? Enhanced { get; init; }

    /// <summary>The CLI order and accept id this command was accepted under (docs/features/cli.md), if any.</summary>
    public long? ConsoleSeq { get; init; }
    public string? AcceptId { get; init; }

    /// <summary>
    /// Why the command was stopped from inside its own turn — the user cancelled its prompt, or nobody answered it
    /// (<see cref="ConsolePromptBroker"/>) — reported as the error its cancelled completion carries. Set before the
    /// prompt ends the pipeline, so an execution that holds one is reported cancelled whether or not the engine saw the
    /// stop in time. Null for any other cancel, which carries none.
    /// </summary>
    public string? CancelReason => Volatile.Read(ref _cancelReason);
    private string? _cancelReason;

    /// <summary>
    /// Records why the command was stopped. The first reason stays: a command that goes on after its prompt ended (a
    /// <c>catch</c>, a <c>finally</c>) can ask again, and how that ends is not why it was stopped.
    /// </summary>
    public void RecordCancelReason(string reason) => Interlocked.CompareExchange(ref _cancelReason, reason, null);

    /// <summary>
    /// The folder the command's turn started in, set by the drain loop just before it runs; null while queued (and for
    /// a command that never ran). With <see cref="ErrorReported"/>, what <see cref="CommandFailureVerdict"/> judges.
    /// </summary>
    public volatile string? CwdBefore;

    /// <summary>The command reported an error while it ran (<c>sm.error</c>), whatever its exit code.</summary>
    public volatile bool ErrorReported;

    /// <summary>Told when the command has finished without an error; null when it is not the person's (FirstTaskRpcHandler). Told under the
    /// report lock: it must only note the fact.</summary>
    public Action? Succeeded { get; init; }

    /// <summary>The process of the terminal the command's programs run on (<c>sm.terminal</c>), once one was opened.</summary>
    public volatile string? TerminalProcessId;

    /// <summary>
    /// The execution's held rows when its client asked for <c>sm.objects</c> batches; null sends each row as its own
    /// <c>sm.object</c>. Touched only under the report lock: every other report and the settlement flush it first.
    /// </summary>
    public ObjectRowBatch? Rows { get; set; }

    /// <summary>
    /// The execution's held text lines when its client asked for <c>sm.outputs</c> batches (<see cref="OutputLineBatch"/>);
    /// null sends each line as its own <c>sm.output</c>. Under the report lock, like <see cref="Rows"/>.
    /// </summary>
    public OutputLineBatch? Lines { get; set; }

    /// <summary>
    /// Sends whatever is held — rows or lines; at most one of them holds anything, since adding to either flushes
    /// the other first. Every other report about the execution, and its settlement, calls this first. Under the
    /// report lock.
    /// </summary>
    public void FlushHeldLocked()
    {
        Rows?.FlushLocked();
        Lines?.FlushLocked();
    }

    /// <summary>The drain loop is about to run it. False: it was cancelled first and must not run.</summary>
    public bool TryStart() => Interlocked.CompareExchange(ref _phase, Running, Queued) == Queued;

    /// <summary><c>sm.cancel</c> on a command that has not started. True: it now never will.</summary>
    public bool TryCancelQueued() =>
        Interlocked.CompareExchange(ref _phase, CancelledWhileQueued, Queued) == Queued;

    public bool IsRunning => Volatile.Read(ref _phase) == Running;

    public bool IsSettled => Volatile.Read(ref _settled) == 1;

    // Orders every report about this execution against its settlement. A check of IsSettled
    // followed by an append is two steps: the cancel watchdog could settle (Error + Complete)
    // between them, and the output callback then appended its Output AFTER the Complete — in the
    // transcript and on the wire. Reports and the settlement both run under this lock instead.
    private readonly object _reportLock = new();

    // Under the report lock, so "it has ended" and "it is given up as still running" have one order.
    private bool _ended;

    /// <summary>
    /// The command is over, its cleanup too, and the session is free again. From here nobody may report it as still
    /// running (<see cref="TrySettle"/>'s <c>givingUp</c>); whoever calls this reports the ending next.
    /// </summary>
    public void MarkEnded()
    {
        lock (_reportLock) _ended = true;
    }

    /// <summary>
    /// Runs <paramref name="report"/> (a transcript append and its notification) unless the
    /// execution has been settled, atomically with respect to <see cref="TrySettle"/>: no report
    /// can land after the settlement's. Keep <paramref name="report"/> short and synchronous —
    /// start a send, never await one. False: settled, nothing ran.
    /// </summary>
    public bool TryReport(Action report)
    {
        lock (_reportLock)
        {
            if (IsSettled) return false;
            report();
            return true;
        }
    }

    /// <summary>
    /// <see cref="TryReport(Action)"/> with its state passed in, so a caller reporting once per
    /// output line or object can use a static lambda instead of allocating a closure (and its
    /// delegate) per report. Same lock, same contract.
    /// </summary>
    public bool TryReport<TState>(TState state, Action<TState> report)
    {
        lock (_reportLock)
        {
            if (IsSettled) return false;
            report(state);
            return true;
        }
    }

    /// <summary>
    /// Claims the one terminal report and makes it (<paramref name="report"/>) under the same lock
    /// <see cref="TryReport"/> takes, so it is the last thing reported about this execution.
    /// False: someone already made it, and <paramref name="report"/> did not run.
    /// </summary>
    /// <param name="report">The report, made under the lock.</param>
    /// <param name="givingUp">The report says the command is still running. It is not made once the command has ended
    /// (<see cref="MarkEnded"/>): looking before the report is not enough, because the report reads the disk first and
    /// the command can end meanwhile. False then, with nothing settled: the command's own report follows.</param>
    public bool TrySettle(Action report, bool givingUp = false)
    {
        lock (_reportLock)
        {
            if (givingUp && _ended) return false;
            if (Interlocked.Exchange(ref _settled, 1) != 0) return false;
            report();
            return true;
        }
    }
}
