using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// PTY transport that proxies a single remote session through a shared
/// ISessionBridge's JSON-RPC channel. Used for both SSH-based workspace
/// connections and WSL Process-based connections. Multiple instances can share
/// one bridge, each filtering notifications by sessionId.
/// </summary>
public sealed class WorkspacePtyTransport : IPtyTransport, ISessionVerifyingTransport
{
    private readonly TransportConfig _config;
    private readonly ISessionBridgeManager _manager;
    // Not readonly: a manual reattach (TryReattachAsync) has to REOPEN the output path that
    // FinalizeDisconnect completed, and a completed PipeWriter cannot be revived.
    private Pipe _outputPipe = NewOutputPipe();

    private static Pipe NewOutputPipe() =>
        new(new PipeOptions(pauseWriterThreshold: 65536, resumeWriterThreshold: 32768));

    private readonly object _writeLock = new();

    private ISessionBridge? _connection;
    private string? _sessionId;
    private string? _connectionKey;
    private Stream? _readerStream;
    private int _pid = -1;
    private int _lastCols;
    private int _lastRows;
    private volatile int _disposed;
    private int _pipeCompleted;
    private int _processExitedRaised;
    private TaskCompletionSource<int>? _exitTcs;
    /// <summary>
    /// Daemon-side client id of the bridge that died under this session, captured in
    /// <see cref="OnDisconnected"/> before the bridge is dropped. It is what the reattach names in
    /// <c>takeover</c>: the daemon displaces exactly that holder and no other.
    /// </summary>
    private string? _lostClientId;
    /// <summary>Set once another client took this session; no reattach is attempted after that.</summary>
    private int _displaced;

    /// <summary>
    /// Notifications that arrived between subscribing to the bridge and learning this transport's
    /// session id from the create/attach reply. The daemon starts reading the PTY before it writes
    /// that reply, so a fast process's output can be enqueued on the connection ahead of the reply
    /// that names its session; until the id is known the filter below cannot tell ours from a
    /// foreign session's. Held and replayed by <see cref="PublishSessionId"/>, bounded so a chatty
    /// host during a slow round trip cannot grow it without limit.
    /// </summary>
    private readonly List<(string Method, JsonElement Params)> _preSessionNotifications = new();
    private readonly object _sessionIdLock = new();
    private const int MaxPreSessionNotifications = 4096;

    public int Pid => _pid;

    /// <summary>Fires ProcessExited at most once — HandleExited, the reattach exited-while-gone
    /// path, and FinalizeDisconnect could otherwise each raise it, duplicating exit events.</summary>
    private void RaiseProcessExitedOnce(int exitCode)
    {
        if (Interlocked.Exchange(ref _processExitedRaised, 1) == 0)
            ProcessExited?.Invoke(this, exitCode);
    }

    public Stream ReaderStream => _readerStream
        ?? throw new InvalidOperationException("Transport not started");

    public Stream WriterStream => _writeStream
        ?? throw new InvalidOperationException("Transport not started");

    public string TransportKind => _config.Kind;

    public string Host => _connection?.Host ?? BuildHostDisplay();

    public event EventHandler<int>? ProcessExited;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// The session could not be VERIFIED: a <c>session.attach</c> the daemon refused or errored,
    /// or a reconnect that ran out of attempts. Distinct from <see cref="ProcessExited"/>, which
    /// now means what it says — the daemon told us the process is gone
    /// (<c>alive:false</c>, or a <c>session.exited</c> notification).
    ///
    /// <para>Both used to collapse into <c>ProcessExited(-1)</c>, so a refused takeover, a
    /// transient daemon error, an RPC an upgraded daemon does not recognise, and a link that is
    /// merely down all reported "the process exited". "Could not VERIFY is not the same as dead"
    /// — and downstream, an exit deletes the session while an unverified one is kept and shown as
    /// an interruption/tombstone.</para>
    /// </summary>
    public event EventHandler<TransportDisconnectedEventArgs>? SessionUnverified;

    private WorkspaceWriteStream? _writeStream;

    /// <summary>
    /// Creates a workspace PTY transport backed by the given manager and config.
    /// </summary>
    /// <param name="manager">Bridge manager that provides shared connections.</param>
    /// <param name="config">Transport configuration (WorkspaceTransportConfig or WslTransportConfig).</param>
    internal WorkspacePtyTransport(ISessionBridgeManager manager, TransportConfig config)
    {
        _manager = manager;
        _config = config;
    }

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        _exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lastCols = options.Cols;
        _lastRows = options.Rows;

        _connection = await _manager.GetOrCreateBridgeAsync(_config, ct);
        _connection.NotificationReceived += OnNotification;
        _connection.Disconnected += OnDisconnected;

        _connectionKey = BuildConnectionKey();
        _manager.BridgeReconnected += OnManagerReconnected;

