using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>The three phases of replacing a host's session server, as the user sees them.</summary>
public enum ReplaceFlowPhase
{
    /// <summary>The daemon waits for every terminal to go idle. New work is held; running work continues.</summary>
    Drain,

    /// <summary>The old daemon stops and the new one starts.</summary>
    Replace,

    /// <summary>The new daemon is up: held work starts on it, stopped terminals come back in place.</summary>
    Continue,

    /// <summary>The replace was taken back (Keep older server): held work starts on the old daemon.</summary>
    Cancelled,

    /// <summary>The replace did not complete (the host could not be reconnected): held work is tried again as is.</summary>
    Failed,
}

/// <summary>How a hold ended, for the request it held.</summary>
public enum HoldOutcome
{
    /// <summary>Send it again as it was: the drain may be over (cancelled, failed, or a periodic look).</summary>
    Retry,

    /// <summary>The user's one-off "Start now on the current server": send it with the plan's override.</summary>
    StartNow,

    /// <summary>The replacement is up: send it again — to the new daemon.</summary>
    Continue,

    /// <summary>Held past <see cref="ReplaceFlows.MaxHeldAge"/>: answer it as not started.</summary>
    Expired,
}

/// <summary>What a held request is, for the window: enough to label it, never its secrets (no env, no args).</summary>
public sealed record HeldRequest(string Method, string? CorrelationId, string? SessionManagerId, string? Program, string? Cwd)
{
    /// <summary>
    /// Where its block lives, as the page that asked said (<see cref="HeldPlacement"/>) — what the backend needs to bring
    /// it back in place when that page is gone (a reload): Continue starts it and records it on the desktop, and a page
    /// renders it as it renders a restored terminal.
    /// </summary>
    public HeldPlacement? Placement { get; init; }

    /// <summary>The command line and arguments asked for (the block's label, and what Continue starts).</summary>
    public string? Command { get; init; }
    public IReadOnlyList<string>? Args { get; init; }
}

/// <summary>An inline terminal block's place: the desktop, the process whose console holds it, and the block.</summary>
public sealed record HeldPlacement(string DesktopId, string OwnerProcessId, string? ExecutionId);

/// <summary>One request held for a drain.</summary>
public sealed class HeldWork
{
    internal HeldWork(string id, string key, string planId, HeldRequest request, DateTimeOffset since)
    {
        Id = id;
        Key = key;
        PlanId = planId;
        Request = request;
        Since = since;
    }

    public string Id { get; }
    public string Key { get; }
    public string PlanId { get; internal set; }
    public HeldRequest Request { get; }
    public DateTimeOffset Since { get; }
    internal TaskCompletionSource<HoldOutcome> Released { get; private set; } = NewTcs();

    /// <summary>A fresh wait once an outcome was taken: the hold (its id, its age) is kept.</summary>
    internal void Rearm() => Released = NewTcs();

