using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// The driver's side of the daemon's pause points (<see cref="StatewalkSeams"/>, compiled only in the
/// <c>Statewalk</c> configuration this driver builds with). A concurrency model's actor — a request, the
/// take-over, a client's cleanup, the over-use tick — runs on its own task under its name
/// (<see cref="Actor"/>, an AsyncLocal, so it follows the work across awaits and nothing else is ever
/// stopped); each point armed for that actor parks it until the driver says go. A model's step is then
/// "let this actor run to its next pause point, or to its end", so every interleaving a model names
/// happens exactly, with no load and no sleeps.
///
/// <para>
/// One wait is on time, for an actor the model lets be blocked (<see cref="ParkedOrEndedAsync"/> is for every other
/// one): <see cref="SettleAsync"/> gives an actor that neither parks nor ends
/// <see cref="Settle"/> to do either before calling it blocked (on a lock, a gate, a long poll). In
/// the daemon as the model says, a blocked actor stays blocked however long one looks, so the result never
/// depends on the machine's speed; in a daemon that lacks the protection, the actor parks or answers well
/// inside it, which is the mismatch the scenario reports.
/// </para>
/// </summary>
sealed class SeamControl : IDisposable
{
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    /// <summary>How often a parked thread wakes the thread pool (<see cref="WaitForGo"/>); well inside <see cref="Settle"/>.</summary>
    private static readonly TimeSpan PoolWake = TimeSpan.FromMilliseconds(10);
    private static readonly AsyncLocal<(SeamControl? Owner, string? Name)> s_actor = new();
    private static SeamControl? s_current;

