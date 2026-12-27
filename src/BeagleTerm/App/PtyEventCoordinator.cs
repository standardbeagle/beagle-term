using BeagleTerm.Utilities;
using System.Collections.Concurrent;
using BeagleTerm.Pty;

namespace BeagleTerm.App;

/// <summary>
/// What every producer of <c>pty:created</c> must do around sending it. A session can exit
/// before its created message goes out; the exit is then held back
/// (<see cref="PtyEventCoordinator"/>) and only this call releases it, in order, after created.
/// </summary>
internal interface IPtyCreatedAnnouncer
{
    /// <summary>Marks <paramref name="sessionId"/> as announced, runs
    /// <paramref name="sendCreated"/>, then sends any <c>pty:exited</c> held back for it.
    /// False when the window has already been told that the session ended: nothing is sent and
    /// nothing stays registered, so the caller owes its request an answer that says so.</summary>
    bool AnnounceCreated(string sessionId, Action sendCreated);
}

/// <summary>
/// Coordinates PTY session lifecycle events, owning the deferred exit
/// race condition logic for fast-exiting processes.
/// </summary>
internal sealed class PtyEventCoordinator : IPtyCreatedAnnouncer, IDisposable
{
    private readonly PtySessionManager _ptySessionManager;
    private readonly Action<string, object> _send;
    private readonly Action<string> _unregisterSession;

    // Track which PTY sessions are backgrounded (sessionId -> isBackgrounded)
    private readonly ConcurrentDictionary<string, bool> _backgroundedPtySessions = new();

    // Whether created or the exit is told first is decided under this lock; nothing is sent while it is held.
    private readonly object _order = new();
    // Created is on its way out: an exit that comes now waits for it. Under _order.
    private readonly HashSet<string> _announcing = [];

    // Buffer pty:exited events that arrive before pty:created is sent
    private readonly ConcurrentDictionary<string, int?> _deferredPtyExits = new();
    private readonly ConcurrentDictionary<string, long> _deferredPtyExitTimes = new();
    // Exits told on the timeout, before their session was announced: whoever announces it later must not. Swept.
    private readonly ConcurrentDictionary<string, long> _exitsToldFirst = new();
    private readonly ConcurrentDictionary<string, byte> _ptyCreatedSent = new();
    private Timer? _deferredPtyExitSweepTimer;

