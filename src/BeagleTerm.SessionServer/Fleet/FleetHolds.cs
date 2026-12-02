using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What a reservation asks for. Facts from the caller; this daemon decides the tman command.</summary>
internal sealed record ReserveSpec(
    string Machine,
    string? Queue,
    string Kind,
    double? Cores = null,
    long? MemMb = null,
    int? Slots = null,
    string? Reason = null,
    FleetHolder? Holder = null,
    string? AgentSession = null,
    string? Program = null,
    string? AgentLabel = null,
    string? Parent = null,
    TimeSpan? Ttl = null);

/// <summary>A tman hold this daemon started and supervises. Mutable only under <see cref="FleetHolds"/>' lock.</summary>
internal sealed class FleetHold
{
    public required string Id { get; init; }
    public required ReserveSpec Spec { get; init; }
    public required DateTimeOffset QueuedAt { get; init; }
    public string State { get; set; } = "waiting"; // waiting | held | ended
    public string? TmanId { get; set; }
    public int? Position { get; set; }
    public DateTimeOffset? AdmittedAt { get; set; }
    public string? EndedWhy { get; set; }
    /// <summary>The terminal an agent slot admitted (the gate binds it after the spawn).</summary>
    public string? BoundProcessId { get; set; }
    /// <summary>The slot or cost the hold was actually booked with (after degrading to what the tman supports).</summary>
    public int? BookedSlots { get; set; }
    public double? BookedCores { get; set; }
    public long? BookedMemMb { get; set; }
    public string? BookedQueue { get; set; }
    /// <summary>
    /// A <c>tman hold --wait</c>: its tman exits once admitted and the hold lives on in tman's store,
    /// owned by <c>--pid</c> (this daemon) until <c>tman release &lt;id&gt;</c>. An older tman keeps a
    /// <c>tman hold</c> process for as long as the hold lasts instead.
    /// </summary>
    public bool Detached { get; set; }
    internal IHoldProcess? Process { get; set; }
    internal ITimer? Expiry { get; set; }
    internal TaskCompletionSource<bool> Admission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A running <c>tman hold</c>.</summary>
internal interface IHoldProcess : IDisposable
{
    Task<int> Exited { get; }
    void Stop();
}

/// <summary>Starts a <c>tman hold</c>, every output line (both streams) to <c>onLine</c>; null when the program could not be started at all.</summary>
internal interface IHoldLauncher
{
    IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine);
}

/// <summary>
/// The daemon's own tman holds (docs/features/fleet-allocation.md): reservations made by
/// <c>fleet.reserve</c> and the agent slots the spawn gate takes. A hold is a supervised
/// <c>tman hold</c> child of this daemon — so it waits in tman's queue like any booking, is admitted
/// by tman's rules, and ends when the daemon ends it (release, its holder's exit, its TTL) or when
/// the daemon itself dies (<c>--pid</c> is the daemon's own pid on this host).
/// </summary>
internal sealed class FleetHolds : IDisposable
{
    internal const int MaxHolds = 256;

    private readonly IHoldLauncher _launcher;
    private readonly Func<string, ITmanTransport?> _transportFor;
    private readonly Func<string, TmanCaps> _capsOf;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, FleetHold> _holds = new(StringComparer.Ordinal);

    /// <summary>A hold changed: <c>queued</c>, <c>admitted</c>, <c>position</c>, <c>ended</c>.</summary>
    public Action<FleetHold, string>? Changed { get; set; }

    /// <summary>The pid a local hold is tied to; the daemon's own by default.</summary>
    internal int OwnerPid { get; set; } = Environment.ProcessId;

    /// <param name="transportFor">The way to a machine's tman; null for one this daemon cannot reach.</param>
    /// <param name="capsOf">What the machine's tman supports (slots, hold --json, its queues).</param>
    public FleetHolds(IHoldLauncher launcher, Func<string, ITmanTransport?> transportFor, Func<string, TmanCaps> capsOf, TimeProvider? time = null)
    {
        _launcher = launcher;
        _transportFor = transportFor;
        _capsOf = capsOf;
        _time = time ?? TimeProvider.System;
    }

    public IReadOnlyList<FleetHold> List()
    {
        lock (_gate) return _holds.Values.ToList();
    }

    public FleetHold? Get(string id)
    {
        lock (_gate) return _holds.GetValueOrDefault(id);
    }

