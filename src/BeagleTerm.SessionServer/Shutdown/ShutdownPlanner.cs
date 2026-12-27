using System.Globalization;
using BeagleTerm.SessionServer.Events;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>One live terminal as a pending shutdown sees it: who it is, and what it is doing (the activity vocabulary).</summary>
/// <param name="Cwd">Where it runs, for a person to recognise it ("claude in ~/work/agnt"); the host's home is <c>~</c>. Null when unknown.</param>
/// <param name="Agent">The agent program it runs, or null (what the shutdown ledger records; never on the wire).</param>
/// <param name="CommandLine">What it runs, joined, for the ledger's not-re-runnable patterns; never on the wire or logged.</param>
/// <param name="RunOnce">Its spawn said it must not run twice (<c>process.spawn {once}</c>).</param>
internal sealed record ShutdownTerminal(string ProcessId, string? PaneId, string Name, string State, string? Cwd = null,
    string? Agent = null, string? CommandLine = null, bool RunOnce = false)
{
    /// <summary>The ledger's record of it, when the host knows more than these fields (an operation's spawn, a shell's agent).</summary>
    public LedgerTerminal? Record { get; init; }

    /// <summary>
    /// It is an agent CHAT, not a terminal a person types into: a <c>/claude</c> pipes process. A live upgrade sorts it
    /// with the other chats (<see cref="BeagleTerm.Utilities.LiveUpgradePolicy.ClassifyChat"/>) instead of counting it.
    /// </summary>
    public bool Chat { get; init; }

    /// <summary>A shell whose text is saved for the one opened in its place (the host's one rule): the only kind a replace asks about.</summary>
    public bool SavesText { get; init; }

    /// <summary>For a <see cref="Chat"/>: its conversation can be resumed (a recorded resume identity).</summary>
    public bool Resumable { get; init; }

    public LedgerTerminal ForLedger() => (Record ?? new(ProcessId, State, Agent, CommandLine, RunOnce)) with { Chat = Chat, Resumable = Resumable };

    /// <summary>
    /// It runs a service that this server restarts: asked to leave before the stop (<see cref="IShutdownHost.LeaveServicesAsync"/>) and started again by
    /// the next server. It is meant to stay on, so no plan waits for it to be idle, whatever it says it is doing.
    /// </summary>
    public bool Service { get; init; }

    /// <summary>Only a working terminal has something a stop would cut short; idle, needs-input and unknown do not.</summary>
    public bool IsWorking => !Service && State == ActivityClassifier.Working;

    /// <summary>A terminal waiting on the user: a stop would not cut work short, but it would lose the question.</summary>
    public bool NeedsInput => !Service && State == ActivityClassifier.NeedsInput;

    /// <summary>
    /// What an until-idle plan waits for: working, or waiting on the user. A replace deferred "until idle" must never
    /// proceed under a permission prompt or a question the user has not answered yet.
    /// </summary>
    public bool IsBusy => IsWorking || NeedsInput;

    public object Wire() => new { processId = ProcessId, paneId = PaneId, name = Name, state = State, cwd = Cwd };
}

/// <summary>
/// Whether a replace of this daemon can be a LIVE UPGRADE (docs/design/live-upgrade.md) — every terminal handed to the
/// new daemon, still running — and if so which terminals move. The one place that is decided: the daemon knows what can
/// move (a PTY terminal in its PTY host, or on Linux by descriptor), and what cannot (a pipes process such as /claude,
/// a PowerShell runspace, an ACP chat — see §4). The window renders the answer and never re-decides it.
/// </summary>
/// <param name="Available">The daemon's handover preflight passes now.</param>
/// <param name="Reason">Why it cannot, for a person ("a terminal ... was started outside the PTY host"), when it cannot.</param>
/// <param name="Moving">The terminals (process ids) a live upgrade hands over. Empty when unavailable.</param>
/// <param name="Shells">PowerShell sessions whose runspace a live upgrade rebuilds: their state restarts, their tab stays.</param>
internal sealed record LiveUpgradeReadiness(bool Available, string? Reason, IReadOnlySet<string> Moving, int Shells = 0)
{
    /// <summary>What could not be saved, for a person: an upgrade now would be refused over it, one later may not.</summary>
    public string? NotSaved { get; init; }

    public static LiveUpgradeReadiness Unavailable(string reason) => new(false, reason, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>True when <paramref name="t"/> keeps running through the upgrade.</summary>
    public bool Moves(ShutdownTerminal t) => Available && Moving.Contains(t.ProcessId);
}

/// <summary>What a draining daemon says about itself: the plan it drains for, and what that plan is still waiting on.</summary>
internal sealed record DrainState(string PlanId, string Action, int Working, int NeedsInput);

/// <summary>The daemon's own parts a <see cref="ShutdownPlanner"/> acts through. A test gives it a fake.</summary>
internal interface IShutdownHost
{
    /// <summary>Every live terminal that can be told: not exited, not a read-only feed.</summary>
    IReadOnlyList<ShutdownTerminal> Terminals();

    /// <summary>Puts one note from BeagleTerm in a terminal's mailbox. False when it did not land (the terminal went, or its box is full).</summary>
    Task<bool> MailAsync(string processId, string text, CancellationToken ct);

    /// <summary>Raises an event on the daemon's stream.</summary>
    void Emit(string type, object data);

    /// <summary>
    /// A cancelled plan: the agent the note made park (it was working at the announcement) is told to carry on once it
    /// is idle at its prompt. Best effort; a host without auto-continue does nothing.
    /// </summary>
    void ContinueParked(LedgerDecision decision) { }

    /// <summary>
    /// Work that is not a terminal but is cut off all the same: PowerShell commands still running, agent chats. Recorded
    /// with the terminals, under the same rule (<see cref="ShutdownLedger"/>). A host without any returns none.
    /// </summary>
    IReadOnlyList<LedgerTerminal> OtherWork() => [];

    /// <summary>The project a folder is in on this host, or null when it is in none. A host without projects knows none.</summary>
    (string Key, string Name)? ProjectOf(string folder) => null;

    /// <summary>Tells every attached client (bounded, best effort) — what the window shows its banner from.</summary>
    void NotifyClients(string method, object payload);

    /// <summary>Whether a replace can hand the terminals over live, and which (<see cref="LiveUpgradeReadiness"/>). A host without it cannot.</summary>
    LiveUpgradeReadiness LiveUpgrade() => LiveUpgradeReadiness.Unavailable("this session server cannot upgrade live");

    /// <summary>
    /// The final step of a STOP: save state, tell the clients which instance is going, end the run loop —
    /// the body <c>server.shutdown</c> has always run. Never called for a replace, which is the replacer's act.
    /// </summary>
    Task FinalStopAsync(string reason, CancellationToken ct);

    /// <summary>
    /// An update is about to end the terminals that are not in <paramref name="moved"/>: what their shells show is saved for the ones
    /// opened in their place. Returns those it is saved of. Bounded, never throws.
    /// </summary>
    Task<IReadOnlySet<string>> SaveScreensAsync(IReadOnlySet<string>? moved) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    /// <summary>
    /// Whether what shells show is saved here at all. False when it is switched off, by the user or an administrator: that the text
    /// goes is known then, and no replace asks about it.
    /// </summary>
    bool SavesScreens => true;

    /// <summary>The server is about to stop: asks its services to leave, and starts none. Ends when they have; bounded.</summary>
    Task LeaveServicesAsync() => Task.CompletedTask;

    /// <summary>The server goes on after all: the services that were asked to leave run again.</summary>
    void StayServices() { }

    /// <summary>
    /// The plan's notice for the user, in the host's own queue (<see cref="Posts.HostNotices"/>): said when the plan begins
    /// and when it changes, taken back when it ends. The daemon decides what the notice is; the window only renders it.
    /// </summary>
    void PlanNotice(ShutdownNotice notice) { }
}

/// <summary>
/// A plan as the user is told of it (<see cref="IShutdownHost.PlanNotice"/>). <paramref name="State"/>:
/// <see cref="ShutdownPlanner.StatePending"/>, <see cref="ShutdownPlanner.StateProceeding"/> or
/// <see cref="ShutdownNotice.Cancelled"/>.
/// </summary>
internal sealed record ShutdownNotice(string Id, string State, string Action, string Reason, bool Live, bool UntilIdle)
{
    /// <summary>The plan's open question (<see cref="UnsavedQuestion"/>), or null.</summary>
    public UnsavedQuestion? Question { get; init; }