    private static TaskCompletionSource<HoldOutcome> NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A flow as the window reads it.</summary>
public sealed record ReplaceFlowView(string ConnectionKey, string? PlanId, ReplaceFlowPhase Phase, int Working, int NeedsInput,
    int Held, bool Legacy, long StartedAt, long PhaseAt, string? Detail)
{
    public string PhaseWord => Phase switch
    {
        ReplaceFlowPhase.Drain => "drain",
        ReplaceFlowPhase.Replace => "replace",
        ReplaceFlowPhase.Continue => "continue",
        ReplaceFlowPhase.Cancelled => "cancelled",
        _ => "failed",
    };

    public Dictionary<string, object?> Wire() => new()
    {
        ["connectionKey"] = ConnectionKey,
        ["planId"] = PlanId,
        ["phase"] = PhaseWord,
        ["working"] = Working,
        ["needsInput"] = NeedsInput,
        ["held"] = Held,
        ["legacy"] = Legacy,
        ["startedAt"] = StartedAt,
        ["phaseAt"] = PhaseAt,
        ["detail"] = Detail,
    };
}

/// <summary>What changed: a flow's phase or counts, a request held, or a hold released.</summary>
public sealed record ReplaceFlowChange(ReplaceFlowView? Flow, HeldWork? Held, HoldOutcome? Released);

/// <summary>
/// <b>Drain → Replace → Continue</b>: one flow per host whose server is being replaced "when idle", carrying the daemon's
/// plan id through all three phases, and the requests held while it drains.
///
/// <para>
/// <b>Where the decision lives.</b> The daemon decides that it drains (<c>DrainPolicy</c>: a pending until-idle plan
/// refuses new work with a structured <c>draining</c> refusal naming the plan). This only carries that verdict out for
/// the window: a refused request is HELD here — not failed — and sent again when the flow moves on: to the new daemon
/// when it continues, to the old one when the replace is cancelled or fails, or now with the plan's override when the
/// user says "Start now on the current server". A daemon too old to drain is never refused anything, so for it the hold
/// is decided here from the plan this backend itself is waiting on (<see cref="LegacyDrainPlan"/>).
/// </para>
/// <para>
/// <b>Why the backend holds, not the daemon.</b> The daemon being drained is the one that goes away: a request parked
/// in it dies with it, while the work has to start on the REPLACEMENT. The backend outlives both daemons and every page
/// reload; the daemon keeps the plan (so a restarted backend picks the drain up again through
/// <c>ShutdownNegotiation.ResumeUntilIdleAsync</c>), and this keeps the held requests and the phase. A caller INSIDE a
/// terminal of the draining host (tmux split-window, bctl run) is refused outright by the daemon instead: holding
/// it would keep its own terminal working, and the drain would wait on itself.
/// </para>
/// <para>
/// <b>Bounds.</b> At most <see cref="MaxHeldPerHost"/> held per host and <see cref="MaxHeldTotal"/> in all — one more
/// is refused at once with the daemon's words — and none longer than <see cref="MaxHeldAge"/>, after which it is answered
/// as not started. Ended flows are forgotten after <see cref="EndedKeep"/>.
/// </para>
/// </summary>
public sealed class ReplaceFlows
{
    /// <summary>The process-wide flows: the connection managers are process-wide too, and so are the holds.</summary>
    public static ReplaceFlows Default { get; } = new();

    public const int MaxHeldPerHost = 32;
    public const int MaxHeldTotal = 128;
    public static readonly TimeSpan MaxHeldAge = TimeSpan.FromHours(4);

    /// <summary>How often a held request looks again while its host drains: a drain ended by someone else (bctl shutdown cancel) is noticed.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(15);

    /// <summary>How soon a request refused for a drain that is already over looks again: the refusal crossed the end on the wire.</summary>
    public static readonly TimeSpan RetryAfterEnd = TimeSpan.FromSeconds(2);

    /// <summary>How long an ended flow (continued, cancelled, failed) stays listed, so the window can say how it ended.</summary>
    public static readonly TimeSpan EndedKeep = TimeSpan.FromMinutes(2);

    private sealed class Flow
    {
        public required string Key;
        public string? PlanId;
        public ReplaceFlowPhase Phase;
        public int Working;
        public int NeedsInput;
        public bool Legacy;
        public DateTimeOffset StartedAt;
        public DateTimeOffset PhaseAt;
        public string? Detail;

        /// <summary>The daemon instance the flow began on, when it was known: a different one answering means it is gone.</summary>
        public string? Instance;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Flow> _flows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HeldWork> _held = new(StringComparer.Ordinal);
    // The daemon instance last seen answering for each host (DaemonSeen). Hosts, so it stays small.
    private readonly Dictionary<string, string> _instances = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private long _seq;

    public ReplaceFlows(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Every change, for the window (EventBridge relays it as <c>connection:replaceFlow</c> / <c>process:drainHeld</c>).</summary>
    public event EventHandler<ReplaceFlowChange>? Changed;

    // ---- phases -------------------------------------------------------------------------------------------

    /// <summary>The daemon drains (or, for an older daemon, this backend waits on its terminals): what it waits on.</summary>
    public void Drain(string key, string? planId, int working, int needsInput, bool legacy = false)
    {
        ReplaceFlowView view;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var known = _flows.TryGetValue(key, out var flow);
            if (known && PastDrain(flow!, planId)) return;
            if (!known || flow!.Phase != ReplaceFlowPhase.Drain)
            {
                flow = new Flow { Key = key, Phase = ReplaceFlowPhase.Drain, StartedAt = now, PhaseAt = now, Instance = InstanceOf(key) };
                _flows[key] = flow;
            }
            else if (flow.PlanId == (planId ?? flow.PlanId) && flow.Working == working && flow.NeedsInput == needsInput && flow.Legacy == legacy)
                return;
            flow.PlanId = planId ?? flow.PlanId;
            flow.Working = Math.Max(0, working);
            flow.NeedsInput = Math.Max(0, needsInput);
            flow.Legacy = legacy;
            view = ViewOf(flow);
        }
        Raise(new ReplaceFlowChange(view, null, null));
    }