    /// <summary>
    /// Starts a hold. Returns at once, queued (or with an error reason: <c>busy</c>, <c>unreachable</c>,
    /// <c>no-tman</c>, <c>invalid</c>); <see cref="WaitAdmittedAsync"/> waits for tman's admission.
    /// </summary>
    public (FleetHold? Hold, string? Error) Start(ReserveSpec spec)
    {
        var transport = _transportFor(spec.Machine);
        if (transport is null) return (null, "unknown");
        var caps = _capsOf(spec.Machine);
        if (!caps.HasTman) return (null, caps.State == "unreachable" ? "unreachable" : "no-tman");

        var hold = new FleetHold
        {
            Id = "fa-" + Guid.NewGuid().ToString("N")[..12],
            Spec = spec,
            QueuedAt = _time.GetUtcNow(),
        };
        var args = HoldArgs(spec, hold.Id, caps, transport.ViaSsh ? null : OwnerPid, hold);
        (string File, IReadOnlyList<string> Args) cmd;
        try { cmd = transport.CommandFor(args); }
        catch (ArgumentException) { return (null, "invalid"); }

        lock (_gate)
        {
            if (_holds.Count >= MaxHolds) return (null, "busy");
            _holds[hold.Id] = hold;
        }
        Dictionary<string, string>? env = null;
        // tman files a hold under the agent session it reads from the environment, as it does a run.
        if (!transport.ViaSsh && spec.AgentSession is { } session && TmanExec.IsPlainWord(session))
            env = new() { ["CLAUDE_CODE_SESSION_ID"] = session };
        var process = _launcher.Start(cmd.File, cmd.Args, env, line => OnLine(hold, line));
        if (process is null)
        {
            lock (_gate) _holds.Remove(hold.Id);
            return (null, transport.ViaSsh ? "unreachable" : "no-tman");
        }
        lock (_gate) hold.Process = process;
        _ = process.Exited.ContinueWith(t => OnExited(hold, t.IsCompletedSuccessfully ? t.Result : -1), TaskScheduler.Default);
        if (spec.Ttl is { } ttl && ttl > TimeSpan.Zero)
            hold.Expiry = _time.CreateTimer(_ => Release(hold.Id, "expired"), null, ttl, Timeout.InfiniteTimeSpan);
        Changed?.Invoke(hold, "queued");
        return (hold, null);
    }

