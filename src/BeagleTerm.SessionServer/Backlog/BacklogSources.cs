namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What a configured source has done lately, for <c>backlog source list</c> and the window (in memory only).</summary>
internal sealed record BacklogSourceStatus
{
    public DateTime? LastPullAt { get; init; }
    /// <summary>Why the last pull failed; null when it worked.</summary>
    public string? LastError { get; init; }
    /// <summary>Ready items the last pull found.</summary>
    public int Ready { get; init; }
    /// <summary>Items imported since this daemon started.</summary>
    public int Imported { get; init; }
    /// <summary>Items skipped at their start since this daemon started, because someone else had taken the work.</summary>
    public int Skipped { get; init; }
    public string? LastSkip { get; init; }
    public DateTime? LastSkipAt { get; init; }
}

/// <summary>
/// The backlog's sources (docs/design/backlog/DESIGN.md §8): other systems' work items, imported into this host's
/// backlog and kept in step with their source while they run. Core owns every decision here; an adapter
/// (<see cref="IBacklogSource"/>) only speaks its system's language.
///
/// <list type="bullet">
/// <item><b>Pull</b> every <see cref="PullInterval"/>: each source's ready items become queued items of its project, once
/// per <c>(kind, ref)</c>. Nothing is claimed while an item waits, so the work stays free for anyone else. A queued item
/// its source no longer lists as ready (someone took it, it was closed) leaves the queue; one the user removed is not
/// brought back. The title, prompt and priority of one that waits follow the source, but for what was changed here
/// (<see cref="SourceText"/>).</item>
/// <item><b>Claim</b> just before the item starts (<see cref="BacklogService.Claim"/>), after capacity is booked. Someone
/// else has it: the item is skipped without a word to the user (counted in the source's status). The source cannot be
/// asked: the item waits and is tried again, no attempt counted. The claim brings the text the agent starts with.</item>
/// <item><b>Renew</b> while it runs, as often as the lease asks. A lapsed lease is taken back when nobody else has it;
/// otherwise the item says the lease is lost and its agent runs on.</item>
/// <item><b>End</b>: a run that exits 0 completes its work in the source; one that fails, is interrupted or is removed
/// releases it. A lease still held by an item that is not running (a restart caught it starting) is released.</item>
/// </list>
/// </summary>
internal sealed class BacklogSources : IDisposable
{
    internal static readonly TimeSpan DefaultPullInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RenewTick = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(90);

    /// <summary>The wait before a run's end is told to its source again after a failure; it doubles up to <see cref="EndRetryMax"/>.</summary>
    internal static readonly TimeSpan EndRetryFirst = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan EndRetryMax = TimeSpan.FromMinutes(10);

    /// <summary>How long after the run's end that goes on; then the item says that its source was never told.</summary>
    internal static readonly TimeSpan EndRetryFor = TimeSpan.FromDays(1);
    internal const int MaxSources = 50;
    internal const int MaxDismissed = 500;
    /// <summary>Only this many of one pull's items, the first ones, are imported; the rest wait for a later pull. Those imported before follow their task wherever they are.</summary>
    internal const int MaxImportPerPull = 50;
    internal const int MaxSettingChars = 512;
    internal const int MaxRefChars = BacklogRpcHandler.MaxSourceRefChars;

    private readonly BacklogService _service;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, IBacklogSource> _adapters;
    private readonly object _lock = new();
    private readonly Dictionary<string, BacklogSourceStatus> _status = new(StringComparer.Ordinal);
    /// <summary>
    /// Items whose lease is being given back or completed; true once the item, or its source, was removed meanwhile: if that did
    /// not reach the source, it is told once more at once, for nobody else knows of it any more.
    /// </summary>
    private readonly Dictionary<string, BacklogItem?> _ending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _renewals = new(StringComparer.Ordinal);
    /// <summary>Under <see cref="_lock"/>: items whose source could not be told of their end, and when it is told again.</summary>
    private readonly Dictionary<string, (DateTime Next, TimeSpan Wait)> _endRetry = new(StringComparer.Ordinal);
    private readonly List<Task> _endings = [];
    private readonly SemaphoreSlim _pulling = new(1, 1);
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private ITimer? _pullTimer;
    private ITimer? _renewTimer;
    private readonly DateTime _startedAt;
    private int _disposed;

    public BacklogSources(BacklogService service, IEnumerable<IBacklogSource> adapters, TimeProvider? time = null)
    {
        _service = service;
        _time = time ?? TimeProvider.System;
        _startedAt = Now;
        _adapters = adapters.ToDictionary(a => a.Kind, StringComparer.Ordinal);
        service.Claim = ClaimAsync;
        service.LeaseEnded = OnLeaseEnded;
        service.LeaseLeaves = (item, why) => EndLease(item, false, why, ifNothingRuns: false, leaves: true);
        service.StartNote = NoteFor;
        service.Dismissed = Dismiss;
        _pullInterval = Settings.ServerSettings.Current.BacklogSourcePoll;
    }

    private TimeSpan _pullInterval;

