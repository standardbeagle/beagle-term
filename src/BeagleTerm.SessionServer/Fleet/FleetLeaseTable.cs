using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>A machine (or any shared thing) agents take turns on. <see cref="Capacity"/> leases may hold it at once.</summary>
internal sealed record FleetResource(string Name, string Kind, int Capacity = 1);

/// <summary>
/// Who holds or waits for a lease: a process on a host, as the daemon that owns the table proved it.
/// <see cref="Host"/> is <see cref="FleetHolder.LocalHost"/> for a terminal of the owner's own daemon
/// (proven by its token), else the connection key of the host whose daemon proved it and whose window
/// relayed it. <see cref="Name"/> is for display only and is never compared.
/// </summary>
internal sealed record FleetHolder(string Host, string ProcessId, string? Name)
{
    public const string LocalHost = "local";

    public bool SameAs(FleetHolder other) =>
        string.Equals(Host, other.Host, StringComparison.Ordinal) && string.Equals(ProcessId, other.ProcessId, StringComparison.Ordinal);
}

internal enum FleetLeaseState { Queued, Held }

/// <summary>One request for a resource, waiting or granted. Mutable only under the table's lock.</summary>
internal sealed class FleetLease
{
    public required string Id { get; init; }
    public required long Seq { get; init; }
    public required FleetHolder Holder { get; init; }
    /// <summary>What was asked for: a resource name or a kind.</summary>
    public required string Target { get; init; }
    public string? Reason { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public FleetLeaseState State { get; set; }
    public string? Resource { get; set; }
    public DateTimeOffset? GrantedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public TimeSpan Ttl { get; set; }
    public DateTimeOffset ExpiresAt => LastSeenAt + Ttl;
}

/// <summary>A copy of a lease as it stood, safe to hand outside the lock.</summary>
internal sealed record FleetLeaseView(string Id, FleetHolder Holder, string Target, string? Reason, string State,
    string? Resource, string? Kind, DateTimeOffset RequestedAt, DateTimeOffset? GrantedAt, DateTimeOffset ExpiresAt, int? Position);

/// <summary>What happened to a lease, for the event stream and the window.</summary>
internal sealed record FleetChange(string Type, FleetLeaseView Lease, string? Why);

/// <summary>
/// The fleet's lease table: named resources with kinds and capacities, and the leases agents hold or
/// wait for on them. Pure state over a <see cref="TimeProvider"/> — no I/O, no RPC; the handler proves
/// identity and the store persists resources.
///
/// <para>
/// <b>FIFO.</b> Waiting leases are granted strictly in the order they were asked for: on every change
/// the queue is walked oldest first and each waiter takes the first matching resource with room. A
/// later waiter can only overtake an earlier one when the earlier one could not use what it took
/// (every resource the earlier one matches is already full), which is not overtaking.
/// </para>
/// <para>
/// <b>A lease never outlives its holder silently.</b> It ends on release by its holder, when its
/// holder's process goes (<see cref="ReleaseHolder"/>), when the user releases it from the window, or
/// when nobody renewed it within its TTL (<see cref="ExpireStale"/>). Another agent cannot end it.
/// </para>
/// <para>
/// <b>Not kept across a daemon restart.</b> A local holder is a terminal of this daemon and dies with
/// it; a remote holder's renew then answers <c>not-found</c> and its <c>beaglectl</c> asks again.
/// Keeping leases would hand a machine to a holder nothing can prove is alive.
/// </para>
/// </summary>
internal sealed class FleetLeaseTable
{
    public const int MaxResources = 256;
    public const int MaxLeases = 512;
    public const int MaxLeasesPerHolder = 16;
    public const int MaxCapacity = 64;
    public const int MaxReasonChars = 200;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MinTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(12);

    private static readonly Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,63}$", RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly List<FleetResource> _resources = [];
    private readonly Dictionary<string, FleetLease> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _waiters = new(StringComparer.Ordinal);
    private long _seq;

    /// <summary>Every change, raised outside the lock in the order it happened. Must not throw.</summary>
    public Action<FleetChange>? Changed { get; set; }