    /// <summary>True once tman admitted it; false when it ended first, or the wait ran out.</summary>
    public async Task<bool> WaitAdmittedAsync(FleetHold hold, TimeSpan? timeout, CancellationToken ct)
    {
        var task = hold.Admission.Task;
        if (timeout is { } t)
        {
            var done = await Task.WhenAny(task, Task.Delay(t, _time, ct)).ConfigureAwait(false);
            if (done != task) { ct.ThrowIfCancellationRequested(); return false; }
        }
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Ends a hold: stops its tman, and tells the machine's tman when it is remote.</summary>
    public FleetHold? Release(string id, string why)
    {
        FleetHold? hold;
        lock (_gate)
        {
            if (!_holds.Remove(id, out hold)) return null;
            if (hold.State == "ended") return hold;
            hold.State = "ended";
            hold.EndedWhy = why;
        }
        Finish(hold);
        return hold;
    }

    /// <summary>Ends every hold of a holder (its process went).</summary>
    public IReadOnlyList<FleetHold> ReleaseHolder(FleetHolder holder, string why)
    {
        List<string> ids;
        lock (_gate) ids = _holds.Values.Where(h => h.Spec.Holder is { } x && x.SameAs(holder)).Select(h => h.Id).ToList();
        return ids.Select(id => Release(id, why)).OfType<FleetHold>().ToList();
    }

    /// <summary>A terminal of this daemon left: its agent slot and the holds it took end.</summary>
    public void OnProcessGone(string processId)
    {
        List<string> ids;
        lock (_gate)
            ids = _holds.Values.Where(h => h.BoundProcessId == processId
                || h.Spec.Holder is { Host: FleetHolder.LocalHost } x && x.ProcessId == processId).Select(h => h.Id).ToList();
        foreach (var id in ids) Release(id, "holder-exited");
    }

    public void Bind(FleetHold hold, string processId)
    {
        lock (_gate) hold.BoundProcessId = processId;
    }

    /// <summary>
    /// What a machine's tman report says about our holds: its id and place in line, found by the
    /// <c>bthold</c> label every hold carries — the only way to learn them from a tman whose
    /// <c>hold</c> prints no JSON.
    /// </summary>
    public void ApplyReport(string machine, TmanQueueReport report)
    {
        // A --wait hold lives only in tman's store: when tman no longer lists it, someone ended it there.
        var listed = report.Queues.SelectMany(q => q.Entries)
            .Select(e => e.Labels.GetValueOrDefault("bthold")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        List<string> gone;
        lock (_gate)
            gone = _holds.Values.Where(h => h.Spec.Machine == machine && h.Detached && h.State == "held" && !listed.Contains(h.Id)
                    && h.AdmittedAt is { } at && _time.GetUtcNow() - at > TimeSpan.FromSeconds(10)) // not a report older than the admission
                .Select(h => h.Id).ToList();
        foreach (var id in gone)
        {
            FleetHold? hold;
            lock (_gate)
            {
                if (!_holds.Remove(id, out hold)) continue;
                hold.State = "ended";
                hold.EndedWhy = "tman-ended";
            }
            hold.Expiry?.Dispose();
            Changed?.Invoke(hold, "ended");
        }

        foreach (var q in report.Queues)
            foreach (var e in q.Entries)
            {
                if (!e.Labels.TryGetValue("bthold", out var id)) continue;
                FleetHold? hold;
                bool moved;
                lock (_gate)
                {
                    if (!_holds.TryGetValue(id, out hold) || hold.Spec.Machine != machine || hold.State == "ended") continue;
                    hold.TmanId ??= e.Id;
                    moved = hold.State == "waiting" && hold.Position != e.Position;
                    if (hold.State == "waiting") hold.Position = e.Position;
                }
                if (moved) Changed?.Invoke(hold, "position");
            }
    }

    private void OnLine(FleetHold hold, string line)
    {
        var (id, position, admitted, _) = TmanJson.HoldLine(line);
        string? change = null;
        lock (_gate)
        {
            if (hold.State == "ended") return;
            if (id is not null && TmanExec.IsPlainWord(id)) hold.TmanId ??= id;
            if (admitted && hold.State == "waiting")
            {
                hold.State = "held";
                hold.Position = null;
                hold.AdmittedAt = _time.GetUtcNow();
                change = "admitted";
            }
            else if (position is not null && hold.State == "waiting" && hold.Position != position)
            {
                hold.Position = position;
                change = "position";
            }
        }
        if (change == "admitted") hold.Admission.TrySetResult(true);
        if (change is not null) Changed?.Invoke(hold, change);
    }

    private void OnExited(FleetHold hold, int exitCode)
    {
        bool ended = false, admittedNow = false;
        lock (_gate)
        {
            if (hold.State == "ended") return;
            if (hold.Detached && exitCode == 0)
            {
                // tman hold --wait exits 0 once admitted; the hold lives on in tman's store.
                if (hold.State == "waiting")
                {
                    hold.State = "held";
                    hold.Position = null;
                    hold.AdmittedAt = _time.GetUtcNow();
                    admittedNow = true;
                }
            }
            else
            {
                hold.EndedWhy = hold.State == "waiting" ? "refused" : "tman-ended";
                hold.State = "ended";
                _holds.Remove(hold.Id);
                ended = true;
            }
        }
        hold.Process?.Dispose();
        if (admittedNow)
        {
            hold.Admission.TrySetResult(true);
            Changed?.Invoke(hold, "admitted");
        }
        if (!ended) return;
        ServerLog.Log($"fleet: hold {hold.Id} on {hold.Spec.Machine} ended by tman (exit {exitCode})");
        hold.Expiry?.Dispose();
        hold.Admission.TrySetResult(false);
        Changed?.Invoke(hold, "ended");
    }

    private void Finish(FleetHold hold)
    {
        hold.Expiry?.Dispose();
        hold.Admission.TrySetResult(false);
        try { hold.Process?.Stop(); } catch (Exception ex) { ServerLog.Log($"fleet: stopping hold {hold.Id}: {ex.GetType().Name}"); }
        hold.Process?.Dispose();
        // A --wait hold has no process of its own to stop, and a remote hold's tman does not see the ssh
        // session end as its end: either is ended by id.
        if (hold.TmanId is { } tmanId && TmanExec.IsPlainWord(tmanId) && _transportFor(hold.Spec.Machine) is { } transport
            && (hold.Detached || transport.ViaSsh))
            _ = EndByIdAsync(transport, tmanId);
        Changed?.Invoke(hold, "ended");
    }

    /// <summary><c>tman release &lt;id&gt;</c>, else (an older tman) <c>tman kill &lt;id&gt;</c>.</summary>
    private static async Task EndByIdAsync(ITmanTransport transport, string tmanId)
    {
        try
        {
            var r = await TmanExec.RunAsync(transport, ["release", tmanId], TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
            if (r.ExitCode != 0)
                await TmanExec.RunAsync(transport, ["kill", tmanId, "--reason", "released by BeagleTerm"], TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { ServerLog.Log($"fleet: ending hold {tmanId} on {transport.Machine}: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// The <c>tman hold</c> argument list for a reservation, degraded to what the machine's tman
    /// supports: a queue it has (else its default queue), <c>--slots</c> where the queue budgets
    /// slots (else a cores + memory cost, which every tman requires), labels as plain words.
    /// </summary>
    internal static List<string> HoldArgs(ReserveSpec spec, string holdId, TmanCaps caps, int? ownerPid, FleetHold? record = null)
    {
        var args = new List<string> { "hold" };
        var queue = spec.Queue is { } q && caps.Queues.Contains(q) ? q : null;
        if (queue is not null) { args.Add("--queue"); args.Add(queue); }
        var slots = queue is not null && caps.SlotQueues.Contains(queue);
        double? cores = spec.Cores;
        long? mem = spec.MemMb;
        if (slots)
        {
            args.Add("--slots");
            args.Add(Math.Clamp(spec.Slots ?? 1, 1, 64).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            var (dc, dm) = DefaultCost(spec.Kind);
            cores ??= dc;
            mem ??= dm;
        }
        if (cores is { } c) { args.Add("--cores"); args.Add(Math.Clamp(c, 0.1, 1024).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)); }
        if (mem is { } m) { args.Add("--mem"); args.Add(Math.Clamp(m, 16, 16L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) + "m"); }
        if (ownerPid is { } pid) { args.Add("--pid"); args.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        void Label(string k, string? v)
        {
            if (Word(v) is { } w) { args.Add("--label"); args.Add(k + "=" + w); }
        }
        Label("kind", spec.Kind);
        Label("agent", spec.AgentLabel);
        Label("parent", spec.Parent);
        Label("owner", "beagleterm");
        Label("bthold", holdId);
        if (caps.HoldJson) args.Add("--json");
        // --wait only where the hold has an owner that outlives the tman command: this daemon's pid.
        var detached = caps.HoldWait && caps.HoldJson && ownerPid is not null;
        if (detached) args.Add("--wait");
        if (record is not null)
        {
            record.Detached = detached;
            record.BookedQueue = queue;
            record.BookedSlots = slots ? Math.Clamp(spec.Slots ?? 1, 1, 64) : null;
            record.BookedCores = cores;
            record.BookedMemMb = mem;
        }
        return args;
    }

    /// <summary>A label value as a plain word every shell passes unchanged: other characters become '-'.</summary>
    internal static string? Word(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sb = new StringBuilder(Math.Min(value.Length, 64));
        foreach (var ch in value.Trim())
        {
            if (sb.Length >= 64) break;
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '/' or '@' or '+' ? ch : '-');
        }
        var w = sb.ToString().Trim('-');
        return w.Length == 0 ? null : w;
    }

    /// <summary>The cost a booking of a kind states when the queue has no count budget.</summary>
    internal static (double Cores, long MemMb) DefaultCost(string kind) => kind switch
    {
        "agent" or "subagent" => (0.5, 512),
        "review" or "lint" => (1, 1024),
        "build" or "test" or "e2e" => (2, 2048),
        _ => (1, 1024),
    };

    public void Dispose()
    {
        foreach (var h in List()) Release(h.Id, "daemon-exit");
    }
}

/// <summary>What a machine's tman supports, as last probed.</summary>
internal sealed record TmanCaps(
    string State,                       // ok | no-tman | unreachable | unknown
    IReadOnlySet<string> Queues,
    IReadOnlySet<string> SlotQueues,
    bool HoldJson,
    bool Watch,
    bool HoldWait = false)
{
    public bool HasTman => State == "ok";
    public static readonly TmanCaps Unknown = new("unknown", new HashSet<string>(), new HashSet<string>(), false, false);
    public static readonly TmanCaps NoTman = new("no-tman", new HashSet<string>(), new HashSet<string>(), false, false);

    public static TmanCaps From(TmanQueueReport report, bool holdJson, bool watch, bool holdWait = false) => new("ok",
        report.Queues.Select(q => q.Name).ToHashSet(StringComparer.Ordinal),
        report.Queues.Where(q => q.Budget.Slots is not null).Select(q => q.Name).ToHashSet(StringComparer.Ordinal),
        holdJson, watch, holdWait);
}

/// <summary>Starts <c>tman hold</c> as a real child process, reading both of its streams line by line.</summary>
internal sealed class ProcessHoldLauncher : IHoldLauncher
{
    public IHoldProcess? Start(string file, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env, Action<string> onLine)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        try
        {
            var p = Process.Start(psi);
            return p is null ? null : new Held(p, onLine);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return null;
        }
    }

    private sealed class Held : IHoldProcess
    {
        private readonly Process _p;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Held(Process p, Action<string> onLine)
        {
            _p = p;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += (_, e) => { if (e.Data is { } d) onLine(d); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is { } d) onLine(d); };
            p.Exited += (_, _) =>
            {
                int code;
                try { code = p.ExitCode; } catch (InvalidOperationException) { code = -1; }
                _exited.TrySetResult(code);
            };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (p.HasExited) _exited.TrySetResult(p.ExitCode);
        }

        public Task<int> Exited => _exited.Task;

        public void Stop()
        {
            try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        public void Dispose()
        {
            try { _p.Dispose(); } catch (InvalidOperationException) { }
        }
    }
}