    internal const string Cancelled = "cancelled";
}

/// <summary>
/// What a replace asks before it ends these shells: what they show could not be saved. Open until the user goes on or cancels the
/// plan, or the text is saved after all; no deadline ends it (tests/Statewalk/models/checked/replace-asks-unsaved.kdl).
/// </summary>
/// <param name="CutsWork">The replace does not wait for idle: going on also ends what still works.</param>
/// <param name="Number">Another one each time other shells are named, so that an answer is only ever about the ones the user read.</param>
internal sealed record UnsavedQuestion(long Number, IReadOnlyList<ShutdownTerminal> Shells, bool CutsWork = false);

/// <summary>What a requester asks for (<c>server.announceShutdown</c>, or <c>server.shutdown</c> without <c>immediately</c>).</summary>
/// <param name="Action"><see cref="ShutdownPlanner.ActionStop"/>: the daemon ends itself when the plan proceeds. <see cref="ShutdownPlanner.ActionReplace"/>: it only says so; the replacer ends it.</param>
/// <param name="Grace">How long agents are given. Zero proceeds at once.</param>
/// <param name="WhenIdle">Proceed as soon as no terminal is working, if that comes before the deadline.</param>
/// <param name="Immediately">On a plan already pending: proceed now. On none: a plan that proceeds at once.</param>
/// <param name="UntilIdle">
/// No deadline: proceed only once no terminal is working OR waiting on the user, however long that takes
/// ("Replace when idle"). <paramref name="Grace"/> is ignored. Joining a pending plan with it removes that plan's deadline.
/// </param>
/// <param name="LiveUpgrade">
/// The replacer will try a live upgrade first (the window's deploy runs the new build's <c>--upgrade-daemon</c>, unless
/// <c>BEAGLE_LIVE_UPGRADE=off</c>). A fact from the requester; whether it CAN is this daemon's answer
/// (<see cref="IShutdownHost.LiveUpgrade"/>). When both hold the plan is live: it waits only for what will not move.
/// </param>
/// <param name="AskUnsaved">
/// Of a replace the user asked for, by a replacer that waits while the plan asks (<see cref="UnsavedQuestion"/>). Only who starts the plan
/// says so: a replacer that does not know the question would stop waiting, and replace.
/// </param>
internal sealed record ShutdownRequest(string Action, string Reason, TimeSpan Grace, bool WhenIdle, bool Immediately,
    string? ReplaceWith, string RequestedBy, bool UntilIdle = false, bool LiveUpgrade = false, TimeSpan? AskAfter = null,
    bool AskUnsaved = false)
{
    /// <summary>
    /// Whether the replacer that asked is gone (its connection ended). Nobody would carry out a plan that asks then, and the user would
    /// be asked for nothing.
    /// </summary>
    public Func<bool>? RequesterGone { get; init; }

    /// <summary>The replacer's next connection takes up a plan that waits for idle, so that one outlives its connection.</summary>
    public bool Resumes { get; init; }
}

/// <summary>A plan as a client reads it.</summary>
/// <remarks>An until-idle plan has no deadline: <see cref="Deadline"/> and <see cref="RemainingMs"/> are -1 and the wire omits them.</remarks>
internal sealed record ShutdownPlanView(string Id, string Action, string Reason, string RequestedBy, string State,
    string? Trigger, long StartedAt, long Deadline, long RemainingMs, int GraceSeconds, bool WhenIdle, string? ReplaceWith,
    int Working, bool Ready, IReadOnlyList<ShutdownTerminal> Terminals, bool UntilIdle = false, int NeedsInput = 0,
    int Refused = 0, bool Live = false, int Moving = 0, bool Overdue = false)
{
    /// <summary>How many of <see cref="Terminals"/> (and of the counts) are busy agent chats rather than terminals.</summary>
    public int BusyChats { get; init; }

    /// <summary>The plan asks before it ends a shell whose text is not saved (<see cref="ShutdownRequest.AskUnsaved"/>).</summary>
    public bool AskUnsaved { get; init; }

    /// <summary>The question it asks now, or null.</summary>
    public UnsavedQuestion? Question { get; init; }

    /// <summary>
    /// A pending until-idle plan drains: new work is refused until it proceeds or is cancelled (<see cref="DrainPolicy"/>).
    /// A live plan does not: a new terminal moves with the others, so there is nothing to hold it for.
    /// </summary>
    public bool Draining => UntilIdle && !Live && State == ShutdownPlanner.StatePending && Question is null;

    public object Wire(bool update = false) => new
    {
        id = Id,
        action = Action,
        reason = Reason,
        requestedBy = RequestedBy,
        state = State,
        trigger = Trigger,
        startedAt = StartedAt,
        deadline = UntilIdle ? (long?)null : Deadline,
        remainingMs = UntilIdle ? (long?)null : RemainingMs,
        graceSeconds = GraceSeconds,
        whenIdle = WhenIdle,
        untilIdle = UntilIdle,
        replaceWith = ReplaceWith,
        working = Working,
        needsInput = NeedsInput,
        ready = Ready,
        draining = Draining,
        refused = Refused,
        // A live upgrade: `terminals`, `working` and `needsInput` are what it cuts off; `moving` keep running.
        liveUpgrade = Live,
        moving = Moving,
        // An until-idle plan the requester asked to hear back from (askAfterSeconds): the wait has gone on that long.
        overdue = Overdue,
        // It proceeds only once the text of every shell it ends is saved, or the user goes on without: `unsaved` names those it asks about.
        askUnsaved = AskUnsaved,
        unsaved = Question?.Shells.Select(t => t.Wire()).ToArray(),
        // Going on ends what works too: this replace does not wait for idle.
        cutsWork = Question?.CutsWork,
        update,
        instanceId = SessionServer.InstanceId,
        terminals = Terminals.Select(t => t.Wire()).ToArray(),
    };
}

/// <summary>
/// The result of <see cref="ShutdownPlanner.AnnounceAsync"/>.
/// </summary>
/// <param name="AlreadyPending">A plan was already in force; this request joined it.</param>
/// <param name="FinalStop">
/// Set when a stop plan proceeded inside the call and its final step is now due. Run it AFTER the reply is
/// written: a reply written after the run loop is being torn down never arrives.
/// </param>
internal sealed record ShutdownAnnounced(ShutdownPlanView Plan, bool AlreadyPending, Func<Task>? FinalStop);

/// <summary>
/// One piece of work a stop or replace would end, with whose it is: a deploy that runs by itself reads from this whether it would
/// cut off work of a project that is not its own (<c>items</c> in <c>server.shutdownPreview</c>).
/// </summary>
/// <param name="Kind"><c>chat</c>, <c>command</c>, <c>agent</c> (a terminal that runs an agent program) or <c>terminal</c>.</param>
/// <param name="Id">The process id of a terminal; for the others the id the ledger knows it by (<see cref="LedgerKinds"/>).</param>
/// <param name="Cwd">The folder it works in, the host's home as <c>~</c>. Null when unknown.</param>
/// <param name="Project">The project of that folder. Null when it is in none, or unknown.</param>
internal sealed record CutItem(string Kind, string Id, string? Name, string? Agent, string State, string? Cwd, (string Key, string Name)? Project)
{
    /// <summary>
    /// Whether what this terminal shows was saved just now, so that the one opened in its place has it. Null when that was not asked
    /// (<c>saveScreens</c>), and for a chat or a command, which show nothing.
    /// </summary>
    public bool? TextSaved { get; init; }