    /// <summary>
    /// The actor the current flow of work belongs to (null: nobody's — never parked), as named under the scenario's
    /// own control: a thread a disposed scenario let go runs on unparked, never into the next scenario's points.
    /// </summary>
    public static string? Actor
    {
        get => s_actor.Value.Name;
        set => s_actor.Value = (value is null ? null : Volatile.Read(ref s_current), value);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<string>> _armed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Parked> _parked = new(StringComparer.Ordinal);
    private bool _disposed;
    private string? _neverLetGo;

    private sealed class Parked(string point)
    {
        public string Point { get; } = point;
        public ManualResetEventSlim Go { get; } = new(false);
    }

    public SeamControl()
    {
        Volatile.Write(ref s_current, this);
        StatewalkSeams.Reached = OnReached;
    }

    public void Dispose()
    {
        StatewalkSeams.Reached = null;
        Interlocked.CompareExchange(ref s_current, null, this);
        lock (_gate)
        {
            _disposed = true;
            foreach (var p in _parked.Values) p.Go.Set();
            _parked.Clear();
        }
    }

    /// <summary>Points at which <paramref name="actor"/> stops.</summary>
    public void Arm(string actor, params string[] points)
    {
        lock (_gate)
        {
            if (!_armed.TryGetValue(actor, out var set)) _armed[actor] = set = new(StringComparer.Ordinal);
            foreach (var p in points) set.Add(p);
        }
    }

    /// <summary><paramref name="actor"/> stops nowhere any more, and goes on if it is parked.</summary>
    public void Disarm(string actor)
    {
        lock (_gate) _armed.Remove(actor);
        Go(actor);
    }

    /// <summary>A pause point of the driver's own fakes (a fake tman's call), parked exactly as the daemon's are.</summary>
    public void Reach(string point) => OnReached(point);

    private void OnReached(string point)
    {
        var (owner, actor) = s_actor.Value;
        if (actor is null || !ReferenceEquals(owner, this)) return;
        Parked parked;
        lock (_gate)
        {
            if (_disposed || !_armed.TryGetValue(actor, out var set) || !set.Contains(point)) return;
            parked = new Parked(point);
            _parked[actor] = parked;
            Monitor.PulseAll(_gate);
        }
        if (WaitForGo(parked.Go)) return;
        // A parked thread that is never let go is a driver fault, never a hang of the run. The throw below ends the
        // actor's work as a failed connect would, and the scenario then read that as the product's answer ("expected
        // Running, observed Done"); so the driver remembers it, and answers with it from then on (Fault).
        var fault = $"statewalk: {actor} parked at {point} and was never let go";
        lock (_gate)
        {
            // Only while the park is still in the table: whoever takes it out let it go (Go, Dispose), however late.
            if (!_parked.TryGetValue(actor, out var p) || !ReferenceEquals(p, parked)) return;
            _parked.Remove(actor);
            _neverLetGo ??= fault;
        }
        throw new TimeoutException(fault);
    }

    /// <summary>
    /// Holds the calling thread at a point of the driver's own (a fake's hook, not an actor's) until
    /// <paramref name="go"/> is set, by the rules of a park: it keeps the pool awake, and a hold that was never let go is
    /// the scenario's <see cref="Fault"/>. The thread goes on then; what it does no longer counts.
    /// </summary>
    public void Hold(ManualResetEventSlim go, string what)
    {
        if (WaitForGo(go)) return;
        lock (_gate)
            if (!_disposed && !go.IsSet) _neverLetGo ??= $"statewalk: {what} was held and never let go";
    }

    /// <summary>
    /// Holds a parked thread until it is let go; false when that never came. A parked thread is usually a thread-pool
    /// thread, and while such threads are held the pool of .NET 10 (seen with 10.0.15) can lose a wake-up: one work item
    /// stays queued although other pool threads are idle and none has been asked for, until something else is queued.
    /// Where the item is the driver's next step, nothing else is queued, so everything stood still until the park ran
    /// out (about one run of host-stop-race in 400). So the thread queues an empty item now and then, which wakes the pool.
    /// </summary>
    private static bool WaitForGo(ManualResetEventSlim go)
    {
        var until = Environment.TickCount64 + (long)Bound.TotalMilliseconds;
        while (!go.Wait(PoolWake))
        {
            if (Environment.TickCount64 > until) return go.IsSet;
            ThreadPool.UnsafeQueueUserWorkItem(static _ => { }, null);
        }
        return true;
    }

    /// <summary>
    /// Why this scenario says nothing about the product: an actor parked and was never let go. Null while none was.
    /// The program asks after every step, so it answers that and not what the scenario then looked like.
    /// </summary>
    public static string? Fault
    {
        get
        {
            if (Volatile.Read(ref s_current) is not { } seams) return null;
            lock (seams._gate) return seams._neverLetGo;
        }
    }

    /// <summary>Where <paramref name="actor"/> is parked, or null.</summary>
    public string? ParkedAt(string actor)
    {
        lock (_gate) return _parked.TryGetValue(actor, out var p) ? p.Point : null;
    }

    /// <summary>Runs <paramref name="work"/> as <paramref name="actor"/> on its own task.</summary>
    public static Task Start(string actor, Func<Task> work) => Task.Run(async () =>
    {
        Actor = actor;
        await work().ConfigureAwait(false);
    });

    /// <summary>
    /// Waits until <paramref name="actor"/>, whom nothing blocks in the model, parks or <paramref name="work"/> ends,
    /// however slow the machine is: a driver's first request on a busy one takes longer than <see cref="Settle"/>.
    /// Past <see cref="Bound"/> it throws, which the program answers as the driver's fault, never as a state.
    /// </summary>
    public async Task ParkedOrEndedAsync(string actor, Task work)
    {
        var until = DateTime.UtcNow + Bound;
        while (ParkedAt(actor) is null && !work.IsCompleted)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"{actor} neither parked nor ended");
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until <paramref name="actor"/> parks or <paramref name="work"/> ends; past <see cref="Settle"/>
    /// it is blocked. Returns where it parked, or null.
    /// </summary>
    public async Task<string?> SettleAsync(string actor, Task work)
    {
        var until = DateTime.UtcNow + Settle;
        while (true)
        {
            if (ParkedAt(actor) is { } at) return at;
            if (work.IsCompleted) return null;
            if (DateTime.UtcNow > until) return null;
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    /// <summary>Waits (bounded) until <paramref name="actor"/> parks at <paramref name="point"/>; false when it did not.</summary>
    public async Task<bool> UntilParkedAsync(string actor, string point)
    {
        var until = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < until)
        {
            if (ParkedAt(actor) == point) return true;
            await Task.Delay(1).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>Lets a parked <paramref name="actor"/> go on. False when it was not parked.</summary>
    public bool Go(string actor)
    {
        Parked? p;
        lock (_gate)
        {
            if (!_parked.Remove(actor, out p)) return false;
        }
        p.Go.Set();
        return true;
    }
}

/// <summary>One request a concurrency model's actor sends: its task and, once answered, its reply frame.</summary>
sealed class Flight
{
    public required string Actor { get; init; }
    public required Task<JsonElement> Reply { get; init; }

    public static Flight Send(string actor, RpcHandlerBase handler, Peer peer, string method, JsonObject args) => new()
    {
        Actor = actor,
        Reply = RunAs(actor, () => Rpc.CallAsync(handler, peer, method, args)),
    };

    /// <summary>The same on a connection that can go away while it is served (<paramref name="gone"/>).</summary>
    public static Flight Send(string actor, Func<Peer, CancellationToken, Task<JsonElement>> call, Peer peer, CancellationToken gone) =>
        new() { Actor = actor, Reply = RunAs(actor, () => call(peer, gone)) };

    private static Task<JsonElement> RunAs(string actor, Func<Task<JsonElement>> work) => Task.Run(async () =>
    {
        SeamControl.Actor = actor;
        return await work().ConfigureAwait(false);
    });

    /// <summary>The refusal code, "" for a result, null while unanswered.</summary>
    public string? Outcome => Reply.IsCompletedSuccessfully
        ? Reply.Result.TryGetProperty("error", out var e)
            ? e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() ?? "error" : "error"
            : ""
        : Reply.IsFaulted ? "fault:" + Reply.Exception!.InnerException?.GetType().Name : null;

    public JsonElement? Result => Reply.IsCompletedSuccessfully && Reply.Result.TryGetProperty("result", out var r) ? r : null;
}
