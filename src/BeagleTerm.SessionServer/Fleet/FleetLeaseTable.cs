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

    /// <summary>The id the holder's session server keeps for itself, as the window that relayed the request learned it; null when unknown.</summary>
    public string? HostId { get; init; }

    /// <summary>How the window names the holder's host in an address (an origin's <c>hostKey</c>); <see cref="Host"/> when it did not say.</summary>
    public string Address { get; init; } = Host;

    /// <summary>The same terminal: one host reached by two routes has two names and one id.</summary>
    public bool SameAs(FleetHolder other) =>
        string.Equals(ProcessId, other.ProcessId, StringComparison.Ordinal)
        && (string.Equals(Host, other.Host, StringComparison.Ordinal) || (HostId is not null && HostId == other.HostId));

    /// <summary>
    /// Whether this is the terminal on another host that <paramref name="origin"/> names, or one that provably started it there (an agent's
    /// <c>op start</c> is a process of its own): the same process on the same host, both as the window knows them. The hosts' ids decide when both are known; else the window's name for each. An origin nobody found is nobody's.
    /// </summary>
    public bool Started(FleetOriginWire? origin) =>
        Host != LocalHost && origin is { HostKey: { } hostKey, ProcessId: { } started }
        && (string.Equals(started, ProcessId, StringComparison.Ordinal) || origin.StartedBy?.Contains(ProcessId, StringComparer.Ordinal) == true)
        && (HostId is not null && origin.HostId is not null ? HostId == origin.HostId : string.Equals(hostKey, Address, StringComparison.Ordinal));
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
    /// <summary>Its holder spoke to this daemon, rather than to the one whose file it was restored from.</summary>
    public bool Heard { get; set; }
    /// <summary>When the command holding it was last seen doing something; null while its holder reports nothing about it.</summary>
    public DateTimeOffset? ActiveAt { get; set; }
    /// <summary>Its silence has been announced (<see cref="FleetLeaseTable.QuietAfter"/>).</summary>
    public bool Quiet { get; set; }
    public DateTimeOffset ExpiresAt => LastSeenAt + Ttl;
}

/// <summary>A copy of a lease as it stood, safe to hand outside the lock.</summary>
internal sealed record FleetLeaseView(string Id, FleetHolder Holder, string Target, string? Reason, string State,
    string? Resource, string? Kind, DateTimeOffset RequestedAt, DateTimeOffset? GrantedAt, DateTimeOffset ExpiresAt, int? Position)
{
    /// <summary>Whether its holder reports what the command holding it does (<c>bctl fleet lease … -- command</c> on Linux).</summary>
    public bool Measured { get; init; }

    /// <summary>Since when that command has used no CPU and read or written nothing; null while it works, or before <see cref="FleetLeaseTable.QuietAfter"/>.</summary>
    public DateTimeOffset? QuietSince { get; init; }
}

