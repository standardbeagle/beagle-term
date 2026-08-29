using System.Collections.Concurrent;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Runs one client's requests with ordering where ordering means something, and concurrency
/// everywhere else.
///
/// <para>
/// The read loop used to <c>await</c> each dispatch, so a client's requests were strictly
/// sequential. That is far stronger than anything the protocol needs, and it made every slow
/// handler a denial of service against the same connection: an <c>acp.input</c> waiting on a
/// rate-limited agent held up the <c>sm.connect</c> for a brand-new tab behind it, which the
/// user experiences as a terminal that never opens while the agent it is queued behind is
/// visibly fine. Dispatching everything concurrently instead would fix that and break something
/// worse — two <c>process.input</c> frames racing each other reorder the user's keystrokes.
/// </para>
/// <para>
/// So requests are grouped into ORDERING KEYS (see <see cref="DispatchOrdering"/>): one serial
/// chain per stream — a PTY, a session's command queue, one agent conversation — and no chain at
/// all for requests that own no stream, which run immediately. A stuck agent turn now blocks
/// exactly one conversation: its own.
/// </para>
/// <para>
/// Faults are contained per request. <see cref="DrainAsync"/> exists because the read loop no
/// longer implies quiescence: disconnect cleanup must not tear down session state while a
/// handler is still writing to it.
/// </para>
/// </summary>
internal sealed class ClientDispatchScheduler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Task> _chains = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly Action<string> _log;

    public ClientDispatchScheduler(Action<string> log) => _log = log;

    /// <summary>
    /// Queues <paramref name="work"/>. A null <paramref name="orderingKey"/> starts immediately;
    /// otherwise it runs after everything already queued under the same key.
    /// </summary>
    public void Run(string? orderingKey, Func<Task> work)
    {
        Task task;

        if (orderingKey is null)
        {
            task = Task.Run(() => GuardAsync(work));
        }
        else
        {
            lock (_gate)
            {
                // Chain onto the key's tail. The predecessor is already guarded, so it never
                // faults and the continuation always runs — a failed request must not strand
                // every later request on the same stream.
                var previous = _chains.TryGetValue(orderingKey, out var t) ? t : Task.CompletedTask;
                task = previous.ContinueWith(
                    _ => GuardAsync(work),
                    CancellationToken.None,
                    TaskContinuationOptions.DenyChildAttach,
                    TaskScheduler.Default).Unwrap();
                _chains[orderingKey] = task;
            }
        }

        _inFlight.TryAdd(task, 0);
        _ = task.ContinueWith(t =>
        {
            _inFlight.TryRemove(t, out _);
            if (orderingKey is null) return;
            // Drop the chain once it is idle, or a long-lived client accumulates one entry per
            // session it has ever touched.
            lock (_gate)
            {
                if (_chains.TryGetValue(orderingKey, out var current)
                    && ReferenceEquals(current, t))
                {
                    _chains.Remove(orderingKey);
                }
            }
        }, CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    private async Task GuardAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown or client teardown. The read loop unwinds on its own cancellation; there
            // is nothing here to report.
        }
        catch (Exception ex)
        {
            // DispatchAsync already answers the client for handler faults. Anything reaching
            // here escaped that, and must not become an unobserved task exception.
            _log($"!! dispatch task faulted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Waits for in-flight requests to finish, bounded by <paramref name="timeout"/>. The bound
    /// is the point: a handler wedged on an unresponsive agent must delay cleanup, not prevent
    /// it forever.
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        using var deadlineCts = new CancellationTokenSource();
        var deadline = Task.Delay(timeout, deadlineCts.Token);

        // Re-checked in a loop: a chained request can start while an earlier one is being
        // awaited, and it is in flight too.
        while (true)
        {
            var pending = _inFlight.Keys.ToArray();
            if (pending.Length == 0) break;

            var winner = await Task.WhenAny(Task.WhenAll(pending), deadline).ConfigureAwait(false);
            if (winner == deadline) break;
        }

        deadlineCts.Cancel();
        if (!_inFlight.IsEmpty)
            _log($"dispatch drain timed out with {_inFlight.Count} request(s) still running");
    }
}

/// <summary>
/// Decides which requests must stay in order relative to each other.
///
/// <para>
/// The key is the STREAM a request acts on, not its method: two <c>process.input</c> frames for
/// the same PTY must not reorder, while the same two for different PTYs have no relationship at
/// all. A request that names no stream — <c>health</c>, <c>sm.connect</c> before a session
/// exists, a file read — is unordered and runs immediately, which is what keeps a new tab from
/// queueing behind someone else's agent.
/// </para>
/// </summary>
internal static class DispatchOrdering
{
    /// <summary>
    /// Ordering key for a request, or null when it may run concurrently with everything.
    /// </summary>
    /// <param name="authenticated">
    /// Pre-auth requests all share one key. Authentication is a state change every later request
    /// reads, so letting it race them would let a method be rejected by an auth check that was
    /// about to pass.
    /// </param>
    public static string? KeyFor(JsonRpcRequest request, bool authenticated)
    {
        if (!authenticated) return "auth";

        var method = request.Method;

        // Agent conversations: one chain per session, so a turn stuck on a rate-limited or
        // unresponsive agent holds up only that conversation.
        if (method.StartsWith("acp.", StringComparison.Ordinal)
            || method.StartsWith("ai.", StringComparison.Ordinal)
            || method.StartsWith("copilot.", StringComparison.Ordinal))
        {
            return Scoped(method, request.GetStringParam("sessionId"));
        }

        // PTY / pipe byte streams and their geometry: input order IS the user's typing.
        if (method.StartsWith("process.", StringComparison.Ordinal))
            return Scoped(method, request.GetStringParam("processId"));

        if (method.StartsWith("session.", StringComparison.Ordinal))
            return Scoped(method, request.GetStringParam("sessionId"));

        // A session manager's command queue: two execs submitted in order must run in that
        // order. sm.connect carries no session id yet, so it is unordered by construction —
        // which is exactly the request that must never wait behind someone else's work.
        if (method.StartsWith("sm.", StringComparison.Ordinal)
            || method.StartsWith("ps.", StringComparison.Ordinal))
        {
            return Scoped(method,
                request.GetStringParam("sessionId") ?? request.GetStringParam("sessionManagerId"));
        }

        // file.*, filetree.*, git.*, db.*, net.*, capabilities.*, health: independent reads and
        // one-shot actions. They own no stream, so ordering them buys nothing and costs latency.
        return null;
    }

    /// <summary>
    /// Namespaces the key by method family so the same id in two id-spaces cannot share a chain.
    /// A null id means the request names no stream and is unordered.
    /// </summary>
    private static string? Scoped(string method, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var dot = method.IndexOf('.');
        var family = dot > 0 ? method[..dot] : method;
        return family + ":" + id;
    }
}