    /// <summary>Another one counts from now on: the next pull is that long from here.</summary>
    public TimeSpan PullInterval
    {
        get => _pullInterval;
        set
        {
            if (_pullInterval == value) return;
            _pullInterval = value;
            _pullTimer?.Change(value, value);
        }
    }

    /// <summary>The sources or their status changed (outside the lock).</summary>
    public Action? Changed { get; set; }

    public IReadOnlyCollection<IBacklogSource> Adapters => _adapters.Values;

    public IReadOnlyList<BacklogSourceConfig> List() => _service.Store.Sources();

    public BacklogSourceStatus StatusOf(string id)
    {
        lock (_lock) return _status.GetValueOrDefault(id) ?? new BacklogSourceStatus();
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The holder a lease is claimed under: which BeagleTerm host and which item, so the source's board says who runs it.</summary>
    internal string HolderFor(BacklogItem item) => $"beagleterm@{_service.Host}/{item.Id}";

    // ---- configuration --------------------------------------------------------------------------------------------

    internal sealed record AddOutcome(BacklogSourceConfig? Source, string? Reason, string? Message);

    internal const string OnlyUserEndsAsking = "Agents ask for permission here; only the user can change that, in the window";

    /// <summary>Adds a source for a project the caller has already resolved. Settings are checked here and by the adapter.</summary>
    /// <param name="byUser">Another's asks for permission where one of the kind in the project does: a second one would be a way around it.</param>
    public AddOutcome Add(string kind, string project, string projectName, IReadOnlyDictionary<string, string> settings, SourceStart start, bool byUser = true)
    {
        if (!_adapters.TryGetValue(kind, out var adapter))
            return new(null, "unknown-kind", $"No source adapter named {kind} (this host has: {string.Join(", ", _adapters.Keys.Order())})");
        if (start.Problem() is { } wrong) return new(null, wrong.Reason, wrong.Message);
        var known = adapter.Settings.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in settings)
        {
            if (!known.Contains(name))
                return new(null, "bad-settings", $"{kind} takes no setting {name} (it takes {string.Join(", ", known.Order())})");
            if (value.Length > MaxSettingChars || value.Any(char.IsControl))
                return new(null, "bad-settings", $"The setting {name} is at most {MaxSettingChars} characters on one line");
            if (value.Trim().Length > 0) clean[name] = value.Trim();
        }
        foreach (var required in adapter.Settings.Where(s => s.Required))
            if (!clean.ContainsKey(required.Name))
                return new(null, "bad-settings", $"{kind} needs the setting {required.Name}: {required.Help}");
        if (adapter.CheckSettings(clean) is { } problem) return new(null, "bad-settings", problem);

        AddOutcome? refused = null;
        var source = _service.AddSource(all =>
        {
            if (all.Count >= MaxSources) refused = new(null, "too-many", $"A host keeps at most {MaxSources} sources");
            else if (all.Any(s => s.Kind == kind && s.Project == project && SameSettings(s.Settings, clean)))
                refused = new(null, "duplicate", "That project already has this source");
            if (!byUser && all.Any(s => s.Kind == kind && s.Project == project && s.AsksPermissions)) start = start with { AsksPermissions = true };
            return refused is not null ? null : With(new BacklogSourceConfig
            {
                Id = "src_" + Guid.NewGuid().ToString("N")[..10],
                Kind = kind,
                Project = project,
                ProjectName = projectName,
                Settings = clean,
                CreatedAt = Now,
                // It may offer what was taken out of another source of the kind.
                Dismissed = all.Where(s => s.Kind == kind).SelectMany(s => s.Dismissed).Distinct(StringComparer.Ordinal)
                    .TakeLast(MaxDismissed).ToList(),
            }, start);
        });
        if (source is null) return refused ?? new(null, "not-saved", _service.NotSavedText);
        ServerLog.Log($"backlog: source {source.Id} ({kind}) added for {projectName}");
        Changed?.Invoke();
        // Its first items arrive now rather than at the next poll.
        Kick(source);
        return new(source, null, null);
    }

    private static BacklogSourceConfig With(BacklogSourceConfig source, SourceStart start) => source with
    {
        Agent = start.Agent, Model = start.Model, Effort = start.Effort, Rules = start.Rules ?? [], AsksPermissions = start.AsksPermissions,
    };

    /// <summary>
    /// Changes what a source's items start. Those it imported already keep what they were given: removing the source and adding
    /// it again, the only way before this, dropped them and their plans.
    /// </summary>
    /// <param name="change">Given what they start now, what they are to start.</param>
    /// <param name="byUser">Only the user ends that agy asks for permission.</param>
    public AddOutcome Update(string id, Func<SourceStart, SourceStart> change, bool byUser)
    {
        (string Reason, string Message)? wrong = null;
        var (outcome, source) = _service.ChangeSource(id, now =>
        {
            var was = new SourceStart(now.Agent, now.Model, now.Effort, now.Rules, now.AsksPermissions);
            var start = change(was);
            wrong = start.Problem();
            if (wrong is null && !byUser && was.AsksPermissions && !start.AsksPermissions) wrong = ("window-only", OnlyUserEndsAsking);
            return wrong is null ? With(now, start) : null;
        });
        if (wrong is { } why) return new(null, why.Reason, why.Message);
        if (source is null) return outcome == BacklogService.Outcome.NotFound ? new(null, "not-found", "No such source") : new(null, "not-saved", _service.NotSavedText);
        ServerLog.Log($"backlog: source {id} starts {source.Agent ?? BacklogAgents.Claude} now, with {source.Rules.Count} tag rule(s)");
        Changed?.Invoke();
        return new(source, null, null);
    }

