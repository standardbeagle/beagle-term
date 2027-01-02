using BeagleTerm.Formatting;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What one start attempt came to.</summary>
/// <param name="ProcessId">The terminal, when it started.</param>
/// <param name="Reason">Why it did not: a short code and sentence (<c>spawn-failed: …</c>).</param>
/// <param name="Wait">
/// Set when the start could not even be tried for a reason that is not the item's (no session manager on this host to
/// start it in): the item stays queued, the attempt is not counted, and the backlog says what it is waiting for.
/// </param>
/// <param name="Final">The item can never start as it is (its project has no folder here): fail it at once.</param>
/// <param name="Skipped">Its source gave the work to someone else: the item leaves the backlog, quietly.</param>
/// <param name="RetryIn">Its source could not be asked: it stays queued, uncounted, and is tried again after this.</param>
internal sealed record BacklogStartResult(string? ProcessId, string? Reason, string? Wait = null, bool Final = false,
    bool Skipped = false, TimeSpan? RetryIn = null, bool MayBeRunning = false)
{
    /// <summary>
    /// Nobody can tell whether the agent runs. It is never started again by itself, which could put a second one at the same
    /// work, and its worktree is left alone.
    /// </summary>
    public static BacklogStartResult Unsure(string reason) => new(null, reason, Final: true, MayBeRunning: true);
    public static BacklogStartResult Started(string processId) => new(processId, null);
    public static BacklogStartResult Failed(string reason, bool final = false) => new(null, reason, Final: final);
    public static BacklogStartResult Waiting(string wait, string text) => new(null, text, wait);
}

/// <summary>
/// What the source of an item said just before it started (DESIGN.md §8): go, with the lease it took (null for an item
/// no adapter imported); skip it, someone else has the work; or wait, the source could not be asked
/// (<paramref name="NotSaved"/>: it was not asked, because the claim could not be put on record first).
/// <paramref name="Said"/> is the task as it was read under that lease.
/// </summary>
internal sealed record BacklogClaim(BacklogLease? Lease, string? Skip = null, string? Wait = null, bool NotSaved = false, SourceText? Said = null)
{
    public static readonly BacklogClaim None = new(Lease: null);
}

