using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// JSON-RPC 2.0 dispatch over any reader/writer stream pair.
/// Handles request/response correlation, notification dispatch, and disconnect detection.
/// Extracted from WorkspaceConnection for reuse by WSL and other bridge types.
/// </summary>
internal sealed class SessionBridge : ISessionBridge
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonRpcResponse>> _pending = new();
    private readonly Func<CancellationToken, Task<string?>> _readLine;
    private readonly Func<string, CancellationToken, Task> _writeLine;
    // Serializes writes: StreamWriter / Tmds.Ssh WriteAsync are not concurrency-safe, and
    // multiplexed sessions + health probe + notifications can issue concurrent writes that
    // interleave into one garbled JSON line, silently dropping the request on the peer.
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _hostDisplay;

    private Task? _readTask;
    private CancellationTokenSource? _readCts;
    private long _requestId;
    private int _disposed;
    // 1 once the read loop has ended (or the bridge is disposed) and pending requests have been
    // drained. A request enqueued after that drain would otherwise never be completed — nothing
    // reads responses anymore — so SendRequestAsync fails fast instead of hanging forever.
    private int _pendingClosed;
    private int _outputNotificationCount;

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
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    public SessionBridge(StreamReader reader, StreamWriter writer, string hostDisplay)
    {
        _readLine = ct => reader.ReadLineAsync(ct).AsTask();
        _writeLine = (line, ct) => writer.WriteLineAsync(line.AsMemory(), ct);
        _hostDisplay = hostDisplay;
    }

    /// <summary>
    /// Creates a bridge using raw read/write delegates (e.g., for Tmds.Ssh RemoteProcess).
    /// </summary>
    public SessionBridge(
        Func<CancellationToken, Task<string?>> readLine,
        Func<string, CancellationToken, Task> writeLine,
        string hostDisplay)
    {
        _readLine = readLine;
        _writeLine = writeLine;
        _hostDisplay = hostDisplay;
    }

    /// <summary>Starts the background read loop.</summary>
    public void StartReading(CancellationToken ct = default)
    {
        _readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _readTask = ReadLoopAsync(_readCts.Token);
    }

    /// <summary>
    /// Default per-request deadline, ALWAYS applied — linked alongside the caller's token
    /// regardless of whether that token can be cancelled. Without it, a caller passing a
    /// long-lived-but-never-fired token (e.g. ListRemoteSessionsAsync) against a half-dead
    /// daemon (socket open but never responding) would await its response forever.
    /// Overridable so tests can drive the deadline without sleeping the full duration.
    /// </summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Sends a JSON-RPC request and waits for the correlated response.</summary>
    public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        // ALWAYS apply the default deadline, linked alongside the caller's token — even a
        // cancellable-but-never-fired token (e.g. ListRemoteSessionsAsync) must not await a
        // silent-but-open bridge forever. The caller still cancels early via its own token.
        using var timeoutCts = new CancellationTokenSource(RequestTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var effectiveCt = linkedCts.Token;

        var id = Interlocked.Increment(ref _requestId);
        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pending.TryAdd(id, tcs))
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

        try
        {
            // Register cancellation BEFORE the write so a request stalled in the write phase
            // (e.g. a half-open bridge) is cancelled, not left hanging until the read loop
            // tears everything down. Both the write and the response await observe effectiveCt.
            using var registration = effectiveCt.Register(() => tcs.TrySetCanceled(effectiveCt));

            var line = JsonRpcProtocol.SerializeRequest(id, method, @params);

            // Split the round-trip into write and wait so a slow transport is distinguishable
            // from a slow peer: "rpc.write" is our own serialize + write-lock + socket cost,
            // "rpc.wait" is time spent waiting on the daemon. Same op names for every
            // transport, so local/WSL/SSH numbers are directly comparable.
            var startTicks = PerfTrace.Now();
            await WriteLineSerializedAsync(line, effectiveCt);
            if (PerfTrace.IsEnabled)
            {
                PerfTrace.RecordSince("rpc.write", startTicks, method);
                var waitStart = PerfTrace.Now();
                try { return await tcs.Task; }
                finally
                {
                    PerfTrace.RecordSince("rpc.wait", waitStart, method);
                    PerfTrace.RecordSince("rpc.total", startTicks, method);
                }
            }

            return await tcs.Task;
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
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
        using var timeoutCts = new CancellationTokenSource(RequestTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var effectiveCt = linkedCts.Token;
        var line = JsonRpcProtocol.SerializeNotification(method, @params);
        await WriteLineSerializedAsync(line, effectiveCt);
    }

    private async Task WriteLineSerializedAsync(string line, CancellationToken ct)
    {
        // Every request, notification, PTY keystroke and health probe on this bridge funnels
        // through _writeLock. Time spent queued behind another writer is indistinguishable
        // from network latency at the caller, so it is measured on its own.
        var lockStart = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
        await _writeLock.WaitAsync(ct);
        if (PerfTrace.IsEnabled) PerfTrace.RecordSince("rpc.writelock", lockStart, _hostDisplay);
        try
        {
            using var _perf = PerfTrace.Span("rpc.socketwrite", _hostDisplay);
            await _writeLine(line, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Fails all pending requests with the given exception.</summary>
    public void FailAllPending(Exception exception)
    {
        foreach (var (id, tcs) in _pending)
        {
            if (_pending.TryRemove(id, out _))
                tcs.TrySetException(exception);
        }
    }

    /// <summary>Cancels all pending requests.</summary>
    public void CancelAllPending()
    {
        foreach (var (id, tcs) in _pending)
        {
            if (_pending.TryRemove(id, out _))
                tcs.TrySetCanceled();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _readLine(ct);
                }
                catch (OperationCanceledException) { break; }
                catch (IOException) { break; }

                if (line is null)
                    break;

                // Any line proves the daemon is alive — stamp activity for the health watchdog.
                LastActivityUtc = DateTime.UtcNow;

                // Try as response first (has "id" + "result"/"error"). Note every
                // notification pays this failed parse before the request parse below —
                // "bridge.parse" measures the combined cost on the PTY echo path.
                var parseStart = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
                var response = JsonRpcProtocol.TryParseResponse(line);
                if (response is not null)
                {
                    if (PerfTrace.IsEnabled) PerfTrace.RecordSince("bridge.parse", parseStart, "response");
                    DispatchResponse(response);
                    continue;
                }

                // Try as notification/request (has "method")
                var request = JsonRpcProtocol.TryParseRequest(line);
                if (PerfTrace.IsEnabled)
                    PerfTrace.RecordSince("bridge.parse", parseStart, request?.Method ?? "unparseable");
                if (request is not null)
                {
                    if (request.Method is "output" or "ps.output")
                    {
                        _outputNotificationCount++;
                        if (_outputNotificationCount == 1)
                            DiagnosticLog.Log($"Bridge [{_hostDisplay}] first output notification received");
                    }
                    else
                    {
                        DiagnosticLog.Log($"Bridge [{_hostDisplay}] notification: {request.Method}");
                    }
                    try
                    {
                        // Notification fan-out runs inline on the read loop, so a slow
                        // subscriber stalls every subsequent frame from this bridge —
                        // including the next chunk of PTY echo. Measured per method.
                        using var _perf = PerfTrace.Span("bridge.notify", request.Method);
                        NotificationReceived?.Invoke(this,
                            new WorkspaceNotificationEventArgs(request.Method, request.Params));
                    }
                    catch (Exception handlerEx)
                    {
                        DiagnosticLog.Log($"Bridge [{_hostDisplay}] notification handler threw on {request.Method}: {handlerEx.GetType().Name}: {handlerEx.Message}");
                    }
                }
                else
                {
                    DiagnosticLog.Log($"Bridge [{_hostDisplay}] unparseable line: {(line.Length > 200 ? line[..200] + "..." : line)}");
                }
            }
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
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] read loop ended, outputNotifications={_outputNotificationCount}");

            // Close the request path BEFORE draining so a request racing in during the drain sees
            // the flag and fails itself rather than lingering forever.
            Volatile.Write(ref _pendingClosed, 1);

            // Fail all pending requests with context about why
            FailAllPending(new IOException($"Session bridge disconnected ({_hostDisplay})"));

            Disconnected?.Invoke(this,
                new TransportDisconnectedEventArgs($"Session bridge to {_hostDisplay} closed"));
        }
    }

    private void DispatchResponse(JsonRpcResponse response)
    {
        if (response.Id is long id && _pending.TryRemove(id, out var tcs))
        {
            tcs.TrySetResult(response);
        }
        else
        {
            // Unmatched or non-long id: the request already timed out/cancelled, or the
            // peer sent a malformed id. Log rather than silently drop (aids bridge debugging).
            DiagnosticLog.Log($"Bridge [{_hostDisplay}] dropped response with unmatched id: {response.Id?.ToString() ?? "null"}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        Volatile.Write(ref _pendingClosed, 1);
        _readCts?.Cancel();
        CancelAllPending();

        try { _readTask?.Wait(TimeSpan.FromSeconds(2)); }
        catch { }

        _readCts?.Dispose();
        _writeLock.Dispose();
    }
}