    private static bool SameSettings(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    internal sealed record RemoveOutcome(bool Removed, string? Reason, int Dropped);

    /// <summary>
    /// Removes a source and the items it queued. What those or its ended items still owe the source is given back once more;
    /// after that a lease lapses on its own. Refused while one of its items is
    /// starting or running: that run's lease is kept and given back through the source, so wait for it (or pause the
    /// project) first. Ended items keep their badge and link.
    /// </summary>
    /// <param name="byUser">Only the user removes one whose agy asks for permission: added again, it would ask no more.</param>
    public RemoveOutcome Remove(string id, bool byUser = true)
    {
        if (!byUser && _service.Store.Source(id) is { AsksPermissions: true }) return new(false, "window-only", 0);
        var (outcome, _, items) = _service.RemoveSource(id, (source, all) =>
        {
            const string why = "its source was removed from the backlog";
            // A queued one is out of the backlog already: the lease it went with is the one to give back.
            foreach (var i in all.Where(i => i.Lease is { IsHeld: true }))
                EndLease(i, false, why, ifNothingRuns: !i.IsWaiting, source, leaves: i.IsWaiting);
        });
        if (outcome != BacklogService.Outcome.Done)
            return new(false, outcome switch
            {
                BacklogService.Outcome.Busy => "source-busy",
                BacklogService.Outcome.NotSaved => "not-saved",
                _ => "not-found",
            }, 0);
        var dropped = items.Count(i => i.IsWaiting);
        lock (_lock) _status.Remove(id);
        ServerLog.Log($"backlog: source {id} removed ({dropped} queued item(s) dropped)");
        Changed?.Invoke();
        return new(true, null, dropped);
    }

    /// <summary>
    /// Unfinished imports leave the backlog: the sources with their refs noted, so that no pull brings them back. Every source of
    /// the kind, for a ref is one work item in all of them, and the one it came from may have been removed and added again.
    /// Whatever changes a source that exists runs under the service's lock, as this does.
    /// </summary>
    private IReadOnlyList<BacklogSourceConfig> Dismiss(IReadOnlyList<BacklogItem> items)
    {
        var changed = new List<BacklogSourceConfig>();
        foreach (var source in _service.Store.Sources())
        {
            var refs = items.Where(i => i.Source?.Kind == source.Kind).Select(i => i.Source!.Ref).OfType<string>()
                .Except(source.Dismissed, StringComparer.Ordinal).ToList();
            if (refs.Count == 0) continue;
            changed.Add(source with { Dismissed = source.Dismissed.Concat(refs).TakeLast(MaxDismissed).ToList() });
        }
        return changed;
    }

    // ---- the loops --------------------------------------------------------------------------------------------------

    public void StartLoop()
    {
        _pullTimer ??= _time.CreateTimer(_ => RunInBackground(PullAsync), null, TimeSpan.FromSeconds(3), PullInterval);
        _renewTimer ??= _time.CreateTimer(_ => RunInBackground(RenewAsync), null, TimeSpan.FromSeconds(5), RenewTick);
    }

    private void RunInBackground(Func<CancellationToken, Task> work)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancellationToken ct;
        lock (_lock)
        {
            if (_frozen) return;
            ct = _freeze.Token;
        }
        _ = Task.Run(async () =>
        {
            try { await work(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* a hand-over: the next daemon asks */ }
            catch (Exception ex) { ServerLog.Log($"backlog: source loop failed ({ex.GetType().Name}: {ex.Message})"); }
        });
    }

    /// <summary>Whether a source added now pulls at once (tests drive <see cref="PullAsync"/> themselves).</summary>
    internal bool PullOnAdd { get; set; } = true;

    private void Kick(BacklogSourceConfig source)
    {
        if (!PullOnAdd) return;
        RunInBackground(async ct =>
        {
            await _pulling.WaitAsync(ct).ConfigureAwait(false);
            try { await PullOneAsync(source, ct).ConfigureAwait(false); }
            finally { _pulling.Release(); }
        });
    }

    /// <summary>One pull of every source. Pulls never overlap; one asked for during another is skipped.</summary>
    public async Task PullAsync(CancellationToken ct)
    {
        if (!await _pulling.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            foreach (var source in List())
            {
                if (ct.IsCancellationRequested) break;
                await PullOneAsync(source, ct).ConfigureAwait(false);
            }
        }
        finally { _pulling.Release(); }
    }

    private async Task PullOneAsync(BacklogSourceConfig source, CancellationToken ct)
    {
        if (!_adapters.TryGetValue(source.Kind, out var adapter))
        {
            SetStatus(source.Id, s => s with { LastPullAt = Now, LastError = $"this build has no {source.Kind} adapter" });
            return;
        }
        // What the answer can speak about: an item queued, or put back in the queue, after the question was asked may have been
        // taken in its source when the answer was made.
        var asked = _service.List().Where(i => i.SourceId == source.Id && i.IsWaiting).ToDictionary(i => i.Id, StringComparer.Ordinal);
        SourcePull pull;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            pull = await adapter.PullAsync(source, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            var why = WhyOf(ex, source.Kind);
            ServerLog.Log($"backlog: source {source.Id} ({source.Kind}) pull failed: {why}");
            SetStatus(source.Id, s => s with { LastPullAt = Now, LastError = why });
            return;
        }
        // The source may have been removed while it was being asked.
        if (_service.Store.Source(source.Id) is not { } current) return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var imported = 0;
        string? notSaved = null;
        var waitingFor = asked.Values.ToLookup(i => i.Source?.Ref, StringComparer.Ordinal);
        foreach (var (at, item) in pull.Items.Index())
        {
            if (string.IsNullOrEmpty(item.Ref) || item.Ref.Length > MaxRefChars || item.Ref.Any(char.IsControl)) continue;
            seen.Add(item.Ref);
            if (notSaved is not null) continue;
            var said = SaidOf(item);
            if (waitingFor[item.Ref].FirstOrDefault() is { } waiting)
            {
                if (_service.FollowSource(waiting, said) == BacklogService.Outcome.NotSaved) notSaved = _service.NotSavedText;
                continue;
            }
            if (at >= MaxImportPerPull) continue;
            var (agent, model, effort) = current.StartFor(item.Tags);
            var added = _service.AddFromSource(new BacklogService.AddRequest(
                current.Project, current.ProjectName, agent,
                said.Prompt, said.Title, Cwd: null, said.Priority,
                Estimate: null, Desktop: null,
                new BacklogSource(adapter.Kind, item.Ref, UrlOf(item.Url), current.Id),
                Model: model, Effort: effort, Kind: said.Kind));
            if (added == BacklogService.Outcome.Done) imported++;
            // The next pull brings the rest: they are still ready there.
            else if (added == BacklogService.Outcome.NotSaved) notSaved = _service.NotSavedText;
        }
        // A complete answer is the whole ready set: a queued item it no longer holds was taken or closed elsewhere.
        var gone = 0;
        if (notSaved is null && pull.Complete && pull.Items.Count <= MaxImportPerPull)
        {
            foreach (var i in _service.List().Where(i => i.SourceId == source.Id && i.IsWaiting
                         && i.Source?.Ref is { } r && !seen.Contains(r) && asked.GetValueOrDefault(i.Id) == i))
                if (_service.RemoveQueued(i.Id, $"no longer ready in {source.Kind}")) gone++;
                else notSaved ??= _service.Store.SaveError;
        }
        if (imported > 0 || gone > 0)
            ServerLog.Log($"backlog: source {source.Id} ({source.Kind}): {imported} imported, {gone} no longer ready");
        SetStatus(source.Id, s => s with { LastPullAt = Now, LastError = notSaved, Ready = pull.Items.Count, Imported = s.Imported + imported });
    }

    /// <summary>What a source says of a task, as an item holds it.</summary>
    private static SourceText SaidOf(SourceItem item) =>
        new(TitleOf(item), PromptOf(item), BacklogPriority.IsValid(item.Priority) ? item.Priority : BacklogPriority.Normal, TaskKinds.Told(item.Tags));

    private static string TitleOf(SourceItem item)
    {
        var line = string.Join(' ', (item.Title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        line = new string(line.Where(c => !char.IsControl(c)).ToArray());
        if (line.Length == 0) line = item.Ref;
        return line.Length <= BacklogNames.MaxTitleChars ? line : line[..(BacklogNames.MaxTitleChars - 1)].TrimEnd() + "…";
    }

    private static string PromptOf(SourceItem item)
    {
        var prompt = (item.Prompt ?? "").Replace("\0", "");
        if (string.IsNullOrWhiteSpace(prompt)) prompt = item.Title ?? item.Ref;
        return Cut(prompt, BacklogRpcHandler.MaxPromptChars);
    }

    /// <summary>
    /// At most <paramref name="max"/> characters, never half of one: half a character is saved as another one, and after a restart the
    /// text would look changed in its source.
    /// </summary>
    internal static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var end = Math.Max(0, max - 1);
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }

    private static string? UrlOf(string? url) =>
        url is { Length: > 0 and <= BacklogRpcHandler.MaxUrlChars } && Uri.TryCreate(url, UriKind.Absolute, out var u)
            && u.Scheme is "https" or "http" ? url : null;

    /// <summary>One sentence about a failed call, never an exception's internals.</summary>
    private static string WhyOf(Exception ex, string kind) => ex switch
    {
        SourceUnreachableException s => s.Message,
        OperationCanceledException => $"{kind} did not answer in time",
        _ => $"{kind} could not be asked ({ex.GetType().Name})",
    };

    private void SetStatus(string id, Func<BacklogSourceStatus, BacklogSourceStatus> change)
    {
        lock (_lock)
        {
            if (_service.Store.Source(id) is null) return;
            _status[id] = change(_status.GetValueOrDefault(id) ?? new BacklogSourceStatus());
        }
        Changed?.Invoke();
    }

    // ---- the claim, just before the start ---------------------------------------------------------------------------

    /// <summary><see cref="BacklogService.Claim"/>: takes the item's lease in its source, after capacity is booked.</summary>
    internal async Task<BacklogClaim> ClaimAsync(BacklogItem item, CancellationToken ct)
    {
        // What an earlier run of it still owed is not waited for by this one.
        lock (_lock) _endRetry.Remove(item.Id);
        if (item.SourceId is not { } id || item.Source?.Ref is not { } reference) return BacklogClaim.None;
        if (_service.Store.Source(id) is not { } source) return new BacklogClaim(null, Skip: "its source was removed");
        if (!_adapters.TryGetValue(source.Kind, out var adapter))
            return new BacklogClaim(null, Wait: $"source-unreachable: this build has no {source.Kind} adapter");
        // The item's last lease has the same holder: taken again while it is still being given back, it would be let go
        // under the agent it was taken for.
        lock (_lock)
        {
            if (_ending.ContainsKey(item.Id)) return new BacklogClaim(null, Wait: "source-busy: its last lease there is still being given back");
            // Not the lease the caller read: it may have been given back while the start waited for room.
            if (_service.Store.Get(item.Id) is { } now) item = item with { Lease = now.Lease };
        }
        var holder = HolderFor(item);
        // On record before it is asked for: a daemon that is stopped between the source's grant and its answer would leave the
        // work taken there, and this item, queued again, would not know that it is its own. Renewed at the slowest pace: no
        // renewal comes in between while the claim is under way.
        var recorded = _service.RecordClaim(item.Id, new BacklogLease(holder, null, null, RenewSeconds(TimeSpan.MaxValue), Now, null,
            BacklogLease.Held, "the claim is being made"));
        if (recorded == BacklogService.Outcome.NotSaved) return new BacklogClaim(null, NotSaved: true);
        if (recorded != BacklogService.Outcome.Done) return new BacklogClaim(null, Skip: "it was removed from the backlog");
        SourceClaim claim;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            claim = await adapter.ClaimAsync(source, reference, holder, item.Lease, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            claim = new SourceClaim.Unreachable(WhyOf(ex, source.Kind));
        }
        // The item goes with this answer, and with it all memory of a lease it still has: that is given back first.
        if (claim is SourceClaim.Taken && item.Lease is { IsHeld: true } old)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(CallTimeout);
                await adapter.ReleaseAsync(source, reference, old, "it cannot be worked now", cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                claim = new SourceClaim.Unreachable(WhyOf(ex, source.Kind));
            }
        }
        switch (claim)
        {
            case SourceClaim.Claimed c:
                ServerLog.Log($"backlog: claimed {source.Kind}:{reference} for {item.Id}");
                return new BacklogClaim(new BacklogLease(holder, c.Lease.Grant, c.Lease.ExpiresAt, RenewSeconds(c.Lease.RenewEvery),
                    Now, Now, BacklogLease.Held), Said: c.Item is { } now ? SaidOf(now) : null);
            case SourceClaim.Taken t:
                NotClaimed();
                SetStatus(id, s => s with { Skipped = s.Skipped + 1, LastSkip = $"{reference}: {t.Why}", LastSkipAt = Now });
                return new BacklogClaim(null, Skip: $"taken: {t.Why}");
            case SourceClaim.Unreachable u:
                ServerLog.Log($"backlog: claim of {source.Kind}:{reference} for {item.Id} could not be made: {u.Why}");
                // Perhaps granted: kept as held, so it is claimed again or given back, whatever becomes of this daemon.
                var perhaps = u.MayHoldUntil is { } until
                    ? new BacklogLease(holder, null, until, RenewSeconds(RenewTick), Now, null, BacklogLease.Held, "the claim was not answered")
                    : null;
                if (perhaps is null) NotClaimed();
                return new BacklogClaim(perhaps, Wait: $"source-unreachable: {u.Why}");
            default:
                NotClaimed();
                return new BacklogClaim(null, Wait: "source-unreachable: no answer");
        }

        // The item has again what it had before this claim: nothing, or a lease it still owes.
        void NotClaimed() => _service.UpdateLease(item.Id, _ => item.Lease);
    }

    /// <summary>A renewal period within reason: no shorter than one pass of the timer, at most ten minutes.</summary>
    private static int RenewSeconds(TimeSpan every) => (int)Math.Clamp(every.TotalSeconds, RenewTick.TotalSeconds, 600);

    private string? NoteFor(BacklogItem item)
    {
        var handIn = HandInNote(item);
        if (item.Lease is not { IsHeld: true } lease || item.SourceId is not { } id || item.Source?.Ref is not { } reference) return handIn;
        if (_service.Store.Source(id) is not { } source || !_adapters.TryGetValue(source.Kind, out var adapter)) return handIn;
        try
        {
            return adapter.StartNote(source, reference, lease) is { } note
                ? $"{note} {HandIn(item)} Given up, the task goes back to the tracker, however you exit."
                : handIn;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: {source.Kind} start note failed ({ex.GetType().Name})");
            return handIn;
        }
    }

    private static string HandInNote(BacklogItem item) => "\n\n---\n" + HandIn(item);

    private static string HandIn(BacklogItem item) =>
        "When you are done, say how it ended, as the last thing you do: " + BacklogService.HandInWays(item.Id)
        + " Exiting without a word does not count as solved.";

    // ---- renewal ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// One renewal pass: every held lease of a running item that is due is renewed, and that of one that ended without closing, whose task
    /// nobody else gets until somebody has said how it ended. A held lease of any other item that is not running is released, unless an agent
    /// may still be at work for it. Passes never overlap.
    /// </summary>
    public async Task RenewAsync(CancellationToken ct)
    {
        if (!await _renewing.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var now = Now;
            var due = new List<Task>();
            foreach (var item in _service.List())
            {
                if (ct.IsCancellationRequested) break;
                if (item.Lease is not { IsHeld: true } lease) continue;
                lock (_lock) if (_ending.ContainsKey(item.Id)) continue;
                if (!item.IsActive && !item.IsUnclosed)
                {
                    // An agent may be on that work: not renewed, for nobody would end that, and not given back by itself. It is
                    // still owed: the user's Retry or removal of the item settles it.
                    if (item.MayBeRunning) continue;
                    // A restart caught it starting, its end was missed, or its source could not be told: nothing runs under it.
                    lock (_lock) if (_endRetry.TryGetValue(item.Id, out var retry) && retry.Next > now) continue;
                    EndLease(item, false, "its run is not going on", ifNothingRuns: true, byItself: true);
                    continue;
                }
                var last = lease.RenewedAt ?? lease.ClaimedAt;
                // A lease from before this daemon may have ended with the last one's session, which leaves the task free to
                // anyone: it is asked for again on the first pass, not when it would have been due.
                if (last >= _startedAt && last + TimeSpan.FromSeconds(Math.Max(RenewTick.TotalSeconds, lease.RenewEverySeconds)) > now) continue;
                // Side by side: one source that does not answer must not let the other leases run out.
                due.Add(RenewUnlessEndingAsync(item.Id, ct));
            }
            await Task.WhenAll(due).ConfigureAwait(false);
        }
        finally { _renewing.Release(); }
    }

    /// <summary>
    /// Renews the item's lease unless it is being given back, or was: a renewal may take a lapsed lease again, and one after the
    /// end would leave the task held by nothing. An end that comes meanwhile waits for it (<see cref="EndLease"/>).
    /// </summary>
    private async Task RenewUnlessEndingAsync(string itemId, CancellationToken ct)
    {
        BacklogItem item;
        BacklogLease lease;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_ending.ContainsKey(itemId)) return;
            if (_service.Store.Get(itemId) is not { Lease: { IsHeld: true } held } now || !(now.IsActive || now.IsUnclosed)) return;
            (item, lease) = (now, held);
            _renewals[itemId] = done.Task;
        }
        try { await RenewOneAsync(item, lease, ct).ConfigureAwait(false); }
        finally
        {
            lock (_lock) _renewals.Remove(itemId);
            done.SetResult();
        }
    }

    private async Task RenewOneAsync(BacklogItem item, BacklogLease lease, CancellationToken ct)
    {
        if (item.SourceId is not { } id || item.Source?.Ref is not { } reference) return;
        if (_service.Store.Source(id) is not { } source || !_adapters.TryGetValue(source.Kind, out var adapter)) return;
        SourceRenewal renewal;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            renewal = await adapter.RenewAsync(source, reference, lease, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            renewal = new SourceRenewal.Unreachable(WhyOf(ex, source.Kind));
        }
        switch (renewal)
        {
            case SourceRenewal.Renewed r:
                _service.UpdateLease(item.Id, l => l is { IsHeld: true }
                    ? l with
                    {
                        Grant = r.Lease.Grant ?? l.Grant, ExpiresAt = r.Lease.ExpiresAt, RenewedAt = Now,
                        RenewEverySeconds = RenewSeconds(r.Lease.RenewEvery), Note = null,
                    }
                    : l);
                break;
            case SourceRenewal.Lost lost:
                ServerLog.Log($"backlog: {item.Id} lost its {source.Kind} lease on {reference}: {lost.Why}");
                _service.UpdateLease(item.Id, l => l is { IsHeld: true } ? l with { State = BacklogLease.Lost, Note = lost.Why } : l);
                break;
            case SourceRenewal.Unreachable u:
                // Kept as held: the next pass tries again, and the lease's own expiry is the backstop.
                ServerLog.Log($"backlog: renewing {item.Id}'s {source.Kind} lease could not be done: {u.Why}");
                _service.UpdateLease(item.Id, l => l is { IsHeld: true } ? l with { Note = $"renewal failed: {u.Why}" } : l);
                break;
        }
    }

    // ---- the end ----------------------------------------------------------------------------------------------------

    /// <summary><see cref="BacklogService.LeaseEnded"/>: completes or releases the work in its source, off the caller's thread.</summary>
    private void OnLeaseEnded(BacklogItem item, bool succeeded, string why) => EndLease(item, succeeded, why, ifNothingRuns: false);

    /// <param name="ifNothingRuns">The caller read the item a while ago: only if it still holds a lease with nothing running
    /// under it. An item is active before it is claimed, and a claim waits while <c>_ending</c> has it, so the lease of a
    /// start under way is never given back here.</param>
    /// <param name="byItself">Nobody asked for it: not when an agent may be on that work since the caller read the item.</param>
    /// <param name="removed">The item's source, when it is being removed: the store no longer has it when this runs.</param>
    /// <param name="leaves">The item leaves the backlog, under the service's lock (<see cref="BacklogService.LeaseLeaves"/>).
    /// Everybody else asks the store: an item that is gone took its lease with it, and one started again holds it anew.</param>
    private void EndLease(BacklogItem item, bool succeeded, string why, bool ifNothingRuns,
        BacklogSourceConfig? removed = null, bool byItself = false, bool leaves = false)
    {
        Task renewal;
        BacklogSourceConfig? source;
        lock (_lock)
        {
            if (ifNothingRuns)
            {
                if (_service.Store.Get(item.Id) is not { IsActive: false, Lease.IsHeld: true } now || byItself && now.MayBeRunning) return;
                item = now;
                // Its end is known here a moment before it is reported: work that succeeded is completed, not put back.
                succeeded = now.Succeeded;
                why = now.Reason is { Length: > 0 } reason ? reason : now.ExitCode is { } code and not 0 ? $"the agent exited with {code}" : why;
            }
            else if (!leaves && _service.Store.Get(item.Id) is not { IsActive: false, Lease.IsHeld: true }) return;
            // Taken out of the backlog after a good end its source was not told of yet: still work that is done.
            succeeded |= item.Succeeded;
            // The lease stays marked held, so the renewal pass of whoever serves next gives it back.
            if (_frozen) return;
            if (!_ending.TryAdd(item.Id, null))
            {
                if (leaves || removed is not null) _ending[item.Id] = item;
                return;
            }
            // Now: it may be removed as well before the source is told.
            source = removed ?? (item.SourceId is { } id ? _service.Store.Source(id) : null);
            renewal = _renewals.GetValueOrDefault(item.Id) ?? Task.CompletedTask;
        }
        var task = Task.Run(async () =>
        {
            var ending = true;
            try
            {
                await renewal.ConfigureAwait(false);
                // The lease as that renewal left it; an item already taken out of the backlog has only the one it went with.
                if (_service.Store.Get(item.Id) is { } now && removed is null)
                {
                    if (now.Lease is not { IsHeld: true }) return;
                    item = item with { Lease = now.Lease };
                }
                if (await EndAsync(item, succeeded, why, source, again: removed is null).ConfigureAwait(false)) return;
                lock (_lock)
                    if (_ending[item.Id] is null)
                    {
                        // In this step: a removal after it asks by itself, and what it asks for is not ended below.
                        ending = !_ending.Remove(item.Id);
                        return;
                    }
                await EndAsync(item, succeeded, why, source, again: false).ConfigureAwait(false);
            }
            catch (Exception ex) { ServerLog.Log($"backlog: ending {item.Id}'s lease failed ({ex.GetType().Name})"); }
            finally
            {
                if (ending) lock (_lock) _ending.Remove(item.Id);
            }
        });
        lock (_endings)
        {
            _endings.RemoveAll(t => t.IsCompleted);
            _endings.Add(task);
        }
    }

    /// <summary>False when the source could not be told.</summary>
    /// <param name="again">A renewal pass may tell it later.</param>
    private async Task<bool> EndAsync(BacklogItem item, bool succeeded, string why, BacklogSourceConfig? source, bool again)
    {
        var completes = succeeded && _service.BeginCompleting(item.Id);
        BacklogItem? left;
        // After that: one taken out before it has left by now, with what was said of it until then.
        lock (_lock) left = _ending.GetValueOrDefault(item.Id);
        if (completes && left is { Succeeded: false })
        {
            _service.CompletingOver(item.Id);
            completes = false;
        }
        if ((_service.Store.Get(item.Id) ?? left ?? item).Unsolved) why = BacklogService.EndedUnsolved;
        else if (succeeded && !completes) why = "it is to be tried again";
        succeeded = completes;
        try { return await TellEndAsync(item, succeeded, why, source, again).ConfigureAwait(false); }
        finally { if (succeeded) _service.CompletingOver(item.Id); }
    }

    private async Task<bool> TellEndAsync(BacklogItem item, bool succeeded, string why, BacklogSourceConfig? source, bool again)
    {
        if (item.Lease is not { } lease || item.Source?.Ref is not { } reference) return true;
        var told = false;
        string state = succeeded ? BacklogLease.Completed : BacklogLease.Released;
        string note;
        if (source is null || !_adapters.TryGetValue(source.Kind, out var adapter))
        {
            state = BacklogLease.Released;
            note = "its source is gone; the lease lapses on its own";
        }
        else
        {
            try
            {
                using var cts = new CancellationTokenSource(CallTimeout);
                note = succeeded
                    ? await adapter.CompleteAsync(source, reference, lease, cts.Token).ConfigureAwait(false)
                    : await adapter.ReleaseAsync(source, reference, lease, why, cts.Token).ConfigureAwait(false);
                told = true;
                ServerLog.Log($"backlog: {item.Id}'s {source.Kind} task {reference} {(succeeded ? "completed" : "released")}: {note}");
            }
            catch (Exception ex)
            {
                var what = WhyOf(ex, source.Kind);
                if (again && EndAgainLater(item.Id))
                {
                    // Still held: a renewal pass ends it again. Until then the source shows the work as under way.
                    ServerLog.Log($"backlog: {item.Id}'s {source.Kind} task {reference} could not be {(succeeded ? "completed" : "released")} yet: {what}");
                    _service.UpdateLease(item.Id, l => l is { IsHeld: true }
                        ? l with { Note = $"the run is over; {source.Kind} is told again soon ({what})" } : l);
                    return false;
                }
                // Expiry is the backstop: the source lets the lease go on its own.
                state = BacklogLease.Released;
                note = $"could not be given back ({what}); the lease lapses on its own";
                ServerLog.Log($"backlog: {item.Id}'s {source.Kind} lease on {reference}: {note}");
            }
        }
        lock (_lock) _endRetry.Remove(item.Id);
        _service.UpdateLease(item.Id, l => l is null ? null : l with { State = state, Note = note });
        return told;
    }

    /// <summary>Plans the next try at ending the item's lease; false when there is none: the item was removed, or its run ended too long ago (counted from this daemon's start for one that ended before).</summary>
    private bool EndAgainLater(string itemId)
    {
        var now = Now;
        if (_service.Store.Get(itemId) is not { IsActive: false } item) return false;
        var since = item.EndedAt is not { } ended ? now : ended > _startedAt ? ended : _startedAt;
        if (now - since >= EndRetryFor) return false;
        lock (_lock)
        {
            var wait = _endRetry.TryGetValue(itemId, out var before) ? before.Wait * 2 : EndRetryFirst;
            if (wait > EndRetryMax) wait = EndRetryMax;
            _endRetry[itemId] = (now + wait, wait);
        }
        return true;
    }

    // ---- a live upgrade ---------------------------------------------------------------------------------------------

    private bool _frozen;
    private bool _holdsPulling;
    private bool _holdsRenewing;
    private CancellationTokenSource _freeze = new();

    /// <summary>
    /// Stops asking the sources and writing what they say, as <see cref="BacklogService.FreezeAsync"/>: a pull or a renewal under
    /// way is called off (the next pass repeats it), a lease being given back is waited for. False when that took longer
    /// than <paramref name="bound"/>; the loops go on then.
    /// </summary>
    internal async Task<bool> FreezeAsync(TimeSpan bound)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan Left() => bound > waited.Elapsed ? bound - waited.Elapsed : TimeSpan.Zero;
        CancellationTokenSource freeze;
        lock (_lock)
        {
            _frozen = true;
            freeze = _freeze;
        }
        freeze.Cancel();
        if (await _pulling.WaitAsync(Left()).ConfigureAwait(false))
        {
            lock (_lock) _holdsPulling = true;
            if (await _renewing.WaitAsync(Left()).ConfigureAwait(false))
            {
                lock (_lock) _holdsRenewing = true;
                if (await BacklogService.EndsWithinAsync(EndingsSettled(), Left()).ConfigureAwait(false)) return true;
            }
        }
        Thaw();
        return false;
    }

    /// <summary>As <see cref="BacklogService.Hold"/>: nothing is asked of a source until this daemon has the terminals.</summary>
    internal void Hold()
    {
        lock (_lock)
        {
            if (!_pulling.Wait(0)) throw new InvalidOperationException("the backlog's sources were being asked already");
            _frozen = _holdsPulling = true;
            if (!_renewing.Wait(0)) throw new InvalidOperationException("the backlog's leases were being renewed already");
            _holdsRenewing = true;
        }
        _freeze.Cancel();
    }

    private bool _givenUp;

    /// <summary>As <see cref="BacklogService.GiveUp"/>: another server asks the sources from now on, renews the leases and gives them back.</summary>
    internal void GiveUp()
    {
        CancellationTokenSource freeze;
        lock (_lock)
        {
            _frozen = _givenUp = true;
            freeze = _freeze;
        }
        freeze.Cancel();
    }

    internal void Thaw()
    {
        lock (_lock)
        {
            if (!_frozen || _givenUp) return;
            _frozen = false;
            _freeze = new CancellationTokenSource();
            if (_holdsPulling) _pulling.Release();
            if (_holdsRenewing) _renewing.Release();
            _holdsPulling = _holdsRenewing = false;
        }
    }

    /// <summary>Waits, at most <paramref name="bound"/>, for the leases being given back.</summary>
    internal Task<bool> SettledAsync(TimeSpan bound) => BacklogService.EndsWithinAsync(EndingsSettled(), bound);

    /// <summary>Every complete/release started so far has finished.</summary>
    internal Task EndingsSettled()
    {
        lock (_endings) return Task.WhenAll(_endings.ToArray());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _pullTimer?.Dispose();
        _renewTimer?.Dispose();
        foreach (var a in _adapters.Values.OfType<IDisposable>())
        {
            try { a.Dispose(); } catch (Exception ex) { ServerLog.Log($"backlog: disposing a source adapter failed ({ex.GetType().Name})"); }
        }
    }
}
