using BeagleTerm.PtyHost;
using BeagleTerm.Terminal;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A PTY session managed by the server, holding the Porta.Pty connection
/// and forwarding output to an attached client.
///
/// <para>
/// Output delivery — the ring, the screen, attach, paint, drain, drop markers — is the
/// <see cref="PtyOutputPump"/>'s (screen mode), shared with <see cref="ManagedProcess"/>. The
/// <c>session.*</c> id-space used to keep its own copy, and the two drifted.
/// </para>
/// </summary>
internal sealed class ManagedSession : IExitedPtyHolder
{
    private readonly IPtyConnection _connection;
    private readonly PtyOutputPump _pump;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private int _disposed;
    private int _isRunning = 1;

    /// <summary>
    /// The PTY exit code once known, and the exactly-once report — the same
    /// <see cref="PtyExitTracker"/> <see cref="ManagedProcess"/> uses. This class had its own copy
    /// that lacked both of that one's fixes: a quick exit whose event fired before this class
    /// subscribed waited 5s and reported a made-up 0, and an exit that arrived after the read loop
    /// had ended was never reported, so <see cref="ExitedAt"/> stayed null and the session was
    /// never reaped.
    /// </summary>
    private readonly PtyExitTracker _exit = new();
    private int? PendingExitCode => _exit.Code;
    /// <summary>How long its output is still read once its program has ended.</summary>
    private ExitDrain _drain;

    /// <summary>The clock of that drain; tests set theirs before the read starts.</summary>
    internal TimeProvider DrainClock { set => _drain = new ExitDrain(value, ManagedProcess.MayFlood(_connection)); }

    /// <summary>How many 100ms polls the read loop spends, after EOF, waiting for the exit (5s).</summary>
    internal int ExitWaitPolls { get; set; } = 50;

    /// <summary>Whether the read loop has ended (tests).</summary>
    internal bool ReadEnded => _exit.ReadEnded;

    public string Id { get; }
    public string Name { get; set; }
    public string Command { get; }
    public string Cwd { get; }
    public int Pid => _connection.Pid;
    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
    /// <summary>
    /// What a window is told: running until the exit is reported with its code. In between, while the last output is still
    /// being delivered, "not running" would come without a code and read as a success.
    /// </summary>
    internal bool EndNotReported => IsRunning || ExitedAt is null && PendingExitCode is not null;
    public int? ExitCode { get; private set; }

    private readonly TaskCompletionSource _exitSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the exit has been reported (<see cref="Exited"/> has run) or the session was disposed.</summary>
    internal Task ExitSettled => _exitSettled.Task;

    /// <summary>
    /// The holder has been given the last output and its exit is on its way. A window that took the terminal over now
    /// would be told of the exit before it has been given a screen, so an attach waits for <see cref="ExitSettled"/>.
    /// </summary>
    internal bool IsEnding => _pump.Ended && !_exitSettled.Task.IsCompleted;

    /// <summary>
    /// UTC time the exit was finalised (exit code known, <see cref="Exited"/> about to fire).
    /// Null while running. The exited-session sweep keys its TTL on this, so a session is
    /// retained long enough for a reattaching GUI to learn the exit code before it is disposed.
    /// </summary>
    public DateTime? ExitedAt { get; private set; }

    /// <summary>
    /// The <c>session.*</c> spelling of a final exit: not running AND <see cref="ExitedAt"/>
    /// stamped. <see cref="IsRunning"/> drops as soon as the child is seen to exit, but the exit is
    /// finalised only once the read loop has drained the output and learnt the code — a session
    /// mid-drain has <c>IsRunning == false</c> and no <see cref="ExitedAt"/>, and is not reaped.
    /// </summary>
    DateTime? IExitedPtyHolder.ExitFinalisedAt => IsRunning ? null : ExitedAt;

    public DateTime Created { get; init; } = DateTime.UtcNow;
    /// <summary>It came from a session server too old to say when it was started; <see cref="Created"/> is when it was taken over.</summary>
    public bool StartUnknown { get; internal set; }
    public DateTime LastAttached { get; private set; } = DateTime.UtcNow;
    public string? AttachedClientId => _pump.AttachedClientId;

    /// <summary>What <see cref="OwnershipGuard"/> is asked with (<see cref="PtyOutputPump.GuardedBy"/>).</summary>
    public string? GuardedBy => _pump.GuardedBy;

    /// <summary>Whether the user's window holds it (<see cref="PtyOutputPump.IsWindowHeld"/>).</summary>
    internal bool IsWindowHeld => _pump.IsWindowHeld;