    /// <summary>
    /// The flow has moved past the drain of this very plan, so what still says "draining" is older than that: a refusal
    /// or a status that was on its way. Taken as news it opened the drain again, and nothing would ever end that one: the
    /// window went on saying the host waits to be updated after the user had kept the server. A failed replace is not
    /// past it, since that daemon may go on draining.
    /// </summary>
    private static bool PastDrain(Flow flow, string? planId)
        => planId is not null && flow.PlanId == planId
           && flow.Phase is ReplaceFlowPhase.Replace or ReplaceFlowPhase.Continue or ReplaceFlowPhase.Cancelled;

    /// <summary>The old daemon is going: held work waits for the new one (no periodic retry against a daemon being torn down).</summary>
    public void Replace(string key) => Move(key, ReplaceFlowPhase.Replace, null, release: null, createIfMissing: true);

    /// <summary>The replacement is up: every hold on the host is released to start on it.</summary>
    public void Continue(string key)
    {
        // Only a host that was being replaced continues: a plain reconnect of a host with no flow is not news.
        // A reconnect during the DRAIN (a network blip) is not the replacement: only the Replace phase continues.
        lock (_gate) if (!_flows.TryGetValue(key, out var f) || f.Phase != ReplaceFlowPhase.Replace) return;
        Move(key, ReplaceFlowPhase.Continue, null, HoldOutcome.Continue, createIfMissing: false);
    }

    /// <summary>
    /// The daemon now answering for <paramref name="key"/> (<c>sm.connect</c>, a reconnect's <c>health</c>). A flow still
    /// draining or replacing whose daemon is no longer the one it began on is over, however the old daemon went: replaced by
    /// this flow, by the installer, by <c>tman stop-daemon</c>, or by a crash and a restart. Its plan died with that
    /// daemon (plans are never persisted), so the flow continues — what it held starts on the daemon that is up now, which
    /// is not draining. Without this a flow whose replace happened outside it stayed in Drain for as long as the backend
    /// lived, and the window said the host "will be replaced once its terminals are idle" about a host already replaced.
    /// Unknown on either side proves nothing: a flow that began before any daemon was seen takes this one as its own.
    /// </summary>
    public void DaemonSeen(string key, string? instanceId)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(instanceId)) return;
        lock (_gate)
        {
            _instances.TryGetValue(key, out var before);
            _instances[key] = instanceId;
            if (!_flows.TryGetValue(key, out var flow) || Ended(flow.Phase)) return;
            flow.Instance ??= before ?? instanceId;
            if (string.Equals(flow.Instance, instanceId, StringComparison.Ordinal)) return;
        }
        Move(key, ReplaceFlowPhase.Continue, null, HoldOutcome.Continue, createIfMissing: false);
    }

    private string? InstanceOf(string key) => _instances.TryGetValue(key, out var i) ? i : null;

    /// <summary>The replace was taken back: held work starts on the old daemon, which no longer drains.</summary>
    public void Cancel(string key) => Move(key, ReplaceFlowPhase.Cancelled, null, HoldOutcome.Retry, createIfMissing: false);

    /// <summary>The replace failed: held work is sent again as it was, and the daemon answering it decides.</summary>
    public void Fail(string key, string? why) => Move(key, ReplaceFlowPhase.Failed, why, HoldOutcome.Retry, createIfMissing: false);