        var isAttach = options.RemoteSessionId is not null;
        var rpcMethod = isAttach ? "session.attach" : "session.create";

        var response = isAttach
            ? await _connection.SendRequestAsync("session.attach", new
            {
                sessionId = options.RemoteSessionId,
                cols = options.Cols,
                rows = options.Rows
            }, ct)
            : await _connection.SendRequestAsync("session.create",
                BuildCreateParams(options), ct);

        if (response.IsError)
            throw new InvalidOperationException(
                $"{rpcMethod} failed: {response.Error!.Message} (code {response.Error.Code})");

        var result = response.Result!.Value;
        var sessionId = result.GetProperty("sessionId").GetString()
            ?? throw new InvalidOperationException($"{rpcMethod} response missing sessionId");
        PublishSessionId(sessionId);

        if (result.TryGetProperty("pid", out var pidElement) && pidElement.ValueKind == JsonValueKind.Number)
            _pid = pidElement.GetInt32();

        _writeStream = new WorkspaceWriteStream(_connection, sessionId);
        _readerStream = _outputPipe.Reader.AsStream();
    }

    // Serialize resize notifications so concurrent fire-and-forget sends apply in call
    // order (last-write-wins). Without this, two SendNotificationAsync calls could
    // interleave on the wire and leave the remote TTY at a stale size after a rapid drag.
    // Mirrors DockerPtyTransport's ordered-apply approach.
    private readonly SemaphoreSlim _resizeLock = new(1, 1);

    public void Resize(int cols, int rows)
    {
        if (_sessionId is not { } sessionId)
            throw new InvalidOperationException("Transport not started");

        // Always remember the size: while the bridge is down (_connection nulled by
        // OnDisconnected) the reattach replays _lastCols/_lastRows, so a resize during an
        // outage is not lost, merely deferred.
        _lastCols = cols;
        _lastRows = rows;

        if (_connection is { } connection)
            _ = ResizeAsync(connection, sessionId, cols, rows);
    }

    /// <summary>
    /// Observes a fire-and-forget send so a faulted task (the bridge guards return one when
    /// disconnected) never surfaces as an unobserved-task exception.
    /// </summary>
    private static void FireAndForget(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        task.ContinueWith(static t => { _ = t.Exception; },
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private async Task ResizeAsync(ISessionBridge connection, string sessionId, int cols, int rows)
    {
        await _resizeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await connection.SendNotificationAsync("session.resize", new
            {
                sessionId,
                cols,
                rows
            }).ConfigureAwait(false);
        }
        catch
        {
            // Best effort — reattach replays the cached _lastCols/_lastRows.
        }
        finally
        {
            _resizeLock.Release();
        }
    }

    /// <summary>
    /// Set when <see cref="Kill"/> was asked for while no bridge was available to carry it. The
    /// close is DEFERRED, not dropped: <see cref="FlushPendingKillAsync"/> replays it on the next
    /// bridge. Dropping it meant a close issued during a VPN blip silently did nothing and the
    /// reattach brought the session back alive, with <c>PtySession.Dispose</c> having spent its
    /// 1s exit wait on a session nobody had asked to end. Resize already caches for the same
    /// reason (<c>_lastCols</c>/<c>_lastRows</c>); this is the same rule for the close.
    /// </summary>
    private int _killPending;

    /// <summary>
    /// Sends a <c>session.close</c> that <see cref="Kill"/> could not deliver, if there is one.
    /// Called by the reattach path with the bridge it has just attached through — the close must
    /// be replayed AFTER the attach, since the daemon needs a holder to accept it, and before
    /// this transport is treated as live again.
    /// </summary>
    /// <returns>True when a deferred close was sent.</returns>
    internal async Task<bool> FlushPendingKillAsync(ISessionBridge bridge)
    {
        if (Interlocked.Exchange(ref _killPending, 0) == 0) return false;
        if (_sessionId is null) return false;

        try
        {
            await bridge.SendRequestAsync("session.close", new { sessionId = _sessionId })
                .ConfigureAwait(false);
            DiagnosticLog.Log(
                $"[WorkspacePtyTransport] deferred session.close for {_sessionId} delivered after reattach");
            return true;
        }
        catch (Exception ex)
        {
            // Re-arm: a close that could not be delivered on THIS bridge is still owed.
            Interlocked.Exchange(ref _killPending, 1);
            DiagnosticLog.Log(
                $"[WorkspacePtyTransport] deferred session.close for {_sessionId} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Hands a still-owed <c>session.close</c> to the manager so the next bridge for this
    /// connection key delivers it, and clears it from this transport. No-op when nothing is owed
    /// (the common case: <see cref="Kill"/> had a live bridge and sent it there and then).
    /// </summary>
    private void HandOffPendingClose()
    {
        if (Interlocked.Exchange(ref _killPending, 0) == 0) return;
        if (_sessionId is not { } sessionId) return;

        // A live bridge means Kill can still carry it itself.
        if (_connection is { } connection)
        {
            try
            {
                FireAndForget(connection.SendRequestAsync("session.close", new { sessionId }));
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log(
                    $"[WorkspacePtyTransport] owed session.close for {sessionId} not sent: {ex.Message}");
            }
            return;
        }

        DeferredSessionClose.Owe(_manager, _connectionKey, sessionId);
    }

    public void Kill()
    {
        if (_sessionId is null) return;

        if (_connection is null)
        {
            // The bridge is down (a VPN blip; OnDisconnected nulls it). Remember the close and
            // replay it on reattach rather than reporting success for a request nobody carried.
            Interlocked.Exchange(ref _killPending, 1);
            DiagnosticLog.Log(
                $"[WorkspacePtyTransport] session.close for {_sessionId} deferred — no bridge");
            return;
        }

        try
        {
            FireAndForget(_connection.SendRequestAsync("session.close", new { sessionId = _sessionId }));
        }
        catch (Exception ex)
        {
            // Best effort — a bridge that cannot carry the close is one the session has
            // already been lost from; Dispose must still run to completion.
            DiagnosticLog.Log($"[WorkspacePtyTransport] session.close for {_sessionId} not sent: {ex.Message}");
        }
    }

    public bool WaitForExit(int timeoutMs)
    {
        if (_exitTcs is null) return true;
        return _exitTcs.Task.Wait(timeoutMs);
    }

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Params is not { } p) return;

        string? sessionId;
        lock (_sessionIdLock)
        {
            sessionId = _sessionId;
            if (sessionId is null)
            {
                // We cannot tell our output from a foreign session's until the reply names ours,
                // and the daemon may emit ours first. Hold it rather than drop it.
                if (_preSessionNotifications.Count < MaxPreSessionNotifications)
                    _preSessionNotifications.Add((e.Method, p.Clone()));
                return;
            }
        }

        ProcessNotification(sender, e.Method, p, sessionId);
    }

    /// <summary>
    /// Assigns the session id learned from the create/attach reply and replays any notification
    /// that arrived before it, in arrival order — so output the daemon delivered ahead of the reply
    /// still reaches the reader first instead of being lost with an empty terminal.
    /// </summary>
    private void PublishSessionId(string sessionId)
    {
        List<(string Method, JsonElement Params)>? pending = null;
        lock (_sessionIdLock)
        {
            _sessionId = sessionId;
            if (_preSessionNotifications.Count > 0)
            {
                pending = _preSessionNotifications.ToList();
                _preSessionNotifications.Clear();
            }
        }

        if (pending is null) return;
        foreach (var (method, p) in pending)
            ProcessNotification(null, method, p, sessionId);
    }

    private void ProcessNotification(object? sender, string method, JsonElement p, string sessionId)
    {
        // Filter by sessionId
        if (!p.TryGetProperty("sessionId", out var sidElement) ||
            sidElement.GetString() != sessionId)
            return;

        switch (method)
        {
            case "output":
                _outputCount++;
                if (_outputCount == 1)
                    DiagnosticLog.Log($"First output notification for session {_sessionId}");
                HandleOutput(p);
                break;
            case "session.exited":
                DiagnosticLog.Log($"session.exited for {_sessionId}, exitCode={p}");
                HandleExited(p);
                break;
            case "session.displaced":
                HandleDisplaced(sender as ISessionBridge, p);
                break;
        }
    }

    /// <summary>
    /// Another client named this bridge in a <c>takeover</c> and the daemon handed it the
    /// session. The session is alive but no longer ours: stop treating the bridge as its
    /// transport, do not reattach when the bridge next reconnects, and surface a Disconnected so
    /// the GUI stops reading an idle stream as a stalled shell. Nothing is killed: the process
    /// belongs to whoever holds it now.
    /// </summary>
    private void HandleDisplaced(ISessionBridge? bridge, JsonElement p)
    {
        if (Interlocked.Exchange(ref _displaced, 1) == 1) return;
        var by = p.TryGetProperty("byClientId", out var byEl) && byEl.ValueKind == JsonValueKind.String
            ? byEl.GetString() : null;
        DiagnosticLog.Log($"[WorkspacePtyTransport] Session {_sessionId} taken over by client {by ?? "?"}");

        var held = bridge ?? _connection;
        if (held is not null)
        {
            held.NotificationReceived -= OnNotification;
            held.Disconnected -= OnDisconnected;
            if (ReferenceEquals(_connection, held))
                _connection = null;
        }
        Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("Session taken over by another client"));
    }
    private int _outputCount;

    private void HandleOutput(JsonElement p)
    {
        if (!p.TryGetProperty("data", out var dataElement)) return;

        byte[] bytes;
        if (dataElement.ValueKind == JsonValueKind.String)
        {
            var str = dataElement.GetString();
            if (str is null) return;

            // Try base64 first, fall back to UTF-8 text
            try
            {
                bytes = Convert.FromBase64String(str);
            }
            catch (FormatException)
            {
                bytes = Encoding.UTF8.GetBytes(str);
            }
        }
        else
        {
            return;
        }

        lock (_writeLock)
        {
            if (Volatile.Read(ref _pipeCompleted) == 1) return;
            var writer = _outputPipe.Writer;
            var memory = writer.GetMemory(bytes.Length);
            bytes.CopyTo(memory);
            writer.Advance(bytes.Length);
            var flushTask = writer.FlushAsync();
            if (!flushTask.IsCompleted)
                flushTask.AsTask().ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private void HandleExited(JsonElement p)
    {
        var exitCode = 0;
        if (p.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number)
            exitCode = ec.GetInt32();

        _exitTcs?.TrySetResult(exitCode);
        CompletePipeWriter();
        RaiseProcessExitedOnce(exitCode);
    }

    /// <summary>
    /// The bridge an attach is currently in flight on, and the signal that it was lost before the
    /// attach was answered. <see cref="OnDisconnected"/> sets the signal; it is what lets a failed
    /// attach tell "the daemon refused" from "the bridge this attach rode on died under it".
    /// </summary>
    private ISessionBridge? _attachingBridge;
    private TaskCompletionSource? _attachingBridgeLost;

    /// <summary>How long a failed attach waits for its bridge's own Disconnected to confirm the loss.</summary>
    internal static TimeSpan AttachBridgeLossGrace { get; set; } = TimeSpan.FromSeconds(2);

    private void OnDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        // Unsubscribe from the bridge that actually raised the event, not from whatever
        // _connection currently is: a late Disconnected from an already-replaced bridge must not
        // strip the handlers off — or null out — the replacement that Reattach installed.
        var dead = sender as ISessionBridge ?? _connection;
        if (dead is not null)
        {
            dead.NotificationReceived -= OnNotification;
            dead.Disconnected -= OnDisconnected;
            // The bridge is gone; nothing may be sent on it. Null it so Kill/Resize/Dispose
            // take their no-bridge paths instead of failing against a dead one. Reattach
            // installs the replacement.
            if (ReferenceEquals(_connection, dead))
            {
                _lostClientId = dead.ClientId;
                _connection = null;
            }
            else
            {
                // Not the bridge this session is ON — but it may be the one it is attaching
                // THROUGH: the reconnected bridge dropped again before session.attach answered.
                if (ReferenceEquals(Volatile.Read(ref _attachingBridge), dead))
                    Volatile.Read(ref _attachingBridgeLost)?.TrySetResult();
                return; // stale event from a superseded bridge; the live one is unaffected
            }
        }

        _manager.BridgeReconnectFailed += OnManagerReconnectFailed;
        Disconnected?.Invoke(this, e);
    }

    private void OnManagerReconnected(object? sender, SessionBridgeReconnectedEventArgs e)
    {
        if (e.Key != _connectionKey || _sessionId is null) return;
        if (_disposed == 1 || Volatile.Read(ref _displaced) == 1) return;

        _ = ReattachSessionAsync(e.NewBridge);
    }

    /// <summary>
    /// The automatic path: the manager reconnected under us, so re-attach through the bridge it
    /// handed us. A thin wrapper — the attach itself is <see cref="AttachToBridgeAsync"/>, shared
    /// with the user-driven <see cref="TryReattachAsync"/>, because two copies of "re-attach,
    /// name the lost holder in takeover, handle disposed / refused / exited-while-gone / deferred
    /// close" is two places for those four cases to drift apart.
    /// </summary>
    private async Task ReattachSessionAsync(ISessionBridge newBridge)
    {
        // Every terminal on the host subscribes to the same BridgeReconnected, so a host with a
        // dozen terminals was sent a dozen session.attach requests in one instant — each one a
        // screen snapshot to serialize — on a daemon that had just been reached again. They take
        // turns per host instead (HostReattachGate); the order does not matter, the burst did.
        using var turn = await HostReattachGate.EnterAsync(_connectionKey).ConfigureAwait(false);
        if (_disposed == 1 || Volatile.Read(ref _displaced) == 1) return;
        await AttachToBridgeAsync(newBridge, CancellationToken.None, automatic: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-runs <c>session.attach</c> for this session against <paramref name="newBridge"/>.
    /// Raises <see cref="SessionUnverified"/> (never <c>ProcessExited</c>) when the daemon refuses
    /// or errors, and <c>ProcessExited</c> only when the daemon itself reports the process gone.
    /// </summary>
    /// <returns>True only when the session was handed back and is live on this transport again.</returns>
    private async Task<bool> AttachToBridgeAsync(
        ISessionBridge newBridge, CancellationToken ct, bool automatic = false)
    {
        var bridgeLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _attachingBridgeLost, bridgeLost);
        Volatile.Write(ref _attachingBridge, newBridge);
        try
        {
            // Re-open what a previous FinalizeDisconnect completed. No-op on the automatic path
            // (nothing has been finalized there), load-bearing on the manual one: without it the
            // attach succeeds and not a byte of output can reach the reader again.
            ReopenOutputPath();

            // Subscribe BEFORE the attach round trip. A Disconnected raised by the new bridge
            // while the RPC is in flight used to find no handler on it — OnDisconnected saw a
            // sender that was not _connection and dropped it as stale — leaving the session on a
            // dead bridge with no reconnect path. Handlers on a bridge we then fail to attach
            // through are stripped again below.
            //
            // The paired `-=` first makes this idempotent: a manual retry can name the bridge this
            // transport is ALREADY on (reconnect exhausted while the socket was fine), and a second
            // bare `+=` would deliver every output notification twice for the rest of the session.
            newBridge.NotificationReceived -= OnNotification;
            newBridge.NotificationReceived += OnNotification;
            newBridge.Disconnected -= OnDisconnected;
            newBridge.Disconnected += OnDisconnected;

            // takeover names the holder to displace: the daemon-side client of OUR dead bridge,
            // which is typically still un-faulted (sshd keeps the forwarded socket open after a
            // VPN drop), so without it the daemon refuses the attach as a second GUI stealing
            // the terminal — which FinalizeDisconnect below then paints as an exited session
            // that is in fact still running. Naming it, rather than asserting "take it", is
            // what keeps a genuinely foreign holder safe: the daemon displaces that id or none.
            var attachParams = new Dictionary<string, object?>
            {
                ["sessionId"] = _sessionId,
                ["cols"] = _lastCols,
                ["rows"] = _lastRows
            };
            if (_lostClientId is { Length: > 0 } lost)
                attachParams["takeover"] = lost;

            var response = await newBridge.SendRequestAsync("session.attach", attachParams, ct);

            // Dispose can run while the attach round trip is in flight (the user closes the tile
            // during a VPN blip). Dispose saw _connection == null — OnDisconnected nulled it — so
            // it unsubscribed nothing from THIS bridge; publishing below would leave a disposed
            // transport permanently subscribed to the long-lived shared bridge, receiving every
            // notification for a session it no longer owns and never sending session.detach.
            if (_disposed == 1)
            {
                newBridge.NotificationReceived -= OnNotification;
                newBridge.Disconnected -= OnDisconnected;
                if (!response.IsError && _sessionId is not null)
                {
                    FireAndForget(newBridge.SendNotificationAsync(
                        "session.detach", new { sessionId = _sessionId }));
                }
                return false;
            }

            if (response.IsError)
            {
                newBridge.NotificationReceived -= OnNotification;
                newBridge.Disconnected -= OnDisconnected;
                Console.Error.WriteLine(
                    $"[WorkspacePtyTransport] Session re-attach failed for {_sessionId}: " +
                    $"{response.Error!.Message}");
                // NOT an exit: the daemon refused or errored the attach. The session may well
                // still be running there.
                FinalizeDisconnect(unverifiedReason:
                    $"Could not re-attach to the session after reconnect: {response.Error.Message}");
                return false;
            }

            _connection = newBridge;
            _lostClientId = null;
            _writeStream = new WorkspaceWriteStream(_connection, _sessionId!);

            _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;
            // Re-arm the automatic path. FinalizeDisconnect unsubscribed it, so a session that was
            // recovered by a manual retry would otherwise never react to the NEXT bridge loss —
            // one Retry and then permanent silence. Paired `-=` keeps it a single subscription.
            _manager.BridgeReconnected -= OnManagerReconnected;
            _manager.BridgeReconnected += OnManagerReconnected;

            // Check if the session exited while we were disconnected
            var result = response.Result!.Value;
            if (result.TryGetProperty("alive", out var aliveEl) && aliveEl.ValueKind == JsonValueKind.False)
            {
                var exitCode = 0;
                if (result.TryGetProperty("exitCode", out var ecEl) && ecEl.ValueKind == JsonValueKind.Number)
                    exitCode = ecEl.GetInt32();

                DiagnosticLog.Log(
                    $"[WorkspacePtyTransport] Session {_sessionId} exited while disconnected (exitCode={exitCode})");

                _exitTcs?.TrySetResult(exitCode);
                CompletePipeWriter();
                RaiseProcessExitedOnce(exitCode);
                // Attached, but to a corpse. Not a reattach — the caller must not paint this live.
                return false;
            }

            // A close issued while the bridge was down was deferred, not dropped. Replay it now,
            // after the attach (the daemon needs a holder to accept it) — otherwise this reattach
            // silently resurrects a session the user asked to end.
            await FlushPendingKillAsync(newBridge);

            Console.Error.WriteLine(
                $"[WorkspacePtyTransport] Session {_sessionId} re-attached after reconnect");
            return true;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_connection, newBridge))
            {
                newBridge.NotificationReceived -= OnNotification;
                newBridge.Disconnected -= OnDisconnected;
            }
            Console.Error.WriteLine(
                $"[WorkspacePtyTransport] Session re-attach exception for {_sessionId}: {ex.Message}");

            // The bridge the manager handed us dropped again before the attach was answered: a
            // link that flaps on its way back up. That is a second LOSS, not a verdict on the
            // session, and the manager is already reconnecting for it — so this stays where a
            // first loss leaves it, waiting on BridgeReconnected (attach again) or
            // BridgeReconnectFailed (unverified). Finalizing here unsubscribed both, and the
            // reconnect that landed two seconds later found nobody listening: the pane said
            // "could not re-attach" over a session that was running and reachable.
            // Only the automatic path, and only when the bridge itself reported the loss — the
            // manual Retry has no further event coming, so it must still get its answer here.
            if (automatic && _disposed == 0 && _connection is null &&
                await AttachBridgeWasLostAsync(bridgeLost.Task, ex).ConfigureAwait(false))
            {
                _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;
                _manager.BridgeReconnectFailed += OnManagerReconnectFailed;
                _manager.BridgeReconnected -= OnManagerReconnected;
                _manager.BridgeReconnected += OnManagerReconnected;
                return false;
            }

            FinalizeDisconnect(unverifiedReason: "Could not re-attach to the session after reconnect");
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _attachingBridge, null, newBridge);
            Interlocked.CompareExchange(ref _attachingBridgeLost, null, bridgeLost);
        }
    }

    /// <summary>
    /// True when the bridge an attach rode on reported its own loss. The exception usually beats
    /// the bridge's Disconnected event by a moment, so a failure that LOOKS like a dead channel
    /// waits briefly for the event; any other failure (a timeout, a protocol error) is answered
    /// from what is known now. The event is the proof — an exception type alone is not, because
    /// nothing would then be reconnecting and the session would wait forever.
    /// </summary>
    private static async Task<bool> AttachBridgeWasLostAsync(Task bridgeLost, Exception ex)
    {
        if (bridgeLost.IsCompleted) return true;
        if (ex is not (IOException or ObjectDisposedException or InvalidOperationException)) return false;

        await Task.WhenAny(bridgeLost, Task.Delay(AttachBridgeLossGrace)).ConfigureAwait(false);
        return bridgeLost.IsCompleted;
    }

    /// <summary>
    /// User-driven Retry. See <see cref="ISessionVerifyingTransport.TryReattachAsync"/>.
    ///
    /// <para>The automatic path hangs entirely off <c>BridgeReconnected</c>, so the two states
    /// this exists for — reconnect exhausted, and an attach the daemon refused — are exactly the
    /// two where no further event will ever arrive. The bridge is resolved through
    /// <c>GetOrCreateBridgeAsync</c>, which connects when none is up; <paramref name="ct"/> is the
    /// bounded deadline on that.</para>
    /// </summary>
    public async Task<bool> TryReattachAsync(CancellationToken ct = default)
    {
        if (_disposed == 1 || _sessionId is null) return false;

        if (Volatile.Read(ref _displaced) == 1)
        {
            // Someone else holds it. Re-attaching would steal a terminal from another client,
            // which is precisely what the named-holder `takeover` exists to prevent.
            SessionUnverified?.Invoke(this, new TransportDisconnectedEventArgs(
                "Another client has taken over this session"));
            return false;
        }

        ISessionBridge bridge;
        try
        {
            bridge = await _manager.GetOrCreateBridgeAsync(_config, ct);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log(
                $"[WorkspacePtyTransport] manual re-attach for {_sessionId} found no bridge: {ex.Message}");
            // Still UNVERIFIED, not exited: we could not reach the host to ask.
            SessionUnverified?.Invoke(this, new TransportDisconnectedEventArgs(
                "Could not reach the host to re-attach this session"));
            return false;
        }

        return await AttachToBridgeAsync(bridge, ct);
    }

    /// <summary>
    /// Undoes <see cref="FinalizeDisconnect"/>'s teardown of the output path so a recovered
    /// session can produce bytes again: a completed <see cref="PipeWriter"/> is permanently
    /// completed, and the exit TCS it faulted would make <see cref="WaitForExit"/> throw for a
    /// session that is running. No-op when nothing was finalized.
    /// </summary>
    private void ReopenOutputPath()
    {
        lock (_writeLock)
        {
            if (Interlocked.Exchange(ref _pipeCompleted, 0) == 1)
            {
                _outputPipe.Reader.Complete();
                _outputPipe = NewOutputPipe();
                _readerStream = _outputPipe.Reader.AsStream();
            }
        }

        // Faulted only — a TCS carrying a real exit CODE must keep it.
        if (_exitTcs is { Task.IsFaulted: true } stale)
        {
            // Observe the IOException FinalizeDisconnect set, or it surfaces later as an
            // unobserved task exception on the finalizer thread.
            _ = stale.Task.Exception;
            _exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void OnManagerReconnectFailed(object? sender, SessionBridgeReconnectFailedEventArgs e)
    {
        if (e.Key != _connectionKey) return;

        if (e.LastException is ReconnectAbandonedException)
        {
            // The user disconnected the host mid-reconnect. Nothing gave up and nothing is
            // unverified: stop waiting for a verdict (this is the only one this loop will give)
            // and leave the session exactly where a disconnect of a CONNECTED host leaves it —
            // detached, no SessionUnverified, no "reconnect gave up" marker on the pane. The
            // BridgeReconnected subscription stays, as it does there, and a manual re-attach
            // re-arms everything else.
            _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;
            return;
        }

        // Reconnect EXHAUSTED — the link is down, which says nothing about the process.
        FinalizeDisconnect(unverifiedReason: "Connection lost and reconnect gave up");
    }

    /// <summary>
    /// Ends this transport's participation in the session.
    /// </summary>
    /// <param name="unverifiedReason">
    /// Why the session could not be verified. Every path here is an UNVERIFIED one — the attach
    /// failed, or reconnect was exhausted — so <see cref="SessionUnverified"/> is raised and
    /// <see cref="ProcessExited"/> is not. Raising a synthetic <c>ProcessExited(-1)</c> here is
    /// what turned "we could not check" into "it died", and downstream an exit DELETES the
    /// session. Only the daemon's own <c>alive:false</c> / <c>session.exited</c> reports an exit.
    /// </param>
    private void FinalizeDisconnect(string unverifiedReason)
    {
        _manager.BridgeReconnected -= OnManagerReconnected;
        _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;

        _exitTcs?.TrySetException(
            new IOException("Session connection lost and reconnect failed"));
        CompletePipeWriter();

        SessionUnverified?.Invoke(this, new TransportDisconnectedEventArgs(unverifiedReason));
    }

    private void CompletePipeWriter()
    {
        // Complete under _writeLock so it can't interleave with HandleOutput's
        // GetMemory/Advance/Flush — completing the writer mid-write throws
        // "writing is not allowed after the writer was completed". HandleOutput checks
        // _pipeCompleted under the same lock, so after this it bails out cleanly.
        lock (_writeLock)
        {
            if (Interlocked.Exchange(ref _pipeCompleted, 1) == 0)
                _outputPipe.Writer.Complete();
        }
    }

    /// <summary>
    /// Builds session.create params, omitting empty command/cwd so the remote
    /// daemon uses its own defaults (avoids sending Windows paths to WSL).
    /// </summary>
    private static Dictionary<string, object?> BuildCreateParams(TransportStartOptions options)
    {
        var p = new Dictionary<string, object?>
        {
            ["cols"] = options.Cols,
            ["rows"] = options.Rows
        };

        if (!string.IsNullOrEmpty(options.Command))
            p["command"] = options.Command;
        if (options.Args.Length > 0)
            p["args"] = options.Args;
        if (!string.IsNullOrEmpty(options.Cwd))
            p["cwd"] = options.Cwd;
        if (options.Environment.Count > 0)
            p["env"] = options.Environment;

        return p;
    }

    private string BuildHostDisplay() => _config switch
    {
        WorkspaceTransportConfig ws => ws.Username is not null
            ? $"{ws.Username}@{ws.Hostname}" : ws.Hostname,
        WslTransportConfig wsl => wsl.Distro is not null ? $"WSL:{wsl.Distro}" : "WSL",
        _ => "remote"
    };

    private string BuildConnectionKey() => _config.ConnectionKey ?? "unknown";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // BEFORE the unsubscribes below: a close deferred by Kill() is only ever replayed from
        // ReattachSessionAsync, and PtySession.Dispose calls Kill() then Dispose() immediately —
        // so unsubscribing BridgeReconnected here discarded the deferral, the daemon's PTY
        // session survived the reconnect with no owner, and it came back as a stale attachment
        // the user could neither see nor stop. The owed close outlives this transport.
        HandOffPendingClose();

        _manager.BridgeReconnected -= OnManagerReconnected;
        _manager.BridgeReconnectFailed -= OnManagerReconnectFailed;

        if (_connection is { } connection)
        {
            connection.NotificationReceived -= OnNotification;
            connection.Disconnected -= OnDisconnected;

            // Detach so the remote session persists beyond this transport's lifetime. Best
            // effort: the guards return a faulted task when disconnected, and FireAndForget
            // observes it — Dispose used to throw here and never reach the cleanup below,
            // leaving the exit TCS pending and the owning PtySession marked running forever.
            if (_sessionId is not null)
            {
                try
                {
                    FireAndForget(connection.SendNotificationAsync("session.detach", new { sessionId = _sessionId }));
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"[WorkspacePtyTransport] session.detach for {_sessionId} not sent: {ex.Message}");
                }
            }
        }

        _exitTcs?.TrySetCanceled();
        CompletePipeWriter();
        _outputPipe.Reader.Complete();
        _writeStream?.Dispose();
    }
}

