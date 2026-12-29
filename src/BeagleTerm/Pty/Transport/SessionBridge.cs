using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// JSON-RPC 2.0 dispatch over any reader/writer stream pair.
/// Handles request/response correlation, notification dispatch, and disconnect detection.
/// Extracted from WorkspaceConnection for reuse by WSL and other bridge types.
/// </summary>
internal sealed class SessionBridge : ISessionBridge
{
    /// <summary>
    /// In-flight requests. The deadline source is held alongside the completion source so a
    /// <c>$/progress</c> heartbeat from the daemon can push the deadline out — see
    /// <see cref="RequestTimeout"/>.
    /// </summary>
    private sealed record PendingRequest(
        TaskCompletionSource<JsonRpcResponse> Completion,
        CancellationTokenSource Deadline);

    private readonly ConcurrentDictionary<long, PendingRequest> _pending = new();
    private readonly Func<CancellationToken, Task<string?>> _readLine;
    private readonly Func<string, CancellationToken, Task> _writeLine;
    // Serializes writes: StreamWriter / Tmds.Ssh WriteAsync are not concurrency-safe, and
    // multiplexed sessions + health probe + notifications can issue concurrent writes that
    // interleave into one garbled JSON line, silently dropping the request on the peer.
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _hostDisplay;
    // Clock for the request deadline and activity stamp; tests substitute a fake one so deadline
    // behaviour is driven by explicit Advance calls instead of wall-clock waits.
    private readonly TimeProvider _time;

    private Task? _readTask;
    private CancellationTokenSource? _readCts;
    private long _requestId;
    private int _disposed;
    // 1 once the read loop has ended (or the bridge is disposed) and pending requests have been
    // drained. A request enqueued after that drain would otherwise never be completed — nothing
    // reads responses anymore — so SendRequestAsync fails fast instead of hanging forever.
    private int _pendingClosed;
    // 1 once ReadLoopAsync has entered its finally. Dispose reads it to avoid waiting on itself.
    private int _readLoopEnding;
    private int _outputNotificationCount;

    /// <summary>
    /// True once the read loop has ended (or the bridge was disposed) and no further request can
    /// be answered. A connection hands this to its manager so a bridge that closed a moment before
    /// the transport's own <c>Disconnected</c>/state transition is evicted rather than handed to a
    /// caller — see <c>RemoteConnectionManagerBase</c>'s hand-out predicate.
    /// </summary>
    public bool IsClosed => Volatile.Read(ref _pendingClosed) == 1;

    /// <summary>Fired when a notification arrives from the remote server.</summary>
    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;

    /// <summary>Fired when the bridge connection is lost.</summary>
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    public string Host => _hostDisplay;

    /// <summary>
    /// UTC timestamp of the last line received from the remote (response or notification).
    /// A health watchdog uses this to distinguish a <em>busy</em> daemon (data still flowing)
    /// from a <em>dead</em> one (silent), so a slow command never looks like a disconnect.
    /// </summary>
    public DateTime LastActivityUtc { get; private set; }

    /// <inheritdoc />
    public string? ClientId { get; private set; }

