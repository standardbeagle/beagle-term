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
    private readonly object _exitLock = new();
    private int? _pendingExitCode;

    /// <summary>
    /// The PTY exit code once known. Written by <see cref="OnProcessExited"/> on the event thread
    /// and read by <see cref="ReadOutputAsync"/> on the read-loop thread. A bare non-volatile
    /// <c>int?</c> gave no memory barrier, so the poll could miss the write and synthesize
    /// exitCode=0 over a real one. Every access goes through <see cref="_exitLock"/>, exactly as
    /// <c>ManagedProcess.PendingExitCode</c> does.
    /// </summary>
    private int? PendingExitCode
    {
        get { lock (_exitLock) return _pendingExitCode; }
        set { lock (_exitLock) _pendingExitCode = value; }
    }

    public string Id { get; }
    public string Name { get; set; }
    public string Command { get; }
    public string Cwd { get; }
    public int Pid => _connection.Pid;
    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
    public int? ExitCode { get; private set; }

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

    public DateTime Created { get; } = DateTime.UtcNow;
    public DateTime LastAttached { get; private set; } = DateTime.UtcNow;
    public string? AttachedClientId => _pump.AttachedClientId;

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
        IPtyConnection connection, int cols = 80, int rows = 24)
    {
        Id = id;
        Name = name;
        Command = command;
        Cwd = cwd;
        _connection = connection;
        // Screen mode: reattach paints the emulator's current screen. The session.* id-space used
        // to replay the ring instead while process.* painted — one tmux contract, two mechanisms,
        // and only one of them showed a full-screen program correctly.
        _pump = new PtyOutputPump($"Session {id}", hasScreen: true, cols, rows,
            DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("output", "sessionId", id));
        _connection.ProcessExited += OnProcessExited;
        Secrets.SecretUsage.Process.Track(id, Secrets.SecretUsage.AutoNamesNow(), DateTimeOffset.UtcNow);
    }

    public void StartReading()
    {
        _readCts = new CancellationTokenSource();
        _readTask = ReadOutputAsync(_readCts.Token);

        // If process already exited before reading started, OnProcessExited
        // called _readCts?.CancelAfter() which was a no-op (CTS didn't exist yet).
        // Apply the drain timeout now.
        if (PendingExitCode is not null)
            _readCts.CancelAfter(TimeSpan.FromSeconds(2));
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
    /// always allowed.
    /// </returns>
    public bool Attach(ServerClient client, bool expectPaint = true, string? takeover = null)
    {
        // Published under the pump's lock, the same one that guards the ring, so a live append
        // racing the attach cannot observe a half-published state.
        if (!_pump.TryClaim(client, takeover, holdForPaint: expectPaint,
                admit: () =>
                {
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
        _connection.WriterStream.Write(bytes);
        _connection.WriterStream.Flush();
    }

    public void Resize(int cols, int rows)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Session process has exited");
        if (!TerminalGeometry.IsValid(cols, rows))
            throw new ArgumentOutOfRangeException(nameof(cols), TerminalGeometry.InvalidMessage);

        _connection.Resize(cols, rows);

        // Wrapped lines reflow rather than clip, so this preserves text.
        _pump.ResizeScreen(cols, rows);
    }

    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        // 32 KB (one ring page): a read returns whatever is ready up to this, so an idle prompt
        // still gets its few bytes at once, while a flood arrives as an eighth as many chunks —
        // and as many notifications, each of which costs the page a dispatch whatever its size.
        var buffer = new byte[ManagedProcess.ReadBufferBytes];
        long totalBytes = 0;

        ServerLog.Log($"ReadOutputAsync started for session {Id}, hasClient={_pump.HasClient}");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead;
                try
                {
                    // Bare ReadAsync ignores ct on Porta.Pty's blocking FileStream
                    // (dotnet/runtime#85560); CancellablePtyRead bounds the await.
                    // Dispose() Kills+disposes _connection, closing the master fd so
                    // the orphaned read unblocks.
                    bytesRead = await BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(
                        _connection.ReaderStream, buffer, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
                catch (IOException ex)
                {
                    ServerLog.Log($"Session {Id} IOException during read: {ex.Message}");
                    break;
                }

                if (bytesRead == 0)
                {
                    ServerLog.Log($"Session {Id} EOF on reader (0 bytes)");
                    break;
                }

                totalBytes += bytesRead;

                // Every chunk goes through the ring (and the screen), then is drained to the
                // attached client, if any — see PtyOutputPump.
                _pump.Append(buffer, bytesRead);
                await _pump.DeliverAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: process exit drain timeout or server shutdown
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Session {Id} read error: {ex}");
        }

        ServerLog.Log($"ReadOutputAsync ended for session {Id}: totalBytes={totalBytes} " +
            $"buffered={_pump.BufferedBytes}B droppedOverflow={_pump.DroppedBytes}B");

        // The read loop may exit (via EIO/EOF) before OnProcessExited fires —
        // the PTY slave closes before Porta.Pty delivers the exit event.
        // Wait briefly for the exit event to arrive (skip if we're being disposed).
        if (PendingExitCode is null && !cancellationToken.IsCancellationRequested)
        {
            for (int i = 0; i < 50 && PendingExitCode is null; i++)
                await Task.Delay(100);
        }

        // Fire exit AFTER all output has been drained — this guarantees
        // clients receive all output notifications before session.exited.
        if (PendingExitCode is null)
        {
            // ProcessExited event never fired (common on Windows ConPTY for
            // short-lived processes). Check if the process actually exited
            // and synthesize the exit notification so clients aren't left waiting.
            // ??= under the lock: a real exit code arriving concurrently must never be
            // clobbered by the synthesized 0.
            try
            {
                if (_connection.WaitForExit(0))
                {
                    ServerLog.Log($"Session {Id} process exited but ProcessExited event never fired — synthesizing exit code 0");
                    lock (_exitLock) _pendingExitCode ??= 0;
                    Volatile.Write(ref _isRunning, 0);
                }
            }
            catch { /* WaitForExit may throw if already disposed */ }
        }

        if (PendingExitCode is { } exitCode)
        {
            ExitCode = exitCode;
            ExitedAt = DateTime.UtcNow;
            ServerLog.Log($"Session {Id} firing Exited (deferred) with code {exitCode}");
            Exited?.Invoke(Id, exitCode);
        }
        else if (!IsRunning)
        {
            ServerLog.Log($"Session {Id} WARNING: read loop ended, IsRunning=false but no pending exit code");
        }
    }

    private void OnProcessExited(object? sender, PtyExitedEventArgs e)
    {
        ServerLog.Log($"Session {Id} process exited with code {e.ExitCode}");
        Secrets.SecretUsage.Process.Forget(Id);
        PendingExitCode = e.ExitCode;
        Volatile.Write(ref _isRunning, 0);
        // Don't fire Exited here — ReadOutputAsync will fire it after
        // draining all remaining output from the PTY stream.
        // Cancel the read CTS after a drain period — the PTY master FD
        // may not EOF until Dispose(), so we can't rely on EOF alone.
        // CancelAfter on the MAIN CTS ensures the currently-blocking
        // ReadAsync gets interrupted (unlike a separate drain CTS which
        // only takes effect on the next iteration).
        _readCts?.CancelAfter(TimeSpan.FromSeconds(2));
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
        _connection.Dispose();
        // The pump's deliver gate is dropped, never disposed (see PtyOutputPump): a disposed
        // SemaphoreSlim abandons its async waiters (a session.attach replay parked behind the live
        // drain) and they never return.

        Volatile.Write(ref _isRunning, 0);
    }
}