    /// <summary>See <see cref="PtyOutputPump.KeepForWindow"/>.</summary>
    internal void KeepForWindow() => _pump.KeepForWindow();

    /// <summary>Decoded bytes currently held in the detach buffer (diagnostics/tests).</summary>
    internal long BufferedBytes => _pump.BufferedBytes;

    /// <summary>Chunks currently held in the detach buffer (diagnostics/tests).</summary>
    internal int BufferedChunkCount => _pump.BufferedChunkCount;

    /// <summary>
    /// The connection that owns this session (last attached). Unlike <see cref="AttachedClientId"/>
    /// this is NOT cleared on <see cref="Detach"/>, so a process exit can still be pushed to the
    /// owning connection while the session is detached but the connection is still alive — the VPN
    /// reliability contract. Cross-connection isolation still holds: only the owner is notified,
    /// never every client. When the owning connection has dropped, delivery is a no-op and the exit
    /// is reconciled on reattach via session.list.
    /// </summary>
    public string? OwnerClientId { get; private set; }

    /// <summary>
    /// Fired when the PTY process exits.
    /// </summary>
    public event Action<string, int>? Exited;

    /// <param name="cols">
    /// PTY width. Passed in rather than defaulted because the screen is laid out at this width:
    /// a session created at 200 columns whose screen assumed 80 paints its first snapshot with
    /// the wrong wrapping, and nothing corrects it until the client happens to resize.
    /// </param>
    /// <param name="rows">PTY height, for the same reason.</param>
    public ManagedSession(string id, string name, string command, string cwd,
        IPtyConnection connection, int cols = 80, int rows = 24, bool agent = false)
    {
        Id = id;
        Name = name;
        Command = command;
        Cwd = cwd;
        _connection = connection;
        _drain = new ExitDrain(TimeProvider.System, ManagedProcess.MayFlood(connection));
        // Screen mode: reattach paints the emulator's current screen. The session.* id-space used
        // to replay the ring instead while process.* painted — one tmux contract, two mechanisms,
        // and only one of them showed a full-screen program correctly.
        _pump = new PtyOutputPump($"Session {id}", hasScreen: true, cols, rows,
            DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("output", "sessionId", id));
        _pump.ScreenOwners = PtyScreenOwners.For(_connection);
        _pump.Answer = new TerminalAnswerWriter($"Session {id}", bytes => { if (IsRunning) WriteToProgram(bytes); }).Write;
        _connection.ProcessExited += OnProcessExited;
        Secrets.SecretUsage.Process.Track(id, Secrets.SecretUsage.AutoNamesNow(agent: agent), DateTimeOffset.UtcNow);
        _cols = cols;
        _rows = rows;
    }

    public void StartReading()
    {
        _readCts = new CancellationTokenSource();
        _pump.ReaderStops = _readCts.Token;

        // A program that ended before anyone listened (see ManagedProcess.SettleEarlierExit).
        if (_exit.MissedExit(_connection) is { } missed) OnExited(missed);
        _readTask = ReadOutputAsync(_readCts.Token);
    }