    /// <summary>The parameter that asks for a window's place. It claims no authority: <c>WindowDeclaration</c> does that.</summary>
    internal static readonly IReadOnlyDictionary<string, object?> WindowPlace =
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["place"] = "window" };

    private static Dictionary<string, object?> HealthOverALink(bool compressed)
    {
        var all = new Dictionary<string, object?>(WindowPlace, StringComparer.Ordinal) { ["countReceived"] = true };
        if (compressed) all[CompressedOutput.Param] = CompressedOutput.Brotli;
        return all;
    }

    /// <summary>The session server's <c>OutputTurns</c>: from the next line on it is told how much has arrived, and sends no more than the link carries.</summary>
    private const string CountReceivedMethod = "$/countReceived";
    private const string ReceivedMethod = "$/received";
    private bool _countsReceived; // the read loop's
    private long _receivedUnsaid;
    private int _sayingReceived;

    /// <summary>On the read loop, for each line, before it is dealt with. What arrives while one message is on its way goes into the next.</summary>
    private void NoteReceived(int lineBytes)
    {
        if (!_countsReceived) return;
        Interlocked.Add(ref _receivedUnsaid, lineBytes + 1);
        if (Interlocked.Exchange(ref _sayingReceived, 1) == 0) _ = SayReceivedAsync();
    }

    private async Task SayReceivedAsync()
    {
        try
        {
            while (true)
            {
                while (Interlocked.Exchange(ref _receivedUnsaid, 0) is > 0 and var bytes)
                    await SendNotificationAsync(ReceivedMethod, new { bytes }).ConfigureAwait(false);
                Volatile.Write(ref _sayingReceived, 0);
                if (Interlocked.Read(ref _receivedUnsaid) == 0 || Interlocked.Exchange(ref _sayingReceived, 1) == 1) return;
            }
        }
        catch (Exception ex)
        {
            // The link is gone or stuck: its read loop finds out. Left marked as speaking: nothing more is said on it.
            DiagnosticLog.Log($"[SessionBridge] {ReceivedMethod} not sent ({_hostDisplay}): {ex.GetType().Name}");
        }
    }

    // Null for a link that gains nothing by compression. The streams are the read loop's alone.
    private readonly CompressedOutputWish? _compressedOutput;
    private readonly bool _asksForCompressedOutput;
    private readonly OutputDecompressor _outputStreams = new();

    /// <summary>
    /// Records our daemon-side client id from a <c>health</c> reply. Every bridge is health-probed
    /// on verify, so the id is known before any session is attached through it.
    /// </summary>
    private JsonRpcResponse Observe(string method, JsonRpcResponse response)
    {
        if (method == "health"
            && response.Result is { } result
            && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("clientId", out var idEl)
            && idEl.ValueKind == JsonValueKind.String)
        {
            ClientId = idEl.GetString();
        }
        return response;
    }

    /// <param name="maxFrameChars">
    /// Ceiling on one inbound frame (see <see cref="BoundedLineReader"/>); tests lower it.
    /// </param>
    /// <param name="fastPath">
    /// One parse per line, framed as UTF-8 (see <see cref="BridgeFastPath"/>); null takes the
    /// process-wide switch.
    /// </param>
    public SessionBridge(StreamReader reader, StreamWriter writer, string hostDisplay, TimeProvider? time = null,
        int maxFrameChars = BoundedLineReader.MaxFrameChars, bool? fastPath = null, CompressedOutputWish? compressedOutput = null)
    {
        _compressedOutput = compressedOutput;
        _asksForCompressedOutput = compressedOutput is { Asked: true };
        _time = time ?? TimeProvider.System;
        LastActivityUtc = _time.GetUtcNow().UtcDateTime;
        // Bounded: a peer that never sends a newline must end this bridge, not exhaust the GUI.
        // From the stream under the reader, which nothing has read from yet: see FrameStream for the stall this avoids.
        var lines = new BoundedLineReader(FrameStream.Reader(reader.BaseStream), maxFrameChars);
        _readLine = lines.ReadLineAsync;
        _fastPath = fastPath ?? BridgeFastPath.Enabled;
        if (_fastPath) _readUtf8 = lines.ReadLineUtf8Async;
        _writeLine = (line, ct) => writer.WriteLineAsync(line.AsMemory(), ct);
        _hostDisplay = hostDisplay;
        _maxSendChars = maxFrameChars;
    }

    /// <summary>
    /// Creates a bridge using raw read/write delegates (e.g., for Tmds.Ssh RemoteProcess).
    /// </summary>
    public SessionBridge(
        Func<CancellationToken, Task<string?>> readLine,
        Func<string, CancellationToken, Task> writeLine,
        string hostDisplay,
        TimeProvider? time = null,
        bool? fastPath = null,
        int maxFrameChars = BoundedLineReader.MaxFrameChars,
        CompressedOutputWish? compressedOutput = null)
    {
        _compressedOutput = compressedOutput;
        _asksForCompressedOutput = compressedOutput is { Asked: true };
        _time = time ?? TimeProvider.System;
        LastActivityUtc = _time.GetUtcNow().UtcDateTime;
        _readLine = readLine;
        _fastPath = fastPath ?? BridgeFastPath.Enabled;
        _writeLine = writeLine;
        _hostDisplay = hostDisplay;
        _maxSendChars = maxFrameChars;
    }

    /// <summary>
    /// The longest frame this bridge SENDS: the daemon reads at most <see cref="BoundedLineReader.MaxFrameChars"/> and
    /// drops the connection past it, with every request in flight. A longer request is answered here, at once, with
    /// <see cref="JsonRpcProtocol.FrameTooLarge"/>, and never written.
    /// </summary>
    private readonly int _maxSendChars;

    private JsonRpcResponse FrameTooLarge(long id, string method, int chars)
    {
        DiagnosticLog.Log($"[SessionBridge] {method} request is {chars} chars, over the {_maxSendChars}-char frame limit; not sent ({_hostDisplay})");
        return new JsonRpcResponse(id, null, new JsonRpcError(JsonRpcProtocol.FrameTooLarge,
            JsonRpcProtocol.FrameTooLargeMessage("request", chars, _maxSendChars),
            JsonSerializer.SerializeToElement(new { reason = "too-large", chars, maxChars = _maxSendChars })));
    }

    // Fast path (BridgeFastPath): lines framed as UTF-8 when this bridge owns the reader, and
    // classified with ONE parse instead of a failed response parse followed by a request parse
    // that cloned the params. Null when the bridge was handed a string reader (SSH) or the fast
    // path is off; a string line is then transcoded once into a pooled buffer.
    private readonly bool _fastPath;
    private readonly Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>?>>? _readUtf8;

    /// <summary>Starts the background read loop.</summary>
    public void StartReading(CancellationToken ct = default)
    {
        _readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _readTask = ReadLoopAsync(_readCts.Token);
    }

    /// <summary>
    /// Per-request deadline, ALWAYS applied — linked alongside the caller's token regardless of
    /// whether that token can be cancelled. Without it, a caller passing a
    /// long-lived-but-never-fired token (e.g. ListRemoteSessionsAsync) against a half-dead
    /// daemon (socket open but never responding) would await its response forever.
    /// Overridable so tests can drive the deadline without sleeping the full duration.
    ///
    /// <para>
    /// It is a deadline on <b>silence</b>, not on total duration: the daemon emits
    /// <c>$/progress</c> while it is working on a request, and each one restarts this timer. That
    /// distinction is the point. A cold session build legitimately takes seconds, and a fixed
    /// total-duration deadline cannot tell that apart from a dead daemon — it reported one as the
    /// other, which is what surfaced to the user as a timed-out command, an empty history, and an
    /// <c>ls</c> that appeared to do nothing.
    /// </para>
    /// </summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Sends a JSON-RPC request and waits for the correlated response.</summary>
    public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        // ALWAYS apply the default deadline, linked alongside the caller's token — even a
        // cancellable-but-never-fired token (e.g. ListRemoteSessionsAsync) must not await a
        // silent-but-open bridge forever. The caller still cancels early via its own token.
        using var timeoutCts = new CancellationTokenSource(RequestTimeout, _time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var effectiveCt = linkedCts.Token;

        var id = Interlocked.Increment(ref _requestId);
        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pending.TryAdd(id, new PendingRequest(tcs, timeoutCts)))
            throw new InvalidOperationException("Duplicate request ID");

        // The read loop may have ended (and drained _pending) between our TryAdd and now. If so,
        // nothing will ever complete this entry — remove it and fail fast rather than await a task
        // that hangs forever. If the flag flips right after this check, the concurrent
        // FailAllPending / CancelAllPending drain still catches our entry (it's in _pending).
        if (Volatile.Read(ref _pendingClosed) == 1)
        {
            _pending.TryRemove(id, out _);
            throw new IOException($"Session bridge disconnected ({_hostDisplay})");
        }

        var written = false;
        try
        {
            // Register cancellation BEFORE the write so a request stalled in the write phase
            // (e.g. a half-open bridge) is cancelled, not left hanging until the read loop
            // tears everything down. Both the write and the response await observe effectiveCt.
            using var registration = effectiveCt.Register(() => tcs.TrySetCanceled(effectiveCt));

            // Every bridge is a window's. It says so in the requests a connection starts with, so that the daemon gives
            // it one of the places kept for windows (ClientPlaces): agents can fill all the others.
            if (@params is null && method is ("health" or "server.capabilities"))
                @params = method == "health" && _compressedOutput is not null ? HealthOverALink(_asksForCompressedOutput) : WindowPlace;

            var line = JsonRpcProtocol.SerializeRequest(id, method, @params);
            if (line.Length > _maxSendChars)
            {
                _pending.TryRemove(id, out _);
                return FrameTooLarge(id, method, line.Length);
            }

            // Split the round-trip into write and wait so a slow transport is distinguishable
            // from a slow peer: "rpc.write" is our own serialize + write-lock + socket cost,
            // "rpc.wait" is time spent waiting on the daemon. Same op names for every
            // transport, so local/WSL/SSH numbers are directly comparable.
            var startTicks = PerfTrace.Now();
            var write = await StartWriteAsync(line, effectiveCt);
            // From here the daemon gets the whole request, whatever the caller does.
            written = true;
            await write.Finished.WaitAsync(effectiveCt);
            if (PerfTrace.IsEnabled)
            {
                PerfTrace.RecordSince("rpc.write", startTicks, method);
                var waitStart = PerfTrace.Now();
                try { return Observe(method, await tcs.Task); }
                finally
                {
                    PerfTrace.RecordSince("rpc.wait", waitStart, method);
                    PerfTrace.RecordSince("rpc.total", startTicks, method);
                }
            }

            return Observe(method, await tcs.Task);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            // The write's failure is what the caller gets. The teardown may fail this completion as well, and nobody
            // awaits it any more: observed here, or it surfaces later as an unobserved task exception (a crash report).
            _ = tcs.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // The CALLER gave up on a request the daemon already has: tell it, so a cancellable
            // read (a superseded completion) stops instead of holding the session's chain and
            // runspace for an answer nobody will read. Not on our own silence deadline — that
            // means the daemon is unresponsive, and it says nothing about the work. A daemon that
            // does not know the method, or the id, ignores it.
            if (written && ct.IsCancellationRequested)
                _ = SendCancelRequestAsync(id);
            throw;
        }
    }

    /// <summary>The daemon's request-cancel notification (<c>ClientRequestCancellations</c>).</summary>
    internal const string CancelRequestMethod = "$/cancelRequest";

    private async Task SendCancelRequestAsync(long id)
    {
        try
        {
            await SendNotificationAsync(CancelRequestMethod, new { id });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SessionBridge] {CancelRequestMethod} for {id} not sent ({_hostDisplay}): {ex.GetType().Name}");
        }
    }

    /// <summary>Sends a JSON-RPC notification (fire-and-forget).</summary>
    public async Task SendNotificationAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        // Apply the same always-on default deadline as SendRequestAsync, linked alongside the
        // caller's token: without it, a notification against a half-dead daemon (socket open but
        // its write buffer wedged) blocks on _writeLock / the socket write forever, stalling
        // every subsequent send on this bridge — regardless of whether the caller token is
        // cancellable.
        using var timeoutCts = new CancellationTokenSource(RequestTimeout, _time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var effectiveCt = linkedCts.Token;
        var line = JsonRpcProtocol.SerializeNotification(method, @params);
        if (line.Length > _maxSendChars)
        {
            DiagnosticLog.Log($"[SessionBridge] {method} notification is {line.Length} chars, over the {_maxSendChars}-char frame limit; not sent ({_hostDisplay})");
            throw new InvalidOperationException(JsonRpcProtocol.FrameTooLargeMessage("notification", line.Length, _maxSendChars));
        }
        var write = await StartWriteAsync(line, effectiveCt);
        await write.Finished.WaitAsync(effectiveCt);
    }

    /// <summary>A frame being written: <see cref="Finished"/> ends when it is out, or fails with the bridge.</summary>
    private readonly record struct StartedWrite(Task Finished);

    /// <summary>
    /// Waits for this frame's turn on the wire and starts writing it. <paramref name="ct"/> (the caller's token and its
    /// request's deadline) governs the wait for the turn, never the write: a frame that has started is written whole, as
    /// on the daemon's side (<c>ServerClient</c>). A caller that gives up mid-write stops waiting; the write carries on
    /// under its own deadline.
    /// </summary>
    private async Task<StartedWrite> StartWriteAsync(string line, CancellationToken ct)
    {
        // Every request, notification, PTY keystroke and health probe on this bridge funnels
        // through _writeLock. Time spent queued behind another writer is indistinguishable
        // from network latency at the caller, so it is measured on its own.
        var lockStart = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
        await _writeLock.WaitAsync(ct);
        if (PerfTrace.IsEnabled) PerfTrace.RecordSince("rpc.writelock", lockStart, _hostDisplay);
        // A write that failed part-way left an unknown part of its frame on the wire; whatever is written next would
        // be read as the rest of that line. Nothing is written after it.
        if (Volatile.Read(ref _writeTorn) == 1)
        {
            _writeLock.Release();
            throw new IOException($"Session bridge to {_hostDisplay} is closed: an earlier write was cut off mid-frame");
        }
        var finished = WriteHoldingLockAsync(line);
        // Nobody may be left to observe it when its caller has given up; the failure is logged where it happens.
        _ = finished.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new StartedWrite(finished);
    }

    /// <summary>Writes one frame and releases the lock. Its only limit is <see cref="RequestTimeout"/>: a wire that takes nothing.</summary>
    private async Task WriteHoldingLockAsync(string line)
    {
        Exception? torn = null;
        try
        {
            using var deadline = new CancellationTokenSource(RequestTimeout, _time);
            using var _perf = PerfTrace.Span("rpc.socketwrite", _hostDisplay);
            await _writeLine(line, deadline.Token);
        }
        catch (Exception ex)
        {
            torn = ex;
            Volatile.Write(ref _writeTorn, 1); // before the lock is free: the next writer must see it
            throw;
        }
        finally
        {
            _writeLock.Release();
            if (torn is not null) TearDownAfterTornWrite(torn);
        }
    }

    private int _writeTorn;
    private int _disconnectRaised;

    /// <summary>
    /// Ends the bridge after a write that may have left half a frame: pending requests fail with the reason, the read
    /// loop is stopped, and <see cref="Disconnected"/> is raised without waiting for it (a reader that ignores cancellation would otherwise
    /// keep the bridge looking alive) so its owner reconnects to a clean stream.
    /// </summary>
    private void TearDownAfterTornWrite(Exception ex)
    {
        var reason = $"a write was cut off mid-frame ({ex.GetType().Name})";
        DiagnosticLog.Log($"[SessionBridge] {_hostDisplay}: {reason}; closing the bridge");
        Volatile.Write(ref _pendingClosed, 1);
        FailAllPending(new IOException($"Session bridge to {_hostDisplay} closed: {reason}"));
        Shutdown();
        // On the pool: the owner's handler disposes this bridge and starts a reconnect, under locks of its own that the
        // thread whose send failed may already hold.
        _ = Task.Run(() => RaiseDisconnected($"Session bridge to {_hostDisplay} closed: {reason}"));
    }

    private void RaiseDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnectRaised, 1) == 1) return;
        Disconnected?.Invoke(this, new TransportDisconnectedEventArgs(reason));
    }

    /// <summary>Fails all pending requests with the given exception.</summary>
    public void FailAllPending(Exception exception)
    {
        foreach (var (id, pending) in _pending)
        {
            if (_pending.TryRemove(id, out _))
                pending.Completion.TrySetException(exception);
        }
    }

    /// <summary>Cancels all pending requests.</summary>
    public void CancelAllPending()
    {
        foreach (var (id, pending) in _pending)
        {
            if (_pending.TryRemove(id, out _))
                pending.Completion.TrySetCanceled();
        }
    }

    /// <summary>
    /// Why the read loop is ending, said once: an over-long frame (<see cref="BoundedLineReader"/>) and a broken socket both
    /// end it, and the frame case used to leave only "read loop ended" behind, with every request on it failed.
    /// </summary>
    private void LogReadEnd(IOException ex) =>
        DiagnosticLog.Log($"[SessionBridge] read ended ({_hostDisplay}): {ex.Message}");

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_readUtf8 is not null)
                {
                    ReadOnlyMemory<byte>? next;
                    try
                    {
                        next = await _readUtf8(ct);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (IOException ex) { LogReadEnd(ex); break; }

                    if (next is not { } utf8)
                        break;

                    LastActivityUtc = _time.GetUtcNow().UtcDateTime;
                    NoteReceived(utf8.Length);
                    ProcessLine(utf8.Span);
                    continue;
                }

                string? line;
                try
                {
                    line = await _readLine(ct);
                }
                catch (OperationCanceledException) { break; }
                catch (IOException ex) { LogReadEnd(ex); break; }

                if (line is null)
                    break;

                // Any line proves the daemon is alive — stamp activity for the health watchdog.
                LastActivityUtc = _time.GetUtcNow().UtcDateTime;

                if (_countsReceived) NoteReceived(Encoding.UTF8.GetByteCount(line));
                if (_fastPath) ProcessLine(line);
                else ProcessLineSlow(line);
            }
        }
        catch (InvalidDataException ex)
        {
            // From here on a terminal would show something its program never printed. A new connection paints every screen anew.
            _compressedOutput?.GiveUp();
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] {ex.Message}; the connection is closed, and the next asks for plain output");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] read loop broken: {ex.GetType().Name}: {ex.Message}");
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] stack: {ex.StackTrace}");
            if (ex.InnerException != null)
                DiagnosticLog.Log($"Bridge [{_hostDisplay}] inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}\n{ex.InnerException.StackTrace}");
        }
        finally
        {
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] read loop ended, outputNotifications={_outputNotificationCount} ({string.Join(",", _streamingSeen)})");

            // The loop is unwinding: Dispose, reachable synchronously from the Disconnected
            // handler below (connection → manager → connection.Dispose → TeardownBridge), must
            // not wait on the task that is running it — that wait can only expire.
            Volatile.Write(ref _readLoopEnding, 1);
            _outputStreams.Dispose();

            // Close the request path BEFORE draining so a request racing in during the drain sees
            // the flag and fails itself rather than lingering forever.
            Volatile.Write(ref _pendingClosed, 1);

            // Fail all pending requests with context about why
            FailAllPending(new IOException($"Session bridge disconnected ({_hostDisplay})"));

            RaiseDisconnected($"Session bridge to {_hostDisplay} closed");
        }
    }

    /// <summary>
    /// The original classification, kept behind <c>BEAGLE_BRIDGE_FASTPATH=off</c>: a response
    /// parse that every notification fails, then a request parse that clones its params.
    /// </summary>
    private void ProcessLineSlow(string line)
    {
        if (line.StartsWith((char)CompressedOutput.LineMark) && Encoding.UTF8.GetBytes(line) is var utf8 && _outputStreams.IsLine(utf8))
        {
            ProcessCompressedOutput(utf8);
            return;
        }
        var parseStart = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
        var response = JsonRpcProtocol.TryParseResponse(line);
        if (response is not null)
        {
            if (PerfTrace.IsEnabled) PerfTrace.RecordSince("bridge.parse", parseStart, "response");
            DispatchResponse(response);
            return;
        }

        var request = JsonRpcProtocol.TryParseRequest(line);
        if (PerfTrace.IsEnabled)
            PerfTrace.RecordSince("bridge.parse", parseStart, request?.Method ?? "unparseable");

        if (request is not null)
            DispatchNotification(request.Method, request.Params);
        else
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] unparseable line ({line.Length} chars)");
    }

    /// <summary>A string line (the SSH reader's) on the fast path: transcoded once, pooled.</summary>
    private void ProcessLine(string line)
    {
        var byteCount = Encoding.UTF8.GetByteCount(line);
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, byteCount));
        try
        {
            var written = Encoding.UTF8.GetBytes(line, rented);
            ProcessLine(rented.AsSpan(0, written));
        }
        finally
        {
            // Safe: ClassifyFrame's document owns a copy of what it keeps.
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void ProcessCompressedOutput(ReadOnlySpan<byte> line)
    {
        var start = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
        var (method, @params) = _outputStreams.Decode(line);
        if (PerfTrace.IsEnabled) PerfTrace.RecordSince("bridge.parse", start, method);
        DispatchNotification(method, @params);
    }

    private void ProcessLine(ReadOnlySpan<byte> utf8)
    {
        if (_outputStreams.IsLine(utf8))
        {
            ProcessCompressedOutput(utf8);
            return;
        }
        var parseStart = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
        var kind = ClassifyFrame(utf8, out var response, out var method, out var @params);
        if (PerfTrace.IsEnabled)
        {
            PerfTrace.RecordSince("bridge.parse", parseStart, kind switch
            {
                FrameKind.Response => "response",
                FrameKind.Notification => method!,
                _ => "unparseable",
            });
        }

        switch (kind)
        {
            case FrameKind.Response:
                DispatchResponse(response!);
                break;
            case FrameKind.Notification:
                DispatchNotification(method!, @params);
                break;
            default:
                DiagnosticLog.Log($"Bridge [{_hostDisplay}] unparseable line ({utf8.Length} bytes)");
                break;
        }
    }

    internal enum FrameKind { Unparseable, Response, Notification }

    /// <summary>
    /// Classifies one line with a single parse, by the same rules as
    /// <see cref="JsonRpcProtocol.TryParseResponse"/> then <see cref="JsonRpcProtocol.TryParseRequest"/>:
    /// a <c>"jsonrpc":"2.0"</c> object with an <c>id</c> is a response (whether or not it carries
    /// <c>result</c>/<c>error</c>); otherwise one with a string <c>method</c> is a notification;
    /// anything else, including trailing text after the value, is unparseable.
    ///
    /// <para>
    /// The document is <see cref="JsonElement.ParseValue"/>'s, which owns a copy of the bytes and
    /// is never pooled, so <paramref name="params"/> and the response's elements stay valid for
    /// as long as a subscriber holds them — exactly what the <c>Clone()</c> in the slow path bought,
    /// without the second parse. Where the slow path THREW on a well-formed but odd line (a JSON
    /// array, a non-string <c>jsonrpc</c>, a fractional id — none caught, so the read loop and the
    /// bridge died), this answers unparseable, or a response with no usable id.
    /// </para>
    /// </summary>
    internal static FrameKind ClassifyFrame(ReadOnlySpan<byte> utf8, out JsonRpcResponse? response,
        out string? method, out JsonElement? @params)
    {
        response = null;
        method = null;
        @params = null;

        JsonElement root;
        try
        {
            var reader = new Utf8JsonReader(utf8);
            root = JsonElement.ParseValue(ref reader);
            // JsonDocument.Parse rejects text after the value; ParseValue alone would not.
            if (reader.Read()) return FrameKind.Unparseable;
        }
        catch (JsonException)
        {
            return FrameKind.Unparseable;
        }

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("jsonrpc"u8, out var version)
            || version.ValueKind != JsonValueKind.String
            || !version.ValueEquals("2.0"u8))
        {
            return FrameKind.Unparseable;
        }

        if (root.TryGetProperty("id"u8, out var idElement))
        {
            object? id = idElement.ValueKind switch
            {
                JsonValueKind.Number when idElement.TryGetInt64(out var n) => n,
                JsonValueKind.String => idElement.GetString(),
                _ => null,
            };

            JsonElement? result = null;
            JsonRpcError? error = null;
            if (root.TryGetProperty("result"u8, out var r))
            {
                result = r;
            }
            else if (root.TryGetProperty("error"u8, out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("code"u8, out var c) && c.ValueKind == JsonValueKind.Number
                    && c.TryGetInt32(out var parsedCode)
                    ? parsedCode : JsonRpcProtocol.InternalError;
                var message = e.TryGetProperty("message"u8, out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "Unknown error" : "Unknown error";
                JsonElement? data = e.TryGetProperty("data"u8, out var d) ? d : null;
                error = new JsonRpcError(code, message, data);
            }
            else if (root.TryGetProperty("error"u8, out _))
            {
                // A non-object error: the slow path threw reading it. Report it as an error with
                // no detail rather than as a success.
                error = new JsonRpcError(JsonRpcProtocol.InternalError, "Unknown error");
            }

            response = new JsonRpcResponse(id, result, error);
            return FrameKind.Response;
        }

        if (!root.TryGetProperty("method"u8, out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
            return FrameKind.Unparseable;

        method = KnownMethod(methodElement) ?? methodElement.GetString()!;
        if (root.TryGetProperty("params"u8, out var p)) @params = p;
        return FrameKind.Notification;
    }

    /// <summary>
    /// Methods frequent enough that a fresh string per line for the name is worth avoiding; the
    /// constant is handed out instead (they compare equal either way).
    /// </summary>
    private static readonly (string Name, byte[] Utf8)[] KnownMethods =
        new[]
        {
            ProgressMethod, "output", "ps.output", "process.output", "sm.output", "sm.outputs", "sm.object", "sm.objects", "sm.error",
            "sm.complete", "process.exited", "process.activity",
        }
        .Select(name => (name, Encoding.UTF8.GetBytes(name)))
        .ToArray();

    private static string? KnownMethod(JsonElement methodElement)
    {
        foreach (var (name, utf8) in KnownMethods)
        {
            if (methodElement.ValueEquals(utf8)) return name;
        }
        return null;
    }

    /// <summary>
    /// Streams that arrive once per chunk of output. They are counted, not logged one line each:
    /// a line per chunk flooded DiagnosticLog's bounded queue (which drops writes when full) and
    /// evicted the lines worth reading. The first of each is logged, and the total is in the
    /// read-loop-ended line.
    /// </summary>
    private static readonly HashSet<string> StreamingMethods = new(StringComparer.Ordinal)
    {
        "output", "ps.output", "process.output", "sm.output", "sm.outputs", "sm.object", "sm.objects", "sm.error",
    };

    // Read-loop only (single thread): which streaming methods have had their first line logged.
    private readonly HashSet<string> _streamingSeen = new(StringComparer.Ordinal);

    private void DispatchNotification(string method, JsonElement? @params)
    {
        if (method == ProgressMethod)
        {
            ExtendDeadline(@params);
            return;
        }
        if (method == CountReceivedMethod)
        {
            _countsReceived = true;
            return;
        }
        if (method == CompressedOutput.StreamMethod)
        {
            _outputStreams.Begin(@params);
            return;
        }

        if (StreamingMethods.Contains(method))
        {
            _outputNotificationCount++;
            if (_streamingSeen.Add(method))
                DiagnosticLog.Log($"Bridge [{_hostDisplay}] first {method} notification received");
        }
        else if (method == FrameTooLargeMethod)
        {
            // The daemon refused one frame as too large to send and said so; the frame itself never arrives.
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] the daemon refused a frame too large to send: {PayloadLog.Shape(@params)}");
        }
        else
        {
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] notification: {method}");
        }

        try
        {
            // Notification fan-out runs inline on the read loop, so a slow
            // subscriber stalls every subsequent frame from this bridge —
            // including the next chunk of PTY echo. Measured per method.
            using var _perf = PerfTrace.Span("bridge.notify", method);
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, @params));
        }
        catch (Exception handlerEx)
        {
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] notification handler threw on {method}: {handlerEx.GetType().Name}: {handlerEx.Message}");
        }
    }

    /// <summary>JSON-RPC method the daemon heartbeats in-flight requests with.</summary>
    private const string ProgressMethod = "$/progress";

    /// <summary>The daemon's <c>ServerClient.FrameTooLargeMethod</c>: one frame refused as too large to send.</summary>
    private const string FrameTooLargeMethod = "$/frameTooLarge";

    /// <summary>
    /// Restarts the silence deadline for the request a <c>$/progress</c> heartbeat names.
    /// <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> reschedules rather than adds,
    /// so each tick gives the request a fresh full <see cref="RequestTimeout"/> of silence budget.
    ///
    /// <para>
    /// A heartbeat for an id we no longer hold is normal and ignored: the response and the last
    /// tick can cross on the wire.
    /// </para>
    /// </summary>
    private void ExtendDeadline(JsonElement? @params)
    {
        // ValueKind is checked before TryGetInt64 because that method *throws* on a non-number
        // rather than returning false, and this runs on the read loop — an exception here would
        // tear down the bridge and every request on it over one malformed heartbeat.
        if (@params is not { } p
            || !p.TryGetProperty("id", out var idElement)
            || idElement.ValueKind != JsonValueKind.Number
            || !idElement.TryGetInt64(out var id))
        {
            return;
        }

        if (!_pending.TryGetValue(id, out var pending))
            return;

        try
        {
            pending.Deadline.CancelAfter(RequestTimeout);
        }
        catch (ObjectDisposedException)
        {
            // The request completed and disposed its deadline between the lookup and here.
        }
    }

    private void DispatchResponse(JsonRpcResponse response)
    {
        if (response.Id is long id && _pending.TryRemove(id, out var pending))
        {
            pending.Completion.TrySetResult(response);
        }
        else
        {
            // Unmatched or non-long id: the request already timed out/cancelled, or the
            // peer sent a malformed id. Log rather than silently drop (aids bridge debugging).
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] dropped response with unmatched id: {response.Id?.ToString() ?? "null"}");
        }
    }

    /// <summary>
    /// The non-blocking half of <see cref="Dispose"/>: closes the request path, cancels the read
    /// loop's token and every pending request. Idempotent.
    ///
    /// <para>
    /// Separate because a read on a relay PIPE does not observe its token (an anonymous pipe read
    /// on Windows is synchronous underneath), so the read loop ends only when the relay closes.
    /// The owner shuts the bridge down, closes the relay, THEN disposes — and the join in
    /// <see cref="Dispose"/> finds a loop that has already ended instead of waiting out its 2s on
    /// a read that cannot end while the relay is open.
    /// </para>
    /// </summary>
    public void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) == 1) return;

        Volatile.Write(ref _pendingClosed, 1);
        try { _readCts?.Cancel(); }
        catch (ObjectDisposedException) { /* disposed in the meantime */ }
        CancelAllPending();
    }

    private int _shutdown;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        Shutdown();

        // Skip the wait when Dispose runs from inside the read loop's own finally (see
        // ReadLoopAsync): nothing remains for that task to do, and waiting on it from within
        // it burned the full 2s on every EOF-driven disconnect.
        if (Volatile.Read(ref _readLoopEnding) == 0)
        {
            try { _readTask?.Wait(TimeSpan.FromSeconds(2)); }
            catch { }
        }

        _readCts?.Dispose();
        // _writeLock is deliberately NOT disposed. Writers may still hold it (a keystroke or a
        // request mid-write when the bridge dies): disposing it under them made their finally's
        // Release() throw ObjectDisposedException, which REPLACED the real transport error the
        // caller should have seen. A SemaphoreSlim whose AvailableWaitHandle was never touched
        // owns no unmanaged resource, so leaving it to the GC costs nothing; a late writer now
        // fails on the closed transport with the real error.

        try { Closed?.Invoke(this, EventArgs.Empty); }
        catch { /* a subscriber's failure must not fail the dispose */ }
    }

    /// <inheritdoc cref="ISessionBridge.Closed"/>
    public event EventHandler? Closed;
}