    public FleetLeaseTable(TimeProvider? time = null, IEnumerable<FleetResource>? resources = null)
    {
        _time = time ?? TimeProvider.System;
        if (resources is not null)
            foreach (var r in resources)
                if (Validate(r) is null && _resources.Count < MaxResources && !_resources.Any(x => Same(x.Name, r.Name)))
                    _resources.Add(r);
    }

    public static bool IsName(string? s) => s is not null && NamePattern.IsMatch(s);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Why a resource is not one, or null.</summary>
    public static string? Validate(FleetResource r)
    {
        if (!IsName(r.Name)) return "A resource name is 1-64 of A-Z a-z 0-9 . _ : - and starts with a letter or digit";
        if (!IsName(r.Kind)) return "A kind is 1-64 of A-Z a-z 0-9 . _ : - and starts with a letter or digit";
        if (r.Capacity < 1 || r.Capacity > MaxCapacity) return $"Capacity is 1-{MaxCapacity}";
        return null;
    }

    public static TimeSpan ClampTtl(TimeSpan? asked) =>
        asked is { } t ? (t < MinTtl ? MinTtl : t > MaxTtl ? MaxTtl : t) : DefaultTtl;

    public IReadOnlyList<FleetResource> Resources { get { lock (_lock) return _resources.ToArray(); } }

    // ---- resources ------------------------------------------------------------------------------

    /// <summary>Adds or replaces a resource. Null on success, else why not.</summary>
    public string? AddResource(FleetResource resource)
    {
        if (Validate(resource) is { } problem) return problem;
        List<FleetChange> changes;
        lock (_lock)
        {
            var i = _resources.FindIndex(x => Same(x.Name, resource.Name));
            if (i < 0 && _resources.Count >= MaxResources) return $"At most {MaxResources} resources";
            if (i >= 0)
            {
                var held = HeldOn(_resources[i].Name);
                if (held > resource.Capacity || (held > 0 && !Same(_resources[i].Kind, resource.Kind)))
                    return "That resource is leased; release it before changing its kind or lowering its capacity";
                _resources[i] = resource;
            }
            else _resources.Add(resource);
            changes = GrantLocked();
        }
        Raise(changes);
        return null;
    }

    /// <summary>Removes a resource. Refused while it is held or something waits for it by name.</summary>
    public (bool Removed, string? Problem) RemoveResource(string name)
    {
        lock (_lock)
        {
            var i = _resources.FindIndex(x => Same(x.Name, name));
            if (i < 0) return (false, null);
            var r = _resources[i];
            if (HeldOn(r.Name) > 0 || _leases.Values.Any(l => l.State == FleetLeaseState.Queued && Same(l.Target, r.Name)))
                return (false, "in-use");
            _resources.RemoveAt(i);
            return (true, null);
        }
    }

    private int HeldOn(string name) =>
        _leases.Values.Count(l => l.State == FleetLeaseState.Held && l.Resource is { } res && Same(res, name));

    private bool Matches(FleetResource r, string target) => Same(r.Name, target) || Same(r.Kind, target);

    /// <summary>Whether a target names a resource or a kind this table knows.</summary>
    private bool Known(string target) => _resources.Any(r => Matches(r, target));

    // ---- leases ---------------------------------------------------------------------------------

    /// <summary>
    /// Asks for <paramref name="target"/> (a resource name, else a kind). The lease is held at once when
    /// something matching is free and nobody asked before, else queued. Errors: <c>unknown</c>, <c>busy</c>.
    /// </summary>
    public (FleetLeaseView? Lease, string? Error) Request(FleetHolder holder, string target, string? reason, TimeSpan? ttl = null)
    {
        List<FleetChange> changes;
        FleetLeaseView view;
        lock (_lock)
        {
            if (!Known(target)) return (null, "unknown");
            if (_leases.Count >= MaxLeases || _leases.Values.Count(l => l.Holder.SameAs(holder)) >= MaxLeasesPerHolder)
                return (null, "busy");
            var now = _time.GetUtcNow();
            var lease = new FleetLease
            {
                Id = "lease-" + Guid.NewGuid().ToString("N")[..12],
                Seq = ++_seq,
                Holder = holder,
                Target = target,
                Reason = Bound(reason),
                RequestedAt = now,
                LastSeenAt = now,
                Ttl = ClampTtl(ttl),
                State = FleetLeaseState.Queued,
            };
            _leases[lease.Id] = lease;
            changes = GrantLocked();
            if (lease.State == FleetLeaseState.Queued)
                changes.Insert(0, new FleetChange("fleet.queued", ViewLocked(lease), null));
            view = ViewLocked(lease);
        }
        Raise(changes);
        return (view, null);
    }