    /// <summary>
    /// Publishes <paramref name="client"/> as the attached client.
    /// </summary>
    /// <param name="expectPaint">
    /// Whether a <see cref="ReplayBufferedOutputAsync"/> paint follows. When true, live delivery
    /// is held back until that paint has been sent.
    /// <para>
    /// This is not an optimisation, it is a correctness requirement. Attaching and painting are
    /// two calls with an <c>await</c> between them (the attach RESPONSE is written in the gap), so
    /// live chunks could reach the client first — and then the paint, which reflects the same
    /// screen, delivered them a second time. The observable symptom was a duplicated chunk spliced
    /// into an otherwise contiguous stream. A screen paint is only correct if the client has seen
    /// nothing yet, so nothing may be sent until it lands.
    /// </para>
    /// <para>
    /// Pass false only when there is nothing to paint (a brand-new session). A caller that passes
    /// true and never calls <see cref="ReplayBufferedOutputAsync"/> stalls this session's output.
    /// </para>
    /// </param>
    /// <param name="takeover">
    /// The id of the live holder the caller expects to displace, or null to refuse when one
    /// exists. The refusal exists to stop a SECOND GUI from silently stealing a terminal, so a
    /// takeover has to be INFORMED: the caller names the holder (the daemon-side client id of
    /// its own lost bridge, learned from <c>health</c>), and only that holder is displaced. A
    /// name that does not match the current holder is refused exactly like no name at all — a
    /// bare "yes, take it" flag was honoured unconditionally, and on the shared default instance
    /// two windows restoring the same desktop stole every PTY from each other on every reload.
    /// The case this exists for: after an SSH VPN drop the sshd on the host keeps the forwarded
    /// socket open, so the daemon-side client of the lost bridge is never faulted and a plain
    /// re-attach from the replacement bridge is refused. The displaced holder is detached (it
    /// stops receiving output) and is told so with a <c>session.displaced</c> notification, so it
    /// does not sit there looking stalled; the session is not closed.
    /// </param>
    /// <returns>
    /// False when a live, healthy client other than <paramref name="client"/> already holds the
    /// session and <paramref name="takeover"/> does not name it; nothing is changed in that case,
    /// and <see cref="AttachedClientId"/> tells the caller who does hold it. Same rule as
    /// <c>ManagedProcess.AttachAsync</c>: one GUI must not be able to silently steal another's
    /// terminal. A null or faulted holder (a GUI that died without its disconnect cleanup having
    /// run yet) is taken over, and re-attaching the client that already holds the session is
    /// always allowed. Also false while the exit is being reported (<see cref="IsEnding"/>).
    /// </returns>
    public bool Attach(ServerClient client, bool expectPaint = true, string? takeover = null)
    {
        // Published under the pump's lock, the same one that guards the ring, so a live append
        // racing the attach cannot observe a half-published state.
        if (!_pump.TryClaim(client, takeover, holdForPaint: expectPaint,
                admit: () =>
                {
                    if (IsEnding) return false;
                    OwnerClientId = client.Id;
                    LastAttached = DateTime.UtcNow;
                    return true;
                },
                out var displaced))
        {
            return false;
        }

        // Outside the lock: ServerLog does file IO under its own lock, and the notification is
        // a socket write.
        if (displaced is not null)
        {
            ServerLog.Log($"Session {Id}: client {client.Id} took over from live holder {displaced.Id}");
            NotifyDisplaced(displaced, client.Id);
        }
        return true;
    }

    /// <summary>
    /// Tells a holder that another client took its session. Without this the displaced side just
    /// stopped receiving output, which is indistinguishable from a stalled shell. Fire-and-forget:
    /// a dead holder swallows it (WriteLineAsync faults the client rather than throwing).
    /// </summary>
    private void NotifyDisplaced(ServerClient displaced, string byClientId)
    {
        var notification = JsonRpcProtocol.SerializeNotification("session.displaced", new
        {
            sessionId = Id,
            reason = "takeover",
            byClientId
        });
        _ = displaced.WriteLineAsync(notification, CancellationToken.None);
    }

    /// <summary>
    /// Brings the attached client up to date after it stopped receiving output: paints the
    /// current screen, exactly as the <c>process.*</c> id-space does, with the ring as the
    /// fallback (see <see cref="PtyOutputPump.ResumeAsync"/>). Name kept for its callers; it no
    /// longer replays in the normal path.
    /// </summary>
    public Task ReplayBufferedOutputAsync() => _pump.ResumeAsync();

    public void Detach() => _pump.Release();

    /// <summary>
    /// Detaches only if the currently attached client is <paramref name="clientId"/>, atomically
    /// under the pump's lock. Disconnect cleanup must use this rather than a check-then-act on
    /// <see cref="AttachedClientId"/>: a concurrent <see cref="Attach"/> can publish a NEW client
    /// between the check and the detach, and an unguarded <see cref="Detach"/> would then clear the
    /// freshly-attached client — stranding an idle session's buffered prompt (the "reattached but
    /// no prompt" symptom). Returns true if this call performed the detach.
    /// </summary>
    public bool DetachIf(string clientId) => _pump.ReleaseIf(clientId);