    /// <summary>Longer than any attach or spawn takes to answer.</summary>
    private static readonly TimeSpan ToldExitKept = TimeSpan.FromMinutes(30);
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));
    private bool _disposed;

    public PtyEventCoordinator(
        PtySessionManager ptySessionManager,
        Action<string, object> send,
        Action<string> unregisterSession)
    {
        _ptySessionManager = ptySessionManager;
        _send = send;
        _unregisterSession = unregisterSession;

        WireSessionExited();
        WireSessionUnverified();
        WireSessionClosed();
        StartSweepTimer();
    }

    /// <summary>
    /// A CLOSED session never raises <c>SessionExited</c> — <c>CloseSession</c> detaches its events
    /// before disposing it — so its <c>pty:created</c> marker and backgrounded flag were dropped by
    /// nothing, one entry per closed terminal for the life of the window. A deferred exit is left
    /// alone: it still owes the frontend its <c>pty:exited</c>, and its own timer flushes it.
    /// </summary>
    private void WireSessionClosed()
    {
        Action<string> handler = sessionId =>
        {
            lock (_order)
            {
                _announcing.Remove(sessionId);
                _ptyCreatedSent.TryRemove(sessionId, out _);
            }
            _backgroundedPtySessions.TryRemove(sessionId, out _);
        };
        _tracker.Track(
            () => _ptySessionManager.SessionClosed += handler,
            () => _ptySessionManager.SessionClosed -= handler);
    }

    public ConcurrentDictionary<string, bool> BackgroundedPtySessions => _backgroundedPtySessions;
    public ConcurrentDictionary<string, int?> DeferredPtyExits => _deferredPtyExits;
    public ConcurrentDictionary<string, byte> PtyCreatedSent => _ptyCreatedSent;

    public void MarkPtyCreatedSent(string sessionId)
        => _ptyCreatedSent[sessionId] = 0;

    public bool AnnounceCreated(string sessionId, Action sendCreated)
    {
        bool told;
        lock (_order)
        {
            told = _exitsToldFirst.TryRemove(sessionId, out _);
            if (!told) _announcing.Add(sessionId);
        }
        if (told)
        {
            _unregisterSession(sessionId); // registered since the exit was told
            return false;
        }

        try { sendCreated(); }
        finally { ReleaseHeldExit(sessionId); }
        return true;
    }

    /// <summary>Created is out: an exit that came before or meanwhile follows it, a later one goes straight through.</summary>
    private void ReleaseHeldExit(string sessionId)
    {
        int? exitCode;
        lock (_order)
        {
            var open = _announcing.Remove(sessionId); // false: closed meanwhile
            if (!_deferredPtyExits.TryRemove(sessionId, out exitCode))
            {
                if (open) MarkPtyCreatedSent(sessionId);
                return;
            }
            _deferredPtyExitTimes.TryRemove(sessionId, out _);
        }
        // An exit held here came before the caller had registered the session: the exit's own unregister found nothing.
        _unregisterSession(sessionId);
        _send("pty:exited", new { sessionId, exitCode });
    }

    private void WireSessionExited()
    {
        EventHandler<PtyExitEventArgs> handler = (_, e) =>
        {
            _backgroundedPtySessions.TryRemove(e.SessionId, out var _);
            _unregisterSession(e.SessionId);
            DiagnosticLog.Log($"pty:exited sessionId={e.SessionId} exitCode={e.ExitCode}");

            bool held;
            lock (_order)
            {
                held = !_ptyCreatedSent.TryRemove(e.SessionId, out var _);
                if (held)
                {
                    _deferredPtyExits[e.SessionId] = e.ExitCode;
                    _deferredPtyExitTimes[e.SessionId] = Environment.TickCount64;
                }
            }
            if (held)
            {
                DiagnosticLog.Log($"pty:exited DEFERRED (pty:created not yet sent) sessionId={e.SessionId}");

                var capturedSessionId = e.SessionId;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    FlushDeferredPtyExit(capturedSessionId);
                });
                return;
            }

            _unregisterSession(e.SessionId); // announced since: registered between the first unregister and here

            try
            {
                _send("pty:exited", new { sessionId = e.SessionId, exitCode = e.ExitCode });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"Failed to send pty:exited for session {e.SessionId}: {ex.Message}");
            }
        };

        _tracker.Track(
            () => _ptySessionManager.SessionExited += handler,
            () => _ptySessionManager.SessionExited -= handler);
    }

    /// <summary>
    /// Forwards "the session could not be VERIFIED" as its own message, never as
    /// <c>pty:exited</c>.
    ///
    /// <para>Nothing subscribed <c>WorkspacePtyTransport.SessionUnverified</c> when it was split
    /// out of the synthetic <c>ProcessExited(-1)</c>, so a refused re-attach or an exhausted
    /// reconnect went completely silent: the terminal stopped producing output and no indicator
    /// changed. Routing it to <c>pty:exited</c> would be the older, worse bug — an exit DELETES
    /// the session (see <see cref="WireSessionExited"/>: unregister, drop the created-marker,
    /// reap), and this session is very likely still running on the daemon. So: no
    /// <c>_unregisterSession</c>, no <c>_ptyCreatedSent</c> removal, no deferral. Release, not
    /// close.</para>
    /// </summary>
    private void WireSessionUnverified()
    {
        EventHandler<PtyUnverifiedEventArgs> handler = (_, e) =>
        {
            DiagnosticLog.Log($"pty:unverified sessionId={e.SessionId} reason={e.Reason}");

            try
            {
                _send("pty:unverified", new { sessionId = e.SessionId, reason = e.Reason });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log(
                    $"Failed to send pty:unverified for session {e.SessionId}: {ex.Message}");
            }
        };

        _tracker.Track(
            () => _ptySessionManager.SessionUnverified += handler,
            () => _ptySessionManager.SessionUnverified -= handler);
    }

    private void StartSweepTimer()
    {
        _deferredPtyExitSweepTimer = new Timer(CallbackGuard.ForTimer("deferred pty exit sweep", m => DiagnosticLog.Log(m), SweepDeferredPtyExits), null,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Flushes a single deferred PTY exit after a timeout.
    /// </summary>
    internal void FlushDeferredPtyExit(string sessionId)
    {
        int? exitCode;
        lock (_order)
        {
            if (_announcing.Contains(sessionId)) return; // created is going out and takes the exit along
            if (!_deferredPtyExits.TryRemove(sessionId, out exitCode)) return;
            _deferredPtyExitTimes.TryRemove(sessionId, out _);
            _exitsToldFirst[sessionId] = Environment.TickCount64;
        }
        _unregisterSession(sessionId);

        DiagnosticLog.Log($"pty:exited TIMEOUT (deferred exit not consumed within 10s) sessionId={sessionId} exitCode={exitCode}");

        try
        {
            _send("pty:created", new
            {
                sessionId,
                error = "PTY process exited before session was fully created",
                exitCode
            });
            _send("pty:exited", new { sessionId, exitCode });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Failed to flush deferred pty:exited for session {sessionId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Periodic safety-net sweep that flushes any deferred PTY exits older than 30 seconds.
    /// </summary>
    private void SweepDeferredPtyExits()
    {
        var old = Environment.TickCount64 - (long)ToldExitKept.TotalMilliseconds;
        foreach (var kvp in _exitsToldFirst)
            if (kvp.Value < old) _exitsToldFirst.TryRemove(kvp);

        if (_deferredPtyExitTimes.IsEmpty)
            return;

        var cutoff = Environment.TickCount64 - 30_000;
        foreach (var kvp in _deferredPtyExitTimes)
        {
            if (kvp.Value < cutoff)
            {
                DiagnosticLog.Log($"pty:exited SWEEP (stale deferred exit) sessionId={kvp.Key}");
                FlushDeferredPtyExit(kvp.Key);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tracker.Dispose();
        _deferredPtyExitSweepTimer?.Dispose();
    }
}