/// <summary>
/// A <c>session.close</c> the user asked for while no bridge could carry it, kept alive past the
/// closing transport's own lifetime so the next bridge for that connection key still delivers it.
///
/// <para>The transport defers the close (<c>_killPending</c>) and replays it from its reattach
/// path — but <c>PtySession.Dispose</c> calls <c>Kill()</c> and then <c>Dispose()</c>, and Dispose
/// unsubscribes the very <c>BridgeReconnected</c> that replay hangs off. The deferral was
/// therefore defeated by the NORMAL ordering: the daemon kept a PTY session with no owner, which
/// returns as an attachment the user can neither see nor stop.</para>
///
/// <para>Self-cancelling: it unsubscribes on the first matching reconnect (having sent the close)
/// or on reconnect exhaustion, so nothing accumulates on the long-lived manager.</para>
/// </summary>
internal sealed class DeferredSessionClose
{
    private readonly ISessionBridgeManager _manager;
    private readonly string? _connectionKey;
    private readonly string _sessionId;
    private int _settled;

    private DeferredSessionClose(ISessionBridgeManager manager, string? connectionKey, string sessionId)
    {
        _manager = manager;
        _connectionKey = connectionKey;
        _sessionId = sessionId;
    }

    /// <summary>Arms a one-shot deferred close for <paramref name="sessionId"/>.</summary>
    internal static void Owe(ISessionBridgeManager manager, string? connectionKey, string sessionId)
    {
        var owed = new DeferredSessionClose(manager, connectionKey, sessionId);
        manager.BridgeReconnected += owed.OnReconnected;
        manager.BridgeReconnectFailed += owed.OnReconnectFailed;
        DiagnosticLog.Log(
            $"[DeferredSessionClose] session.close for {sessionId} owed until {connectionKey ?? "?"} reconnects");
    }