    public void WriteInput(string data)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Session process has exited");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(data); }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Invalid base64 input: {ex.Message}", nameof(data));
        }
        ShelllessSuspend.WatchIfSuspendKey(_connection.Pid, bytes, $"Session {Id}");
        _pump.NoteTyped(bytes);
        WriteToProgram(bytes);
    }

    private readonly Lock _inputWriteLock = new();

    /// <summary>One write at a time: a key and the daemon's own answer (<see cref="TerminalQuestions"/>) never mix.</summary>
    private void WriteToProgram(byte[] bytes)
    {
        lock (_inputWriteLock)
        {
            _connection.WriterStream.Write(bytes);
            _connection.WriterStream.Flush();
        }
    }

    public void Resize(int cols, int rows, CellPixelSize? cell = null)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Session process has exited");
        if (!TerminalGeometry.IsValid(cols, rows))
            throw new ArgumentOutOfRangeException(nameof(cols), TerminalGeometry.InvalidMessage);

        // The cell size, when sent, is kept for later resizes that do not repeat it (see ManagedProcess.Resize).
        if (cell is not null) _cell = cell;
        CellPixelSize.Resize(_connection, cols, rows, _cell);

        // Wrapped lines reflow rather than clip, so this preserves text.
        _pump.ResizeScreen(cols, rows, cell);
        Volatile.Write(ref _cols, cols);
        Volatile.Write(ref _rows, rows);
    }

    private CellPixelSize? _cell;

    // ── Live upgrade (docs/design/live-upgrade.md); the same contract as ManagedProcess's ──────

    private int _frozen;
    private int _cols;
    private int _rows;

    internal IPtyConnection Connection => _connection;
    internal (int Cols, int Rows) Geometry => (Volatile.Read(ref _cols), Volatile.Read(ref _rows));
    /// <summary>The exit code for the manifest (<see cref="PtyExitTracker.CodeToHand"/>).</summary>
    internal int? ExitCodeToHand(bool nobodyToAsk) => _exit.CodeToHand(_connection, nobodyToAsk);
    private bool ExitCodeKnown => _connection is not IExitStatusKnowledge k || k.ExitCodeKnown;
    /// <summary>The program's own code, for a reply: null while it runs, and where nobody knows it.</summary>
    internal int? ReportedExitCode => ExitCodeKnown ? ExitCode : null;
    internal bool IsFrozen => Volatile.Read(ref _frozen) == 1;

    internal async Task<bool> FreezeAsync(TimeSpan timeout)
    {
        if (!_connection.SupportsCancellableRead || _readTask is null || Volatile.Read(ref _disposed) == 1) return false;
        Volatile.Write(ref _frozen, 1);
        _readCts?.Cancel();
        return await ReadLoopStop.WithinAsync(_readTask, timeout).ConfigureAwait(false);
    }

    internal async Task ThawAsync()
    {
        if (Volatile.Read(ref _frozen) == 0) return;
        if (_readTask is { } previous)
        {
            try { await previous.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                ServerLog.Log($"Session {Id}: read loop did not stop for the thaw; leaving it frozen");
                return;
            }
        }
        Volatile.Write(ref _frozen, 0);
        if (Volatile.Read(ref _disposed) == 1) return;
        var old = _readCts;
        StartReading();
        old?.Dispose();
    }

    internal string? SnapshotForHandover() => _pump.SnapshotForHandover();

    internal void SeedScreen(string? snapshot)
    {
        if (snapshot is not null) _pump.SeedScreenFromHandover(snapshot);
    }

    /// <summary>Lets go of a session another daemon now serves, without signalling or closing anything.</summary>
    internal void ReleaseForHandover()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _connection.ProcessExited -= OnProcessExited;
        Secrets.SecretUsage.Process.Forget(Id);
        // A PTY-host terminal is told to stop routing here, so this daemon's exit never closes it.
        (_connection as PtyHost.HostPtyConnection)?.Release();
    }

    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        // 32 KB (one ring page): a read returns whatever is ready up to this, so an idle prompt
        // still gets its few bytes at once, while a flood arrives as an eighth as many chunks —
        // and as many notifications, each of which costs the page a dispatch whatever its size.
        var buffer = new byte[ManagedProcess.ReadBufferBytes];
        long totalBytes = 0;
        // Read directly when the stream honours the token, by the race wrapper when it does not (see ManagedProcess).
        Func<CancellationToken, ValueTask<int>> read = _connection.SupportsCancellableRead
            ? ct => _connection.ReaderStream.ReadAsync(buffer, ct)
            : ct => new(BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(_connection.ReaderStream, buffer, ct));

        ServerLog.Log($"ReadOutputAsync started for session {Id}, hasClient={_pump.HasClient}");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead;
                try
                {
                    bytesRead = await _drain.ReadAsync(read, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // Porta.Pty 2.x reports a child's exit as a read of 0; an IOException (or, under UseAsyncIo,
                    // a dispose that lands on the read) still ends the loop the same way.
                    ServerLog.Log($"Session {Id} {ex.GetType().Name} during read: {ex.Message}");
                    break;
                }

                if (_connection is PtyHost.HostPtyConnection inHost && inHost.TakeLost() is > 0 and var lost) _pump.OutputMissing(lost);
                if (bytesRead == 0)
                {
                    ServerLog.Log($"Session {Id} EOF on reader (0 bytes)");
                    break;
                }

                totalBytes += bytesRead;

                // Every chunk goes through the ring (and the screen), then is drained to the
                // attached client, if any — see PtyOutputPump.
                _pump.Append(buffer, bytesRead);
                (_connection as PtyHost.HostPtyConnection)?.Stored();
                await _pump.DeliverAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: the server is shutting down, or the session is closed or frozen.
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Session {Id} read error: {ex}");
        }

        ServerLog.Log($"ReadOutputAsync ended for session {Id}: totalBytes={totalBytes} " +
            $"buffered={_pump.BufferedBytes}B droppedOverflow={_pump.DroppedBytes}B");

        // The read loop may exit (via EIO/EOF) before OnProcessExited fires — the PTY slave
        // closes before Porta.Pty delivers the exit event — or the event may have fired before
        // this class subscribed. PtyExitTracker waits briefly, takes the connection's own code
        // when the child has gone, and publishes "the read has ended".
        // Frozen for a live upgrade (see ManagedProcess.FreezeAsync): not the end of the stream.
        if (Volatile.Read(ref _frozen) == 1) return;

        var known = await _exit.OnReadEndedAsync(_connection, ExitWaitPolls,
            waitForEvent: !cancellationToken.IsCancellationRequested);

        // Fire exit AFTER all output has been drained — this guarantees clients receive all
        // output notifications before session.exited. Not known yet: the exit event reports it.
        if (known is { } exitCode)
        {
            Volatile.Write(ref _isRunning, 0);
            await EndThenReportAsync(exitCode);
        }
    }

    /// <summary>The window takes what is left, and only then hears of the end.</summary>
    private async Task EndThenReportAsync(int exitCode)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { await _pump.EndAsync(); }
            catch (Exception ex) { ServerLog.Log($"Session {Id}: its last output was not delivered: {ex.GetType().Name}: {ex.Message}"); }
        }
        ReportExitOnce(exitCode);
    }

    private void ReportExitOnce(int exitCode)
    {
        if (!_exit.TryClaimReport()) return;
        ExitCode = exitCode;
        ExitedAt = DateTime.UtcNow;
        ServerLog.Log($"Session {Id} firing Exited with code {exitCode}");
        try { Exited?.Invoke(Id, exitCode); }
        finally { _exitSettled.TrySetResult(); }
    }

    private void OnProcessExited(object? sender, PtyExitedEventArgs e) => OnExited(UnheardExit.Of(e));

    /// <summary>Its program has ended. Runs twice when the event comes as the missed exit is found; the second changes nothing.</summary>
    private void OnExited(int exitCode)
    {
        ServerLog.Log($"Session {Id} process exited with code {exitCode}");
        Secrets.SecretUsage.Process.Forget(Id);
        var readEnded = _exit.OnExitEvent(exitCode);
        Volatile.Write(ref _isRunning, 0);
        _pump.ProgramEnded();
        // Don't fire Exited here — ReadOutputAsync will fire it after
        // draining all remaining output from the PTY stream. The PTY master may not
        // EOF until Dispose(), so from now on the output's silence ends it too.
        _drain.Known();

        // The read loop already ended without a code (output hit EOF while the child lived on),
        // so it reported nothing and never will: this event is the last chance.
        if (readEnded && Volatile.Read(ref _disposed) == 0)
            _ = EndThenReportAsync(exitCode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Secrets.SecretUsage.Process.Forget(Id);

        _readCts?.Cancel();
        _connection.ProcessExited -= OnProcessExited;

        if (IsRunning)
        {
            // session.close: escalates past an ignored SIGHUP (PtyTermination), so a closed
            // terminal's program cannot outlive the close with nothing left to reach it.
            try { PtyTermination.Terminate(_connection, TimeSpan.FromSeconds(1), TimeSpan.Zero); }
            catch { }
        }

        try { _readTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch { }

        _readCts?.Dispose();
        _drain.Dispose();
        _connection.Dispose();
        // The pump's deliver gate is dropped, never disposed (see PtyOutputPump): a disposed
        // SemaphoreSlim abandons its async waiters (a session.attach replay parked behind the live
        // drain) and they never return.

        Volatile.Write(ref _isRunning, 0);
        _exitSettled.TrySetResult();
    }
}