/// <summary>A lease as the owner writes it down to survive its own restart (<see cref="FleetLeaseTable.Export"/>).</summary>
internal sealed record FleetLeaseRecord(string Id, string Host, string ProcessId, string? Name, string Target, string? Reason,
    string State, string? Resource, DateTimeOffset RequestedAt, DateTimeOffset? GrantedAt, DateTimeOffset LastSeenAt, TimeSpan? Ttl,
    DateTimeOffset? ActiveAt = null);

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
/// <b>Kept across a daemon restart, on probation.</b> A restart is not the end of a holder: a live
/// upgrade hands every terminal to the new daemon, and a remote holder is on another host altogether.
/// The owner writes the leases out on every change (<see cref="Export"/>, <see cref="FleetLeaseFile"/>)
/// and reads them back (<see cref="Restore"/>) in their order, each with at least
/// <see cref="RestoreGrace"/> to be renewed. A holder that is alive renews and keeps its place; one
/// that is gone stops renewing and its lease expires as any other — nothing is handed to a holder that
/// cannot prove it is alive for longer than that grace. They used to be dropped: every <c>bctl</c>
/// then asked again by name, and a waiter that had been first in line could find someone else ahead.
/// </para>
/// <para>
/// <b>A waiter that leaves loses its place.</b> A request that the client waiting on it asked to tie to
/// its connection (<see cref="ShortenQueued"/>) expires shortly after that connection closes, unless the
/// holder renews it from another — a killed <c>bctl fleet lease</c> no longer keeps a queue
/// position, and then a machine, for a full TTL.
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
    /// <summary>The least time a restored lease has to be renewed: its holder could not renew while the owner was down.</summary>
    public static readonly TimeSpan RestoreGrace = TimeSpan.FromMinutes(2);
    /// <summary>How long the command holding a lease does nothing before the table says so (<see cref="ActivityEvent"/>).</summary>
    public static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(10);
    /// <summary>The change raised when a lease's command is first measured, goes quiet, or works again; never once per renewal.</summary>
    [Events.DaemonEventType]
    internal const string ActivityEvent = "fleet.activity";

    /// <summary>The refusal of a table that gives out nothing any more (<see cref="StopGranting"/>).</summary>
    internal const string Displaced = "displaced";

    private static readonly Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,63}$", RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly List<FleetResource> _resources = [];
    private readonly Dictionary<string, FleetLease> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _waiters = new(StringComparer.Ordinal);
    private long _seq;
    private volatile bool _stopped;
    /// <summary>It gives out nothing any more (<see cref="StopGranting"/>); true before a waiter hears that its lease ended.</summary>
    public bool Stopped => _stopped;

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
            if (_stopped) return Displaced;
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

    /// <summary>Removes a resource. Refused while it is held or something waits for it by name (<c>in-use</c>), or with <see cref="Displaced"/>.</summary>
    public (bool Removed, string? Problem) RemoveResource(string name)
    {
        lock (_lock)
        {
            if (_stopped) return (false, Displaced);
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
    /// something matching is free and nobody asked before, else queued. Errors: <c>unknown</c>, <c>busy</c>, <see cref="Displaced"/>.
    /// </summary>
    public (FleetLeaseView? Lease, string? Error) Request(FleetHolder holder, string target, string? reason, TimeSpan? ttl = null)
    {
        List<FleetChange> changes;
        FleetLeaseView view;
        lock (_lock)
        {
            if (_stopped) return (null, Displaced);
            if (!Known(target)) return (null, "unknown");
            if (_leases.Count >= MaxLeases || _leases.Values.Count(l => l.Holder.SameAs(holder)) >= MaxLeasesPerHolder)
                return (null, "busy");
            var now = _time.GetUtcNow();
            var lease = new FleetLease
            {
                Id = "lease-" + Guid.NewGuid().ToString("N")[..12],
                Heard = true,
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
    /// is given). <paramref name="active"/>: whether the command holding it did anything since the last renewal, when the
    /// holder can tell. The table only keeps the fact; what it means is <see cref="StuckLeaseRule"/>'s.
    /// <paramref name="at"/>: when the holder said so, if not now; it never takes time from a lease.
    /// Errors: <c>not-found</c> (ended, expired, or a restarted daemon), <c>not-yours</c>.
    /// </summary>
    public (FleetLeaseView? Lease, string? Error) Renew(string leaseId, FleetHolder holder, TimeSpan? ttl = null, bool? active = null, DateTimeOffset? at = null)
    {
        List<FleetChange> changes = [];
        FleetLeaseView view;
        lock (_lock)
        {
            if (!_leases.TryGetValue(leaseId, out var lease)) return (null, "not-found");
            if (!lease.Holder.SameAs(holder)) return (null, "not-yours");
            var now = _time.GetUtcNow();
            if (at is null) lease.Heard = true;
            lease.LastSeenAt = at is not { } said ? now : said > now ? now : said > lease.LastSeenAt ? said : lease.LastSeenAt;
            if (ttl is not null) lease.Ttl = ClampTtl(ttl);
            if (active is { } worked && lease.State == FleetLeaseState.Held)
            {
                var first = lease.ActiveAt is null;
                // The first report starts the count, whatever it says: what came before it nobody measured.
                if (worked || first) lease.ActiveAt = lease.LastSeenAt;
                var quiet = lease.LastSeenAt - lease.ActiveAt >= QuietAfter;
                var turned = quiet != lease.Quiet;
                lease.Quiet = quiet;
                if (first || turned) changes.Add(new FleetChange(ActivityEvent, ViewLocked(lease), quiet ? "quiet" : "active"));
            }
            view = ViewLocked(lease);
        }
        Raise(changes);
        return (view, null);
    }

    /// <summary>
    /// Ends one lease. Only its holder may, or the user (<paramref name="byUser"/>, from the window).
    /// <paramref name="unlessHeard"/>: not when its holder has spoken to this daemon itself (<c>in-use</c>).
    /// Errors: <c>not-found</c>, <c>not-yours</c>.
    /// </summary>
    public (FleetLeaseView? Lease, string? Error) Release(string leaseId, FleetHolder? holder, bool byUser, bool unlessHeard = false)
    {
        List<FleetChange> changes;
        FleetLeaseView view;
        lock (_lock)
        {
            if (!_leases.TryGetValue(leaseId, out var lease)) return (null, "not-found");
            if (!byUser && (holder is null || !lease.Holder.SameAs(holder))) return (null, "not-yours");
            if (unlessHeard && lease.Heard) return (null, "in-use");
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

    /// <summary>
    /// A release that names no lease: ends the holder's lease only when it has exactly one, held or
    /// waiting. With none, nothing (<c>Released</c> null, <c>Holding</c> empty); with more than one,
    /// NOTHING is ended and <c>Holding</c> lists them, oldest first, for the caller to choose from. One
    /// terminal can host several agents (a session's subagents share its terminal and its token), so
    /// "this terminal's leases" is not "the caller's lease" once there are two of them.
    /// </summary>
    public (FleetLeaseView? Released, IReadOnlyList<FleetLeaseView> Holding) ReleaseOnly(FleetHolder holder, string why)
    {
        List<FleetChange> changes = [];
        FleetLeaseView? released = null;
        lock (_lock)
        {
            var mine = _leases.Values.Where(l => l.Holder.SameAs(holder)).OrderBy(l => l.Seq).ToList();
            if (mine.Count > 1) return (null, mine.Select(ViewLocked).ToList());
            if (mine.Count == 0) return (null, []);
            released = ViewLocked(mine[0]);
            EndLocked(mine[0], why, changes);
            changes.AddRange(GrantLocked());
        }
        Raise(changes);
        return (released, []);
    }

    /// <summary>
    /// The table is another daemon's now: nothing is granted here any more, no resource changes, and what waits ends. What is
    /// held stays until its holder ends it or stops renewing it.
    /// </summary>
    public void StopGranting(string why)
    {
        List<FleetChange> changes = [];
        lock (_lock)
        {
            _stopped = true;
            foreach (var lease in _leases.Values.Where(l => l.State == FleetLeaseState.Queued).OrderBy(l => l.Seq).ToList())
                EndLocked(lease, why, changes);
        }
        Raise(changes);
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

    /// <summary>
    /// A waiting lease whose waiter went away: it now expires within <paramref name="grace"/> unless its
    /// holder renews it (a renew restores its TTL). A held lease, or one already ending sooner, is left
    /// alone. False when it is not a queued lease of this table.
    /// </summary>
    public bool ShortenQueued(string leaseId, TimeSpan grace)
    {
        lock (_lock)
        {
            if (!_leases.TryGetValue(leaseId, out var lease) || lease.State != FleetLeaseState.Queued) return false;
            var until = _time.GetUtcNow() + grace;
            if (lease.ExpiresAt > until) lease.LastSeenAt = until - lease.Ttl;
            return true;
        }
    }

    /// <summary>Every lease as it must be written down to survive a restart, in request order.</summary>
    public IReadOnlyList<FleetLeaseRecord> Export()
    {
        lock (_lock)
            return _leases.Values.OrderBy(l => l.Seq).Select(l => new FleetLeaseRecord(l.Id, l.Holder.Host, l.Holder.ProcessId,
                l.Holder.Name, l.Target, l.Reason, l.State == FleetLeaseState.Held ? "held" : "queued", l.Resource,
                l.RequestedAt, l.GrantedAt, l.LastSeenAt, l.Ttl, l.Quiet ? l.ActiveAt : null)).ToList();
    }

    /// <summary>
    /// Takes back the leases a previous owner wrote down, in the order they were asked for: a held lease
    /// stays on its resource while the resource has room, else it waits in its original place; each
    /// gets at least <see cref="RestoreGrace"/> to be renewed. Records that are malformed, name a
    /// resource or kind this table does not know, or repeat an id are skipped. Returns how many were taken.
    /// </summary>
    public int Restore(IEnumerable<FleetLeaseRecord> records)
    {
        List<FleetChange> changes;
        var taken = 0;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            foreach (var r in records)
            {
                if (_leases.Count >= MaxLeases) break;
                if (string.IsNullOrEmpty(r.Id) || r.Id.Length > 128 || _leases.ContainsKey(r.Id)) continue;
                if (string.IsNullOrEmpty(r.Host) || r.Host.Length > 256 || string.IsNullOrEmpty(r.ProcessId) || r.ProcessId.Length > 128) continue;
                if (!IsName(r.Target) || !Known(r.Target)) continue;
                var holder = new FleetHolder(r.Host, r.ProcessId, Bound(r.Name));
                if (_leases.Values.Count(l => l.Holder.SameAs(holder)) >= MaxLeasesPerHolder) continue;
                var ttl = ClampTtl(r.Ttl);
                var lease = new FleetLease
                {
                    Id = r.Id,
                    Seq = ++_seq,
                    Holder = holder,
                    Target = r.Target,
                    Reason = Bound(r.Reason),
                    RequestedAt = r.RequestedAt,
                    LastSeenAt = r.LastSeenAt + ttl < now + RestoreGrace ? now + RestoreGrace - ttl : r.LastSeenAt,
                    Ttl = ttl,
                    State = FleetLeaseState.Queued,
                };
                // A held lease keeps its resource if that is still one, the target still matches it, and it has room.
                var res = r.State == "held" && r.Resource is { } name ? _resources.FirstOrDefault(x => Same(x.Name, name)) : null;
                if (res is not null && Matches(res, r.Target) && HeldOn(res.Name) < res.Capacity)
                {
                    lease.State = FleetLeaseState.Held;
                    lease.Resource = res.Name;
                    lease.GrantedAt = r.GrantedAt ?? now;
                    // Only a silence is kept over a restart: of a command that worked, nobody recorded since when it has not.
                    lease.ActiveAt = r.ActiveAt;
                    lease.Quiet = r.ActiveAt is not null;
                }
                _leases[lease.Id] = lease;
                taken++;
            }
            changes = GrantLocked();
        }
        Raise(changes);
        return taken;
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
        if (_stopped) return changes;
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
            l.Resource, kind, l.RequestedAt, l.GrantedAt, l.ExpiresAt, position)
        {
            Measured = l.ActiveAt is not null,
            QuietSince = l.Quiet ? l.ActiveAt : null,
        };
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