    private void Move(string key, ReplaceFlowPhase phase, string? detail, HoldOutcome? release, bool createIfMissing)
    {
        ReplaceFlowView view;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!_flows.TryGetValue(key, out var flow))
            {
                if (!createIfMissing) { ReleaseAll(key, release); return; }
                flow = new Flow { Key = key, StartedAt = now, Instance = InstanceOf(key) };
                _flows[key] = flow;
            }
            if (flow.Phase == phase && detail is null) { ReleaseAll(key, release); return; }
            flow.Phase = phase;
            flow.PhaseAt = now;
            flow.Detail = detail;
            view = ViewOf(flow);
        }
        Raise(new ReplaceFlowChange(view, null, null));
        ReleaseAll(key, release);
    }

    private void ReleaseAll(string key, HoldOutcome? outcome)
    {
        if (outcome is not { } o) return;
        foreach (var h in _held.Values.Where(h => h.Key == key)) h.Released.TrySetResult(o);
    }

    /// <summary>
    /// The plan this backend is waiting on for a host whose daemon cannot drain itself (an older build), or null. A
    /// request to such a host is held here without being sent while the flow drains.
    /// </summary>
    public string? LegacyDrainPlan(string? key)
    {
        if (key is null) return null;
        lock (_gate)
            return _flows.TryGetValue(key, out var f) && f.Phase == ReplaceFlowPhase.Drain && f.Legacy ? f.PlanId ?? "legacy:" + key : null;
    }

    // ---- holds --------------------------------------------------------------------------------------------

    /// <summary>
    /// Holds a request the daemon refused as draining, or null when the bounds are full (the refusal then stands).
    /// </summary>
    public HeldWork? TryHold(string key, string planId, HeldRequest request)
    {
        HeldWork held;
        lock (_gate)
        {
            if (_held.Count >= MaxHeldTotal || _held.Values.Count(h => h.Key == key) >= MaxHeldPerHost) return null;
            held = new HeldWork("held-" + Interlocked.Increment(ref _seq) + "-" + Guid.NewGuid().ToString("N")[..6], key, planId, request, _time.GetUtcNow());
            _held[held.Id] = held;
            // A refusal from a daemon this backend did not start the replace on (bctl shutdown announce --until-idle,
            // another window, a restarted backend) still has a flow: the daemon says it drains, so it does.
            var known = _flows.TryGetValue(key, out var flow);
            if (!known || (flow!.Phase != ReplaceFlowPhase.Drain && !PastDrain(flow, planId)))
            {
                var now = _time.GetUtcNow();
                _flows[key] = new Flow { Key = key, PlanId = planId, Phase = ReplaceFlowPhase.Drain, StartedAt = now, PhaseAt = now, Instance = InstanceOf(key) };
            }
            else flow!.PlanId ??= planId;
        }
        Raise(new ReplaceFlowChange(FlowView(key), held, null));
        return held;
    }

    /// <summary>
    /// Waits for the hold to end: a phase change, the user's Start now, the periodic look while the host drains, the age
    /// bound, or the caller giving up (<paramref name="ct"/>, which throws).
    /// </summary>
    public async Task<HoldOutcome> WaitAsync(HeldWork held, CancellationToken ct)
    {
        var age = held.Since + MaxHeldAge - _time.GetUtcNow();
        if (age <= TimeSpan.Zero) return HoldOutcome.Expired;
        // Only a server being torn down is waited for without looking. A flow already over releases nobody a second time.
        var look = PhaseOf(held.Key) switch
        {
            ReplaceFlowPhase.Replace => age,
            null or ReplaceFlowPhase.Drain => RetryEvery,
            _ => RetryAfterEnd,
        };
        var wait = look < age ? look : age;
        try
        {
            var outcome = await held.Released.Task.WaitAsync(wait, _time, ct).ConfigureAwait(false);
            // Taken, so the next one can come. Not when the request is refused again: an outcome that arrives while it is
            // out (Start now, the end of the drain) belongs to the wait that follows.
            held.Rearm();
            return outcome;
        }
        catch (TimeoutException)
        {
            return wait == age ? HoldOutcome.Expired : HoldOutcome.Retry;
        }
    }

    /// <summary>A retry found the host still draining: the hold stays (same id and age), now under this plan.</summary>
    public void StillHeld(HeldWork held, string planId) => held.PlanId = planId;

    /// <summary>The user's "Start now on the current server" for one held request (by hold id or the request's correlation id).</summary>
    public bool StartNow(string idOrCorrelation)
    {
        var held = _held.TryGetValue(idOrCorrelation, out var h) ? h
            : _held.Values.FirstOrDefault(x => x.Request.CorrelationId == idOrCorrelation);
        return held is not null && held.Released.TrySetResult(HoldOutcome.StartNow);
    }

    /// <summary>The hold is over (started, refused for good, abandoned): it is forgotten and the window told.</summary>
    public void Release(HeldWork held, HoldOutcome outcome)
    {
        if (!_held.TryRemove(held.Id, out _)) return;
        Raise(new ReplaceFlowChange(FlowView(held.Key), held, outcome));
    }

    // ---- reads --------------------------------------------------------------------------------------------

    public ReplaceFlowPhase? PhaseOf(string key)
    {
        lock (_gate) return _flows.TryGetValue(key, out var f) ? f.Phase : null;
    }

    /// <summary>Every flow still worth showing; ended ones past <see cref="EndedKeep"/> are dropped.</summary>
    public IReadOnlyList<ReplaceFlowView> Flows()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var key in _flows.Values.Where(f => Ended(f.Phase) && now - f.PhaseAt > EndedKeep && !_held.Values.Any(h => h.Key == f.Key))
                         .Select(f => f.Key).ToList())
                _flows.Remove(key);
            return _flows.Values.Select(ViewOf).ToList();
        }
    }

    public IReadOnlyList<HeldWork> Held() => _held.Values.OrderBy(h => h.Since).ToList();

    private static bool Ended(ReplaceFlowPhase p) => p is ReplaceFlowPhase.Continue or ReplaceFlowPhase.Cancelled or ReplaceFlowPhase.Failed;

    private ReplaceFlowView? FlowView(string key)
    {
        lock (_gate) return _flows.TryGetValue(key, out var f) ? ViewOf(f) : null;
    }

    private ReplaceFlowView ViewOf(Flow f) => new(f.Key, f.PlanId, f.Phase, f.Working, f.NeedsInput,
        _held.Values.Count(h => h.Key == f.Key), f.Legacy, f.StartedAt.ToUnixTimeMilliseconds(), f.PhaseAt.ToUnixTimeMilliseconds(), f.Detail);

    private void Raise(ReplaceFlowChange change)
    {
        try { Changed?.Invoke(this, change); }
        catch (Exception ex) { Console.Error.WriteLine($"[ReplaceFlows] change handler failed: {ex.Message}"); }
    }

    // ---- the wire -----------------------------------------------------------------------------------------

    /// <summary>A held request as the window reads it (<c>process:drainHeld</c>, <c>connection:replaceFlows</c>).</summary>
    public static Dictionary<string, object?> HeldWire(HeldWork h, ReplaceFlowView? flow) => new()
    {
        ["heldId"] = h.Id,
        ["connectionKey"] = h.Key,
        ["planId"] = h.PlanId,
        ["method"] = h.Request.Method,
        ["correlationId"] = h.Request.CorrelationId,
        ["sessionManagerId"] = h.Request.SessionManagerId,
        ["program"] = h.Request.Program,
        ["cwd"] = h.Request.Cwd,
        ["command"] = h.Request.Command,
        ["args"] = h.Request.Args,
        ["desktopId"] = h.Request.Placement?.DesktopId,
        ["ownerProcessId"] = h.Request.Placement?.OwnerProcessId,
        ["executionId"] = h.Request.Placement?.ExecutionId,
        ["since"] = h.Since.ToUnixTimeMilliseconds(),
        ["phase"] = flow?.PhaseWord ?? "drain",
        ["working"] = flow?.Working ?? 0,
        ["needsInput"] = flow?.NeedsInput ?? 0,
    };

    public static string OutcomeWord(HoldOutcome o) => o switch
    {
        HoldOutcome.StartNow => "start-now",
        HoldOutcome.Continue => "continue",
        HoldOutcome.Expired => "expired",
        _ => "retry",
    };
}

/// <summary>The daemon's <c>draining</c> refusal (<c>DrainPolicy</c>), read in one place. Text is never matched.</summary>
public static class DrainRefusal
{
    public const int Code = -32050;
    public const string Reason = "draining";

    public static bool TryRead(JsonRpcError? error, out string planId, out int working, out int needsInput)
    {
        planId = "";
        working = needsInput = 0;
        if (error is null || error.Code != Code || error.Data is not { ValueKind: JsonValueKind.Object } data) return false;
        if (!(data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == Reason)) return false;
        if (!(data.TryGetProperty("planId", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 and <= 64 } id)) return false;
        planId = id;
        if (data.TryGetProperty("working", out var w) && w.TryGetInt32(out var wv)) working = Math.Max(0, wv);
        if (data.TryGetProperty("needsInput", out var n) && n.TryGetInt32(out var nv)) needsInput = Math.Max(0, nv);
        return true;
    }
}