/// <summary>
/// The backlog and its admission loop (docs/design/backlog/DESIGN.md). The daemon owns it; the window, bctl and
/// the MCP tools pass facts and draw the answer.
///
/// <list type="bullet">
/// <item><b>Admission.</b> On every tick (<see cref="TickInterval"/>, and at once on <see cref="Nudge"/>): while fewer
/// than <see cref="MaxRunning"/> items hold a slot (<see cref="HoldsSlot"/>), take <see cref="BacklogOrder.Next"/>, ask the capacity
/// provider for room, book it, and start the item as a terminal. One start at a time.</item>
/// <item><b>Slots.</b> An item holds its slot from its start until its terminal ends, or until its agent has been done
/// for <see cref="IdleGrace"/>, or has only waited a while for something that uses nothing here
/// (<see cref="BacklogSlotRule"/>). Its terminal is never closed for that, and it holds a slot again as soon as it works
/// again: nothing that runs is stopped, new starts wait. An idle agent the daemon cannot vouch for keeps its slot until
/// its work is on main or was given up, and the wait of the next item names it.</item>
/// <item><b>Pause.</b> Global or per project: nothing new starts there; what runs goes on.</item>
/// <item><b>A failed start</b> returns to the queue with its reason and is not tried again for
/// <see cref="RetryBackoff"/> × attempts; after <see cref="MaxAttempts"/> it is <c>failed</c> until the user retries it.
/// A start that could not be tried (no session here) is not an attempt.</item>
/// <item><b>Restart.</b> An item caught <c>starting</c> by a restart is queued again, unless its terminal was opening: that
/// one counts as running. One <c>running</c> under a daemon that is gone, whose terminal no live process answers for after
/// <see cref="AdoptionGrace"/> (a live upgrade hands terminals over), is <c>finished</c> with reason <c>interrupted</c> —
/// never re-run on its own, since it may have done half its work.</item>
/// </list>
/// </summary>
internal sealed partial class BacklogService : IDisposable
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan AdoptionGrace = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan AcquireTimeout = TimeSpan.FromMinutes(2);
    internal const int MaxAttempts = 3;
    internal const int MaxQueued = 1000;
    /// <summary>Ended items kept for the user to read or retry; past this the oldest ended one goes (logged).</summary>
    internal const int MaxEnded = 200;
    /// <summary>The most without a set number where nothing can tell the machine's room (<see cref="MaxRunning"/>).</summary>
    internal const int DefaultMaxRunning = 2;
    /// <summary>How long an agent is done before its slot goes to the next item: a follow-up typed at once keeps it.</summary>
    internal static readonly TimeSpan IdleGrace = TimeSpan.FromMinutes(2);

    private readonly BacklogStore _store;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _tick = new(1, 1);
    private readonly Dictionary<string, DateTime> _lastStart = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sentWaits = new(StringComparer.Ordinal);
    private readonly DateTime _bornAt;
    private ITimer? _timer;
    private (string Wait, string? Text)? _blocked;
    private bool _blockedUntold;
    /// <summary>The <see cref="BacklogStore.SaveError"/> subscribers were last told of.</summary>
    private string? _toldSaveError;
    /// <summary>
    /// How long each running item's agent has waited for the user, and since when it does now. Only of items this daemon
    /// started: of one handed over, the wait before that is not known.
    /// </summary>
    private readonly Dictionary<string, (TimeSpan Total, DateTime? Since)> _asked = new(StringComparer.Ordinal);
    /// <summary>How many held a slot and how many were finished, as subscribers were last told.</summary>
    private (int Running, int Finished) _toldCounts;
    private int _disposed;

    /// <param name="plansFirst">Nothing starts without a plan that fits (BacklogService.Ready.cs). Off, a new item is in line at once.</param>
    /// <param name="owner">This process, for the items it runs.</param>
    /// <param name="ownerLives">Whether the process of another daemon still runs; one that cannot be told does.</param>
    public BacklogService(BacklogStore store, TimeProvider? time = null, int? maxRunning = null, bool plansFirst = false,
        BacklogOwner? owner = null, Func<BacklogOwner, bool>? ownerLives = null)
    {
        _store = store;
        _owner = owner;
        _ownerLives = ownerLives ?? BacklogOwner.Lives;
        PlansFirst = plansFirst;
        _time = time ?? TimeProvider.System;
        _bornAt = Now;
        if (maxRunning is { } most) MaxRunning = most;
        RequeueInterrupted();
    }

    /// <summary>
    /// A start a restart interrupted: one that had not come to its terminal is queued again, and it was no try. One that had may have an agent at
    /// work (what became of it could not be saved, say), so it is running until <see cref="Reconcile"/> finds its terminal gone.
    /// One that another daemon is starting, which still lives, is that one's.
    /// </summary>
    private IReadOnlyList<BacklogItem> RequeueInterrupted()
    {
        if (_displaced) return [];
        var interrupted = CutOff(_store.List().Where(i => i.State == BacklogStates.Starting && !(IsOthers(i) && LivesElsewhere(i))))
            .Concat(ToWeigh(_store.List())).ToArray();
        if (interrupted.Length > 0) _store.Put(interrupted);
        return interrupted;
    }

    private IEnumerable<BacklogItem> CutOff(IEnumerable<BacklogItem> starting) => starting
            .Select(i => i.ProcessId is not null
                ? i with { State = BacklogStates.Running, Reason = null }
                : i with { State = NewState, Attempts = Math.Max(0, i.Attempts - 1), Reason = "interrupted: the session server restarted while it was starting" })
            .Select(i => i.IsWaiting ? i.Unpicked() : i);

    // ---- another session server on the same file (tests/Statewalk/models/backlog-displaced.kdl) -----------------------

    private readonly BacklogOwner? _owner;
    private readonly Func<BacklogOwner, bool> _ownerLives;
    private volatile bool _displaced;
    /// <summary>Other daemons seen alive with an item of theirs, and when each was found gone: its terminals may be taken over then. Only the tick uses them.</summary>
    private readonly HashSet<string> _seenAlive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _goneAt = new(StringComparer.Ordinal);

    internal const string AnotherServesText = "Another session server on this host runs the backlog now";

    /// <summary>Another server serves this one's path (<see cref="GiveUp"/>).</summary>
    internal bool IsDisplaced => _displaced;

    /// <summary>
    /// Another server serves this one's path, and the backlog is its from now on. Nothing starts, is planned or is cleaned up here any
    /// more, and no change is taken. A start whose terminal is on record goes on and stays this server's; one before that is put
    /// back. What becomes of the items that run here is still written, and nothing else is.
    /// </summary>
    internal void GiveUp()
    {
        lock (_gate)
        {
            if (_displaced) return;
            _displaced = true;
            _store.GiveUp();
            SetBlocked(BacklogWaits.NoSession, AnotherServesText);
        }
        CancellationTokenSource freeze;
        lock (_cleanups) freeze = _freeze;
        freeze.Cancel();
        Main?.Fetching.EndAll();
        Nudge();
    }

    /// <summary>Another daemon is on its record, and its terminal is not here.</summary>
    private bool IsOthers(BacklogItem i) => i.DaemonInstanceId is { } daemon && daemon != InstanceId && !(i.ProcessId is { } pid && IsLive(pid));

    private bool LivesElsewhere(BacklogItem i) => i.Owner is { } owner && _ownerLives(owner);

    /// <summary>
    /// Takes over what other daemons wrote about the items they run, and finishes here what one that ended there left to do. Returns the
    /// daemons whose items are to be left alone: they live. Null when the file could not be read: nothing is known of any.
    /// </summary>
    private HashSet<string>? FollowOthers(DateTime now)
    {
        if (_displaced) return [];
        var items = _store.List();
        var others = items.Where(i => i.IsActive && IsOthers(i)).ToList();
        // One that lost its path to this server may have started more since this one read the file, until it noticed.
        var asked = now - _bornAt < AdoptionGrace ? items : others;
        if (asked.Count == 0) return [];
        // Asked before the file is read: one that has gone writes no more, so what is read after that is its last word.
        var living = others.Where(LivesElsewhere).Select(i => i.DaemonInstanceId!).ToHashSet(StringComparer.Ordinal);
        foreach (var daemon in others.Select(i => i.DaemonInstanceId!).Distinct(StringComparer.Ordinal))
            if (living.Contains(daemon)) _seenAlive.Add(daemon);
            else if (_seenAlive.Remove(daemon)) _goneAt[daemon] = now;
        var changed = new List<BacklogItem>();
        var removed = new List<string>();
        lock (_gate)
        {
            if (_store.TakeRuns(asked.Select(i => i.Id)) is not { } news) return null;
            foreach (var (was, item) in news)
            {
                if (item is not { } one)
                {
                    removed.Add(was.Id);
                    continue;
                }
                if (one.State == BacklogStates.Finished)
                {
                    var judged = BacklogClosingWord.AtEnd(one, one with { Landing = LandingAtEnd(one) }, AskedAtEnd(was), Now);
                    if (judged != one) _store.Put(one = judged);
                    if (one is { Succeeded: true, EndedAt: { } end }) AgentFinished(one, end);
                }
                changed.Add(one);
            }
            var cutOff = CutOff(others.Where(i => !living.Contains(i.DaemonInstanceId!)).Select(i => _store.Get(i.Id)).OfType<BacklogItem>()
                .Where(i => i.State == BacklogStates.Starting)).ToArray();
            if (cutOff.Length > 0) _store.Put(cutOff);
            changed.RemoveAll(c => cutOff.Any(i => i.Id == c.Id));
            changed.AddRange(cutOff);
        }
        foreach (var id in removed) Removed?.Invoke(id);
        foreach (var i in changed)
        {
            Changed?.Invoke(i);
            if (i.IsActive) continue;
            CleanUpWorktree(i);
            if (!i.MayBeRunning) EndLeaseUnlessUnclosed(i, i.Reason ?? (i.ExitCode is { } c ? $"the agent exited with {c}" : "the agent's terminal ended"));
        }
        if (changed.Any(i => !i.IsActive)) TrimEnded();
        return living;
    }

    /// <summary>
    /// The host's settings were changed (<see cref="SettingsFile"/>). What runs goes on to its end, also when there are more of them than
    /// may be now, and a start under way ends as it began. With plans switched on what waits is planned first; off, it is in line.
    /// </summary>
    internal void Configure(BacklogSettings settings)
    {
        lock (_gate) (PlansFirst, _limitSet) = (settings.PlansFirst, settings.MaxRunning);
        if (Branches is { } ledger) ledger.Quiet = settings.LeftoverAfter;
        // While another daemon takes over, that one weighs what it finds in the file.
        if (!IsFrozen && !_unread) Settle();
        StateChanged?.Invoke();
        Nudge();
        LookSoon();
        RoomChanged?.Invoke();
    }

    /// <summary>The file the settings are in, for whoever changes one or says what is wrong with it; null on a backlog without one (tests).</summary>
    internal Settings.SettingsFile<BacklogSettings>? SettingsFile { get; init; }

    /// <summary>Puts another limit into the host's file, which counts at once. Null, or why it can't be saved.</summary>
    internal string? SetMaxRunning(int most) =>
        _displaced ? AnotherServesText
        : SettingsFile is not { } file ? "This backlog has no settings file"
        : file.Write(BacklogSettings.MaxRunningName, most.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public BacklogStore Store => _store;

    /// <summary>Who decides room; null: only <see cref="MaxRunning"/>.</summary>
    public IBacklogCapacity? Capacity { get; set; }

    /// <summary>Starts an item's terminal. Unset: nothing starts (a daemon not wired for it).</summary>
    public Func<BacklogItem, string, string, CancellationToken, Task<BacklogStartResult>>? Start { get; set; }

    /// <summary>A project's checkout on this host (<c>ProjectRegistry.RootOf</c>), for an item that names no folder.</summary>
    public Func<string, string?> ProjectRoot { get; set; } = _ => null;

    /// <summary>
    /// The folder of every agent running on this host, whoever started it: a terminal's, a <c>/claude</c> or <c>/acp</c>
    /// chat's, a thread's. No item starts in the working tree of one of them.
    /// </summary>
    public Func<IEnumerable<string>> AgentFolders { get; set; } = () => [];

    /// <summary>Whether an agy in this folder can be given its rules (<see cref="AgyAutoRules.CanBeKept"/>); otherwise it asks each time.</summary>
    internal Func<string, bool> CanKeepAgyRules { get; set; } = _ => true;

    /// <summary>Makes and cleans up the worktrees concurrent items of one project get; null: every item runs in its checkout.</summary>
    public IBacklogWorktrees? Worktrees { get; set; }

    private readonly List<Task> _cleanups = [];
    /// <summary>Items whose worktree is being cleaned up; under <see cref="_cleanups"/>.</summary>
    private readonly HashSet<string> _cleaning = new(StringComparer.Ordinal);

    /// <summary>Test seam: every worktree cleanup started so far has finished.</summary>
    internal Task CleanupsSettled()
    {
        lock (_cleanups) return Task.WhenAll(_cleanups.ToArray());
    }

    /// <summary>
    /// Claims an item in its source just before it starts (<see cref="BacklogSources.ClaimAsync"/>); unset or
    /// <see cref="BacklogClaim.None"/>: the item has no source to claim in.
    /// </summary>
    public Func<BacklogItem, CancellationToken, Task<BacklogClaim>>? Claim { get; set; }

    /// <summary>
    /// An item holding a lease in its source ended (outside the lock): <c>true</c> when its run succeeded (the work is
    /// completed), <c>false</c> when it failed or was interrupted (the work is released), with why. The item may have been
    /// removed or started again by the time this is told.
    /// </summary>
    public Action<BacklogItem, bool, string>? LeaseEnded { get; set; }

    /// <summary>
    /// An item holding a lease leaves the backlog, with why: from here on only this copy knows of the lease. Under <c>_gate</c>,
    /// which <see cref="UpdateLease"/> takes: a lease the item still holds here has not been given back, or is just being.
    /// </summary>
    public Action<BacklogItem, string>? LeaseLeaves { get; set; }

    /// <summary>Text appended to an item's first prompt as it starts (its source's note about the lease); never stored.</summary>
    public Func<BacklogItem, string?> StartNote { get; set; } = _ => null;

    /// <summary>An item's agent is finished (<see cref="AgentFinished"/>), by its id. Called under the lock: it only takes note.</summary>
    public Action<string>? AgentIsFinished { get; set; }

    /// <summary>
    /// These imports leave the backlog unfinished: the sources as they are to be kept, so that none brings them back. Saved with
    /// the removal, or neither is. Under <c>_gate</c>: it may only read the store.
    /// </summary>
    public Func<IReadOnlyList<BacklogItem>, IReadOnlyList<BacklogSourceConfig>>? Dismissed { get; set; }

    /// <summary>How long an item whose source could not be asked waits before it is tried again.</summary>
    internal static readonly TimeSpan SourceRetry = TimeSpan.FromSeconds(30);

    /// <summary>When an item whose folder is taken, and cannot be copied, is tried again.</summary>
    internal static readonly TimeSpan FolderRetry = TimeSpan.FromSeconds(30);

    internal const string FolderTakenText = "Another agent works in this folder. It is not in git, so there is no copy to work in";
    internal const string BranchFolderTakenText = "The agent that left this branch still has its terminal open. Close it, or have it finish the work";

    /// <summary>Whether this host has a session to start a terminal in (the start would answer no-session otherwise).</summary>
    public Func<bool> HasSession { get; set; } = () => true;

    /// <summary>
    /// Whether this server has begun to end. It takes its terminals down with it, so an agent started then is killed at its
    /// start and its item is over. What ends is still recorded.
    /// </summary>
    public Func<bool> ServerEnds { get; set; } = () => false;

    internal const string ServerEndsText = "Waiting for the session server, which is stopping";

    internal const string NoSessionText = "Waiting for a session on this host (open BeagleTerm)";

    /// <summary>Whether a terminal is alive on this daemon, or has ended and <see cref="OnExited(string, int?)"/> is still to be told of it.</summary>
    public Func<string, bool> IsLive { get; set; } = _ => false;

    /// <summary>A running terminal's activity in the shared vocabulary (<c>working</c>, <c>needs-input</c>, <c>ready</c>).</summary>
    public Func<string, string?> ActivityOf { get; set; } = _ => null;

    /// <summary>Why it is there: what a terminal waiting on the user asks (<see cref="ActivityWhy"/>, the one rule).</summary>
    public Func<string, ActivityWhy.Why?> WhyOf { get; set; } = _ => null;

    /// <summary>This daemon process (<see cref="SessionServer.InstanceId"/>).</summary>
    public string InstanceId { get => _store.InstanceId; set => _store.InstanceId = value; }

    public string Host { get; set; } = Environment.MachineName.ToLowerInvariant();

    /// <summary>An item was added or changed (outside the lock).</summary>
    public Action<BacklogItem>? Changed { get; set; }

    /// <summary>The backlog was looked at once more: what follows it brings itself in line.</summary>
    internal Action? Looked { get; set; }

    /// <summary>An item was removed (outside the lock).</summary>
    public Action<string>? Removed { get; set; }

    /// <summary>What was attached to the items; null on a service wired without it (tests).</summary>
    internal BacklogFiles? Files { get; init; }

    /// <summary>This daemon took an item out (outside the lock): its files go with it, and whoever listens is told.</summary>
    /// <param name="hadAgent">One was started for it, or may have been: that may run on without it, or be resumed later, and was told where the files are.</param>
    private void Gone(string id, bool hadAgent = false)
    {
        // Not while the file may still have the item: it would come back without them.
        if (_store.SaveError is null) Files?.Drop(id, inUse: hadAgent);
        Removed?.Invoke(id);
    }

    /// <summary>Clears away files whose item is gone. Only by a daemon that knows which items there are.</summary>
    internal void SweepFiles()
    {
        if (_displaced || _unread || !_store.IsPersistent) return;
        Files?.Sweep(id => _store.Get(id) is not null);
    }

    /// <summary>The pause switches, the cap or the capacity answer changed (outside the lock).</summary>
    public Action? StateChanged { get; set; }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---- the loop ---------------------------------------------------------------------------------------------

    public void StartLoop()
    {
        _timer ??= _time.CreateTimer(_ => Nudge(), null, TimeSpan.FromSeconds(1), TickInterval);
        _lookTimer ??= _time.CreateTimer(CallbackGuard.ForTimer("backlog plan look", m => ServerLog.Log(m), () => LookSoon("the timer"), _time), null, TimeSpan.FromSeconds(5), BacklogMain.FetchEvery);
        StartFollowing();
    }

    /// <summary>Whether a change runs a tick at once. Tests turn it off and drive <see cref="TickAsync"/> themselves.</summary>
    internal bool NudgeOnChange { get; set; } = true;

    /// <summary>Runs a tick soon, on the thread pool. Never throws.</summary>
    public void Nudge()
    {
        if (Volatile.Read(ref _disposed) != 0 || !NudgeOnChange) return;
        _ = Task.Run(async () =>
        {
            try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"backlog: tick failed ({ex.GetType().Name}: {ex.Message})"); }
        });
    }

    /// <summary>One pass: reconcile what runs, then start what fits. Ticks never overlap; a tick asked for during one is skipped.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        // Whoever is at it already may be waiting for the file: a tick does not queue up behind it.
        if (_unread && Monitor.TryEnter(_resuming))
            try { if (_unread) Resume(_beforeLoop); }
            finally { Monitor.Exit(_resuming); }
        if (!await _tick.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            RetrySaving();
            Reconcile();
            if (_displaced)
            {
                RefreshSlots();
                lock (_gate) SetBlocked(BacklogWaits.NoSession, AnotherServesText);
            }
            else if (_store.SaveError is { } notSaved)
            {
                // Just tried: no start is tried on top, which could wait for the file (another program holds it) once more.
                RefreshSlots();
                lock (_gate) SetBlocked(BacklogWaits.NotSaved, notSaved);
            }
            else
            {
                Settle();
                await LookAtAccountsAsync(ct).ConfigureAwait(false);
                // Read again before every start: an agent that went back to work meanwhile holds its slot again.
                do
                {
                    RefreshSlots();
                    await LookAtAgentsAsync(ct).ConfigureAwait(false);
                }
                while (!ct.IsCancellationRequested && !IsFrozen && await TryStartNextAsync(ct).ConfigureAwait(false));
            }
            BroadcastWaits();
            Looked?.Invoke();
            CloseFinishedSoon();
        }
        finally { _tick.Release(); }
    }

    /// <summary>
    /// What the file did not take is offered to it again, and a file that could not be opened is opened again; then the backlog
    /// goes on from what it says. Nothing was started or accepted meanwhile (<see cref="BacklogStore.Commit"/>).
    /// </summary>
    private void RetrySaving()
    {
        if (_frozen) return;
        if (_store.IsPersistent || _displaced) _store.Flush(); // also without an error: it notices a file that has gone missing
        else if (_store.SaveError is not null) TakeUpFile(keepUnsaved: true);
    }

    /// <summary>Takes the file's rows, and tells what changed by it. Without them nothing is decided: false.</summary>
    private bool TakeUpFile(bool keepUnsaved)
    {
        bool read;
        IReadOnlyList<BacklogItem> changed, requeued;
        IReadOnlyList<string> gone;
        lock (_gate)
        {
            (changed, gone) = _store.Reload(keepUnsaved);
            read = _store.IsPersistent || _store.SaveError is null;
            requeued = read ? RequeueInterrupted() : [];
        }
        foreach (var id in gone) Removed?.Invoke(id);
        foreach (var i in changed.Where(c => requeued.All(r => r.Id != c.Id)).Concat(requeued)) Changed?.Invoke(i);
        if (read) StateChanged?.Invoke();
        return read;
    }

    /// <summary>Why a change was refused as <see cref="Outcome.NotSaved"/>, for whoever asked for it.</summary>
    public string NotSavedText => _displaced ? AnotherServesText : _store.SaveError ?? "Can't save the backlog at the moment";

    // ---- a live upgrade (docs/design/live-upgrade.md §5.6) ------------------------------------------------------------

    private volatile bool _frozen;
    private volatile bool _held;
    private bool _holdsTick;
    /// <summary>This daemon has the terminals, but not yet what the other one wrote: its loop still waits for that.</summary>
    private volatile bool _unread;

    /// <summary>It answers, but could not yet read what the daemon before it wrote, and has nothing to hand over.</summary>
    internal bool IsUnread => _unread;

    /// <summary>Not while the queue is another daemon's, or its file could not be read: an item that is not known then is not gone.</summary>
    internal bool IsServing => !IsFrozen && !IsUnread && (Store.IsPersistent || Store.SaveError is null);

    private Action? _beforeLoop;
    private TaskCompletionSource _serving = Served();

    private static TaskCompletionSource Served()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }

    private CancellationTokenSource _freeze = new();

    /// <summary>A hand-over is under way, or another server has the backlog: nothing starts here, and nothing is cleaned up here.</summary>
    internal bool IsFrozen => _frozen || _displaced;

    private CancellationToken FreezeToken { get { lock (_cleanups) return _freeze.Token; } }

    /// <summary>
    /// Stops the loop, so that what the file says is what the next daemon finds: a start under way is finished first
    /// (one that only waits for room gives up its place), and so is a cleanup. False when they did not end within
    /// <paramref name="bound"/>; the loop goes on then. Whoever hands over saves the store after it. An item that ends while
    /// frozen is still recorded, and the rest of its end is done by whoever serves next (<see cref="ResumeAfterHandover"/>).
    /// </summary>
    internal async Task<bool> FreezeAsync(TimeSpan bound)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        CancellationTokenSource freeze;
        lock (_cleanups)
        {
            // It has not read what it would hand over, and calling this off would start its loop.
            if (_held) return false;
            _frozen = true;
            freeze = _freeze;
        }
        freeze.Cancel();
        // The next daemon fetches for itself.
        Main?.Fetching.EndAll();
        if (await _tick.WaitAsync(bound).ConfigureAwait(false))
        {
            lock (_cleanups) _holdsTick = true;
            if (await EndsWithinAsync(CleanupsSettled(), bound - waited.Elapsed).ConfigureAwait(false))
            {
                // What was still finishing may have begun another.
                Main?.Fetching.EndAll();
                return true;
            }
        }
        Thaw();
        return false;
    }

    /// <summary>
    /// The other side of <see cref="FreezeAsync"/>, before this daemon's loop has ever run: nothing starts until it has the
    /// terminals. What it holds is what it read at its start, so none of it is written, and the file is right about all of it.
    /// </summary>
    internal void Hold()
    {
        lock (_cleanups)
        {
            _frozen = _held = true;
            _serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        lock (_gate) _queueIsOld = true;
        if (!_tick.Wait(0)) throw new InvalidOperationException("the backlog was running already");
        lock (_cleanups) _holdsTick = true;
    }

    /// <summary>
    /// Completes when this daemon may answer for the queue: at once, except in one still taking another's terminals
    /// (<see cref="Hold"/>). What it read at its start is old by then, and what is changed there would be done to the wrong item.
    /// </summary>
    public Task ServingAsync(CancellationToken ct)
    {
        lock (_cleanups) return _serving.Task.WaitAsync(ct);
    }

    /// <summary>Waits, at most <paramref name="bound"/>, for the tick and the cleanups under way to end.</summary>
    internal async Task<bool> SettledAsync(TimeSpan bound)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        if (!await _tick.WaitAsync(bound).ConfigureAwait(false)) return false;
        _tick.Release();
        return await EndsWithinAsync(CleanupsSettled(), bound - waited.Elapsed).ConfigureAwait(false);
    }

    internal static async Task<bool> EndsWithinAsync(Task work, TimeSpan bound)
    {
        if (work.IsCompleted) return true;
        return await Task.WhenAny(work, Task.Delay(bound > TimeSpan.Zero ? bound : TimeSpan.Zero)).ConfigureAwait(false) == work;
    }

    private void Thaw()
    {
        lock (_cleanups)
        {
            if (!_frozen) return;
            _frozen = _held = false;
            if (!_displaced) _freeze = new CancellationTokenSource();
            if (_holdsTick) _tick.Release();
            _holdsTick = false;
        }
        // What ended meanwhile, and what a daemon that stopped left behind.
        foreach (var i in _store.List().Where(i => !i.IsActive)) CleanUpWorktree(i);
        Nudge();
        FollowSoon();
    }

    /// <summary>
    /// This daemon has the terminals, just handed to it or kept because the hand-over failed: it goes on from what the other
    /// one wrote. Does nothing in a daemon that is not frozen, which has been the only one to write.
    /// <para>One that never read that (<see cref="Hold"/>) and cannot now answers from what it has, takes no change and does
    /// nothing by itself: it would act on a queue long gone, and write it over the real one. Every tick tries again.</para>
    /// </summary>
    /// <param name="beforeLoop">What must be back before the loop is, and only once the file was read: the item sources.</param>
    internal void ResumeAfterHandover(Action? beforeLoop = null)
    {
        lock (_resuming) Resume(beforeLoop);
    }

    private readonly object _resuming = new();

    private void Resume(Action? beforeLoop)
    {
        if (!_frozen) return;
        var read = true;
        try
        {
            // Told before the loop runs: a tick that starts one of these says so after this, not before it.
            // What a held one has not saved is older than the file; what ended here meanwhile is in _exits.
            read = TakeUpFile(keepUnsaved: !_held);
        }
        catch (Exception ex)
        {
            // The queue itself is read; it must not stay stopped because somebody could not be told.
            ServerLog.Log($"backlog: telling what changed in the hand-over failed: {ex.GetType().Name}: {ex.Message}");
        }
        if (_held && !read)
        {
            (_beforeLoop, _unread) = (beforeLoop, true);
            lock (_cleanups) _serving.TrySetResult();
            lock (_gate) SetBlocked(BacklogWaits.NotSaved, NotSavedText);
            try { TellBlocked(); }
            catch (Exception ex) { ServerLog.Log($"backlog: telling why it stands still failed: {ex.GetType().Name}: {ex.Message}"); }
            return;
        }
        (_beforeLoop, _unread) = (null, false);
        beforeLoop?.Invoke();
        ApplyExits(queueIsRead: true);
        Thaw();
        lock (_cleanups) _serving.TrySetResult();
    }

    private void Reconcile()
    {
        var now = Now;
        var living = FollowOthers(now);
        var ended = new List<BacklogItem>();
        lock (_gate)
        {
            foreach (var i in _store.List().Where(i => i.State == BacklogStates.Running && i.ProcessId is not null))
            {
                var foreign = i.DaemonInstanceId != InstanceId;
                if (IsLive(i.ProcessId!))
                {
                    // Handed over to this daemon: from now on it is the one to ask for.
                    if (foreign && !_displaced) _store.Put(i with { DaemonInstanceId = InstanceId, Owner = _owner });
                    continue;
                }
                if (foreign && (_displaced || living is null || i.DaemonInstanceId is { } daemon && living.Contains(daemon))) continue;
                // A terminal of another daemon may still be handed over (a live upgrade), or taken over once that one has gone: give it the grace.
                if (foreign && now - _goneAt.GetValueOrDefault(i.DaemonInstanceId ?? "", _bornAt) < AdoptionGrace) continue;
                var done = i with
                {
                    State = BacklogStates.Finished,
                    EndedAt = now,
                    Landing = LandingAtEnd(i),
                    Close = BacklogClose.Next(i.Close, BacklogCloseEvent.Ended, now),
                    Reason = i.Close is { Step: BacklogCloseStep.Closing } ? null : foreign ? "interrupted: the session server restarted and its terminal ended with it" : i.Reason,
                };
                ended.Add(BacklogClosingWord.AtEnd(i, done, AskedAtEnd(i), now));
            }
            if (ended.Count > 0) _store.Put(ended.ToArray());
        }
        foreach (var e in ended)
        {
            Changed?.Invoke(e);
            CleanUpWorktree(e);
            EndLeaseUnlessUnclosed(e, e.Reason ?? (e.Succeeded ? "its session was closed" : "its terminal is gone"));
        }
        if (ended.Count > 0) TrimEnded();
        // Also of one queued again by a restart before its agent came to work there: its next start needs the place.
        foreach (var i in _store.List().Where(i => !i.IsActive)) CleanUpWorktree(i);
    }

    /// <summary>Hands an ended item's lease to its source: completed on success, released otherwise.</summary>
    private void EndLease(BacklogItem item, bool succeeded, string why)
    {
        if (item.Lease is not { IsHeld: true }) return;
        try { LeaseEnded?.Invoke(item, succeeded, why); }
        catch (Exception ex) { ServerLog.Log($"backlog: ending {item.Id}'s lease failed ({ex.GetType().Name})"); }
    }

    private async Task<bool> TryStartNextAsync(CancellationToken ct)
    {
        try { return await StartNextAsync(ct).ConfigureAwait(false); }
        finally
        {
            // Whatever ended meanwhile is told now, after its start: it may have been this one's own terminal.
            bool started;
            lock (_gate) (started, _startUnderWay, _startedProcess) = (_startUnderWay, false, null);
            if (started) ApplyExits();
        }
    }

    private async Task<bool> StartNextAsync(CancellationToken ct)
    {
        var start = Start;
        // As it is now, to the end of this start.
        var plansFirst = PlansFirst;
        BacklogItem next;
        BacklogItem? elsewhere = null;
        DateTime? asked;
        bool mayPassLimit;
        string? checkout, agent, baseBranch;
        var now = Now;
        MainLook? look = null;
        if (_toLookAt is { } toLookAt)
        {
            _toLookAt = null;
            look = await LookAtMainAsync(toLookAt, ct).ConfigureAwait(false);
            if (!look.Fits) return true; // it is Entered now, or waits; the next one may go
            // An agent whose files were free may have gone on while main was read.
            ReadSlots();
            now = Now;
        }
        lock (_gate)
        {
            var items = _store.List();
            var running = SlotsHeld(items);
            // A thread that waits asked before this start: the user is waiting for it.
            var taken = running + ThreadsWaiting(now);
            var noPlace = BacklogAgents.All.ToDictionary(a => a, a => NoPlaceFor(a, taken, running, items));
            // Not one whose last worktree is still being removed: the new one would go where that one is.
            HashSet<string> cleaning;
            lock (_cleanups) cleaning = [.. _cleaning];
            var rested = items.Where(i => !cleaning.Contains(i.Id)).ToList();
            var pick = PickAgent();
            // Who starts it, and why not now.
            string? AgentOf(BacklogItem i) => i.Agent ?? pick;
            (string Wait, string Text)? HeldBackBy(BacklogItem i) => AgentOf(i) is not { } its ? (BacklogWaits.NoAgent, NoAgentText)
                : (NoAccountFor(its) ?? (i.MayPassLimit ? null : noPlace.GetValueOrDefault(its))) is { } full ? (BacklogWaits.RunningCap, full) : null;
            var candidate = BacklogOrder.Next(rested.Where(i => HeldBackBy(i) is null), HeldNow, _lastStart, now);
            // At the limit it is said also when nothing waits: an item added next reads why it does.
            var heldBack = candidate is null ? BacklogOrder.Next(rested, HeldNow, _lastStart, now) : null;
            if (candidate is null && (heldBack is not null ? HeldBackBy(heldBack) : taken >= MaxRunning ? HeldBackBy(ThreadRequest) : null) is { } why)
            {
                SetBlocked(why.Wait, why.Text);
                return false;
            }
            if (candidate is null || start is null)
            {
                SetBlocked(null, null);
                return false;
            }
            if (ServerEnds())
            {
                SetBlocked(BacklogWaits.NoSession, ServerEndsText);
                return false;
            }
            // Nothing could start here now: say so without touching the item, so no source lease is taken and given
            // back on every tick while the host waits for a session.
            if (!HasSession())
            {
                SetBlocked(BacklogWaits.NoSession, NoSessionText);
                return false;
            }
            agent = AgentOf(candidate);
            var room = RoomFor(candidate);
            if (room.State == BacklogRoom.Full)
            {
                SetBlocked(BacklogWaits.Capacity, room.Text ?? "Waiting for capacity");
                return false;
            }
            // It could start. Main is read for it outside the lock, and all of this is asked again with what that said.
            if (plansFirst && !candidate.IsBranchSettler && !StillReady(candidate, look, items))
            {
                _toLookAt = candidate;
                return true;
            }
            // Where it works (DESIGN.md §5.1): its folder, else the project's checkout.
            checkout = FolderOf(candidate, items);
            baseBranch = candidate is { Settles: not null, Cwd: not null } ? null : BaseBranchOf(candidate);
            (asked, mayPassLimit) = (candidate.StartAskedAt, candidate.MayPassLimit);
            next = candidate with
            {
                State = BacklogStates.Starting, Agent = agent, AgentPicked = candidate.Agent is null, Attempts = candidate.Attempts + 1, NotBefore = null, StartAskedAt = null,
                DaemonInstanceId = InstanceId, Owner = _owner,
                Checkout = checkout, RanIn = null, Worktree = null, WorktreeState = null, MayBeRunning = false, PermissionsSkipped = null, ReleasedFiles = null,
                KeptWorktrees = candidate is { Worktree: { } left, WorktreeState: { } state } && state != "removed"
                    ? [.. candidate.KeptWorktrees ?? [], new BacklogKeptWorktree(left, state)]
                    : candidate.KeptWorktrees,
            };
            // Not begun without a record of it: the claim and the worktree that follow would be nobody's after a kill.
            if (_store.Commit(put: [next]))
            {
                _startUnderWay = true;
                SetBlocked(null, null);
            }
            // Another server has had it: the store has what the file says now.
            else if (_store.Get(candidate.Id) is { } there && !ReferenceEquals(there, candidate)) elsewhere = there;
            else
            {
                SetBlocked(BacklogWaits.NotSaved, NotSavedText);
                return false;
            }
        }
        if (elsewhere is not null)
        {
            Changed?.Invoke(elsewhere);
            return true; // the next one may go
        }
        Changed?.Invoke(next);
        TellBlocked();
        BacklogWorktree? worktree = null;

        IBacklogGrant? grant = null;
        var inLine = false;
        string? opening = null;
        BacklogStartResult result;
        try
        {
            // Nothing is booked or claimed for an item that could only wait: its source would see a lease come and go.
            if (checkout is not null && (next is { Settles: not null, Cwd: not null } || Worktrees is not null && RepoIdentityResolver.Locate(checkout) is null) && Taken(checkout, next.Id))
                throw new BacklogFolderTakenException();
            if (Capacity is { } capacity)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, FreezeToken);
                cts.CancelAfter(AcquireTimeout);
                inLine = true;
                grant = await capacity.AcquireAsync(next, cts.Token).ConfigureAwait(false);
                inLine = false;
            }
            // Room can take long, and the user may have paused meanwhile. Its source is not asked for work that is not to begin.
            if (MayNotBegin(next) is { } held) throw new BacklogHeldException(held);
            // The branch it was to be brought to is gone: it ends on the default then, or it would wait for ever and hold the project.
            if (next.IsBranchSettler && BaseBranchOf(next) is { } end && checkout is not null && Main is { } asks
                && (await asks.ReadAsync(checkout, null, ct, end).ConfigureAwait(false)).NoBranch)
            {
                lock (_gate) _store.Put(next = (_store.Get(next.Id) ?? next) with { BaseBranch = "" });
                baseBranch = null;
            }
            // A plan has the commit it was checked against. Without one the branch is read now: it may be there no more.
            string? from = plansFirst && !next.IsBranchSettler ? next.Plan?.CheckedCommit : null;
            if (baseBranch is not null && from is null && checkout is not null)
            {
                var there = Main is { } main ? await main.ReadAsync(checkout, null, ct, baseBranch).ConfigureAwait(false) : new MainNow(null, []);
                from = there.Head ?? throw new BacklogNoBaseBranchException(there.Error ?? $"The branch {baseBranch} can't be read");
            }
            // Its source's lease, taken now and never earlier, so a queued item stays free for others in its source until
            // it really starts (DESIGN.md §8). Taken elsewhere: skip it; source unreachable: it waits, uncounted.
            var claimed = Claim is { } claim ? await claim(next, ct).ConfigureAwait(false) : BacklogClaim.None;
            var needsPlan = false;
            if (claimed.Lease is { } lease)
            {
                lock (_gate)
                {
                    var leased = (_store.Get(next.Id) ?? next) with { Lease = lease };
                    next = claimed.Said is { } said ? Following(leased, said) : leased;
                    needsPlan = plansFirst && next.Prompt != leased.Prompt;
                    _store.Put(next);
                }
            }
            if (claimed.Skip is { } skip)
                result = new BacklogStartResult(null, skip, Skipped: true);
            else if (claimed.NotSaved)
                result = BacklogStartResult.Waiting(BacklogWaits.NotSaved, NotSavedText);
            else if (claimed.Wait is { } unreachable)
                result = new BacklogStartResult(null, unreachable, RetryIn: SourceRetry);
            else if (needsPlan)
                result = BacklogStartResult.Waiting(BacklogWaits.Behind, "its task was changed, and is planned again first");
            else if (checkout is null || !Directory.Exists(checkout))
                result = BacklogStartResult.Failed("no-folder: the project has no folder on this host", final: true);
            else
            {
                // Looked at last: booking and asking the source take seconds, and an agent that came meanwhile counts.
                // An agent that is not asked for permission gets its own folder even where nobody else works. When there is none to
                // be had it may still work in the checkout, and is asked.
                // One that settles a branch works in that branch's own folder, once nobody else is there; without one, always in a new one.
                var inPlace = next is { Settles: not null, Cwd: not null };
                bool MustBeApart() => !inPlace && (plansFirst || next.IsBranchSettler || baseBranch is not null) && RepoIdentityResolver.Locate(checkout) is not null || Taken(checkout, next.Id);
                var apart = MustBeApart();
                if (inPlace && apart) throw new BacklogFolderTakenException();
                if (Worktrees is { } worktrees && !inPlace && (apart || MaySkipPermissions(next)))
                {
                    bool Record(BacklogWorktree made)
                    {
                        var planned = made with { BaseBranch = baseBranch };
                        lock (_gate)
                        {
                            var named = (_store.Get(next.Id) ?? next) with { Worktree = planned, WorktreeState = "active" };
                            if (!_store.Commit(put: [named])) return false;
                            next = named;
                            return true;
                        }
                    }
                    try { worktree = await worktrees.CreateAsync(checkout, next.Id, ct, Record, from).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not (OperationCanceledException or BacklogWorktreeNotRecordedException))
                    {
                        if (apart || MustBeApart()) throw new BacklogWorktreeException(ex.Message);
                        ServerLog.Log($"backlog: no worktree for {next.Id} ({ex.Message}); it is started in the checkout, with permission questions");
                        next = await WithoutWorktreeAsync(next, worktrees).ConfigureAwait(false);
                    }
                    // Recorded already (Record), before it was made.
                    if (worktree is null && (apart || MustBeApart())) throw new BacklogFolderTakenException();
                }
                if (SlotLostWhileStarting(next, mayPassLimit) is { } full)
                    result = BacklogStartResult.Waiting(BacklogWaits.RunningCap, full);
                else
                {
                    // On record before it is so, with the id it will have: what became of the start may not be saved, and a
                    // killed daemon would leave an item that looks as if it had never begun, beside an agent at work.
                    // Asked under the lock that takes a pause: one confirmed before this record is kept, one after it finds the
                    // agent running (tests/Statewalk/models/checked/backlog-pause.kdl). A server told to end by now starts it
                    // no more (backlog-ending.kdl); one told a moment later may still, as it may any terminal.
                    bool recorded;
                    var tells = TellsBeginning(next);
                    lock (_gate)
                    {
                        if (MayNotBegin(next) is { } heldNow) throw new BacklogHeldException(heldNow);
                        // Nor beside an agent that went on in the same files while this one got ready. Its files are free no more.
                        // Whether its plan may be looked at again is settled: it has the commit it was taken with, and is told what changed.
                        if (plansFirst && !next.IsBranchSettler && !BacklogReadiness.Weigh(AsPlanned(_store.Get(next.Id) ?? next) with { ChecksSpent = true },
                                _store.List().Select(AsPlanned), SharedIn(RepositoryOf(next))).IsReady)
                            throw new BacklogHeldException((BacklogWaits.Behind, "An agent went on in the same files"));
                        next = (_store.Get(next.Id) ?? next) with
                        {
                            ProcessId = SessionManagerInstance.NewProcessId(), DaemonInstanceId = InstanceId, StartedAt = Now, Begin = tells ? new BacklogBegin(BacklogBeginStep.Awaited, Now) : null,
                            RanIn = worktree?.Path ?? checkout,
                            ToSettle = next.SettlesBranches && Branches?.Last(next.Project) is { } old ? WithLeftovers(next.ToSettle, old) : next.ToSettle,
                            PermissionsSkipped = MaySkipPermissions(next) ? worktree is not null && CanKeepAgyRules(worktree.Path) : null,
                        };
                        recorded = _store.Commit(put: [next]);
                    }
                    if (!recorded) result = BacklogStartResult.Waiting(BacklogWaits.NotSaved, NotSavedText);
                    else
                    {
                        opening = next.ProcessId;
                        var note = BacklogFiles.Note(next) + BaseBranchNote(next, inPlace ? BaseBranchOf(next) : baseBranch) + OtherBasesNote(next) + PlanNote(next) + AnswersNote(next) + StartNote(next);
                        var launched = string.IsNullOrEmpty(note) ? next : next with { Prompt = next.Prompt + note };
                        result = await start(launched, BacklogNames.TerminalName(next), worktree?.Path ?? checkout, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (BacklogWorktreeNotRecordedException)
        {
            result = BacklogStartResult.Waiting(BacklogWaits.NotSaved, NotSavedText);
        }
        catch (BacklogHeldException ex)
        {
            result = BacklogStartResult.Waiting(ex.Wait, ex.Message);
        }
        catch (BacklogFolderTakenException)
        {
            result = new BacklogStartResult(null, next is { Settles: not null, Cwd: not null } ? BranchFolderTakenText : FolderTakenText, RetryIn: FolderRetry);
        }
        catch (BacklogNoBaseBranchException ex)
        {
            // Nothing was tried: it waits, says why, and goes once the branch can be read.
            result = new BacklogStartResult(null, ex.Message, RetryIn: SourceRetry);
        }
        catch (BacklogWorktreeException ex)
        {
            result = BacklogStartResult.Failed($"worktree-failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (inLine)
        {
            // Still in line for room when its time there was over (AcquireTimeout) or the hand-over came: it, or whoever serves next, asks
            // again. Nothing was tried, so it is no failed try, however often that happens.
            var (wait, text) = MayNotBegin(next) ?? (BacklogWaits.Capacity, "Waiting for capacity");
            result = BacklogStartResult.Waiting(wait, text);
        }
        catch (OperationCanceledException)
        {
            // Once its terminal was asked for, a cancelled start says nothing about whether the agent runs.
            result = opening is not null
                ? BacklogStartResult.Unsure("start-unsure: the start was cancelled before it was known whether the agent runs")
                : BacklogStartResult.Failed("start-cancelled: the start was cancelled before its terminal was opened");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: start of {next.Id} failed ({ex.GetType().Name}: {ex.Message})");
            result = BacklogStartResult.Failed($"start-failed: {ex.GetType().Name}");
        }

        // Neither a pause nor the server's end ends a wait for room or a worktree, and one that came to nothing under it was no
        // try of the agent. Nor is it one when the ending server refused the terminal: asked for just before it was told to end.
        if (result is { ProcessId: null, Wait: null, Final: false, Skipped: false, RetryIn: null } && (opening is null || ServerEnds())
            && MayNotBegin(next) is { } heldMeanwhile)
        {
            ServerLog.Log($"backlog: {next.Id} was held back while it got ready ({heldMeanwhile.Text}), which came to nothing ({result.Reason})");
            result = BacklogStartResult.Waiting(heldMeanwhile.Wait, heldMeanwhile.Text);
        }

        // It failed after its terminal had opened: the agent is at work, or was, and another start would be a second one.
        if (result.ProcessId is null && opening is not null && (IsLive(opening) || HasEnded(opening)))
        {
            ServerLog.Log($"backlog: {next.Id} has its terminal although its start failed ({result.Reason})");
            result = BacklogStartResult.Started(opening);
        }

        // It is all that has the user's answer: it stays, and says why it did not start.
        if (result.Skipped && _store.Get(next.Id)?.UserAnswers is { Count: > 0 })
            result = BacklogStartResult.Failed($"taken-elsewhere: {result.Reason}", final: true);

        if (result.Skipped)
        {
            // Normal contention: someone else took the work in its source. The item goes without a word to the user; the
            // log and the source's own counters (backlog source list) say so for whoever asks.
            lock (_gate)
            {
                // Not this server's to take out any more: put back, and the other one asks the source itself.
                if (_displaced) result = BacklogStartResult.Waiting(BacklogWaits.NoSession, AnotherServesText);
                else _store.Remove(next.Id);
            }
        }
        if (result.Skipped)
        {
            try { grant?.Release("backlog-start-skipped"); } catch (Exception ex) { ServerLog.Log($"backlog: releasing a booking failed ({ex.GetType().Name})"); }
            ServerLog.Log($"backlog: skipped {next.Id} ({next.Source?.Kind}:{next.Source?.Ref}): {result.Reason}");
            Gone(next.Id);
            return true;
        }

        BacklogItem after;
        // It was no try when it only has to wait, so what was asked for stands, unless its task is another one now.
        if (BackInLine(_store.Get(next.Id) ?? next) == BacklogStates.Entered) asked = null;
        lock (_gate)
        {
            var begin = _store.Get(next.Id)?.Begin;
            // The item may have been changed meanwhile (reorder, priority): keep those, apply the outcome.
            var current = (_store.Get(next.Id) ?? next) with
            {
                // Still named: by it another server on the file knows that this one wrote what became of the start.
                ProcessId = null, DaemonInstanceId = InstanceId, Owner = null, StartedAt = null, RanIn = null, Begin = null,
            };
            if (result.ProcessId is { } pid)
            {
                after = current with
                {
                    State = BacklogStates.Running, ProcessId = pid, DaemonInstanceId = InstanceId, Owner = _owner,
                    StartedAt = Now, EndedAt = null, ExitCode = null, Reason = null, RanIn = worktree?.Path ?? checkout,
                    Begin = begin is null ? null : begin with { StartedAt = Now },
                    Conversation = ConversationOf(pid) ?? current.Conversation,
                };
                _startedProcess = pid;
                _lastStart[current.Project] = Now;
                _asked[after.Id] = (TimeSpan.Zero, null);
            }
            else if (result.Wait is { } wait)
            {
                after = current with { State = BackInLine(current), Attempts = Math.Max(0, current.Attempts - 1), StartAskedAt = asked };
                // A pause says so itself on every item it holds (WaitOf), and one whose files were taken says that when it is weighed
                // again: neither is what the other items wait for.
                if (!OnlyItsOwn(wait)) SetBlocked(wait, result.Reason);
            }
            else if (result.RetryIn is { } later)
            {
                after = current with
                {
                    State = BackInLine(current), Attempts = Math.Max(0, current.Attempts - 1), Reason = result.Reason, StartAskedAt = asked,
                    NotBefore = Now + later,
                };
            }
            else if (result.Final || current.Attempts >= MaxAttempts)
            {
                after = current with
                {
                    State = BacklogStates.Failed, Reason = result.Reason, EndedAt = Now, MayBeRunning = result.MayBeRunning,
                    WorktreeState = result.MayBeRunning && current.Worktree is not null ? "kept: its agent may still be at work" : current.WorktreeState,
                };
            }
            else
            {
                after = current with
                {
                    State = BackInLine(current), Reason = result.Reason,
                    NotBefore = Now + RetryBackoff * current.Attempts,
                };
            }
            if (after.IsWaiting) after = after.Unpicked();
            _store.Put(after);
        }
        if (result.ProcessId is { } bound)
        {
            try
            {
                grant?.Bind(bound);
                // Over already: nobody is told of a terminal's end twice, so what it had booked goes back here.
                if (HasEnded(bound)) grant?.Release("backlog-agent-ended");
            }
            catch (Exception ex) { ServerLog.Log($"backlog: binding a booking failed ({ex.GetType().Name})"); }
            ServerLog.Log($"backlog: started {after.Id} ({after.Agent}) in {after.ProjectName} as {bound}");
        }
        else
        {
            try { grant?.Release("backlog-start-failed"); } catch (Exception ex) { ServerLog.Log($"backlog: releasing a booking failed ({ex.GetType().Name})"); }
            ServerLog.Log($"backlog: {after.Id} did not start ({result.Reason}); now {after.State}");
            // A worktree made for a start that did not happen holds nothing: cleaned up like any ended one, half made or not.
            CleanUpWorktree(after);
            // A lease taken for a start that did not happen goes back at once: the work is free for others again. Not while an
            // agent may be on that work: then it goes back when the user retries or removes the item.
            if (!after.MayBeRunning) EndLease(after, false, $"it did not start: {result.Reason}");
        }
        Changed?.Invoke(after);
        // Not listed as ready for a moment longer than it is, nor taken again by this loop.
        if (result.Wait == BacklogWaits.Behind)
        {
            Settle();
            if (after.Plan is null) LookSoon();
        }
        // A start keeps the loop going this tick, and so does an item that only waits on its source, was paused or lost its files (others
        // may go); a failure waits for the next one.
        return result.ProcessId is not null || result.RetryIn is not null || result.Wait is { } own && OnlyItsOwn(own);
    }

    /// <summary>A wait that came up while an item was starting and says nothing about the others.</summary>
    private static bool OnlyItsOwn(string wait) => wait is BacklogWaits.Paused or BacklogWaits.ProjectPaused or BacklogWaits.Leftovers or BacklogWaits.Behind;

    private BacklogRoom RoomFor(BacklogItem item)
    {
        try { return Capacity?.Check(item) ?? BacklogRoom.Unlimited; }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: capacity check failed ({ex.GetType().Name}); deciding by the running cap alone");
            return BacklogRoom.Unlimited;
        }
    }

    private void SetBlocked(string? wait, string? text)
    {
        var now = wait is null ? ((string, string?)?)null : (wait, text);
        if (Equals(now, _blocked)) return;
        _blocked = now;
        _blockedUntold = true;
    }

    /// <summary>Tells subscribers what every start waits for, if that changed since they were last told. Outside <c>_gate</c>.</summary>
    private void TellBlocked()
    {
        lock (_gate)
        {
            if (!_blockedUntold) return;
            _blockedUntold = false;
        }
        StateChanged?.Invoke();
    }

    /// <summary>
    /// What a window shows of an item that no change of the item itself announces: why a queued one waits, and what a
    /// running one's terminal is doing or asking. Never an age: windows count those themselves.
    /// </summary>
    private string RunningKeyOf(string processId)
    {
        var why = WhyOf(processId);
        return $"{ActivityOf(processId)}\n{why?.Level}\n{why?.Detail}";
    }

    /// <summary>
    /// Tells subscribers about every item whose wait, activity or question changed since it was last told. Without the
    /// running ones, an agent stuck at a question at start-up read as working until something else changed its item.
    /// </summary>
    private void BroadcastWaits()
    {
        // Read before the lock: a terminal's facts take its own locks, and an exit takes this one.
        var running = _store.List().Where(i => i.State == BacklogStates.Running && i.ProcessId is not null)
            .Select(i => i.ProcessId!).Distinct(StringComparer.Ordinal).ToDictionary(pid => pid, RunningKeyOf, StringComparer.Ordinal);
        var changed = new List<BacklogItem>();
        bool counts;
        lock (_gate)
        {
            var items = _store.List();
            foreach (var i in items)
            {
                var key = ToldKey(i, items);
                if (i.State == BacklogStates.Running && i.ProcessId is { } pid) key += "\n" + running.GetValueOrDefault(pid);
                if (_sentWaits.TryGetValue(i.Id, out var was) && was == key) continue;
                _sentWaits[i.Id] = key;
                changed.Add(i);
            }
            foreach (var gone in _sentWaits.Keys.Where(k => _store.Get(k) is null).ToList()) _sentWaits.Remove(gone);
            var now = (SlotsHeld(items), items.Count(IsFinishedWaiting));
            var saveError = _store.SaveError;
            counts = now != _toldCounts || _blockedUntold || saveError != _toldSaveError;
            _toldSaveError = saveError;
            _toldCounts = now;
            _blockedUntold = false;
        }
        foreach (var i in changed) Changed?.Invoke(i);
        if (!counts) return;
        StateChanged?.Invoke();
        RoomChanged?.Invoke();
    }

    // ---- the terminal's end ---------------------------------------------------------------------------------

    /// <summary>A terminal of this daemon exited: its item, if it has one, is finished.</summary>
    public void OnExited(string processId, int? exitCode) => OnExited(processId, exitCode, Now);

    private const int MaxExits = 1000;

    /// <summary>
    /// Ends that no item could be given yet: this daemon has the terminals but not the queue (<see cref="Hold"/>), or the start
    /// is not through. Oldest first, under <c>_gate</c>; without them finished work would count as interrupted.
    /// </summary>
    private readonly List<(string ProcessId, int? ExitCode, DateTime At)> _exits = [];
    /// <summary>What this daemon knows of the queue is old (<see cref="Hold"/>): an end is not matched against it. Under <c>_gate</c>.</summary>
    private bool _queueIsOld;
    /// <summary>
    /// From the record of a start until everybody was told of it, with the terminal it opened: an end meanwhile waits, so that
    /// nobody hears of it before the start, and a start's end is not lost. Of others it is told at once. Under <c>_gate</c>.
    /// </summary>
    private bool _startUnderWay;
    private string? _startedProcess;

    private bool HasEnded(string processId)
    {
        lock (_gate) return _exits.Any(e => e.ProcessId == processId);
    }

    private void ApplyExits(bool queueIsRead = false)
    {
        (string ProcessId, int? ExitCode, DateTime At)[] exits;
        lock (_gate)
        {
            if (queueIsRead)
            {
                _queueIsOld = false;
                SaveRestsMeanwhile();
            }
            exits = [.. _exits];
            _exits.Clear();
        }
        foreach (var e in exits)
        {
            try { OnExited(e.ProcessId, e.ExitCode, e.At, again: true); }
            catch (Exception ex) { ServerLog.Log($"backlog: telling that {e.ProcessId} ended failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void OnExited(string processId, int? exitCode, DateTime at, bool again = false)
    {
        BacklogItem? done = null;
        // A thread's. Not when told again: its chat may have started again meanwhile, under the same id.
        if (!again) Free(processId);
        lock (_gate)
        {
            var item = _store.List().FirstOrDefault(i => i.ProcessId == processId && i.State == BacklogStates.Running);
            if (!again && (_queueIsOld || _startUnderWay && (item is null || processId == _startedProcess)))
            {
                if (_exits.Count >= MaxExits)
                {
                    ServerLog.Log($"backlog: over {MaxExits} terminals ended before the queue could be read; how {_exits[0].ProcessId} ended is forgotten");
                    _exits.RemoveAt(0);
                }
                _exits.Add((processId, exitCode, at));
                return;
            }
            if (item is not null)
            {
                item = AtEnd(item);
                done = item with { State = BacklogStates.Finished, EndedAt = at, ExitCode = exitCode, Landing = LandingAtEnd(item), Close = BacklogClose.Next(item.Close, BacklogCloseEvent.Ended, at) };
                // How the program took being ended says nothing of the work.
                if (done.Close is not null) done = done with { ExitCode = null };
                done = BacklogClosingWord.AtEnd(item, done, AskedAtEnd(item), at);
                _store.Put(done);
                // An agent that failed or was closed from outside measures nothing about how long the work takes.
                // One whose session was closed was measured when it finished.
                if (done.Succeeded && done.Close is null) AgentFinished(item, at);
            }
        }
        if (done is null) return;
        Changed?.Invoke(done);
        CleanUpWorktree(done);
        EndLeaseUnlessUnclosed(done, done.Close is not null ? "its session was closed" : exitCode is { } c ? $"the agent exited with {c}" : "the agent's terminal ended");
        TrimEnded();
        Nudge();
        FollowSoon();
    }

    /// <summary>
    /// An item whose worktree could not be made and is not needed: off its record once nothing of it is left, else among the kept.
    /// </summary>
    private async Task<BacklogItem> WithoutWorktreeAsync(BacklogItem item, IBacklogWorktrees worktrees)
    {
        if ((_store.Get(item.Id) ?? item).Worktree is not { } planned) return item;
        string state;
        try { state = await worktrees.CleanupAsync(planned, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { state = $"kept: cleanup failed ({ex.GetType().Name})"; }
        lock (_gate)
        {
            var current = _store.Get(item.Id) ?? item;
            current = current with
            {
                Worktree = null, WorktreeState = null,
                KeptWorktrees = state == "removed" ? current.KeptWorktrees : [.. current.KeptWorktrees ?? [], new BacklogKeptWorktree(planned, state)],
            };
            _store.Put(current);
            return current;
        }
    }

    /// <summary>How often git gave no answer about an ended item's worktree, in this daemon's life, and when last. Under <see cref="_cleanups"/>.</summary>
    private readonly Dictionary<string, (int Times, DateTime At)> _unreadCleanups = new(StringComparer.Ordinal);
    private const int MaxUnreadCleanups = 5;

    /// <summary>One nobody has looked at yet, or that stays for a reason that passes (<see cref="GitBacklogWorktrees.IsKeptForNow"/>): that one is asked again.</summary>
    private bool IsToBeCleanedUp(BacklogItem item)
    {
        if (!GitBacklogWorktrees.IsKeptForNow(item.WorktreeState)) return item.WorktreeState == "active";
        // What needs it may run for days; a git that gives no answer is given up on.
        var most = item.WorktreeState == GitBacklogWorktrees.BranchUnread ? MaxUnreadCleanups : int.MaxValue;
        // Each time a minute later than the last: a git that is busy now is still busy at the next tick.
        lock (_cleanups) return !_unreadCleanups.TryGetValue(item.Id, out var last) || last.Times < most && !IsWithin(last.At, TimeSpan.FromMinutes(last.Times));
    }

    /// <summary>
    /// An item's worktree after the item ended, off the caller's thread: removed when nothing in it would be lost, kept
    /// (and the item says why) when it holds work that is not on main.
    /// </summary>
    private void CleanUpWorktree(BacklogItem item)
    {
        if (item.Worktree is not { } wt || !IsToBeCleanedUp(item) || Worktrees is not { } worktrees) return;
        lock (_cleanups)
        {
            if (IsFrozen) return; // whoever serves next cleans up what is left (ResumeAfterHandover)
            // Not by what the caller knew: it may be done, or the item at work again, in another worktree.
            if (_store.Get(item.Id) is { } known && (known.IsActive || !IsToBeCleanedUp(known) || known.Worktree?.Path != wt.Path)) return;
            if (!_cleaning.Add(item.Id)) return; // under way
            var task = Task.Run(async () =>
            {
                string state;
                // What it changed is only to be seen while its folder is there.
                await LookAtWorkAsync(item.Id, null, CancellationToken.None).ConfigureAwait(false);
                try
                {
                    // What was merged into a branch that is gone from the remote is nowhere else for sure.
                    var gone = wt.BaseBranch is { } its && Main is { } main && Directory.Exists(wt.Path) && (await main.ReadAsync(wt.Path, null, CancellationToken.None, its).ConfigureAwait(false)).NoBranch;
                    state = !await NoteOwnBranchesAsync(_store.Get(item.Id) ?? item, CancellationToken.None).ConfigureAwait(false) ? GitBacklogWorktrees.BranchUnread
                        : gone ? $"kept: the repository has no branch {wt.BaseBranch}"
                        : BaseBranchesIn(item.Project).All.Contains(wt.Branch) ? $"kept: other work starts from {wt.Branch}" : await worktrees.CleanupAsync(wt, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { state = $"kept: cleanup failed ({ex.GetType().Name})"; }
                ServerLog.Log($"backlog: {item.Id}'s worktree {wt.Path}: {state}");
                BacklogItem? updated = null;
                lock (_gate)
                {
                    if (_store.Get(item.Id) is { } current && current.Worktree?.Path == wt.Path)
                    {
                        updated = current with { WorktreeState = state };
                        _store.Put(updated);
                    }
                }
                lock (_cleanups)
                {
                    _cleaning.Remove(item.Id);
                    if (GitBacklogWorktrees.IsKeptForNow(state)) _unreadCleanups[item.Id] = (_unreadCleanups.GetValueOrDefault(item.Id).Times + 1, Now);
                    else _unreadCleanups.Remove(item.Id);
                }
                if (updated is not null) Changed?.Invoke(updated);
                Nudge(); // it may be queued again and next
            });
            _cleanups.RemoveAll(t => t.IsCompleted);
            _cleanups.Add(task);
        }
    }

    /// <summary>
    /// Where an item starts: the folder it names, else the project's checkout. An item is often added by an agent in its own
    /// worktree, which is removed when that agent has finished: then the project's checkout too, where there is one. Not for one
    /// that settles a branch, whose folder is the branch's own.
    /// </summary>
    private string? FolderOf(BacklogItem item, IReadOnlyCollection<BacklogItem> items)
    {
        if (item.Cwd is { } named && (item.Settles is not null || Directory.Exists(named))) return named;
        return CheckoutOf(ProjectRoot(item.Project), items) is { } checkout && (item.Cwd is null || Directory.Exists(checkout)) ? checkout : item.Cwd;
    }

    /// <summary>
    /// A project's folder may be the worktree an item was given, where the repository has no main working tree (bare): its
    /// agent still works there, or left work there. An item that names no folder is placed against the checkout behind it.
    /// </summary>
    private static string? CheckoutOf(string? root, IReadOnlyCollection<BacklogItem> items)
    {
        for (var i = 0; root is not null && i <= items.Count; i++)
        {
            var given = items.SelectMany(x => (x.KeptWorktrees ?? []).Select(k => k.Worktree).Prepend(x.Worktree))
                .FirstOrDefault(w => w is not null && SamePath(w.Path, root));
            if (given is null || !Directory.Exists(given.Checkout)) break;
            root = given.Checkout;
        }
        return root;
    }

    /// <summary>
    /// Whether somebody else works anywhere in <paramref name="checkout"/>'s working tree: another item than
    /// <paramref name="itemId"/>, or any agent, whoever started it.
    /// </summary>
    private bool Taken(string checkout, string itemId)
    {
        var tree = TreeOf(checkout);
        return _store.List().Where(i => i.Id != itemId).Select(i => i.WorksIn).OfType<string>().Concat(AgentFolders())
            .Any(folder => SamePath(TreeOf(folder), tree));
    }

    /// <summary>The working tree a folder is in, so an item naming a folder inside it counts as in it. The folder itself outside git.</summary>
    private static string TreeOf(string folder)
    {
        try
        {
            // `/repo/.` is `/repo`, and an agent may name through a link the folder a project has by where it really is.
            folder = RepoPaths.RealPath(folder);
            return RepoIdentityResolver.Locate(folder)?.Root ?? folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return folder; }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed class BacklogWorktreeException(string message) : Exception(message);

    /// <summary>The branch the work is to start from can't be read. It never starts from another one instead.</summary>
    private sealed class BacklogNoBaseBranchException(string message) : Exception(message);

    /// <summary>The folder is taken and is not in git: two agents there would overwrite each other's edits.</summary>
    private sealed class BacklogFolderTakenException : Exception;

    /// <summary>Nothing runs under its lease and its source has not been told yet: kept until it has, or its tracker would show it as under way for good.</summary>
    private static bool OwesItsSource(BacklogItem item) => item.Lease is { IsHeld: true };

    /// <summary>
    /// Whether an ended item may be forgotten without naming it. One whose agent may be at work may not: it is all that says
    /// its folder is taken. Nor one whose work is not on main, or that ended without closing: it is all that says so.
    /// </summary>
    private bool CanBeForgotten(BacklogItem item) => item.Id != _reopening && !item.HoldsFiles && !item.IsUnclosed && !OwesItsSource(item);

    /// <summary>
    /// The sources to save with the removal of <paramref name="leaving"/>. An import whose task is not closed over there is ready
    /// again as soon as its lease is given back, and the next pull would start a second agent on it. One that was completed is
    /// closed there: ready once more, somebody opened it again, and that is new work. One that is closed there without this
    /// host having been told so (its lease was lost first, or the answer is still under way) stays out as well.
    /// </summary>
    private IReadOnlyList<BacklogSourceConfig>? DismissedBy(IEnumerable<BacklogItem> leaving)
    {
        var unfinished = leaving.Where(i => i.SourceId is not null
            && i is not { Succeeded: true, Lease.State: BacklogLease.Completed }).ToList();
        return unfinished.Count > 0 ? Dismissed?.Invoke(unfinished) : null;
    }

    private void TrimEnded()
    {
        List<string> drop;
        List<BacklogItem> freed;
        lock (_gate)
        {
            var ended = _store.List().Where(i => i.State is BacklogStates.Finished or BacklogStates.Failed)
                .OrderByDescending(i => i.EndedAt ?? i.CreatedAt).ToList();
            var leaving = ended.Skip(MaxEnded).Where(i => CanBeForgotten(i) && !StillSettles(i)).ToList();
            // They stay until the file takes writes again: gone here alone, they would be imported anew.
            if (leaving.Count == 0 || _store.SaveError is not null) return;
            drop = leaving.Select(i => i.Id).ToList();
            freed = NoLongerWaitingFor(leaving);
            if (!_store.Commit(put: freed, remove: drop, sources: DismissedBy(leaving))) return;
        }
        foreach (var i in freed) Changed?.Invoke(i);
        foreach (var id in drop)
        {
            ServerLog.Log($"backlog: ended item {id} dropped, over the {MaxEnded} kept");
            Gone(id, hadAgent: true);
        }
    }

    // ---- the user's acts --------------------------------------------------------------------------------------

    internal sealed record AddRequest(string Project, string ProjectName, string? Agent, string Prompt, string? Title, string? Cwd,
        string Priority, BacklogEstimate? Estimate, string? Desktop, BacklogSource? Source, bool Held = false,
        bool HeldByUser = false, IReadOnlyList<PlanReply>? Answers = null, string? MovedBy = null,
        string? Model = null, string? Effort = null, bool AsksPermissions = false, string? AddedBy = null,
        bool SettlesBranches = false, IReadOnlyList<Posts.CarriedAnswer>? UserAnswers = null, bool UnassignedHost = false,
        string? Id = null, IReadOnlyList<BacklogFile>? Files = null, bool PlanNow = false, bool NotifyOnPlan = false,
        string? BaseBranch = null, string? Proof = null);

    /// <summary>
    /// Queues an item at the end of its project's priority band. <c>Duplicate</c>, with the item there is: the project's old branches have
    /// one that settles them (<see cref="BacklogItem.SettlesBranches"/>).
    /// </summary>
    public (Outcome Outcome, BacklogItem? Item) Add(AddRequest r) => Add(r, null);

    /// <param name="refuse">Asked under the lock the item is added in: what it answers is why the item is not added.</param>
    private (Outcome Outcome, BacklogItem? Item) Add(AddRequest r, Func<IReadOnlyList<BacklogItem>, Outcome?>? refuse)
    {
        BacklogItem item;
        bool unseen;
        List<string> covered = [];
        lock (_gate)
        {
            var items = _store.List();
            if (refuse?.Invoke(items) is { } why) return (why, null);
            if (r.SettlesBranches)
            {
                if (SettlerOfAll(items, r.Project) is { } under) return (Outcome.Duplicate, under);
                covered = CoveredBySettlerOfAll(items, r.Project);
            }
            // A full queue that waits for leftovers must still take what ends them.
            else if (items.Count(i => i.IsWaiting) >= MaxQueued) return (Outcome.Full, null);
            var now = Now;
            item = new BacklogItem
            {
                Id = r.Id ?? NewId(),
                Project = r.Project,
                ProjectName = r.ProjectName,
                Agent = r.Agent,
                Model = r.Model,
                Effort = r.Effort,
                AsksPermissions = r.AsksPermissions,
                Prompt = r.Prompt,
                Title = !string.IsNullOrWhiteSpace(r.Title) ? r.Title.Trim()
                    : BacklogNames.TitleFrom(string.IsNullOrWhiteSpace(r.Prompt) && r.Files is { Count: > 0 } attached ? attached[0].Name : r.Prompt),
                Files = r.Files is { Count: > 0 } ? r.Files : null,
                Cwd = r.Cwd,
                BaseBranch = r.BaseBranch,
                Proof = r.Proof,
                Priority = r.Priority,
                Rank = BacklogOrder.RankAtEnd(items, r.Project),
                Estimate = r.Estimate,
                Desktop = r.Desktop,
                Source = r.Source,
                CreatedAt = now,
                AddedBy = r.AddedBy,
                UnassignedHost = r.UnassignedHost,
                State = r.Held ? BacklogStates.Entered : PlansFirst && r.SettlesBranches ? BacklogStates.Ready : NewState,
                SettlesBranches = r.SettlesBranches,
                HeldAt = r.Held ? now : null,
                HeldByUser = r.Held && r.HeldByUser,
                Arrival = r.MovedBy is { } move ? new BacklogArrival(move, now) : null,
                PlanAnswers = r.Answers is { Count: > 0 } ? r.Answers : null,
                UserAnswers = r.UserAnswers,
                // Settling branches needs no plan. One that is held back or has no host is planned when that is over.
                PlanAskedAt = r.PlanNow && !r.SettlesBranches ? now : null,
                NotifyOnPlan = r.NotifyOnPlan && !r.SettlesBranches,
            };
            if (item.SourceId is not null) item = item with { SourceSaid = new SourceText(item.Title, item.Prompt, item.Priority) };
            if (!_store.Commit(put: [item], remove: covered)) return (Outcome.NotSaved, null);
            unseen = !r.UnassignedHost && HoldUntilSeen(r.Project);
        }
        foreach (var id in covered) Gone(id);
        Changed?.Invoke(item);
        if (unseen) FollowSoon();
        Nudge();
        LookSoon();
        return (Outcome.Done, item);
    }

    /// <summary><c>NotSaved</c>: the file did not take the change, so it was not made (<see cref="NotSavedText"/> says why).</summary>
    internal enum Outcome { Done, NotFound, Busy, NotQueued, Changed, Full, Duplicate, NotSaved, Refused, NotReady, AsksUser, UsersHold, AtWork, NotMoving, Edited, Late, Moving, Linked, HasAnswers, HasFiles, HasBranch, NoHost }

    /// <param name="ifHeld">Only one that is still held back: a copy the user has let go on may be all there is of it.</param>
    /// <param name="move">
    /// Only while it is held back for this move, and still the task the move read: <c>Edited</c> when it is not. Or the copy this move
    /// brought. <c>Late</c>: the request comes after the move's time, and the user may have acted on what they saw since.
    /// Without it, <c>Moving</c>: a copy whose original may still be taken out on its host is not removed, or the task would be lost.
    /// </param>
    public Outcome Remove(string id, bool ifHeld = false, string? move = null)
    {
        BacklogItem item;
        List<BacklogItem> freed;
        lock (_gate)
        {
            var found = _store.Get(id);
            if (found is null) return Outcome.NotFound;
            // Mid-start the terminal may be about to exist: removing now would orphan it from its record.
            if (found.State == BacklogStates.Starting || _reopening == id) return Outcome.Busy;
            if ((ifHeld || move is not null) && !found.IsWaiting) return Outcome.NotQueued;
            if (ifHeld && found.HeldAt is null) return Outcome.NotQueued;
            var copy = found.Arrival is { } came && came.By == move;
            if (!copy && found.Arrival is { } arrival && IsWithin(arrival.At, BacklogArrival.Stays)) return Outcome.Moving;
            if (copy && !IsWithin(found.Arrival!.At, BacklogMove.Lasts)) return Outcome.Late;
            if (move is not null && !copy)
            {
                if (found.Move is not { } held || held.By != move) return Outcome.NotMoving;
                if (held.Edited) return Outcome.Edited;
                if (held.At is not { } at || !IsWithin(at, BacklogMove.Lasts)) return Outcome.Late;
                if (IsLinked(found)) return Outcome.Linked;
            }
            // Only the item says which files its agent is changing: without it, another could become ready beside it.
            if (PlansFirst && found.State == BacklogStates.Running) return Outcome.AtWork;
            item = found;
            freed = NoLongerWaitingFor([item]);
            // The user took it out: a running one's lease is released (cancel = release; its terminal keeps running).
            if (!_store.Commit(put: freed, remove: [id], sources: DismissedBy([item]))) return Outcome.NotSaved;
            if (OwesItsSource(item)) LeaseLeaves?.Invoke(item, "it was removed from the backlog");
        }
        foreach (var i in freed) Changed?.Invoke(i);
        Gone(id, hadAgent: !item.IsWaiting || item.MayBeRunning);
        Nudge();
        return Outcome.Done;
    }

    /// <summary>
    /// Queues an item a source pulled, unless one with the same <c>(kind, ref)</c> is already here in any state (the
    /// identity rule: pulling twice adds nothing), or the user took it out, also while the pull was under way.
    /// </summary>
    public Outcome AddFromSource(AddRequest r)
    {
        if (r.Source is not { Ref: { } reference } source) return Outcome.NotFound;
        return Add(r, items =>
            source.SourceId is not { } from || _store.Source(from) is not { } config ? Outcome.NotFound
            : config.Dismissed.Contains(reference) || items.Any(i => i.Source is { } s && s.Kind == source.Kind && s.Ref == reference)
                ? Outcome.Duplicate : null).Outcome;
    }

    /// <summary>
    /// Brings a waiting item up to what its source says of its task now (<see cref="Following"/>). <c>Changed</c>: it is not as it was
    /// when the source was asked, so that answer may be older than what the item has; the next pull says it again.
    /// </summary>
    /// <param name="asked">The item as it was then.</param>
    public Outcome FollowSource(BacklogItem asked, SourceText said)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(asked.Id) is not { IsWaiting: true } item || item != asked) return Outcome.Changed;
            updated = Following(item, said);
            if (updated == item) return Outcome.Done;
            if (!_store.Commit(put: [updated])) return Outcome.NotSaved;
        }
        ServerLog.Log($"backlog: {updated.Id} follows its task in {updated.Source?.Kind}{(updated.Prompt != asked.Prompt ? ", whose text was changed" : "")}");
        Changed?.Invoke(updated);
        Nudge();
        LookSoon();
        return Outcome.Done;
    }

    /// <summary>
    /// The item with what its source says now, in every field nobody changed here. Where nothing is on record of what the source said (an
    /// older build's import), one that differs may be the user's, and stays.
    /// </summary>
    private static BacklogItem Following(BacklogItem item, SourceText said)
    {
        var last = item.SourceSaid;
        return WithTask(item,
            item.Priority == last?.Priority ? said.Priority : item.Priority,
            item.Title == last?.Title ? said.Title : item.Title,
            item.Prompt == last?.Prompt ? said.Prompt : item.Prompt) with { SourceSaid = said };
    }

    /// <summary>
    /// Saves the source <paramref name="make"/> gives for the ones there are, under the lock a removal notes its refs in: a
    /// source added meanwhile has the ref. Null: none was made, or it could not be saved.
    /// </summary>
    public BacklogSourceConfig? AddSource(Func<IReadOnlyList<BacklogSourceConfig>, BacklogSourceConfig?> make)
    {
        lock (_gate)
            return make(_store.Sources()) is { } source && _store.Commit(sources: [source]) ? source : null;
    }

    /// <summary>Saves what <paramref name="change"/> makes of a source as it is now; <c>Refused</c> when that is nothing.</summary>
    public (Outcome Outcome, BacklogSourceConfig? Source) ChangeSource(string id, Func<BacklogSourceConfig, BacklogSourceConfig?> change)
    {
        lock (_gate)
        {
            if (_store.Source(id) is not { } now) return (Outcome.NotFound, null);
            if (change(now) is not { } next) return (Outcome.Refused, null);
            return _store.Commit(sources: [next]) ? (Outcome.Done, next) : (Outcome.NotSaved, null);
        }
    }

    /// <summary>
    /// Removes a source and the items it queued, in one write. Refused as <see cref="Outcome.Busy"/> while one of its items is
    /// starting or running. <c>Items</c> are all it had, as they were: what they owe the source is the caller's to give back.
    /// </summary>
    /// <param name="leaving">Told of all it had while the lock is still held, as <see cref="LeaseLeaves"/>.</param>
    public (Outcome Outcome, BacklogSourceConfig? Source, IReadOnlyList<BacklogItem> Items) RemoveSource(string id,
        Action<BacklogSourceConfig, IReadOnlyList<BacklogItem>>? leaving = null)
    {
        BacklogSourceConfig source;
        List<BacklogItem> items;
        lock (_gate)
        {
            if (_store.Source(id) is not { } found) return (Outcome.NotFound, null, []);
            source = found;
            items = _store.List().Where(i => i.SourceId == id).ToList();
            if (items.Any(i => i.IsActive)) return (Outcome.Busy, source, []);
            var queued = items.Where(i => i.IsWaiting).Select(i => i.Id).ToList();
            if (!_store.Commit(remove: queued, removeSource: id)) return (Outcome.NotSaved, source, []);
            leaving?.Invoke(source, items);
        }
        foreach (var i in items.Where(i => i.IsWaiting)) Gone(i.Id);
        return (Outcome.Done, source, items);
    }

    /// <summary>
    /// Takes a QUEUED item out without the user's hand (its source no longer has it ready). False when it is not queued, or still
    /// has a lease to give back: its source shows it as taken because of that lease, and only the item remembers it. False too when
    /// it cannot be saved; the next pull says so again.
    /// </summary>
    public bool RemoveQueued(string id, string why)
    {
        lock (_gate)
        {
            if (_store.Get(id) is not { IsWaiting: true, UserAnswers: null } item || OwesItsSource(item)) return false;
            if (!_store.Commit(remove: [id])) return false;
        }
        ServerLog.Log($"backlog: {id} left the queue: {why}");
        Gone(id);
        return true;
    }

    /// <summary>Changes an item's lease (renewed, lost, completed, released); false when the item is gone.</summary>
    public bool UpdateLease(string id, Func<BacklogLease?, BacklogLease?> change)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return false;
            updated = item with { Lease = change(item.Lease) };
            _store.Put(updated);
        }
        Changed?.Invoke(updated);
        return true;
    }

    /// <summary>Puts a claim about to be sent on the item's record. Unless it is <see cref="Outcome.Done"/> the claim must not be sent.</summary>
    public Outcome RecordClaim(string id, BacklogLease lease)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return Outcome.NotFound;
            updated = item with { Lease = lease };
            if (!_store.Commit(put: [updated])) return Outcome.NotSaved;
        }
        Changed?.Invoke(updated);
        return Outcome.Done;
    }

    /// <summary>"Clear finished": forgets every ended (finished or failed) item (<see cref="CanBeForgotten"/>), of one project or all.</summary>
    /// <param name="keep">Those that name work which is not on main.</param>
    public (Outcome Outcome, int Removed) ClearEnded(string? project, IReadOnlySet<string>? keep = null)
    {
        List<string> gone;
        List<BacklogItem> freed = [];
        lock (_gate)
        {
            var leaving = _store.List()
                .Where(i => i.State is BacklogStates.Finished or BacklogStates.Failed && (project is null || i.Project == project) && CanBeForgotten(i) && keep?.Contains(i.Id) != true)
                .ToList();
            gone = leaving.Select(i => i.Id).ToList();
            if (gone.Count > 0 && !_store.Commit(put: freed = NoLongerWaitingFor(leaving), remove: gone, sources: DismissedBy(leaving))) return (Outcome.NotSaved, 0);
        }
        foreach (var i in freed) Changed?.Invoke(i);
        foreach (var id in gone) Gone(id, hadAgent: true);
        if (gone.Count > 0) ServerLog.Log($"backlog: cleared {gone.Count} ended item(s){(project is null ? "" : " of " + project)}");
        return (Outcome.Done, gone.Count);
    }

    /// <summary>
    /// A move, as facts: just above <paramref name="BeforeId"/>, the top or bottom of <paramref name="Priority"/> (its own when
    /// null), or the <paramref name="Rank"/> in that priority an earlier move's undo named. It is refused as
    /// <see cref="Outcome.Changed"/> when the item is no longer at <paramref name="From"/> (somebody moved it since), or the
    /// queue is no longer the one <paramref name="Order"/> names (<see cref="BacklogOrder.Token"/>).
    /// </summary>
    internal sealed record MoveRequest(string Id, string? BeforeId, string? Position, string? Priority = null, double? Rank = null,
        MovePlace? From = null, string? Order = null)
    {
        public bool Holds(BacklogItem item, IReadOnlyList<BacklogItem> items) =>
            (From is null || From == new MovePlace(item.Priority, item.Rank)) && (Order is null || Order == BacklogOrder.Token(items));
    }

    internal sealed record MovePlace(string Priority, double Rank);

    /// <summary>
    /// Moves a queued item. <c>Undo</c> is the move that puts it back, read under the same lock: the priority and rank it had
    /// (<see cref="BacklogOrder.PutBack"/>), good only while it stays where this move put it.
    /// </summary>
    public (Outcome Outcome, BacklogItem? Item, MoveRequest? Undo) Reorder(MoveRequest move)
    {
        BacklogOrder.Moved moved;
        MoveRequest undo;
        lock (_gate)
        {
            if (_store.Get(move.Id) is not { } item) return (Outcome.NotFound, null, null);
            if (!item.IsWaiting) return (Outcome.NotQueued, item, null);
            var items = _store.List();
            if (!move.Holds(item, items)) return (Outcome.Changed, item, null);
            if (BacklogOrder.Move(items, item, move.BeforeId, move.Position, move.Priority, move.Rank) is not { } to) return (Outcome.NotFound, null, null);
            // The copy a move has made has the old priority.
            moved = to.Item.Priority == item.Priority ? to : to with { Item = to.Item with { Move = EditedIn(item) } };
            var (priority, rank) = BacklogOrder.PutBack(items, item, moved);
            undo = new MoveRequest(item.Id, null, null, priority, rank, new MovePlace(moved.Item.Priority, moved.Item.Rank));
            if (!_store.Commit(put: [.. moved.Respaced, moved.Item])) return (Outcome.NotSaved, null, null);
        }
        foreach (var r in moved.Respaced) Changed?.Invoke(r);
        Changed?.Invoke(moved.Item);
        Nudge();
        return (Outcome.Done, moved.Item, undo);
    }

    /// <summary>
    /// The plan of the queue as it is and, with a <paramref name="move"/>, as it would be after it. Nothing is changed. The
    /// queue is read under the lock and played through outside it.
    /// </summary>
    public (Outcome Outcome, BacklogPlanInput? Input, IReadOnlyList<BacklogPlanned>? Now, IReadOnlyList<BacklogPlanned>? Moved) Plan(MoveRequest? move)
    {
        BacklogPlanInput input;
        lock (_gate)
        {
            var items = _store.List();
            var last = new Dictionary<string, DateTime>(_lastStart, StringComparer.Ordinal);
            // One that is starting has its project's turn already; the service notes it once the start is through.
            foreach (var i in items.Where(i => i.State == BacklogStates.Starting)) last[i.Project] = Now;
            input = new BacklogPlanInput(items, items.Where(HoldsSlot).Select(i => i.Id).ToHashSet(StringComparer.Ordinal), HeldNow,
                last, MaxRunning, _store.Runs(), Now, PickAgent());
        }
        if (move is null) return (Outcome.Done, input, BacklogPlan.Of(input), null);
        if (input.Items.FirstOrDefault(i => i.Id == move.Id) is not { } item) return (Outcome.NotFound, null, null, null);
        if (!item.IsWaiting) return (Outcome.NotQueued, null, null, null);
        if (!move.Holds(item, input.Items)) return (Outcome.Changed, null, null, null);
        if (BacklogOrder.Move(input.Items, item, move.BeforeId, move.Position, move.Priority, move.Rank) is not { } moved) return (Outcome.NotFound, null, null, null);
        var changed = moved.Respaced.Append(moved.Item).ToDictionary(i => i.Id, StringComparer.Ordinal);
        var after = input with { Items = input.Items.Select(i => changed.GetValueOrDefault(i.Id) ?? i).ToList() };
        return (Outcome.Done, input, BacklogPlan.Of(input), BacklogPlan.Of(after));
    }

    /// <param name="byUser">Asked in a window. Another task drops the plan, and with it a question only the user may answer.</param>
    /// <param name="starts">Another agent, model and effort; null keeps them.</param>
    public (Outcome Outcome, BacklogItem? Item) Update(string id, string? priority, string? title, string? prompt, bool byUser = true, Func<BacklogItem, AgentChoice>? starts = null)
    {
        BacklogItem updated;
        lock (_gate)
        {
            var item = _store.Get(id);
            if (item is null) return (Outcome.NotFound, null);
            if (item is not ({ IsWaiting: true } or { State: BacklogStates.Failed })) return (Outcome.NotQueued, item);
            updated = WithTask(item, priority ?? item.Priority, title is { Length: > 0 } ? title.Trim() : item.Title, prompt is { Length: > 0 } ? prompt : item.Prompt);
            if (updated.Prompt != item.Prompt && item.IsWaiting && item.Plan is { Questions.Count: > 0 } && !byUser) return (Outcome.AsksUser, item);
            // The agent that was picked for it, chosen now, stays its agent when it is tried again.
            if (starts?.Invoke(item) is { } on && (on != new AgentChoice(item.Agent, item.Model, item.Effort) || item.AgentPicked && on.Agent is not null))
                updated = updated with { Agent = on.Agent, AgentPicked = false, Model = on.Model, Effort = on.Effort, Move = EditedIn(item) };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null);
        }
        Changed?.Invoke(updated);
        Nudge();
        LookSoon();
        return (Outcome.Done, updated);
    }

    /// <summary>What an item is started on. No agent: the backlog picks one.</summary>
    internal sealed record AgentChoice(string? Agent, string? Model, string? Effort);

    /// <summary>The item with its task as it is given. Another prompt is another task: what was planned, and is being planned now, is for the old one.</summary>
    private static BacklogItem WithTask(BacklogItem item, string priority, string title, string prompt)
    {
        var updated = item with { Priority = priority, Title = title, Prompt = prompt };
        if (updated.Prompt != item.Prompt)
            updated = updated with
            {
                Plan = null, Overview = null, PlanRevision = item.PlanRevision + 1, PlanProblem = null, PlanLooks = null, PlanAnswers = null, StartAskedAt = null,
                State = item.State == BacklogStates.Ready ? BacklogStates.Entered : item.State,
            };
        return updated == item ? item : updated with { Move = EditedIn(item) };
    }

    /// <summary>
    /// Whether the item may run with <see cref="AgyAutoRules"/> now, asked only before what is risky. What its source says counts for what was imported before too; with the
    /// source gone, nobody can say that it did not have its agents ask.
    /// </summary>
    internal bool MaySkipPermissions(BacklogItem item) =>
        item is { Agent: BacklogAgents.Agy, AsksPermissions: false } && (item.SourceId is null || _store.Source(item.SourceId) is { AsksPermissions: false });

    private static BacklogMove? EditedIn(BacklogItem item) => item.Move is { } move ? move with { Edited = true } : null;

    private BacklogItem BackAsNew(BacklogItem item) => item.Unpicked() with
    {
        State = NewState, Attempts = 0, NotBefore = null, Landing = null, LandingSaid = null, WentOnAfterWord = false, Silence = null, AskedToSettle = null, Unsolved = false, Close = null, StayOpen = null, Reopened = false, Begin = null, LastMessage = null, Worked = false, ChangedPaths = null, ReleasedFiles = null, Tip = null, BranchTips = null, Reason = null, ProcessId = null,
        StartedAt = null, EndedAt = null, ExitCode = null, DaemonInstanceId = InstanceId, Owner = null,
        Checkout = null, RanIn = null, MayBeRunning = false,
        Lease = OwesItsSource(item) ? item.Lease : null,
    };

    /// <summary>
    /// A failed or finished item back in the queue, as if new (attempts cleared, its place kept). Its worktree stays on record
    /// until its next start, which keeps it among <see cref="BacklogItem.KeptWorktrees"/> unless it is removed. What an earlier
    /// attempt left off main is given up by it: its files are free. Should it be merged after all, main has moved like any other time.
    /// <c>Duplicate</c>, with the item there is: another one settles the project's old branches by now.
    /// </summary>
    public (Outcome Outcome, BacklogItem? Item) Retry(string id)
    {
        BacklogItem again;
        List<string> covered = [];
        lock (_gate)
        {
            var item = _store.Get(id);
            if (item is null) return (Outcome.NotFound, null);
            if (_reopening == id) return (Outcome.Busy, item);
            if (item.State is not (BacklogStates.Failed or BacklogStates.Finished)) return (Outcome.NotQueued, item);
            if (item.SettlesBranches)
            {
                var items = _store.List();
                if (SettlerOfAll(items, item.Project) is { } under) return (Outcome.Duplicate, under);
                covered = CoveredBySettlerOfAll(items, item.Project);
            }
            again = BackAsNew(item);
            if (!_store.Commit(put: [again], remove: covered)) return (Outcome.NotSaved, null);
        }
        foreach (var gone in covered) Gone(gone);
        Changed?.Invoke(again);
        FetchAnew(again);
        Nudge();
        return (Outcome.Done, again);
    }

    /// <summary>Pauses (or resumes) everything, or one project. Running agents are never touched.</summary>
    public Outcome SetPaused(string? project, bool paused)
    {
        lock (_gate)
        {
            BacklogPause now;
            var was = _store.Pause;
            if (project is null) now = was with { Global = paused };
            else
            {
                var set = new HashSet<string>(was.Projects, StringComparer.Ordinal);
                if (paused) set.Add(project); else set.Remove(project);
                now = was with { Projects = set };
            }
            if (!_store.Commit(pause: now)) return Outcome.NotSaved;
        }
        ServerLog.Log($"backlog: {(paused ? "paused" : "resumed")} {(project is null ? "globally" : "a project")}");
        StateChanged?.Invoke();
        Nudge();
        return Outcome.Done;
    }

    /// <summary>
    /// A project has another key now: its items, the running ones too, its sources and its measured runs go along. A pause goes
    /// along with items that wait, so that none starts by moving, and to a project that has none of its own; otherwise it ends, so
    /// that an old one does not stop a project in use. The base branch goes along where the project has none. Throws when the file does not take it: nothing is changed then.
    /// </summary>
    public void MoveProject(string from, string to, string toName)
    {
        List<BacklogItem> items;
        List<BacklogSourceConfig> sources;
        BacklogPause? pause = null;
        PlanSettings? plans = null;
        var look = false;
        List<string> doubled;
        lock (_gate)
        {
            var all = _store.List();
            items = [.. all.Where(i => i.Project == from).Select(i => i with { Project = to, ProjectName = toName })];
            doubled = DoubledByMove(items, [.. all.Where(i => i.Project == to)], to);
            sources = [.. _store.Sources().Where(s => s.Project == from).Select(s => s with { Project = to, ProjectName = toName })];
            if (_store.Pause is var was && was.Projects.Contains(from))
            {
                var set = new HashSet<string>(was.Projects, StringComparer.Ordinal);
                set.Remove(from);
                if (items.Exists(i => i.IsWaiting || i.State == BacklogStates.Starting) || all.All(i => i.Project != to)) set.Add(to);
                pause = was with { Projects = set };
            }
            if (_store.Plans is var settings && settings.BranchOf(from) is { } branch)
            {
                plans = settings.WithBranch(from, "");
                if (settings.BranchOf(to) is null) plans = plans.WithBranch(to, branch);
            }
            // Before the items: should those not be saved, the next try finds both.
            if (!_store.MoveRuns(from, to)) throw new IOException("the backlog's measured runs could not be saved");
            if (items.Count + sources.Count > 0 || pause is not null || plans is not null)
                if (!_store.Commit(put: [.. items.Where(i => !doubled.Contains(i.Id))], sources: sources, pause: pause, remove: doubled, plans: plans)) throw new IOException("the backlog could not be saved");
            if (_lastStart.Remove(from, out var last) && (!_lastStart.TryGetValue(to, out var other) || other < last)) _lastStart[to] = last;
            // What held them back is still there under the new key: nothing starts beside unfinished work until that is looked at.
            if (items.Count > 0)
            {
                look = HoldUntilSeen(to);
                if (_heldByBranches.Contains(from) && !_heldByBranches.Contains(to)) (_heldByBranches, look) = (_heldByBranches.Append(to).ToHashSet(StringComparer.Ordinal), true);
            }
        }
        if (items.Count + sources.Count == 0 && pause is null && plans is null) return;
        ServerLog.Log($"backlog: {items.Count} items and {sources.Count} sources of {from} moved to {to}");
        foreach (var id in doubled) Gone(id);
        foreach (var item in items.Where(i => !doubled.Contains(i.Id))) Changed?.Invoke(item);
        if (look) FollowSoon();
        StateChanged?.Invoke();
        Nudge();
    }

    // ---- reads ------------------------------------------------------------------------------------------------

    public IReadOnlyList<BacklogItem> List() => _store.List();

    public BacklogPause Pause => _store.Pause;

    public int RunningCount
    {
        get { lock (_gate) return SlotsHeld(_store.List()); }
    }

    /// <summary>Running items whose agent is done and whose slot is free: their terminals wait for the user.</summary>
    public int FinishedWaitingCount
    {
        get { lock (_gate) return _store.List().Count(IsFinishedWaiting); }
    }

    /// <summary>
    /// Both counts as one, for a list reply. A start under way may still go back (its item then waits again), and the tick
    /// compares with the counts it told last: a reply that says others makes the next tick tell them all again.
    /// </summary>
    internal (int Running, int FinishedWaiting) CountsForReply()
    {
        lock (_gate)
        {
            var items = _store.List();
            var now = (SlotsHeld(items), items.Count(IsFinishedWaiting));
            if (now != _toldCounts) _toldCounts = (-1, -1);
            return now;
        }
    }

    /// <summary>
    /// Why the machine has no room for the next item, as its capacity provider last said; null when it did not say so. Unlike
    /// <see cref="CapacityNow"/>, never the running cap, which the plan counts by itself.
    /// </summary>
    public string? NoRoom => _blocked is { Wait: BacklogWaits.Capacity } b ? b.Text ?? "the machine is full" : null;

    /// <summary>The capacity answer now (for the window's header): that nothing can be saved, else the provider's, else the running cap's.</summary>
    public (string? Provider, string State, string? Text) CapacityNow()
    {
        if (_store.SaveError is { } notSaved) return (Capacity?.Name, BacklogRoom.Unknown, notSaved);
        var blocked = _blocked;
        if (blocked is { Wait: BacklogWaits.Capacity } b) return (Capacity?.Name, BacklogRoom.Full, b.Text);
        if (blocked is { Wait: BacklogWaits.RunningCap } r) return (Capacity?.Name, BacklogRoom.Full, r.Text);
        if (blocked is { Wait: BacklogWaits.NoSession } n) return (Capacity?.Name, BacklogRoom.Unknown, n.Text);
        return (Capacity?.Name, BacklogRoom.Free, null);
    }

    /// <summary>Why a queued item is not running yet, decided here so every client says the same thing.</summary>
    public (string? Wait, string? Text) WaitOf(BacklogItem item, IReadOnlyList<BacklogItem>? all = null)
    {
        if (item is { UnassignedHost: true, IsWaiting: true, HeldAt: null }) return (BacklogWaits.NoHost, NoHostText);
        if (!PlansFirst && item is { State: BacklogStates.Entered, HeldAt: not null }) return (BacklogWaits.Held, HeldText(item));
        if (!item.MayStart) return (null, null);
        if (PausedNow(item) is { } paused) return paused;
        var pause = HeldNow;
        var now = Now;
        if (item.NotBefore is { } nb && nb > now)
            return (BacklogWaits.RetryLater, $"Trying again in {Math.Max(1, (int)Math.Ceiling((nb - now).TotalSeconds))}s");
        var items = all ?? _store.List();
        var head = BacklogOrder.Next(items, pause, _lastStart, now);
        if (head is not null && head.Id != item.Id) return (BacklogWaits.Behind, "Queued");
        if (_blocked is { } b) return (b.Wait, b.Text);
        return (null, null);
    }

    /// <summary>The pause that keeps an item from starting, or null.</summary>
    private (string Wait, string Text)? PausedNow(BacklogItem item)
    {
        var pause = _store.Pause;
        return pause.Global ? (BacklogWaits.Paused, "The backlog is paused")
            : pause.Projects.Contains(item.Project) ? (BacklogWaits.ProjectPaused, $"{item.ProjectName} is paused")
            : HeldNow.Blocks(item) ? (BacklogWaits.Leftovers, LeftoversText(item.Project))
            : null;
    }

    /// <summary>Why an item that was taken to start may not begin after all, or null.</summary>
    private (string Wait, string Text)? MayNotBegin(BacklogItem item) =>
        ServerEnds() ? (BacklogWaits.NoSession, ServerEndsText) : _displaced ? (BacklogWaits.NoSession, AnotherServesText)
            // Its project may have got another key since it was taken, and its pause with it.
            : PausedNow(item with { Project = (_store.Get(item.Id) ?? item).Project });

    /// <summary>
    /// A pause, or the server's end, came while the item was getting ready to start: it goes back to the queue, and it is no
    /// failed try.
    /// </summary>
    private sealed class BacklogHeldException((string Wait, string Text) held) : Exception(held.Text)
    {
        public string Wait { get; } = held.Wait;
    }

    // ---- slots (DESIGN.md §5.2) -----------------------------------------------------------------------------------

    /// <summary>What is known about a running item's agent (<c>ProcessRpcHandler.BacklogFactsOf</c>); null: it counts as working.</summary>
    public Func<string, BacklogAgentFacts?> FactsOf { get; set; } = _ => null;

    /// <summary>A running item's slot when its agent is not working; null while it works, or for an item not running.</summary>
    public BacklogSlot? SlotOf(BacklogItem item)
    {
        lock (_gate) return item.State == BacklogStates.Running ? SlotFor(item) : null;
    }

    /// <summary>
    /// The slot as it counts. An agent need not say how its turn ended while nothing of its item is left to do; that is read from the
    /// record each time, so a daemon that takes over knows it too, and it ends with the record. Under <c>_gate</c>.
    /// </summary>
    private BacklogSlot? SlotFor(BacklogItem item) =>
        SlotNotBegun(item) ?? (KnownSlot(item) is { } slot
            ? item.IsFreed && slot.Kind == BacklogSlotKind.Unsure ? slot with { Free = true } : slot
            : null);

    /// <summary>Whether an item counts towards <see cref="MaxRunning"/>. Under <c>_gate</c>.</summary>
    private bool HoldsSlot(BacklogItem i) =>
        i.IsActive && !(i.State == BacklogStates.Running && SlotFor(i) is { Free: true });

    /// <summary>
    /// Running items whose terminal is not here: it may still be handed over, or be taken over late after a crash. Nothing is known of their
    /// agents until then, so they hold their slots; what was kept of their rest is left as it is, for the look that finds the terminal.
    /// </summary>
    private readonly HashSet<string> _away = new(StringComparer.Ordinal);

    /// <summary>The slot of an agent known to rest; null: it works, or nothing is known of it. Under <c>_gate</c>.</summary>
    private BacklogSlot? KnownSlot(BacklogItem item) => _away.Contains(item.Id) ? null : _store.RestOf(item)?.Slot;

    private bool IsFinishedWaiting(BacklogItem i) =>
        i.State == BacklogStates.Running && i.NotBegun is null && KnownSlot(i) is { Finished: true };

    /// <summary>Reads every running item's agent, and the chats' threads, and moves the slots on.</summary>
    private void RefreshSlots()
    {
        RecountThreads?.Invoke();
        LookAtBeginnings();
        ReadSlots();
    }

    /// <summary>One reader at a time: what an older look saw is never written over a newer one. Taken before <c>_gate</c>, never under it.</summary>
    private readonly Lock _slotReads = new();

    /// <summary>
    /// The agents alone. The facts are read outside <c>_gate</c>. One that goes on holds its files again in the step that sees it
    /// (<see cref="GoesOn"/>), before anything else can start.
    /// </summary>
    private void ReadSlots()
    {
        List<BacklogItem> wentOn = [], done = [];
        lock (_slotReads) ReadSlotsInto(wentOn, done);
        if (wentOn.Count + done.Count == 0) return;
        foreach (var i in done)
        {
            ServerLog.Log($"backlog: {i.Id}'s agent had said that it is done, and its turn is over; its files are free until it goes on");
            Changed?.Invoke(i);
        }
        foreach (var i in wentOn)
        {
            ServerLog.Log($"backlog: {i.Id}'s agent went on; it holds its files again");
            Changed?.Invoke(i);
        }
        Settle();
        // At once, so that what it does from now on is told from what it had done.
        if (done.Count > 0) LookAtOnce([.. done.Select(i => i.Id)]);
    }

    private void ReadSlotsInto(List<BacklogItem> wentOn, List<BacklogItem> done)
    {
        var read = new Dictionary<string, (BacklogItem Item, BacklogAgentFacts? Facts)>(StringComparer.Ordinal);
        foreach (var i in _store.List())
        {
            if (i.State != BacklogStates.Running || i.ProcessId is not { } pid) continue;
            try { read[i.Id] = (i, SinceReopened(i, FactsOf(pid))); }
            catch (Exception ex)
            {
                // Unread is not idle: it goes on holding its slot.
                read[i.Id] = (i, null);
                ServerLog.Log($"backlog: reading {i.Id}'s agent failed ({ex.GetType().Name})");
            }
        }
        lock (_gate)
        {
            var now = Now;
            var resting = new List<RestingAgent>();
            _away.Clear();
            foreach (var gone in _saidBefore.Keys.Where(id => !read.ContainsKey(id)).ToList()) _saidBefore.Remove(gone);
            foreach (var gone in _asked.Keys.Where(id => !read.ContainsKey(id)).ToList()) _asked.Remove(gone);
            foreach (var (id, (seen, facts)) in read)
            {
                var kept = _store.RestOf(seen);
                if (kept is not null && facts is null && !IsLive(seen.ProcessId!))
                {
                    _away.Add(id);
                    resting.Add(kept);
                    continue;
                }
                var was = kept?.Slot;
                var slot = BacklogSlot.Next(was, facts, now, IdleGrace);
                if (slot is not null) resting.Add(new RestingAgent(id, seen.ProcessId!, seen.DaemonInstanceId, slot));
                if (!_displaced && GoesOn(was, slot) && _store.Get(id) is { IsFreed: true } freed)
                {
                    if (freed.LandingSaid is not null) _saidBefore[id] = freed;
                    var holds = BegunByUser(was, facts) ? BacklogClosingWord.TakeBack(freed) : BacklogClosingWord.Suspend(freed);
                    _store.Put(holds);
                    wentOn.Add(holds);
                }
                else if (!_displaced && CarryOutWord(_store.Get(id), slot) is { } said)
                {
                    _store.Put(said);
                    done.Add(said);
                }
                if (!_displaced && _store.Get(id) is { State: BacklogStates.Running } spoken && WithoutOldWord(spoken, was, facts) is { } unsaid) _store.Put(unsaid);
                if (!_displaced && WithoutOldStay(_store.Get(id), was, slot, facts) is { } mayClose) _store.Put(mayClose);
                if (_asked.TryGetValue(id, out var asked) && BacklogSlotRule.AsksUser(facts) != asked.Since is not null)
                    _asked[id] = asked.Since is { } since ? (asked.Total + (now - since), null) : (asked.Total, now);
                if (slot is { Finished: true } && was is not { Finished: true })
                {
                    // The look that sees it may come long after the grace (a restart in between); the agent did not work then.
                    var free = slot.Since + IdleGrace;
                    if (_store.Get(id) is { State: BacklogStates.Running } item) AgentFinished(item, free < now ? free : now);
                    ServerLog.Log($"backlog: {id}'s agent is finished; its slot is free");
                }
                else if (slot is { Free: true } && was is not { Free: true })
                    ServerLog.Log($"backlog: {id}'s agent only waits; its slot is free until it goes on");
                else if (slot is not { Free: true } && was is { Free: true })
                    ServerLog.Log($"backlog: {id}'s agent {(slot is null ? "went on" : "needs its slot")}; it holds a slot again");
            }
            // After what became of the items: cut short in between, the next daemon sees the same change again.
            _store.SetSlots(resting);
            _slotsReadAt = now;
        }
    }

    /// <summary>
    /// An item's agent is finished: it rests with nothing left to do, or its terminal ended well. Told of both, so it may come twice for one start;
    /// how long the item held its slot is kept the first time. Under <c>_gate</c>.
    /// </summary>
    private void AgentFinished(BacklogItem item, DateTime end)
    {
        AgentIsFinished?.Invoke(item.Id);
        if (item.Reopened || item.StartedAt is not { } start || end <= start) return;
        double? waited = _asked.TryGetValue(item.Id, out var asked)
            ? Math.Clamp((asked.Total + (asked.Since is { } since ? end - since : TimeSpan.Zero)).TotalSeconds, 0, (end - start).TotalSeconds) : null;
        _store.AddRun(new BacklogRun(item.Id, item.Project, item.Agent!, start, end, waited));
    }

    /// <summary>
    /// The cap's text when the slot <paramref name="item"/> is starting into has gone: booking room, taking the source's lease
    /// and making a worktree take a while, and a finished agent the user prompted meanwhile holds its slot again.
    /// </summary>
    /// <param name="mayPassLimit">The user started it over the limit: who went on is still seen, as its files may be taken.</param>
    private string? SlotLostWhileStarting(BacklogItem item, bool mayPassLimit)
    {
        RefreshSlots();
        if (mayPassLimit) return null;
        lock (_gate)
        {
            var items = _store.List();
            var others = items.Count(i => i.Id != item.Id && HoldsSlot(i)) + _threads.Count;
            return NoPlaceFor(item.Agent!, others, others, items);
        }
    }

    /// <summary>Why the running cap holds the next item back, naming the idle agents that hold a slot. Under <c>_gate</c>.</summary>
    private string RunningCapText(int running, IReadOnlyList<BacklogItem> items)
    {
        var text = _threads.Count > 0 ? $"{running} of {MaxRunning} agents running ({_threads.Count} in chat threads)"
            : $"{running} of {MaxRunning} backlog agents running";
        // Below the limit, what holds the next start back is the turn of a thread that asked first.
        if (running < MaxRunning) text += "; a chat's thread is next";
        var idle = items.Where(HoldsSlot)
            .Select(i => (Item: i, Slot: SlotFor(i)))
            .Where(x => x.Slot is { Text: not null })
            .OrderBy(x => x.Slot!.Since).ToList();
        foreach (var (item, slot) in idle.Take(MaxNamedIdle))
            text += $"; “{ShortTitle(item.Title)}” idle since {IdleSinceText(slot!.Since)}: {slot.Why}";
        return idle.Count > MaxNamedIdle ? text + $"; {idle.Count - MaxNamedIdle} more idle" : text;
    }

    private const int MaxNamedIdle = 3;

    private static string ShortTitle(string title) => title.Length > 40 ? title[..39] + "…" : title;

    /// <summary>How the user reads the times in a wait's text.</summary>
    internal Func<ViewerFormats> Formats { get; init; } = () => ViewerFormatsBook.Here;

    /// <summary>The user's day and time, never an age: the text is told once per change, not once per minute.</summary>
    private string IdleSinceText(DateTime since) => Formats().DayClock(new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc)), _time.GetUtcNow());

    /// <summary>
    /// What subscribers were last told about an item besides its record: a queued one's wait (with the running cap's text,
    /// which names who holds the slots), a running one's slot. Never a countdown, which would be news every tick.
    /// </summary>
    private string ToldKey(BacklogItem i, IReadOnlyList<BacklogItem> items)
    {
        if (i.State == BacklogStates.Running) return SlotFor(i) is { } s ? $"{s.Finished}|{s.Since:O}|{s.Text}" : "";
        var (wait, text) = WaitOf(i, items);
        return wait is BacklogWaits.RunningCap or BacklogWaits.NotSaved ? wait + "|" + text : wait ?? "";
    }

    internal static string NewId() => "bl_" + Guid.NewGuid().ToString("N")[..10];

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer?.Dispose();
        _lookTimer?.Dispose();
        _followTimer?.Dispose();
        _closing.Cancel();
        Main?.Fetching.EndAll();
        if (_displaced) _store.Flush(); // the last chance to say how its items ended
    }
}

/// <summary>How a backlog item and its terminal are named (#149: a terminal is named by its project, then its title).</summary>
internal static class BacklogNames
{
    public const int MaxTitleChars = 120;
    public const int DefaultTitleChars = 60;

    /// <summary>The first non-empty line of the prompt, cut to <see cref="DefaultTitleChars"/>.</summary>
    public static string TitleFrom(string prompt)
    {
        var line = prompt.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "Agent session";
        return line.Length <= DefaultTitleChars ? line : line[..(DefaultTitleChars - 1)].TrimEnd() + "…";
    }

    /// <summary>The terminal's title: <c>project: title</c>, which the rail and the dock lead with.</summary>
    public static string TerminalName(BacklogItem item) => $"{item.ProjectName}: {item.Title}";
}