    /// <summary>
    /// The holder says it is alive: the lease's TTL restarts (and is changed when <paramref name="ttl"/>
    /// is given). Errors: <c>not-found</c> (ended, expired, or a restarted daemon), <c>not-yours</c>.
    /// </summary>
    public (FleetLeaseView? Lease, string? Error) Renew(string leaseId, FleetHolder holder, TimeSpan? ttl = null)
    {
        lock (_lock)
        {
            if (!_leases.TryGetValue(leaseId, out var lease)) return (null, "not-found");
            if (!lease.Holder.SameAs(holder)) return (null, "not-yours");
            lease.LastSeenAt = _time.GetUtcNow();
            if (ttl is not null) lease.Ttl = ClampTtl(ttl);
            return (ViewLocked(lease), null);
        }
    }

    /// <summary>
    /// Ends one lease. Only its holder may, or the user (<paramref name="byUser"/>, from the window).
    /// Errors: <c>not-found</c>, <c>not-yours</c>.
    /// </summary>
    public (FleetLeaseView? Lease, string? Error) Release(string leaseId, FleetHolder? holder, bool byUser)
    {
        List<FleetChange> changes;
        FleetLeaseView view;
        lock (_lock)
        {
            if (!_leases.TryGetValue(leaseId, out var lease)) return (null, "not-found");
            if (!byUser && (holder is null || !lease.Holder.SameAs(holder))) return (null, "not-yours");
            view = ViewLocked(lease);
            changes = [];
            EndLocked(lease, byUser ? "released-by-user" : "released", changes);
            changes.AddRange(GrantLocked());
        }
        Raise(changes);
        return (view, null);
    }

    /// <summary>Ends every lease of one holder: its process went, or it released them all.</summary>
    public IReadOnlyList<FleetLeaseView> ReleaseHolder(FleetHolder holder, string why)
    {
        List<FleetChange> changes = [];
        List<FleetLeaseView> ended = [];
        lock (_lock)
        {
            foreach (var lease in _leases.Values.Where(l => l.Holder.SameAs(holder)).OrderBy(l => l.Seq).ToList())
            {
                ended.Add(ViewLocked(lease));
                EndLocked(lease, why, changes);
            }
            if (ended.Count > 0) changes.AddRange(GrantLocked());
        }
        Raise(changes);
        return ended;
    }