    public object Wire() => new
    {
        kind = Kind, id = Id, name = Name, agent = Agent, state = State, cwd = Cwd,
        project = Project is { } p ? new { key = p.Key, name = p.Name } : null,
        textSaved = TextSaved,
    };
}

/// <summary>
/// What a stop or replace would end, asked BEFORE anyone asks for one (<c>server.shutdownPreview</c>): every live terminal
/// with its activity state, the counts a person decides on, and the plan already in force if there is one. A dry run —
/// nothing is announced, mailed or started.
/// </summary>
/// <remarks>
/// Asked for a replace the requester will try live (<c>liveUpgrade: true</c>) and the daemon can do it, the counts and the
/// list are what the replace CUTS OFF — terminals that cannot move — with <see cref="Moving"/> keeping running, and the
/// non-terminal work that restarts (<see cref="Commands"/>, <see cref="Chats"/>, <see cref="Shells"/>). So a window that
/// predates the live fields still reads "stops N terminals" right: N is what stops.
/// </remarks>
internal sealed record ShutdownPreview(IReadOnlyList<ShutdownTerminal> Terminals, int Total, int Working, int NeedsInput,
    int Idle, int GraceSeconds, ShutdownPlanView? Plan)
{
    /// <summary>The replace is a live upgrade: only what is listed is cut off.</summary>
    public bool Live { get; init; }

    /// <summary>Asked about a live upgrade and the daemon cannot do one: why (for a person). Null otherwise.</summary>
    public string? LiveUnavailable { get; init; }

    /// <summary>A live upgrade is possible, but not before this is saved (<see cref="LiveUpgradeReadiness.NotSaved"/>). Null otherwise.</summary>
    public string? NotSaved { get; init; }

    /// <summary>Terminals a live upgrade hands over, still running.</summary>
    public int Moving { get; init; }

    /// <summary>PowerShell commands running now (a live upgrade cuts them off; the ledger restarts what may run again).</summary>
    public int Commands { get; init; }

    /// <summary>Agent chats (ACP): a live upgrade restarts them, resuming their conversation.</summary>
    public int Chats { get; init; }

    /// <summary>PowerShell sessions whose runspace a live upgrade rebuilds.</summary>
    public int Shells { get; init; }

    /// <summary>
    /// The chats a live upgrade cuts, sorted (<see cref="BeagleTerm.Utilities.LiveUpgradePolicy.ClassifyChat"/>): ACP chats
    /// and <c>/claude</c> pipes processes that do not move. Those are then NOT in <see cref="Total"/> and its counts, which
    /// are the other terminals cut. Null for a preview that is not a live upgrade.
    /// </summary>
    public BeagleTerm.Utilities.ChatClassCounts? ChatClasses { get; init; }

    /// <summary>Nothing would be cut short or lose a question: replacing at once needs no warning.</summary>
    public bool Quiet => Working == 0 && NeedsInput == 0 && (!Live || Commands == 0) && ChatClasses is not { Defers: > 0 };

    /// <summary>What would be cut off, by kind (<c>agent</c> per agent program, <c>terminal</c>, <c>command</c>, <c>chat</c>).</summary>
    public IReadOnlyList<BeagleTerm.Utilities.UpgradeCut> Cuts { get; init; } = [];

    /// <summary>Every piece of work that would end, idle ones too, none left out for length: a chat that resumes is in it as well.</summary>
    public IReadOnlyList<CutItem> Items { get; init; } = [];

    /// <summary>False when the chats and commands could not be read, so <see cref="Items"/> may lack some.</summary>
    public bool ItemsComplete { get; init; } = true;

    /// <summary>
    /// The upgrade impacts nothing: live, and nothing at all cut off (<see cref="BeagleTerm.Utilities.LiveUpgradePolicy.IsNoImpact"/>,
    /// the one rule). The window upgrades such a server without asking and without a message.
    /// </summary>
    public bool NoImpact => ChatClasses is { } classes
        ? BeagleTerm.Utilities.LiveUpgradePolicy.IsNoImpact(Live, Total, Working, NeedsInput, Commands, classes)
        : BeagleTerm.Utilities.LiveUpgradePolicy.IsNoImpact(Live, Total, Working, NeedsInput, Commands, Chats);

    /// <summary>The upgrade waits for working chats rather than asking (<see cref="BeagleTerm.Utilities.LiveUpgradePolicy.Defers"/>).</summary>
    public bool Defer => ChatClasses is { } classes && BeagleTerm.Utilities.LiveUpgradePolicy.Defers(Live, Total, Commands, classes);

    public object Wire() => new
    {
        noImpact = NoImpact,
        defer = Defer,
        chatClasses = ChatClasses is { } cc ? new { defers = cc.Defers, resumes = cc.Resumes, asks = cc.Asks } : null,
        recommendLater = BeagleTerm.Utilities.LiveUpgradePolicy.RecommendLater(Working, NeedsInput, Commands, ChatClasses?.Defers ?? 0),
        cuts = Cuts.Select(c => new { kind = c.Kind, agent = c.Agent, count = c.Count, working = c.Working, needsInput = c.NeedsInput }).ToArray(),
        items = Items.Select(i => i.Wire()).ToArray(),
        itemsComplete = ItemsComplete,
        liveUpgrade = Live,
        liveUpgradeUnavailable = LiveUnavailable,
        notSaved = NotSaved,
        moving = Moving,
        commands = Commands,
        chats = Chats,
        shells = Shells,
        total = Total,
        working = Working,
        needsInput = NeedsInput,
        idle = Idle,
        other = Total - Working - NeedsInput - Idle,
        quiet = Quiet,
        graceSeconds = GraceSeconds,
        terminals = Terminals.Select(t => t.Wire()).ToArray(),
        plan = Plan?.Wire(),
        instanceId = SessionServer.InstanceId,
    };
}

/// <summary>
/// A pending shutdown: the daemon's state for "this server is about to stop or be replaced", with a reason and
/// a deadline. The daemon owns the decision; the window and the CLI only render it and pass facts.
///
/// <para>
/// <b>States.</b> No plan; <c>pending</c> (agents warned, waiting for the deadline or, with
/// <see cref="ShutdownRequest.WhenIdle"/>, for every terminal to be idle or waiting on the user);
/// <c>proceeding</c> (the wait is over: a stop runs its final step, a replace is released to the replacer).
/// An until-idle plan (<see cref="ShutdownRequest.UntilIdle"/>) is pending with no deadline at all, and proceeds only when
/// no terminal is working or waiting on the user — "Replace when idle", which must never cut an agent short.
/// <see cref="CancelAsync"/> ends a pending plan. A proceeding plan cannot be cancelled — the stop is under way.
/// </para>
/// <para>
/// <b>What starting does.</b> Raises <c>server.shutdownPending</c> on the event stream and to every client, and puts ONE
/// mailbox note from "beagleterm" in every live terminal (a terminal that appears while the plan is pending is told
/// on the next tick, once). Whether a terminal is ready comes from the activity classifier's state, never from the
/// page. Nothing here knows a transport: the replacer and the stopper are callers.
/// </para>
/// <para>
/// Nothing to warn, nothing to wait for: a plan with no terminals, or none working under when-idle, proceeds
/// inside the announce.
/// </para>
/// </summary>
internal sealed class ShutdownPlanner : IDisposable
{
    [DaemonEventType] internal const string PendingEvent = "server.shutdownPending";
    [DaemonEventType] internal const string CancelledEvent = "server.shutdownCancelled";
    [DaemonEventType] internal const string ProceedingEvent = "server.shutdownProceeding";

    internal const string ActionStop = "stop";
    internal const string ActionReplace = "replace";
    internal const string StatePending = "pending";
    internal const string StateProceeding = "proceeding";

    /// <summary>The mailbox sender's name.</summary>
    internal const string SenderName = "beagleterm";

    internal const int MaxReasonChars = 200;
    internal const int MaxTerminalsListed = 64;
    internal static readonly TimeSpan TickEvery = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan MaxGrace = TimeSpan.FromHours(1);

    /// <summary>How often an open <see cref="UnsavedQuestion"/> tries again to save the text: one try can take ten seconds.</summary>
    internal static readonly TimeSpan SaveAgainEvery = TimeSpan.FromSeconds(15);

    /// <summary>What services have to leave before the server stops: their own grace, and the moment it takes to end one that did not.</summary>
    internal static readonly TimeSpan ServicesLeave = TimeSpan.FromSeconds(15);

    /// <summary>How long a proceeding plan is held: a replacer that never came, or a stop that did not end the process, is not a state to keep for ever.</summary>
    internal static readonly TimeSpan ProceedingHold = TimeSpan.FromMinutes(2);

