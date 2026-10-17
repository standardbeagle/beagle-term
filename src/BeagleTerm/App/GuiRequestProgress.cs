using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App;

/// <summary>
/// Emits periodic <c>rpc:progress</c> messages to the frontend while a request is being handled,
/// so the frontend can tell a <em>slow</em> GUI backend from a <em>dead</em> one.
///
/// <para>
/// This is the GUI→frontend twin of <c>SessionServer.RequestProgress</c>, which does the same job
/// on the GUI→daemon hop. Both hops are needed: they are separate wires with separate deadlines,
/// and a frontend deadline would otherwise fail a request underneath a bridge that was waiting
/// patiently — the exact shape of the bug that made a cold <c>sm.connect</c> surface as an
/// <c>ls</c> that did nothing.
/// </para>
///
/// <para>
/// Generic on purpose: it wraps dispatch, so every correlated message type is covered rather than
/// the handful we happen to know are slow today. <c>pty:resolveCommand:progress</c> predates this
/// and is still emitted by its handler for compatibility; new code needs to emit nothing.
/// </para>
/// </summary>
internal sealed class GuiRequestProgress : IAsyncDisposable
{
    /// <summary>
    /// Delay before the first tick. Long enough that the overwhelming majority of requests finish
    /// without ever emitting one, short enough that the frontend sees liveness inside its deadline.
    /// </summary>
    private static readonly TimeSpan FirstTick = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Tick spacing thereafter. Must stay comfortably below the frontend deadline (10s default in
    /// <c>lib/stores/rpc.ts</c>) so losing one tick to a busy write queue cannot fail the request.
    /// </summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _ticker;

    private GuiRequestProgress(Action<string, object> send, string correlationId, string type, TimeProvider time)
    {
        _ticker = TickAsync(send, correlationId, type, time, _cts.Token);
    }

    /// <summary>
    /// Starts heartbeating for a correlated request. Returns null for fire-and-forget messages —
    /// nothing is waiting on a reply, so there is nothing to reassure. <paramref name="time"/> is
    /// the clock the ticks are scheduled on (the system clock unless a test drives it).
    /// </summary>
    public static GuiRequestProgress? Begin(Action<string, object> send, string? correlationId, string type,
        TimeProvider? time = null)
        => correlationId is null ? null : new GuiRequestProgress(send, correlationId, type, time ?? TimeProvider.System);

    private static async Task TickAsync(Action<string, object> send, string correlationId,
        string type, TimeProvider time, CancellationToken ct)
    {
        try
        {
            var started = time.GetUtcNow();
            var delay = FirstTick;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(delay, time, ct).ConfigureAwait(false);
                delay = Interval;

                var elapsedMs = (long)(time.GetUtcNow() - started).TotalMilliseconds;
                // Both spellings ride along: the frontend rpc module keys on correlationId, while
                // call sites still using requestId (file:*, sm:children) match the same tick.
                send("rpc:progress", new { correlationId, requestId = correlationId, type, elapsedMs });
            }
        }
        catch (OperationCanceledException)
        {
            // Normal: the request finished.
        }
        catch (Exception ex)
        {
            // A heartbeat must never be able to fail the request it is only reporting on.
            DiagnosticLog.Log($"[GuiRequestProgress] ticker for {type} stopped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { await _ticker.ConfigureAwait(false); } catch { /* already logged / cancelled */ }
        _cts.Dispose();
    }
}
