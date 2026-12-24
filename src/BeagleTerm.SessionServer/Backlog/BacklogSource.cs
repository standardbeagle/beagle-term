namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// One configured source (DESIGN.md §8): an adapter feeding one project of this host's backlog. Its settings are the
/// adapter's (worktrack: <c>workspace</c>, <c>tag</c>, …), checked by the adapter when the source is added.
/// </summary>
internal sealed record BacklogSourceConfig
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Project { get; init; }
    public required string ProjectName { get; init; }
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
    /// <summary>The agent its items start (<c>claude</c> when null).</summary>
    public string? Agent { get; init; }
    public DateTime CreatedAt { get; init; }
    /// <summary>
    /// Refs of imports that left the backlog unfinished: a later pull does not bring them back. Bounded
    /// (<see cref="BacklogSources.MaxDismissed"/>, oldest first out).
    /// </summary>
    public IReadOnlyList<string> Dismissed { get; init; } = [];

    public string? Setting(string name) => Settings.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
}

/// <summary>One external work item that is ready to run, as the adapter maps it.</summary>
/// <param name="Ref">Its id in the source: with the kind, the item's identity (one backlog item per ref).</param>
/// <param name="Title">One line.</param>
/// <param name="Prompt">The agent's first prompt: the work, and a link back.</param>
/// <param name="Url">A page about it, http(s) only, or null.</param>
/// <param name="Priority">A backlog priority (<see cref="BacklogPriority"/>).</param>
internal sealed record SourceItem(string Ref, string Title, string Prompt, string? Url, string Priority);

/// <summary>A pull's answer. <paramref name="Complete"/>: these are ALL the ready items, so a queued one missing from it is no longer ready.</summary>
internal sealed record SourcePull(IReadOnlyList<SourceItem> Items, bool Complete);

/// <summary>A lease as the adapter took or renewed it.</summary>
/// <param name="Grant">The source's own handle on the lease the agent may act under (worktrack: the session-qualified holder).</param>
/// <param name="RenewEvery">How often it must be renewed while the item runs.</param>
internal sealed record SourceLease(string? Grant, DateTime? ExpiresAt, TimeSpan RenewEvery);

/// <summary>What a claim just before the start came to.</summary>
internal abstract record SourceClaim
{
    /// <summary>The lease is ours: start.</summary>
    public sealed record Claimed(SourceLease Lease) : SourceClaim;

    /// <summary>Someone else has it, or it is no longer workable: skip the item, quietly (ordinary contention).</summary>
    public sealed record Taken(string Why) : SourceClaim;

    /// <summary>The source could not be asked: the item waits and is tried again; no attempt is counted.</summary>
    /// <param name="MayHoldUntil">The claim was sent and not answered, so the source may have granted it: until when that lease
    /// could last. The item keeps it as held, so that it is claimed again or given back, after a restart too.</param>
    public sealed record Unreachable(string Why, DateTime? MayHoldUntil = null) : SourceClaim;
}

/// <summary>What renewing a lease came to.</summary>
internal abstract record SourceRenewal
{
    public sealed record Renewed(SourceLease Lease) : SourceRenewal;

    /// <summary>The lease is gone and could not be taken back: the item runs on without it, and says so.</summary>
    public sealed record Lost(string Why) : SourceRenewal;

    /// <summary>The source could not be asked: try again at the next renewal.</summary>
    public sealed record Unreachable(string Why) : SourceRenewal;
}

/// <summary>A source refused or could not be reached; the message is one sentence, safe to show.</summary>
internal sealed class SourceUnreachableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A setting an adapter takes, for the window's form and <c>bctl backlog source add</c>.</summary>
internal sealed record SourceSetting(string Name, bool Required, string Help);

/// <summary>
/// An adapter between another system's work items and this host's backlog (DESIGN.md §8). The core owns the decisions —
/// when to pull, what is a duplicate, when to claim (just before the start, never while the item waits), when to renew,
/// and whether an ended run completes or releases its item. The adapter only speaks its system's language: which items
/// are ready, how to take, keep and give back a lease, and how to word an item as a prompt.
///
/// <para>
/// Every call may be slow or fail. A call that cannot reach the source throws <see cref="SourceUnreachableException"/> or
/// answers its <c>Unreachable</c> case; a source that is down never fails an item, it only makes it wait.
/// </para>
/// </summary>
internal interface IBacklogSource
{
    /// <summary>The source kind: an item's <c>source.kind</c> (<c>worktrack</c>, <c>linear</c>, <c>jira</c>).</summary>
    string Kind { get; }

    /// <summary>The settings it takes; any other name is refused.</summary>
    IReadOnlyList<SourceSetting> Settings { get; }

    /// <summary>Null when <paramref name="settings"/> are usable, else a sentence saying what to fix.</summary>
    string? CheckSettings(IReadOnlyDictionary<string, string> settings);

    /// <summary>The items ready to run for this source's filter, most urgent first. Claims nothing.</summary>
    Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct);

    /// <summary>Takes the lease on <paramref name="reference"/> under <paramref name="holder"/>; called just before the item starts.</summary>
    /// <param name="last">The lease the item already has, held or not: one still held may be this host's own, left by a session
    /// that ended without giving it back, so finding it in the source is no sign that someone else took the work.</param>
    Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct);

    /// <summary>Renews the lease while the item runs; may take it back when it lapsed and nobody else has it.</summary>
    Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct);

    /// <summary>
    /// The run succeeded: mark the work done (as far as the source allows) and let the lease go. Returns what became of it. One
    /// that throws is called again later, so it starts from what the source says now.
    /// </summary>
    Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct);

    /// <summary>The run failed or was cancelled: give the work back, ready for someone else. Returns what became of it; one that throws is called again later.</summary>
    Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct);

    /// <summary>Appended to the agent's first prompt when its item starts: which item it is and how its lease is kept.</summary>
    string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease);
}