    /// <summary><c>BEAGLE_SHUTDOWN_GRACE_SECONDS</c>, else 30s: the deadline of a stop that names none.</summary>
    internal static TimeSpan DefaultGrace
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable("BEAGLE_SHUTDOWN_GRACE_SECONDS");
            return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s >= 0
                ? TimeSpan.FromSeconds(Math.Min(s, MaxGrace.TotalSeconds))
                : TimeSpan.FromSeconds(30);
        }
    }

    private sealed class Plan
    {
        public required string Id;
        public required string Action;
        public required string Reason;
        public required string RequestedBy;
        public required DateTimeOffset StartedAt;
        public required DateTimeOffset Deadline;
        public required TimeSpan Grace;
        public bool WhenIdle;
        public bool UntilIdle;
        /// <summary>A live upgrade (<see cref="ShutdownRequest.LiveUpgrade"/> and the daemon can): waits only for what will not move.</summary>
        public bool Live;
        public TimeSpan? AskAfter;
        public string? ReplaceWith;
        public string State = StatePending;
        public string? Trigger;
        public DateTimeOffset ProceededAt;
        public readonly HashSet<string> Mailed = new(StringComparer.Ordinal);
        /// <summary>The terminals whose note asks them to stop (guarded by _gate): a cancel tells the agents among these to carry on, and no other.</summary>
        public readonly HashSet<string> ToldToStop = new(StringComparer.Ordinal);
        public string LastSignature = "";
        public int Refused;
        public bool AskUnsaved;
        public Func<bool>? RequesterGone;
        public bool Resumes;
        /// <summary>Another one when the user chooses to wait for idle: what ended the wait before that no longer counts.</summary>
        public int Wait;
        /// <summary>What it asks now, and what ended its wait: that is what goes on once the question is over.</summary>
        public UnsavedQuestion? Question;
        public string? HeldTrigger;
        public long Asked;
        public DateTimeOffset SaveAgainAt;
        /// <summary>The services were asked to leave (guarded by _gate): it goes on when they have, or at <see cref="LeaveUntil"/>.</summary>
        public Task? Leaving;
        public DateTimeOffset LeaveUntil;
        /// <summary>Nothing ran when it was announced, but a service was on its way (guarded by _gate): the tick goes on as soon as that has left.</summary>
        public bool OnlyServices;
        /// <summary>The shells the user goes on without the text of.</summary>
        public readonly HashSet<string> GoOnWithout = new(StringComparer.Ordinal);
        /// <summary>
        /// The announcement is still telling the terminals (guarded by _gate). The tick leaves the plan alone until it is
        /// done: the announcer decides whether nothing is left to wait for, and runs the final stop after its reply. A
        /// tick that found the terminals idle meanwhile stopped the daemon before it had answered, and the caller
        /// killed it as one that does not answer.
        /// </summary>
        public bool Announcing;
    }

    private readonly IShutdownHost _host;
    private readonly ShutdownLedger? _ledger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private ITimer? _timer;
    private Plan? _plan;
    private long _seq;

    public ShutdownPlanner(IShutdownHost host, TimeProvider? time = null, bool startTimer = true, ShutdownLedger? ledger = null)
    {
        _host = host;
        _ledger = ledger;
        _time = time ?? TimeProvider.System;
        if (startTimer) _timer = _time.CreateTimer(_ => _ = SafeTickAsync(), null, TickEvery, TickEvery);
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>
    /// The plan this daemon is DRAINING for, or null: a pending until-idle plan. While it waits for every terminal to go
    /// idle, new work is refused here (<see cref="DrainPolicy"/>) — a new terminal is one more thing to wait for, and on a
    /// busy host the plan would never proceed. A grace plan has a deadline and does not drain; a proceeding plan is past
    /// waiting (the replacer is on its way), and new work then fails with the daemon like everything else.
    /// </summary>
    public DrainState? Draining()
    {
        Plan? plan;
        lock (_gate)
        {
            plan = _plan;
            // While it asks, nobody knows when the answer comes: work goes on, and once it is there the plan waits for idle again.
            if (plan is null || plan.State != StatePending || !plan.UntilIdle || plan.Live || plan.Question is not null) return null;
        }
        var terminals = _host.Terminals();
        var chats = BusyChats();
        return new DrainState(plan.Id, plan.Action, terminals.Count(t => t.IsWorking) + chats.Count(t => t.IsWorking),
            terminals.Count(t => t.NeedsInput) + chats.Count(t => t.NeedsInput));
    }

    /// <summary>Counts one new-work request refused while draining, for the plan's view (<c>refused</c>).</summary>
    public void NoteRefused(string planId)
    {
        lock (_gate) if (_plan is { } plan && plan.Id == planId) plan.Refused++;
    }

    /// <summary>Whether anything is running that a stop would end, so there is someone to warn.</summary>
    public bool HasTerminals() => _host.Terminals().Count > 0;

    /// <summary>Whether work that is not a terminal would be cut off (<see cref="IShutdownHost.OtherWork"/>); true when that cannot be read.</summary>
    public bool HasOtherWork() => TryOtherWork() is not { Count: 0 };

    /// <summary>
    /// Whether the plan's idle test passes: an until-idle plan waits out working AND needs-input terminals; a when-idle
    /// plan (bounded by its deadline) waits out working ones only. A plan with neither never proceeds on idleness.
    /// </summary>
    private bool IsIdle(Plan plan, IReadOnlyList<ShutdownTerminal> terminals)
    {
        bool untilIdle, whenIdle;
        lock (_gate) { untilIdle = plan.UntilIdle; whenIdle = plan.WhenIdle; }
        terminals = Waited(plan, terminals);
        if (untilIdle) return !terminals.Any(t => t.IsBusy);
        return whenIdle && !terminals.Any(t => t.IsWorking);
    }

    /// <summary>
    /// What a plan waits for and cuts off: every terminal, or for a live plan only those that will not move. A terminal
    /// that started after the announcement is judged as it is now (a new PTY terminal moves too).
    /// </summary>
    private IReadOnlyList<ShutdownTerminal> Waited(Plan plan, IReadOnlyList<ShutdownTerminal> terminals)
        => [.. CutTerminals(plan, terminals), .. BusyChats()];

    /// <summary>The terminals a plan cuts off: every one, or for a live plan only those that will not move.</summary>
    private IReadOnlyList<ShutdownTerminal> CutTerminals(Plan plan, IReadOnlyList<ShutdownTerminal> terminals)
    {
        bool live;
        lock (_gate) live = plan.Live;
        if (!live) return terminals;
        var readiness = SafeReadiness();
        // The daemon could upgrade live at the announcement and cannot now (a terminal it cannot hand over was started):
        // the replacer falls back to a stop, so everything is waited for again.
        return readiness.Available ? terminals.Where(t => !readiness.Moves(t)).ToList() : terminals;
    }

    /// <summary>
    /// The agent chats (ACP) that are busy now — a turn in flight, or a permission prompt waiting on the user — as what
    /// a plan waits for, beside the terminals. An ACP agent is a pipes child of this daemon and NEVER moves: a live
    /// upgrade hands over terminals only (docs/design/live-upgrade.md §4), so the agent dies with this daemon and its
    /// turn with it. Counting only terminals, a live plan whose terminals all moved proceeded at once
    /// ("nothing-running") under a chat that was mid-turn, and the window was told "0 working". A busy chat now holds
    /// the plan exactly as a working terminal that cannot move does: until its deadline, or until it is idle when the
    /// user chose to wait for that. An IDLE chat is not waited for: cutting it loses nothing its resume
    /// (<c>session/load</c> over the kept transcript) does not bring back.
    /// </summary>
    private IReadOnlyList<ShutdownTerminal> BusyChats()
        => OtherWork()
            .Where(w => w.Kind == LedgerKinds.Acp
                && (w.State == ActivityClassifier.Working || w.State == ActivityClassifier.NeedsInput))
            .Select(w => new ShutdownTerminal(w.ProcessId, null, "agent chat", w.State, Agent: w.Agent) { Record = w })
            .ToList();

    private LiveUpgradeReadiness SafeReadiness()
    {
        try { return _host.LiveUpgrade(); }
        catch (Exception ex)
        {
            ServerLog.Log($"shutdown: live-upgrade readiness not read: {ex.GetType().Name}");
            return LiveUpgradeReadiness.Unavailable("the session server could not tell whether it can upgrade live");
        }
    }

    /// <summary>The dry run: what a stop or replace would end now, and the plan in force. Announces nothing.</summary>
    /// <param name="liveUpgrade">The replace will be tried live (a fact from the requester): answer what a live upgrade would cut off.</param>
    /// <param name="saved">The terminals whose screen was saved for this answer (<see cref="PreviewAndSaveAsync"/>).</param>
    public ShutdownPreview Preview(bool liveUpgrade = false, IReadOnlySet<string>? saved = null)
    {
        var all = _host.Terminals();
        LiveUpgradeReadiness? live = null;
        if (liveUpgrade)
        {
            var readiness = SafeReadiness();
            live = readiness;
        }
        var cut = live is { Available: true } r ? all.Where(t => !r.Moves(t)).ToList() : all;
        // A live upgrade sorts the chats it cuts instead of counting them as terminals (ChatClasses). Any other replace
        // counts the busy ones as the work they are, beside the terminals (see BusyChats).
        var terminals = live is { Available: true } ? cut.Where(t => !t.Chat).ToList() : cut;
        var busyChats = live is { Available: true } ? [] : BusyChats();
        var ordered = terminals
            .OrderByDescending(t => t.IsWorking).ThenByDescending(t => t.NeedsInput).ThenBy(t => t.Name, StringComparer.Ordinal)
            .Take(MaxTerminalsListed).ToArray();
        Plan? plan;
        lock (_gate) plan = _plan;
        var work = TryOtherWork();
        var preview = new ShutdownPreview(ordered, terminals.Count + busyChats.Count,
            terminals.Count(t => t.IsWorking) + busyChats.Count(t => t.IsWorking), terminals.Count(t => t.NeedsInput) + busyChats.Count(t => t.NeedsInput),
            terminals.Count(t => t.State == ActivityClassifier.Idle),
            (int)Math.Ceiling(DefaultGrace.TotalSeconds),
            plan is null ? null : View(plan, all, _time.GetUtcNow()))
        {
            Items = ItemsOf(cut, work ?? [], saved),
            ItemsComplete = work is not null,
        };
        if (live is null) return preview;
        if (!live.Available) return preview with { LiveUnavailable = live.Reason ?? "this session server cannot upgrade live" };
        var other = work ?? [];
        var commands = other.Count(w => w.Kind == LedgerKinds.Exec);
        var chats = cut.Where(t => t.Chat).Select(t => (t.State, t.Resumable))
            .Concat(other.Where(w => w.Kind is LedgerKinds.Acp).Select(w => (w.State, w.Resumable))).ToList();
        var classes = ClassesOf(chats);
        return preview with
        {
            Live = true,
            NotSaved = live.NotSaved,
            Moving = all.Count - cut.Count,
            Commands = commands,
            Chats = classes.Total,
            ChatClasses = classes,
            Shells = live.Shells,
            Cuts = CutsOf(terminals, commands, classes.Total,
                chats.Count(c => c.State == ActivityClassifier.Working), chats.Count(c => c.State == ActivityClassifier.NeedsInput)),
        };
    }

    /// <summary>
    /// <see cref="Preview"/> after saving what the shells show that the replace would end: whoever deploys by itself reads per terminal
    /// whether its text would be lost, and leaves the server alone then. Still announces and ends nothing.
    /// </summary>
    public async Task<ShutdownPreview> PreviewAndSaveAsync(bool liveUpgrade)
    {
        var moving = liveUpgrade && SafeReadiness() is { Available: true } live ? live.Moving : null;
        return Preview(liveUpgrade, await _host.SaveScreensAsync(moving).ConfigureAwait(false));
    }

    private List<CutItem> ItemsOf(IReadOnlyList<ShutdownTerminal> cut, IReadOnlyList<LedgerTerminal> other, IReadOnlySet<string>? saved)
    {
        var projects = new Dictionary<string, (string Key, string Name)?>(StringComparer.Ordinal);
        (string Key, string Name)? ProjectOf(string? folder)
        {
            if (string.IsNullOrEmpty(folder)) return null;
            if (projects.TryGetValue(folder, out var known)) return known;
            (string Key, string Name)? project = null;
            try { project = _host.ProjectOf(folder); }
            catch (Exception ex) { ServerLog.Log($"shutdown: a project was not read: {ex.GetType().Name}"); }
            return projects[folder] = project;
        }
        return
        [
            .. cut.Select(t => new CutItem(t.Chat ? "chat" : string.IsNullOrEmpty(t.Agent) ? "terminal" : "agent",
                t.ProcessId, t.Name, t.Agent, t.State, t.Cwd, ProjectOf(t.Record?.Cwd)) { TextSaved = t.Chat ? null : saved?.Contains(t.ProcessId) }),
            .. other.Select(w => new CutItem(w.Kind == LedgerKinds.Exec ? "command" : "chat",
                w.ProcessId, null, w.Agent, w.State, DaemonShutdownHost.Tilde(w.Folder), ProjectOf(w.Folder))),
        ];
    }

    /// <summary>The cut chats, each sorted by the one rule (none of them moves: what moves is not cut).</summary>
    internal static BeagleTerm.Utilities.ChatClassCounts ClassesOf(IEnumerable<(string State, bool Resumable)> chats)
    {
        int defers = 0, resumes = 0, asks = 0;
        foreach (var (state, resumable) in chats)
        {
            var busy = state is ActivityClassifier.Working or ActivityClassifier.NeedsInput;
            switch (BeagleTerm.Utilities.LiveUpgradePolicy.ClassifyChat(moves: false, busy, resumable))
            {
                case BeagleTerm.Utilities.ChatUpgradeClass.Defers: defers++; break;
                case BeagleTerm.Utilities.ChatUpgradeClass.Resumes: resumes++; break;
                default: asks++; break;
            }
        }
        return new(defers, resumes, asks);
    }

    /// <summary>
    /// What a live upgrade cuts off, by kind: the terminals that cannot move grouped by the agent they run (a terminal
    /// with none is a plain <c>terminal</c>), then running commands and agent chats. Counts only, never a command line.
    /// </summary>
    internal static IReadOnlyList<BeagleTerm.Utilities.UpgradeCut> CutsOf(IReadOnlyList<ShutdownTerminal> cut, int commands, int chats,
        int chatsWorking = 0, int chatsNeedsInput = 0)
    {
        var cuts = cut
            .GroupBy(t => string.IsNullOrEmpty(t.Agent) ? null : t.Agent)
            .OrderBy(g => g.Key is null).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new BeagleTerm.Utilities.UpgradeCut(g.Key is null ? "terminal" : "agent", g.Key, g.Count(),
                g.Count(t => t.IsWorking), g.Count(t => t.NeedsInput)))
            .ToList();
        if (commands > 0) cuts.Add(new BeagleTerm.Utilities.UpgradeCut("command", null, commands, commands));
        if (chats > 0) cuts.Add(new BeagleTerm.Utilities.UpgradeCut("chat", null, chats, chatsWorking, chatsNeedsInput));
        return cuts;
    }

    /// <summary>
    /// A plan is in force (pending or proceeding) and does not wait for an answer about unsaved text, which can take all night. Cheap:
    /// what the prompt queue asks at every turn end.
    /// </summary>
    public bool HoldsQueues
    {
        get { lock (_gate) return _plan is { Question: null }; }
    }

    /// <summary>The plan in force, or null. For the health reply, which lists no terminals.</summary>
    public ShutdownPlanView? Current()
    {
        Plan? plan;
        lock (_gate) plan = _plan;
        return plan is null ? null : View(plan, _host.Terminals(), _time.GetUtcNow());
    }

    // ---- announce ---------------------------------------------------------------------------------------

    /// <summary>Starts a plan, or joins the one in force (switching it to when-idle, or proceeding it now, as asked).</summary>
    public async Task<ShutdownAnnounced> AnnounceAsync(ShutdownRequest request, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var grace = request.Immediately ? TimeSpan.Zero : Clamp(request.Grace);
        Plan plan;
        var created = false;
        var switchedToIdle = false;
        var liftedDeadline = false;
        lock (_gate)
        {
            if (_plan is null)
            {
                _plan = new Plan
                {
                    Id = "sd-" + Interlocked.Increment(ref _seq).ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6],
                    Action = request.Action,
                    Reason = Clean(request.Reason),
                    RequestedBy = request.RequestedBy,
                    StartedAt = now,
                    Deadline = now + grace,
                    Grace = grace,
                    WhenIdle = request.WhenIdle,
                    UntilIdle = request.UntilIdle && !request.Immediately,
                    Live = request.LiveUpgrade && request.Action == ActionReplace && SafeReadiness().Available,
                    AskUnsaved = request.AskUnsaved && request.Action == ActionReplace,
                    RequesterGone = request.RequesterGone,
                    Resumes = request.Resumes,
                    AskAfter = request.UntilIdle && request.AskAfter is { } after && after > TimeSpan.Zero ? Clamp(after) : null,
                    ReplaceWith = request.ReplaceWith is { } w ? Clean(w) : null,
                    Announcing = true,
                };
                created = true;
            }
            else if (_plan.State == StatePending && request.UntilIdle && !request.Immediately && !_plan.UntilIdle)
            {
                // The deadline goes: the user chose to wait for every terminal, however long that is.
                _plan.UntilIdle = true;
                // It would go on by the deadline that is gone. Once everybody is idle it asks again.
                _plan.Question = null;
                _plan.Wait++;
                switchedToIdle = true;
                liftedDeadline = true;
            }
            else if (_plan.State == StatePending && request.WhenIdle && !_plan.WhenIdle && !_plan.UntilIdle)
            {
                _plan.WhenIdle = true;
                switchedToIdle = true;
            }
            plan = _plan;
        }

        Func<Task>? finalStop = null;
        if (created)
        {
            try
            {
                await BeginAsync(plan, ct).ConfigureAwait(false);
                var terminals = _host.Terminals();
                // An until-idle plan has no deadline, so a zero grace means nothing to it.
                var trigger = request.Immediately ? "immediately"
                    : !plan.UntilIdle && grace <= TimeSpan.Zero ? "deadline"
                    : Waited(plan, terminals).Count == 0 ? "nothing-running"
                    : IsIdle(plan, terminals) ? "idle"
                    : null;
                if (trigger is not null) finalStop = await ProceedAsync(plan, trigger).ConfigureAwait(false);
            }
            // Also when the caller went away in between: the tick then carries the plan on.
            finally { lock (_gate) plan.Announcing = false; }
        }
        else if (request.Immediately) finalStop = await ProceedAsync(plan, "immediately").ConfigureAwait(false);
        else if (switchedToIdle)
        {
            var terminals = _host.Terminals();
            if (IsIdle(plan, terminals)) finalStop = await ProceedAsync(plan, "idle").ConfigureAwait(false);
            bool waits;
            lock (_gate) waits = ReferenceEquals(_plan, plan) && plan.State == StatePending;
            if (waits)
            {
                // Read again: saving the screens takes time, and the next tick only says what changed since its own last look.
                terminals = _host.Terminals();
                Update(plan, terminals);
                // Waiting until idle is no longer a decision for the user: the notice says so.
                if (liftedDeadline) NoticeIfPending(plan);
                // Every terminal told of a deadline is told it is gone, or an agent stops work it need not stop.
                if (liftedDeadline) await MailAllAsync(plan, terminals.Where(t => { lock (_gate) return plan.Mailed.Contains(t.ProcessId); }).ToList(), ct).ConfigureAwait(false);
            }
        }

        return new ShutdownAnnounced(ViewOf(plan), AlreadyPending: !created, finalStop);
    }

    /// <summary>The plan was started: tell the stream, the clients and every terminal, once each.</summary>
    private async Task BeginAsync(Plan plan, CancellationToken ct)
    {
        var terminals = _host.Terminals();
        lock (_gate) foreach (var t in terminals) plan.Mailed.Add(t.ProcessId);
        // What each terminal is doing NOW, before the note makes an agent park: what the next daemon brings back.
        RecordLedger(plan.Action, terminals);
        var view = ViewOf(plan, terminals);
        ServerLog.Log($"shutdown plan {plan.Id} ({plan.Action}, by {plan.RequestedBy}): {plan.Reason}; " +
            (plan.UntilIdle ? "until idle (no deadline)" : $"grace {plan.Grace.TotalSeconds:0}s whenIdle={plan.WhenIdle}") +
            (plan.Live ? $"; live upgrade ({view.Moving} terminal(s) keep running)" : "") +
            $"; {terminals.Count} terminal(s), {view.Working} working, {view.NeedsInput} needs-input" +
            (view.BusyChats > 0 ? $" (of which {view.BusyChats} agent chat(s), which cannot move)" : ""));
        // Cancelled while the terminals were read: nobody has been told of the plan, and its cancel has been said.
        bool current;
        lock (_gate)
        {
            current = ReferenceEquals(_plan, plan);
            if (current) _host.NotifyClients(PendingEvent, view.Wire());
        }
        if (!current) { ForgetRecorded(plan); return; }
        _host.Emit(PendingEvent, EventData(view));
        NoticeIfPending(plan);
        await MailAllAsync(plan, terminals, ct).ConfigureAwait(false);
    }

    private async Task MailAllAsync(Plan plan, IReadOnlyList<ShutdownTerminal> terminals, CancellationToken ct)
    {
        if (terminals.Count == 0) return;
        var text = NoteText(plan);
        bool live;
        lock (_gate) live = plan.Live;
        var readiness = live ? SafeReadiness() : null;
        var liveText = LiveNoteText(plan.Reason, ComesBack);
        // A service gets a signal instead: the note's "commands are not run again" is not true of it.
        terminals = [.. terminals.Where(t => !t.Service)];
        var sent = await Task.WhenAll(terminals.Select(async t =>
        {
            // A terminal that moves is told it keeps running, never to park: stopping its work is what live upgrade spares it.
            var moves = readiness is { } r && r.Moves(t);
            // Before the note lands: a cancel in between must not leave an agent stopped that has just read it.
            if (!moves) lock (_gate) plan.ToldToStop.Add(t.ProcessId);
            try { return await _host.MailAsync(t.ProcessId, moves ? liveText : text, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServerLog.Log($"shutdown plan {plan.Id}: mailing {t.ProcessId} failed: {ex.GetType().Name}");
                return false;
            }
        })).ConfigureAwait(false);
        ServerLog.Log($"shutdown plan {plan.Id}: mailed {sent.Count(s => s)} of {terminals.Count} terminal(s)");
    }

    /// <summary>The one note an agent finds in its mailbox. Plain text, one purpose: what is coming, by when, what to do.</summary>
    /// <param name="comesBack">The next daemon restarts this terminal and tells a working agent to continue (the shutdown ledger is on).</param>
    internal static string NoteText(ShutdownPlanView plan, bool comesBack = true)
        => plan.UntilIdle ? UntilIdleNoteText(plan.Action, plan.Reason, comesBack) : NoteText(plan.Action, plan.Reason, plan.Deadline, plan.GraceSeconds, comesBack);

    private string NoteText(Plan plan)
        // A bool read is atomic; a plan switched to until-idle mid-mailing tells the rest the gentler note.
        => Volatile.Read(ref plan.UntilIdle) ? UntilIdleNoteText(plan.Action, plan.Reason, ComesBack)
            : NoteText(plan.Action, plan.Reason, plan.Deadline.ToUnixTimeMilliseconds(), (int)plan.Grace.TotalSeconds, ComesBack);

    /// <summary>Whether what a stop cuts off comes back by itself (the ledger records it, and the restart is on).</summary>
    private bool ComesBack => _ledger is { AutoRestart: true };

    /// <summary>
    /// What happens after the replace, in the note: an agent resumes its conversation, and one that was working is told
    /// to continue — so an agent parks and goes idle instead of waiting on the event stream for ever. A command it runs is
    /// not run again (<see cref="Shutdown.ComesBack"/>), which it must know to start its build or test run over.
    /// </summary>
    private static string AfterText(string action, bool comesBack) => comesBack
        ? $"You do not need to wait for the outcome: when the {(action == ActionReplace ? "newer server" : "server")} is back, an agent " +
          "resumes its conversation by itself, and if you were in the middle of work BeagleTerm types a message telling you to " +
          "continue. Commands are not run again: a build, test run or script that is cut off here has to be started again. " +
          "Leave notes so you can pick up from them. "
        : "Watch for the outcome: bctl events watch --type 'server.*' (server.shutdownCancelled means carry on). ";

    /// <summary>
    /// The note for a terminal a live upgrade hands over: it keeps running, so there is nothing to finish, save or park.
    /// Said in case the upgrade cannot be done live after all (the replacer then stops the server, and the ledger
    /// brings back what comes back after any replace).
    /// </summary>
    internal static string LiveNoteText(string reason, bool comesBack)
        => $"[beagleterm shutdown] This BeagleTerm session server is being upgraded to a newer build ({reason}). " +
           "This terminal keeps running through the upgrade: nothing to finish, save or park - carry on as usual. " +
           (comesBack
               ? "If the upgrade cannot be done live after all, an agent resumes its conversation by itself; other commands are not run again. "
               : "") +
           "Read it again any time: bctl shutdown status.";

    /// <summary>The note for a plan that waits for every terminal: nothing is cut short, so it asks for nothing to be.</summary>
    private static string UntilIdleNoteText(string action, string reason, bool comesBack)
    {
        var what = action == ActionReplace ? "replaced by a newer build" : "stopped";
        return $"[beagleterm shutdown] This BeagleTerm session server will be {what} ({reason}) once no terminal on this host " +
            "is working or waiting for input. There is no deadline: nothing will be cut short, so finish your current task normally. " +
            "Until then the server drains: new terminals wait for the update (tmux split-window, bctl run and new agent chats " +
            "are refused with 'draining'), while running terminals - this one included - continue as usual. " +
            "When you are done, go idle rather than starting long new work; the server (and every terminal on it) is replaced " +
            "as soon as every terminal is idle. " +
            AfterText(action, comesBack) +
            "Read it again any time: bctl shutdown status.";
    }

    private static string NoteText(string action, string reason, long deadlineMs, int graceSeconds, bool comesBack)
    {
        var what = action == ActionReplace ? "replaced by a newer build" : "stopped";
        var by = ViewerFormatsBook.Here.ExactClock(DateTimeOffset.FromUnixTimeMilliseconds(deadlineMs));
        return $"[beagleterm shutdown] This BeagleTerm session server is about to be {what}: {reason}. " +
            $"Every terminal on this host ends with it - within about {graceSeconds}s (by {by}), sooner if every terminal is idle and the user chose to wait for that. " +
            "Reach a stopping point now: finish or park what you are doing, save your work and whatever you need to resume (commit, write notes), " +
            "then stop and go idle. Do not start long new work. " +
            AfterText(action, comesBack) +
            "Read it again any time: bctl shutdown status.";
    }

    // ---- the question about unsaved text --------------------------------------------------------------------

    /// <summary>
    /// The user goes on although what these shells show is not saved. Holds for the ones named and no other: a replace that would
    /// end one more asks again. Only for the plan named, and only while it asks: an answer never starts or hurries a plan.
    /// </summary>
    public async Task<bool> GoOnWithoutAsync(string planId, IReadOnlyCollection<string> processIds)
    {
        Plan plan;
        string trigger;
        int wait;
        lock (_gate)
        {
            if (_plan is not { State: StatePending, Question: not null, HeldTrigger: { } held } current || current.Id != planId) return false;
            plan = current;
            trigger = held;
            wait = plan.Wait;
            plan.GoOnWithout.UnionWith(processIds);
        }
        ServerLog.Log($"shutdown plan {plan.Id}: the user goes on without the text of {processIds.Count} terminal(s)");
        // A replace has no final step of its own to hand back.
        await ProceedAsync(plan, trigger, wait).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Saves what the shells show that the plan ends, and finds those it could not be saved of. One that opened while the others were
    /// saved gets its turn before it is called unsaved.
    /// </summary>
    private async Task<IReadOnlyList<ShutdownTerminal>> SaveAsync(Plan plan)
    {
        for (var again = false; ; again = true)
        {
            var readiness = plan.Live ? SafeReadiness() : null;
            var before = _host.Terminals().Select(t => t.ProcessId).ToHashSet(StringComparer.Ordinal);
            var saved = await _host.SaveScreensAsync(readiness is { Available: true } r ? r.Moving : null).ConfigureAwait(false);
            if (!plan.AskUnsaved || !_host.SavesScreens) return [];
            // A shell with an agent in it comes back with that agent's conversation.
            var unsaved = CutTerminals(plan, _host.Terminals())
                .Where(t => t.SavesText && string.IsNullOrEmpty(t.Agent) && !saved.Contains(t.ProcessId)).ToList();
            if (again || unsaved.All(t => before.Contains(t.ProcessId))) return unsaved;
        }
    }

    /// <summary>
    /// Ends the plan's wait, or finds what still holds it, in one step: whether it is in force, and whether the user has to be asked about
    /// <paramref name="unsaved"/> first.
    /// </summary>
    private bool TryEndWait(Plan plan, string trigger, int wait, IReadOnlyList<ShutdownTerminal> unsaved, bool idle, out bool asks)
    {
        asks = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_plan, plan) || plan.State != StatePending) return false;
            // Saving takes seconds, and the user may have chosen meanwhile to wait for idle.
            if (plan.Wait != wait || trigger == "deadline" && plan.UntilIdle) return false;
            var had = plan.Question;
            if (!idle)
            {
                plan.Question = null;
                asks = had is not null;
                return false;
            }
            var open = unsaved.Where(t => !plan.GoOnWithout.Contains(t.ProcessId)).ToList();
            if (open.Count > 0)
            {
                plan.HeldTrigger = trigger;
                plan.SaveAgainAt = _time.GetUtcNow() + SaveAgainEvery;
                var cutsWork = trigger is not ("idle" or "nothing-running");
                asks = had is null || had.CutsWork != cutsWork || !had.Shells.Select(t => t.ProcessId).ToHashSet(StringComparer.Ordinal).SetEquals(open.Select(t => t.ProcessId));
                if (asks) plan.Question = new UnsavedQuestion(++plan.Asked, open, cutsWork);
                return false;
            }
            plan.Question = null;
            plan.State = StateProceeding;
            plan.Trigger = trigger;
            plan.ProceededAt = _time.GetUtcNow();
            return true;
        }
    }

    // ---- cancel -------------------------------------------------------------------------------------------

    /// <summary>Ends a pending plan. A plan already proceeding is not cancellable: the stop is under way.</summary>
    /// <param name="notComing">
    /// The replacer itself says that it does not come after all, naming its plan: a live upgrade that proceeds ends then, rather
    /// than hold every chat's queue for <see cref="ProceedingHold"/>. Nobody was told to park for one.
    /// </param>
    public (bool Cancelled, string? Why, string? Id) Cancel(string? id, string by, string? reason, bool notComing = false)
    {
        Plan plan;
        lock (_gate)
        {
            if (_plan is null) return (false, "none-pending", null);
            if (!string.IsNullOrEmpty(id) && id != _plan.Id) return (false, "other-plan", _plan.Id);
            if (_plan.State != StatePending && !(notComing && id == _plan.Id && _plan is { Live: true, Action: ActionReplace }))
                return (false, "proceeding", _plan.Id);
            plan = _plan;
            _plan = null;
        }
        Cancelled(plan, by, reason is { Length: > 0 } r ? Clean(r) : "cancelled");
        return (true, null, plan.Id);
    }

    private void Cancelled(Plan plan, string by, string reason)
    {
        ServerLog.Log($"shutdown plan {plan.Id} cancelled by {by}: {reason}");
        ServicesStay(plan);
        try
        {
            if (_ledger is not null)
                CarryOn(plan, _ledger.ForgetOwn());
        }
        catch (Exception ex) { ServerLog.Log($"shutdown plan {plan.Id}: ledger not cleared: {ex.GetType().Name}"); }
        var data = new { id = plan.Id, action = plan.Action, reason, by, instanceId = SessionServer.InstanceId };
        _host.Emit(CancelledEvent, data);
        _host.NotifyClients(CancelledEvent, data);
        Notice(plan, ShutdownNotice.Cancelled);
    }

    /// <summary>
    /// Tells the agents that were at work and were asked to stop to carry on. One that was told it keeps running never stopped:
    /// told to continue once its turn is over, it would do finished work again.
    /// </summary>
    private void CarryOn(Plan plan, IReadOnlyList<LedgerDecision> dropped)
    {
        HashSet<string> stopped;
        lock (_gate) stopped = new(plan.ToldToStop, StringComparer.Ordinal);
        foreach (var decision in dropped.Where(d => d.Continue && stopped.Contains(d.ProcessId)))
        {
            ServerLog.Log($"shutdown plan {plan.Id}: {decision.ProcessId} is told to carry on ({decision.Why})");
            _host.ContinueParked(decision with { Action = ShutdownLedger.ActionCancelled });
        }
    }

    // ---- the tick -----------------------------------------------------------------------------------------

    private async Task SafeTickAsync()
    {
        try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"shutdown: tick failed: {ex.GetType().Name}"); }
    }

    /// <summary>Tells late terminals, takes the deadline and the when-idle test, and says when readiness changed.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        if (!await _ticking.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            Plan? plan;
            lock (_gate) plan = _plan is { Announcing: true } ? null : _plan;
            if (plan is null) return;
            var now = _time.GetUtcNow();

            if (plan.State == StateProceeding)
            {
                if (now - plan.ProceededAt < ProceedingHold) return;
                lock (_gate) { if (!ReferenceEquals(_plan, plan)) return; _plan = null; }
                Cancelled(plan, "daemon", plan.Action == ActionReplace ? "the replacement never came" : "the stop did not end the daemon");
                return;
            }

            var terminals = _host.Terminals();
            List<ShutdownTerminal> late;
            lock (_gate) late = terminals.Where(t => plan.Mailed.Add(t.ProcessId)).ToList();
            // Late terminals, and work started meanwhile that is not a terminal (a command, a chat): first seen, first recorded.
            RecordLedger(plan.Action, late);
            if (late.Count > 0)
            {
                await MailAllAsync(plan, late, ct).ConfigureAwait(false);
                // Telling them takes time: the plan may be over, and an idle terminal at work again.
                bool current;
                lock (_gate) current = ReferenceEquals(_plan, plan);
                if (!current) { ForgetRecorded(plan); return; }
                terminals = _host.Terminals();
            }

            bool alone;
            lock (_gate) alone = plan.AskUnsaved && !(plan.UntilIdle && plan.Resumes);
            if (alone && plan.RequesterGone?.Invoke() == true)
            {
                Cancel(plan.Id, "daemon", "the window that asked for it is gone");
                return;
            }

            string? held;
            bool saveAgain;
            int wait;
            lock (_gate)
            {
                wait = plan.Wait;
                held = plan.Question is null ? null : plan.HeldTrigger;
                saveAgain = held is not null && (now >= plan.SaveAgainAt || plan.Leaving is not null);
            }
            if (saveAgain) await ProceedAsync(plan, held!, wait).ConfigureAwait(false);
            if (held is not null) return;

            bool due;
            lock (_gate) due = !plan.UntilIdle && now >= plan.Deadline;
            if (due) { await RunAsync(await ProceedAsync(plan, "deadline").ConfigureAwait(false)).ConfigureAwait(false); return; }
            if (IsIdle(plan, terminals))
            {
                await RunAsync(await ProceedAsync(plan, "idle").ConfigureAwait(false)).ConfigureAwait(false);
                return;
            }
            bool onlyServices;
            lock (_gate) onlyServices = plan.OnlyServices = plan.OnlyServices && Waited(plan, terminals).All(t => t.Service);
            if (onlyServices)
            {
                await RunAsync(await ProceedAsync(plan, "nothing-running").ConfigureAwait(false)).ConfigureAwait(false);
                return;
            }
            // Something works again: the services wait for it too, running. Close to the deadline they are on their way out for good.
            bool near;
            lock (_gate) near = !plan.UntilIdle && plan.Deadline - now <= ServicesLeave;
            if (near) ServicesAreLeaving(plan);
            else ServicesStay(plan);
            var signature = string.Join(',', terminals.Concat(BusyChats()).OrderBy(t => t.ProcessId, StringComparer.Ordinal).Select(t => t.ProcessId + ":" + t.State));
            bool changed;
            lock (_gate) { changed = signature != plan.LastSignature; plan.LastSignature = signature; }
            if (changed) Update(plan, terminals);
        }
        finally { _ticking.Release(); }
    }

    /// <summary>
    /// A stop with no plan before it (<c>server.shutdown {immediately}</c>): every live terminal is cut off now. A
    /// terminal a plan already recorded keeps its announcement-time state.
    /// </summary>
    public void RecordAtFinalStop()
    {
        string action;
        lock (_gate) action = _plan?.Action ?? ActionStop;
        RecordLedger(action, _host.Terminals());
        _ledger?.Leaving();
    }

    /// <summary>
    /// A live upgrade hands on the terminals in <paramref name="moved"/>; what else runs is cut off
    /// (<see cref="ShutdownLedger.HandOver"/>, taken back by <see cref="ShutdownLedger.HandoverFailed"/>).
    /// Null when that is on disk; else why not, for the user, and the upgrade must not go on.
    /// </summary>
    public string? RecordForHandover(IReadOnlySet<string> moved)
    {
        string action;
        lock (_gate) action = _plan?.Action ?? ActionStop;
        return RecordLedger(action, _host.Terminals(), moved);
    }

    /// <summary>Null, or for a hand-over (<paramref name="moved"/>) why the record is not on disk. A stop goes on without one.</summary>
    private string? RecordLedger(string action, IReadOnlyList<ShutdownTerminal> terminals, IReadOnlySet<string>? moved = null)
    {
        if (_ledger is null)
        {
            ServerLog.Log($"shutdownLedger: not recorded ({action}): this daemon keeps no ledger");
            return null;
        }
        try
        {
            var records = terminals.Select(t => t.ForLedger()).ToList();
            var other = TryOtherWork();
            if (other is null && moved is not null) return ShutdownLedger.NotSavedWords;
            // A command typed into a PowerShell tab is counted for the user, never recorded: nothing runs it again but its user.
            records.AddRange((other ?? []).Where(w => w.Kind != LedgerKinds.Exec));
            // Always one line, so a stop that recorded nothing is evidence of that, not a silence.
            ServerLog.Log($"shutdownLedger: {action}: {terminals.Count} terminal(s), {records.Count - terminals.Count} other work item(s) to record");
            if (moved is not null) return _ledger.HandOver(action, records, moved);
            if (records.Count > 0) _ledger.Record(action, records);
            return null;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"shutdown: ledger not recorded: {ex.GetType().Name}");
            return moved is null ? null : ShutdownLedger.NotSavedWords;
        }
    }

    /// <summary>The host's other work, never throwing into the plan: a failed read records nothing more.</summary>
    private IReadOnlyList<LedgerTerminal> OtherWork() => TryOtherWork() ?? [];

    /// <summary>Null when the read failed: a settle must then drop nothing, since it cannot tell what ended.</summary>
    private IReadOnlyList<LedgerTerminal>? TryOtherWork()
    {
        try { return _host.OtherWork(); }
        catch (Exception ex)
        {
            ServerLog.Log($"shutdown: other work not read: {ex.GetType().Name}");
            return null;
        }
    }

    private static Task RunAsync(Func<Task>? step) => step?.Invoke() ?? Task.CompletedTask;

    // ---- proceeding ---------------------------------------------------------------------------------------

    /// <summary>
    /// The wait is over. Emits <c>server.shutdownProceeding</c>; a stop's final step is RETURNED for the caller to run
    /// (a request handler runs it after its reply; the tick runs it at once). Null, and nothing happens, when the plan was
    /// cancelled or its deadline lifted since the caller looked (tests/Statewalk/models/checked/shutdown-plan.kdl), or when the user has
    /// to be asked first (<see cref="UnsavedQuestion"/>).
    /// </summary>
    /// <param name="wait">The <see cref="Plan.Wait"/> that ended, when the caller looked earlier; else the one now.</param>
    private async Task<Func<Task>?> ProceedAsync(Plan plan, string trigger, int? wait = null)
    {
        bool StillHolds(IReadOnlyList<ShutdownTerminal> terminals) => trigger switch
        {
            "idle" => IsIdle(plan, terminals),
            "nothing-running" => Waited(plan, terminals).All(t => t.Service),
            _ => true,
        };
        int ended;
        bool leaving;
        lock (_gate)
        {
            ended = wait ?? plan.Wait;
            leaving = plan.Leaving is { IsCompleted: false } && _time.GetUtcNow() < plan.LeaveUntil;
        }
        // The services are on their way out: the texts are saved again when they have gone, not on every tick until then.
        if (leaving && trigger != "immediately" && StillHolds(_host.Terminals())) return null;
        // Before the plan says that it proceeds: a replacer ends this server on that word. A stop saves them in its final step, and a
        // live upgrade those of what it does not hand over, unless this plan has to ask about them.
        IReadOnlyList<ShutdownTerminal> unsaved = [];
        var idle = true;
        if (plan.Action == ActionReplace && (!plan.Live || plan.AskUnsaved))
        {
            unsaved = await SaveAsync(plan).ConfigureAwait(false);
            // That can take seconds, and an agent may be at work again: the tick goes on waiting then.
            idle = StillHolds(_host.Terminals());
        }
        // Asked here, before the plan says that it proceeds and only when nothing else holds it.
        bool open;
        lock (_gate) open = unsaved.Any(t => !plan.GoOnWithout.Contains(t.ProcessId));
        if (trigger != "immediately" && idle && !open && ServicesAreLeaving(plan))
        {
            lock (_gate) plan.OnlyServices = trigger == "nothing-running";
            return null;
        }
        if (!TryEndWait(plan, trigger, ended, unsaved, idle, out var changed))
        {
            ServicesStay(plan);
            if (!changed) return null;
            ServerLog.Log($"shutdown plan {plan.Id}: " + (idle ? $"asks about {unsaved.Count} terminal(s) whose text is not saved" : "waits for idle again"));
            Update(plan);
            NoticeIfPending(plan);
            return null;
        }
        ServerLog.Log($"shutdown plan {plan.Id} proceeding ({trigger})");
        // What ended during the wait was stopped, not cut off: it must not come back.
        try
        {
            if (_ledger is not null && TryOtherWork() is { } other)
            {
                var terminals = _host.Terminals();
                _ledger.Settle(terminals.Select(t => t.ProcessId).Concat(other.Select(w => w.ProcessId))
                    .ToHashSet(StringComparer.Ordinal));
                // A chat is never told to park, so the state it had at the announcement says nothing about the cut: one
                // that finished its turn during the wait is idle now and must not be told to continue.
                _ledger.Restate(terminals.Where(t => t.Chat).Select(t => t.ForLedger())
                    .Concat(other.Where(w => w.Kind is LedgerKinds.Acp)).ToList());
            }
        }
        catch (Exception ex) { ServerLog.Log($"shutdown plan {plan.Id}: ledger not settled: {ex.GetType().Name}"); }
        var data = new { id = plan.Id, action = plan.Action, reason = plan.Reason, trigger, instanceId = SessionServer.InstanceId };
        _host.Emit(ProceedingEvent, data);
        _host.NotifyClients(ProceedingEvent, data);
        Notice(plan, StateProceeding);
        if (plan.Action != ActionStop) return null;
        return async () =>
        {
            try { await _host.FinalStopAsync(plan.Reason, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"shutdown plan {plan.Id}: the final stop failed: {ex.GetType().Name}: {ex.Message}"); }
        };
    }

    /// <summary>
    /// Whether the plan still waits for the services to leave; asks them the first time. Not past the deadline, unless that has
    /// passed already (the user answered a question late). A live upgrade hands them over, so there none is asked.
    /// </summary>
    private bool ServicesAreLeaving(Plan plan)
    {
        if (plan.Live && SafeReadiness().Available) return false;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!ReferenceEquals(_plan, plan) || plan.State != StatePending) return false;
            if (plan.Leaving is null)
            {
                plan.LeaveUntil = now + ServicesLeave;
                if (!plan.UntilIdle && plan.Question is null && plan.Deadline < plan.LeaveUntil) plan.LeaveUntil = plan.Deadline;
                if (plan.LeaveUntil <= now) return false;
                try { plan.Leaving = _host.LeaveServicesAsync(); }
                catch (Exception ex)
                {
                    ServerLog.Log($"shutdown plan {plan.Id}: the services were not asked to leave: {ex.GetType().Name}");
                    plan.Leaving = Task.CompletedTask;
                }
            }
            return !plan.Leaving.IsCompleted && now < plan.LeaveUntil;
        }
    }

    /// <summary>The plan is over, or waits for something else again: the services it asked to leave run again.</summary>
    private void ServicesStay(Plan plan)
    {
        lock (_gate)
        {
            if (plan.Leaving is null) return;
            var current = _plan;
            // It proceeds: whoever asked once more, or came second, starts nothing under a server that is about to end.
            if (ReferenceEquals(current, plan) && plan.State == StateProceeding) return;
            plan.Leaving = null;
            // A newer plan has asked them itself.
            if (current is not null && !ReferenceEquals(current, plan) && current.Leaving is not null) return;
            // Under the lock, so that no newer plan asks them in between.
            try { _host.StayServices(); }
            catch (Exception ex) { ServerLog.Log($"shutdown plan {plan.Id}: the services were not started again: {ex.GetType().Name}"); }
        }
    }

    /// <summary>
    /// What was recorded for a plan after its cancel had dropped the records: nothing is cut off, so none may stay. Left alone when
    /// another plan is in force, whose records these are now.
    /// </summary>
    private void ForgetRecorded(Plan plan)
    {
        if (_ledger is null) return;
        try
        {
            IReadOnlyList<LedgerDecision> dropped;
            lock (_gate)
            {
                if (_plan is not null) return;
                dropped = _ledger.ForgetOwn();
            }
            CarryOn(plan, dropped);
        }
        catch (Exception ex) { ServerLog.Log($"shutdown plan {plan.Id}: ledger not cleared: {ex.GetType().Name}"); }
    }

    private void NoticeIfPending(Plan plan)
    {
        lock (_gate) if (!ReferenceEquals(_plan, plan) || plan.State != StatePending) return;
        Notice(plan, StatePending);
    }

    /// <summary>Tells the host the plan's notice changed. Best effort: a notice that cannot be written never stops a plan.</summary>
    private void Notice(Plan plan, string state)
    {
        ShutdownNotice notice;
        lock (_gate) notice = new ShutdownNotice(plan.Id, state, plan.Action, plan.Reason, plan.Live, plan.UntilIdle) { Question = plan.Question };
        try { _host.PlanNotice(notice); }
        catch (Exception ex) { ServerLog.Log($"shutdown plan {plan.Id}: its notice was not written: {ex.GetType().Name}"); }
    }

    /// <summary>Shows the plan as it stands now. Queued under the lock a cancel takes, so it never follows the plan's end.</summary>
    private void Update(Plan plan, IReadOnlyList<ShutdownTerminal>? terminals = null)
    {
        var view = ViewOf(plan, terminals).Wire(update: true);
        lock (_gate) if (ReferenceEquals(_plan, plan) && plan.State == StatePending) _host.NotifyClients(PendingEvent, view);
    }

    // ---- views --------------------------------------------------------------------------------------------

    private ShutdownPlanView ViewOf(Plan plan, IReadOnlyList<ShutdownTerminal>? terminals = null)
        => View(plan, terminals ?? _host.Terminals(), _time.GetUtcNow());

    private ShutdownPlanView View(Plan plan, IReadOnlyList<ShutdownTerminal> terminals, DateTimeOffset now)
    {
        var all = terminals.Count;
        var cut = CutTerminals(plan, terminals);
        var chats = BusyChats();
        terminals = [.. cut, .. chats];
        lock (_gate)
        {
            var working = terminals.Count(t => t.IsWorking);
            var needsInput = terminals.Count(t => t.NeedsInput);
            var untilIdle = plan.UntilIdle;
            var overdue = untilIdle && plan.State == StatePending && plan.AskAfter is { } after && now - plan.StartedAt >= after;
            var remaining = untilIdle ? -1 : Math.Max(0, (long)(plan.Deadline - now).TotalMilliseconds);
            return new ShutdownPlanView(plan.Id, plan.Action, plan.Reason, plan.RequestedBy, plan.State, plan.Trigger,
                plan.StartedAt.ToUnixTimeMilliseconds(), untilIdle ? -1 : plan.Deadline.ToUnixTimeMilliseconds(), remaining,
                (int)Math.Ceiling(plan.Grace.TotalSeconds), plan.WhenIdle, plan.ReplaceWith, working,
                untilIdle ? working + needsInput == 0 : working == 0,
                terminals.OrderByDescending(t => t.IsWorking).ThenByDescending(t => t.NeedsInput).ThenBy(t => t.Name, StringComparer.Ordinal)
                    .Take(MaxTerminalsListed).ToArray(),
                untilIdle, needsInput, plan.Refused, plan.Live, plan.Live ? all - cut.Count : 0, overdue)
            {
                BusyChats = chats.Count, AskUnsaved = plan.AskUnsaved, Question = plan.Question,
            };
        }
    }

    private static object EventData(ShutdownPlanView v) => new
    {
        id = v.Id,
        action = v.Action,
        reason = v.Reason,
        requestedBy = v.RequestedBy,
        deadline = v.UntilIdle ? (long?)null : v.Deadline,
        graceSeconds = v.GraceSeconds,
        whenIdle = v.WhenIdle,
        untilIdle = v.UntilIdle,
        draining = v.Draining,
        needsInput = v.NeedsInput,
        liveUpgrade = v.Live,
        moving = v.Moving,
        replaceWith = v.ReplaceWith,
        instanceId = SessionServer.InstanceId,
        working = v.Working,
        terminals = v.Terminals.Select(t => t.Wire()).ToArray(),
    };

    private static TimeSpan Clamp(TimeSpan grace) => grace < TimeSpan.Zero ? TimeSpan.Zero : grace > MaxGrace ? MaxGrace : grace;

    /// <summary>One line of printable text, bounded: what a requester names goes into a note an agent reads.</summary>
    internal static string Clean(string? text)
    {
        var line = new string((text ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (line.Length == 0) return "shutdown requested";
        return line.Length <= MaxReasonChars ? line : line[..MaxReasonChars];
    }
}