    private void Disarm()
    {
        _manager.BridgeReconnected -= OnReconnected;
        _manager.BridgeReconnectFailed -= OnReconnectFailed;
    }

    private void OnReconnected(object? sender, SessionBridgeReconnectedEventArgs e)
    {
        if (_connectionKey is not null && e.Key != _connectionKey) return;
        if (Interlocked.Exchange(ref _settled, 1) == 1) return;
        Disarm();

        try
        {
            var send = e.NewBridge.SendRequestAsync("session.close", new { sessionId = _sessionId });
            if (!send.IsCompleted)
                send.ContinueWith(static t => { _ = t.Exception; },
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            else
                _ = send.Exception;

            DiagnosticLog.Log(
                $"[DeferredSessionClose] session.close for {_sessionId} delivered on reconnect");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log(
                $"[DeferredSessionClose] session.close for {_sessionId} failed: {ex.Message}");
        }
    }

    private void OnReconnectFailed(object? sender, SessionBridgeReconnectFailedEventArgs e)
    {
        if (_connectionKey is not null && e.Key != _connectionKey) return;
        if (Interlocked.Exchange(ref _settled, 1) == 1) return;
        Disarm();
        DiagnosticLog.Log(
            $"[DeferredSessionClose] giving up the owed session.close for {_sessionId}: " +
            (e?.LastException is ReconnectAbandonedException
                ? "the host was disconnected"
                : "reconnect was exhausted"));
    }
}

/// <summary>
/// Write-only stream that forwards Write calls to a session bridge
/// as session.input JSON-RPC notifications.
/// </summary>
internal sealed class WorkspaceWriteStream : Stream
{
    private readonly ISessionBridge _connection;
    private readonly string _sessionId;
    private volatile bool _disposed;

    public WorkspaceWriteStream(ISessionBridge connection, string sessionId)
    {
        _connection = connection;
        _sessionId = sessionId;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var data = Convert.ToBase64String(buffer, offset, count);
        _connection.SendNotificationAsync("session.input", new
        {
            sessionId = _sessionId,
            data
        }).GetAwaiter().GetResult();
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var data = Convert.ToBase64String(buffer, offset, count);
        await _connection.SendNotificationAsync("session.input", new
        {
            sessionId = _sessionId,
            data
        }, ct);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var data = Convert.ToBase64String(buffer.Span);
        await _connection.SendNotificationAsync("session.input", new
        {
            sessionId = _sessionId,
            data
        }, ct);
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }
}