    /// <summary>Ends every lease, held or waiting, whose holder has not renewed it within its TTL.</summary>
    public IReadOnlyList<FleetLeaseView> ExpireStale()
    {
        List<FleetChange> changes = [];
        List<FleetLeaseView> ended = [];
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var lease in _leases.Values.Where(l => l.ExpiresAt <= now).OrderBy(l => l.Seq).ToList())
            {
                ended.Add(ViewLocked(lease));
                EndLocked(lease, "expired", changes);
            }
            if (ended.Count > 0) changes.AddRange(GrantLocked());
        }
        Raise(changes);
        return ended;
    }

    /// <summary>One lease as it stands, or null.</summary>
    public FleetLeaseView? Get(string leaseId)
    {
        lock (_lock) return _leases.TryGetValue(leaseId, out var l) ? ViewLocked(l) : null;
    }

    /// <summary>Every lease, held first then the queue, each in request order.</summary>
    public IReadOnlyList<FleetLeaseView> Leases()
    {
        lock (_lock)
            return _leases.Values.OrderBy(l => l.State == FleetLeaseState.Held ? 0 : 1).ThenBy(l => l.Seq)
                .Select(ViewLocked).ToList();
    }

    /// <summary>
    /// Waits until <paramref name="leaseId"/> is held or has ended, at most <paramref name="timeout"/>.
    /// Returns at once when it already is. What it returns is read afresh with <see cref="Get"/>.
    /// </summary>
    public async Task WaitForGrantAsync(string leaseId, TimeSpan timeout, CancellationToken ct)
    {
        Task wait;
        lock (_lock)
        {
            if (!_leases.TryGetValue(leaseId, out var lease) || lease.State == FleetLeaseState.Held) return;
            if (!_waiters.TryGetValue(leaseId, out var tcs))
                _waiters[leaseId] = tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = tcs.Task;
        }
        try { await wait.WaitAsync(timeout, _time, ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* still queued: the caller reads it as it is */ }
    }

    // ---- internals (under _lock) ----------------------------------------------------------------

    private void EndLocked(FleetLease lease, string why, List<FleetChange> changes)
    {
        _leases.Remove(lease.Id);
        Signal(lease.Id);
        changes.Add(new FleetChange("fleet.released", ViewLocked(lease) with { Position = null }, why));
    }

    private void Signal(string leaseId)
    {
        if (_waiters.Remove(leaseId, out var tcs)) tcs.TrySetResult();
    }

    /// <summary>Grants what can be granted, oldest waiter first.</summary>
    private List<FleetChange> GrantLocked()
    {
        var changes = new List<FleetChange>();
        var used = _resources.ToDictionary(r => r.Name, r => HeldOn(r.Name), StringComparer.OrdinalIgnoreCase);
        var now = _time.GetUtcNow();
        foreach (var lease in _leases.Values.Where(l => l.State == FleetLeaseState.Queued).OrderBy(l => l.Seq).ToList())
        {
            // A name names exactly one resource; only a target that is no resource's name means a kind.
            var byName = _resources.FirstOrDefault(r => Same(r.Name, lease.Target));
            var candidates = byName is not null ? [byName] : _resources.Where(r => Same(r.Kind, lease.Target));
            var free = candidates.FirstOrDefault(r => used[r.Name] < r.Capacity);
            if (free is null) continue;
            used[free.Name]++;
            lease.State = FleetLeaseState.Held;
            lease.Resource = free.Name;
            lease.GrantedAt = now;
            Signal(lease.Id);
            changes.Add(new FleetChange("fleet.leased", ViewLocked(lease), null));
        }
        return changes;
    }

    private FleetLeaseView ViewLocked(FleetLease l)
    {
        int? position = null;
        if (l.State == FleetLeaseState.Queued)
            position = 1 + _leases.Values.Count(o => o.State == FleetLeaseState.Queued && o.Seq < l.Seq
                && (Same(o.Target, l.Target) || SharesResource(o.Target, l.Target)));
        var kind = l.Resource is { } res ? _resources.FirstOrDefault(r => Same(r.Name, res))?.Kind
            : _resources.FirstOrDefault(r => Same(r.Name, l.Target))?.Kind ?? (_resources.Any(r => Same(r.Kind, l.Target)) ? l.Target : null);
        return new FleetLeaseView(l.Id, l.Holder, l.Target, l.Reason, l.State == FleetLeaseState.Held ? "held" : "queued",
            l.Resource, kind, l.RequestedAt, l.GrantedAt, l.ExpiresAt, position);
    }

    /// <summary>Whether two targets could be served by the same resource (they compete in one queue).</summary>
    private bool SharesResource(string a, string b) =>
        _resources.Any(r => Matches(r, a) && Matches(r, b));

    private void Raise(List<FleetChange> changes)
    {
        var sink = Changed;
        if (sink is null) return;
        foreach (var c in changes)
        {
            try { sink(c); }
            catch (Exception ex) { ServerLog.Log($"fleet: change subscriber failed: {ex.GetType().Name}"); }
        }
    }

    private static string? Bound(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = new string(text.ReplaceLineEndings(" ").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return line.Length <= MaxReasonChars ? line : line[..MaxReasonChars];
    }
}
