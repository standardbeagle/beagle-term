using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Emits periodic <c>$/progress</c> notifications while a request is being handled, so a client
/// can tell a <em>slow</em> daemon from a <em>dead</em> one.
///
/// <para>
/// The client's per-request deadline is a fixed 30s (<c>SessionBridge.RequestTimeout</c>), and a
/// fixed deadline cannot express "still working". That is the whole failure mode behind the
/// reported symptoms: a cold <c>sm.connect</c> took 9-11s and requests are dispatched
/// <b>sequentially per client</b>, so everything behind it — command resolution, history, the
/// first <c>ls</c> — queued behind that one call and was reported to the user as a timeout, or as
/// nothing happening at all. Raising the deadline would only move the cliff; a heartbeat removes
/// it, because the client resets its deadline on every tick and only gives up on real silence.
/// </para>
///
/// <para>
/// Generic on purpose: it wraps dispatch, so it covers every method rather than the handful we
/// happen to know are slow today.
/// </para>
/// </summary>
internal sealed class RequestProgress : IAsyncDisposable
{
    /// <summary>
    /// Delay before the first tick. Long enough that the overwhelming majority of requests (PTY
    /// keystrokes, output acks) complete without ever emitting one, short enough that a client
    /// sees liveness well inside its deadline.
    /// </summary>
    private static readonly TimeSpan FirstTick = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Tick spacing thereafter. Must stay comfortably below the client deadline so that losing a
    /// single tick to a busy write queue does not by itself fail the request.
    /// </summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _ticker;
    private int _disposed;

    private RequestProgress(ServerClient client, object? id, string method, TimeProvider time, CancellationToken ct)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
        _ticker = TickAsync(client, id, method, time, linked);
    }

    /// <summary>
    /// Starts heartbeating for <paramref name="request"/>. Notifications carry no id, so there is
    /// nothing to heartbeat for them — the caller is not waiting on a response. <paramref name="time"/>
    /// is the clock the ticks are scheduled on (the system clock unless a test drives it).
    /// </summary>
    public static RequestProgress? Begin(ServerClient client, JsonRpcRequest request,
        CancellationToken ct, TimeProvider? time = null)
        => request.IsNotification
            ? null
            : new RequestProgress(client, request.Id, request.Method, time ?? TimeProvider.System, ct);

    private static async Task TickAsync(ServerClient client, object? id, string method,
        TimeProvider time, CancellationTokenSource linked)
    {
        try
        {
            var started = time.GetUtcNow();
            var delay = FirstTick;
            while (!linked.IsCancellationRequested)
            {
                // Nearly every request ends inside the first delay. Its cancellation is an answer here, not an
                // exception: thrown and caught, it was most of what a request allocated.
                await Task.Delay(delay, time, linked.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (linked.IsCancellationRequested) return;
                delay = Interval;

                var elapsedMs = (long)(time.GetUtcNow() - started).TotalMilliseconds;
                var line = JsonRpcProtocol.SerializeNotification(
                    "$/progress", new { id, method, elapsedMs });
                await client.WriteLineAsync(line, linked.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal: the request finished.
        }
        catch (Exception ex)
        {
            // A heartbeat must never be able to fail a request it is only reporting on.
            ServerLog.Log($"progress ticker for {method} stopped: {ex.GetType().Name}: {ex.Message}",
                "progress");
        }
        finally
        {
            linked.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _cts.CancelAsync();
        try { await _ticker; } catch { /* already logged / cancelled */ }
        _cts.Dispose();
    }
}
