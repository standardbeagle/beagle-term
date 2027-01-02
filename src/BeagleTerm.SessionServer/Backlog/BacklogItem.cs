using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Where an item came from: <c>bctl</c>, <c>mcp</c>, <c>window</c>, or a source adapter's kind (<c>worktrack</c>, …).
/// <paramref name="SourceId"/> is the configured source (<see cref="BacklogSourceConfig"/>) that imported it; only such an
/// item is claimed in that source before it starts (DESIGN.md §8). A client's <c>source</c> never carries one.
/// </summary>
internal sealed record BacklogSource(string Kind, string? Ref, string? Url, string? SourceId = null);

/// <summary>
/// What an item's source last said of its task. A field of the item that still equals it follows the source; one that differs was
/// changed here, and stays.
/// </summary>
/// <param name="Kind">What kind of work its tags say it is (<see cref="TaskKinds"/>); null when they say none.</param>
internal sealed record SourceText(string Title, string Prompt, string Priority, string? Kind = null);

/// <summary>
/// The lease an item holds in its source while it runs (DESIGN.md §8): taken just before its terminal starts, renewed
/// while it runs, completed or released when it ends.
/// </summary>
/// <param name="Holder">The holder name the lease was claimed under (<c>beagleterm@host/bl_…</c>).</param>
/// <param name="Grant">The source's own handle on the lease, when it has one the agent can act under; never on the wire.</param>
/// <param name="State"><c>held</c>, <c>lost</c>, <c>completed</c> or <c>released</c>.</param>
/// <param name="Note">What became of it, or why it was lost (<c>done</c>, <c>review: …</c>).</param>
internal sealed record BacklogLease(string Holder, string? Grant, DateTime? ExpiresAt, int RenewEverySeconds, DateTime ClaimedAt,
    DateTime? RenewedAt, string State, string? Note = null)
{
    public const string Held = "held";
    public const string Lost = "lost";
    public const string Completed = "completed";
    public const string Released = "released";

    [JsonIgnore]
    public bool IsHeld => State == Held;
}

/// <summary>
/// The process of the session server that runs an item, with its start time, since a pid is used again. Another server that reads the
/// item asks by it whether that one still lives.
/// </summary>
internal sealed record BacklogOwner(int Pid, long? Started)
{
    public static BacklogOwner ThisProcess() => new(Environment.ProcessId, LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId));

    /// <summary>One that cannot be told counts as living. A record of another server with this one's pid is of one that has gone.</summary>
    public static bool Lives(BacklogOwner owner) =>
        owner.Pid != Environment.ProcessId && LocalServerDiscovery.IsProcessAlive(owner.Pid, owner.Started);
}

/// <summary>What the item expects to cost while it runs; a capacity provider may read it, the core never does.</summary>
internal sealed record BacklogEstimate(double? Cores, long? MemMb);

/// <summary>A file, or folder, of its plan that a started item let go of, and when (<see cref="BacklogService.ReleaseFilesAsync"/>).</summary>
internal sealed record ReleasedFile(string Path, DateTime At);

/// <summary>One time an item was put back: put back again later, it is another one.</summary>
internal sealed record PutBack(string ItemId, DateTime At);

/// <summary>
/// One queued agent session (docs/design/backlog/DESIGN.md §2): a prompt that, once admitted, starts a fresh
/// <c>claude</c> or <c>agy</c> terminal in a project on this host. Immutable; the store swaps whole records.
/// </summary>
internal sealed record BacklogItem
{
    public required string Id { get; init; }
    public required string Project { get; init; }
    public required string ProjectName { get; init; }
    /// <summary>The agent it starts; null: none was chosen, and the backlog picks one at the start (<see cref="AgentPicked"/>).</summary>
    public string? Agent { get; init; }
    /// <summary>The backlog picked <see cref="Agent"/> for this start. Should that come to nothing, the next one picks again (<see cref="Unpicked"/>).</summary>
    public bool AgentPicked { get; init; }
    /// <summary>
    /// No host was chosen: it waits here, unplanned, until this host takes it (<see cref="BacklogService.TakeHere"/>) or it goes to another one.
    /// Its project may be one that only another host has.
    /// </summary>
    public bool UnassignedHost { get; init; }
    /// <summary>The model its agent starts on (<see cref="BacklogAgents.Problem"/>); null: the one the CLI is set to.</summary>
    public string? Model { get; init; }
    /// <summary>The effort its agent starts with; null: the one the CLI is set to.</summary>
    public string? Effort { get; init; }
    /// <summary>
    /// Its agy is to ask for permission. Without it agy asks nothing, but only in a worktree of its own: it always gets one, and is
    /// started with the questions when none can be made (<see cref="PermissionsSkipped"/>).
    /// </summary>
    public bool AsksPermissions { get; init; }
    /// <summary>Of its last start: whether the agent was started with <see cref="AgyAutoRules"/>, to ask only before what is risky. Null when it is to ask, or is another agent, or has not started.</summary>
    public bool? PermissionsSkipped { get; init; }
    public required string Prompt { get; init; }
    public required string Title { get; init; }
    /// <summary>What the user attached to it when it was added (<see cref="BacklogFiles"/>). Never changed afterwards.</summary>
    public IReadOnlyList<BacklogFile>? Files { get; init; }
    public string? Cwd { get; init; }
    /// <summary>The branch its work starts from and ends on, as whoever added it said; null: its project's (<see cref="PlanSettings.Branches"/>), else the repository's default. Empty: the default, whatever the project says; so for one that settles a branch which ends there.</summary>
    public string? BaseBranch { get; init; }
    public string Priority { get; init; } = BacklogPriority.Normal;
    public double Rank { get; init; }
    public BacklogEstimate? Estimate { get; init; }
    public string? Desktop { get; init; }
    public BacklogSource? Source { get; init; }
    /// <summary>Null for an item of no adapter, and for one imported by an older build until its source is heard again.</summary>
    public SourceText? SourceSaid { get; init; }
    public string State { get; init; } = BacklogStates.Queued;
    public string? Reason { get; init; }
    /// <summary>
    /// Its terminal. Chosen and saved just before that opens, while the item is still <c>starting</c>: a daemon that finds one so
    /// after a kill knows which terminal to look for, and that its agent may have worked.
    /// </summary>
    public string? ProcessId { get; init; }
    /// <summary>
    /// The daemon that starts or runs it: a different one finding it "running" knows the terminal went with that daemon, unless that
    /// one still lives (<see cref="Owner"/>). On an item that waits or is over: the daemon that last ran it, or tried to.
    /// </summary>
    public string? DaemonInstanceId { get; init; }
    /// <summary>The process of <see cref="DaemonInstanceId"/>; null in a record of an older build, whose daemon counts as gone.</summary>
    public BacklogOwner? Owner { get; init; }
    public int Attempts { get; init; }
    /// <summary>A re-queued failed start is not tried again before this.</summary>
    public DateTime? NotBefore { get; init; }
    public DateTime CreatedAt { get; init; }
    /// <summary>
    /// Who added it, as proven (<see cref="CallerIdentity"/>): a terminal's process, <see cref="ByWindow"/> or <see cref="ByProgram"/>. Null: a
    /// source or the daemon itself, or an older build, which did not say.
    /// </summary>
    public string? AddedBy { get; init; }
    internal const string ByWindow = "window";
    /// <summary>A program that showed no terminal's token.</summary>
    internal const string ByProgram = "program";
    public DateTime? StartedAt { get; init; }
    public DateTime? EndedAt { get; init; }
    /// <summary>When it last went on after it had ended; what was done in its folder in between is not its agent's.</summary>
    public DateTime? ReopenedAt { get; init; }
    /// <summary>Its start failed without an answer, so an agent may be at work for it that nothing here can name. Until it is queued again.</summary>
    public bool MayBeRunning { get; init; }
    public int? ExitCode { get; init; }
    /// <summary>The checkout the item was placed against (its cwd, else the project's root on this host), once started.</summary>
    public string? Checkout { get; init; }
    /// <summary>Where its terminal ran: the checkout, or its worktree.</summary>
    public string? RanIn { get; init; }
    /// <summary>The worktree it was given because another item held the checkout; null when it ran in the checkout.</summary>
    public BacklogWorktree? Worktree { get; init; }
    /// <summary>The worktree's state: <c>active</c>, <c>removed</c>, or <c>kept: …</c> (it holds work).</summary>
    public string? WorktreeState { get; init; }
    /// <summary>Worktrees of its earlier starts that were kept, oldest first: they may hold work nothing else names.</summary>
    public IReadOnlyList<BacklogKeptWorktree>? KeptWorktrees { get; init; }
    /// <summary>Its lease in the source that imported it, from just before its start; null for an item of no adapter.</summary>
    public BacklogLease? Lease { get; init; }

    /// <summary>The branch it brings to an end, where it was made for that; null for every other item.</summary>
    public BacklogSettles? Settles { get; init; }
    /// <summary>It settles all that is left over in its project, one agent for however many branches. There is one such item in a project at a time.</summary>
    public bool SettlesBranches { get; init; }
    /// <summary>It is what ends leftovers, one or all of them, so it waits for none, and for no plan.</summary>
    [JsonIgnore]
    public bool IsBranchSettler => Settles is not null || SettlesBranches;
    /// <summary>The commit its own agent was last asked to bring to main, so that it is asked once for each.</summary>
    public string? AskedToLand { get; init; }
    /// <summary>
    /// The branches its agent was asked to go on with, where it settles all of a project's: each once for each commit it got to. With its
    /// name, for those that hold only files nobody committed are all at main's commit.
    /// </summary>
    public IReadOnlyList<string>? AskedToSettle { get; init; }
    /// <summary>
    /// The branches that were left over at any of its starts, where it settles all of a project's: it is not done while one is not on main. An
    /// earlier try may have proposed one, which is then no leftover any more. Null: none were read yet.
    /// </summary>
    public IReadOnlyList<string>? ToSettle { get; init; }

    /// <summary>What it is going to change, compared with the code (docs/design/backlog/READY.md); null until somebody wrote it.</summary>
    public WorkPlan? Plan { get; init; }
    /// <summary>What the last overview of its repository said of it; null: none was given its task as it is now.</summary>
    public OverviewNote? Overview { get; init; }
    /// <summary>When an agent looked again at the plan because main had changed there; the count outlives a rewritten plan (<see cref="PlanChecks"/>).</summary>
    public IReadOnlyList<DateTime>? PlanLooks { get; init; }
    /// <summary>The user asked for its plan: it goes first, and past every limit.</summary>
    public DateTime? PlanAskedAt { get; init; }
    /// <summary>The user wants a notice when its planning ends, once (<see cref="BacklogPlanNotices"/>).</summary>
    public bool NotifyOnPlan { get; init; }

    /// <summary>What proof was chosen for it alone as it was queued, as <c>video=never,report=always</c>; null: what its project and this host want (docs/features/proof.md).</summary>
    public string? Proof { get; init; }

    /// <summary>What was asked for can be planned now: it is not held back, for a move either, and a host has it.</summary>
    [JsonIgnore]
    public bool IsPlanDue => this is { PlanAskedAt: not null, HeldAt: null, UnassignedHost: false };

    /// <summary>The user answered every question of this plan. What they told an earlier one does not count, also where the words are the same.</summary>
    [JsonIgnore]
    public bool PlanAnswered => Plan is { Questions.Count: > 0 } plan
        && plan.Questions.All(q => PlanAnswers?.Any(a => a.Question == q && a.ToPlan == plan.Revision) == true);
    /// <summary>
    /// Whether <paramref name="caller"/> may send a plan over this one's open question: the planner asked it and the user has answered none of it, and
    /// the caller added the item (what a source brought, a program outside a terminal speaks for). A question that somebody sent on purpose is the user's alone.
    /// </summary>
    public bool MayReplaceQuestion(Caller caller) => Plan is { IsFromPlanner: true } plan && PlanAnswers?.Any(a => a.ToPlan == plan.Revision) != true
        && !caller.IsWindow && (caller.ProcessId ?? ByProgram) == (AddedBy ?? (SourceId is null ? null : ByProgram));
    /// <summary>Counts every change of the task, its plan or the answers to it: whoever writes a plan names the one it began from.</summary>
    public int PlanRevision { get; init; }
    public IReadOnlyList<PlanReply>? PlanAnswers { get; init; }
    public PlanUse? PlanUse { get; init; }
    /// <summary>The conversation its last agent ran, as far as told: who resumes it goes on with this task (<see cref="BacklogService.WorkOf"/>).</summary>
    public string? Conversation { get; init; }
    /// <summary>What the user answered to earlier agents of this task that had ended by then (<see cref="Posts.AnswerHandoff"/>): each next agent is told.</summary>
    public IReadOnlyList<Posts.CarriedAnswer>? UserAnswers { get; init; }
    /// <summary>The user put it back to Entered, and it stays there until they let it go on.</summary>
    public DateTime? HeldAt { get; init; }
    /// <summary>They did so in a window: no agent lets it go on.</summary>
    public bool HeldByUser { get; init; }
    /// <summary>Held back while it goes to another host, and by whose move. Letting it go on, holding it or planning it ends that move's say.</summary>
    public BacklogMove? Move { get; init; }
    /// <summary>The user put it back, and it may never come. Not one that is held for a move to another host, or came by one and was not let go on.</summary>
    [JsonIgnore]
    public PutBack? PutBack => IsWaiting && Move is null && HeldAt is { } at && Arrival?.At != at ? new(Id, at) : null;
    /// <summary>The put-back items its plan depends on, as far as a planner was told: whoever wrote that plan, or was asked for another one and gave none.</summary>
    public IReadOnlyList<PutBack>? PutBackTold { get; init; }
    /// <summary>It came from another host. While <see cref="HeldAt"/> is that moment, nobody has let it go on or held it since.</summary>
    public BacklogArrival? Arrival { get; init; }
    /// <summary>The user wants this one started next. Until it starts, or is not ready any more.</summary>
    public DateTime? StartAskedAt { get; init; }
    /// <summary>They did so in a window (<see cref="MayPassLimit"/>). Says nothing without <see cref="StartAskedAt"/>.</summary>
    public bool StartAskedByUser { get; init; }
    /// <summary>Why the last try to write its plan came to nothing, in the user's words.</summary>
    public string? PlanProblem { get; init; }
    /// <summary>The copy its plan is being written in; on record so that a daemon killed meanwhile leaves none behind.</summary>
    public BacklogWorktree? PlanWorktree { get; init; }
    /// <summary>What its agent really changed so far, beside what the plan names, and what of it is not on main: read anew at each look.</summary>
    public IReadOnlyList<string>? ChangedPaths { get; init; }
    /// <summary>
    /// What of its plan it said it will not change (any more): that holds nobody up, while it is not among <see cref="ChangedPaths"/>. Of this
    /// start alone; the plan stays as it was written.
    /// </summary>
    public IReadOnlyList<ReleasedFile>? ReleasedFiles { get; init; }
    /// <summary>
    /// What became of a planned item's work (<see cref="BacklogLanding"/>): after its agent ended, or while that rests with its
    /// terminal open (<see cref="IsFreed"/>); null before that, and again once such an agent goes on.
    /// </summary>
    public string? Landing { get; init; }
    /// <summary>
    /// What the user said of an agent whose terminal is open. It stands when that ends, once a look at the folder shows that nothing was done since;
    /// null: nobody said anything, and git is asked again. With no <see cref="Landing"/> yet: its own agent said so within a turn that is not over.
    /// </summary>
    public string? LandingSaid { get; init; }
    /// <summary>
    /// Its agent went on after its word (<see cref="LandingSaid"/>) had counted, in a turn the user did not begin: the word counts again when that
    /// turn is over and left nothing new.
    /// </summary>
    public bool WentOnAfterWord { get; init; }
    /// <summary>How far the daemon has come with its agent's silence about how it ended; null: nothing is missing.</summary>
    public BacklogSilence? Silence { get; init; }
    /// <summary>The step of its agent's that was last refused; null: none was. Moved by <see cref="BacklogClosingWord"/> alone.</summary>
    public BacklogRefusedStep? RefusedStep { get; init; }
    /// <summary>Its agent or the user said that it ends without solving its task. Whatever its exit code, that task is not done.</summary>
    public bool Unsolved { get; init; }
    /// <summary>What becomes of its session once its agent is finished; null while that works. Moved by <see cref="BacklogClose.Next"/> alone.</summary>
    public BacklogClose? Close { get; init; }
    /// <summary>Its terminal is to stay open when its agent is finished; until a time, or its next turn.</summary>
    public BacklogStayOpen? StayOpen { get; init; }
    /// <summary>
    /// Its agent goes on with <see cref="Conversation"/> after it had ended. <see cref="StartedAt"/> stays that of its first start: what it did since
    /// is its work, and how long it took is not measured from this.
    /// </summary>
    public bool Reopened { get; init; }
    /// <summary>
    /// Whether the agent of its last start has begun; null: nobody can tell, or it was started by an older build. Moved by
    /// <see cref="BacklogBegin"/> alone.
    /// </summary>
    public BacklogBegin? Begin { get; init; }
    /// <summary>What its agent said last when it was finished, or the end of it: to be read when its terminal is gone.</summary>
    public string? LastMessage { get; init; }
    /// <summary>Its agent was seen on commits that were not on main: one that rests has done something. A file it only touched is no sign of that.</summary>
    public bool Worked { get; init; }
    /// <summary>The newest commit seen in its folder: what must get to main.</summary>
    public string? Tip { get; init; }
    /// <summary>The newest commit seen on each branch its agent made itself: what must get to main too, also when the branch is gone.</summary>
    public IReadOnlyDictionary<string, string>? BranchTips { get; init; }

    /// <summary>Not started yet, or to be started again.</summary>
    [JsonIgnore]
    public bool IsWaiting => State is BacklogStates.Queued or BacklogStates.Entered or BacklogStates.Ready;

    /// <summary>Its agent runs and has done nothing yet: something on its screen waits for the user. Null for every other item.</summary>
    [JsonIgnore]
    public BacklogBegin? NotBegun => State == BacklogStates.Running && Begin is { Step: BacklogBeginStep.NotBegun } begin ? begin : null;

    /// <summary>Ready, and Entered again when an urgent item needs its files.</summary>
    [JsonIgnore]
    public bool GivesWay => State == BacklogStates.Ready && Priority != BacklogPriority.Urgent && StartAskedAt is null;

    /// <summary>It starts although as many agents run as may. Only the user's own word does that, never an agent's.</summary>
    [JsonIgnore]
    public bool MayPassLimit => StartAskedAt is not null && StartAskedByUser;

    /// <summary>Of those that wait, one the backlog may start.</summary>
    [JsonIgnore]
    public bool MayStart => State is BacklogStates.Queued or BacklogStates.Ready && !UnassignedHost;

    /// <summary>As it was before the backlog picked an agent for it.</summary>
    public BacklogItem Unpicked() => AgentPicked ? this with { Agent = null, AgentPicked = false } : this;

    /// <summary>Its plan says that it changes nothing in the repository, and nothing it changed was seen: it is in nobody's way.</summary>
    [JsonIgnore]
    public bool ChangesNoFile => Plan is { ChangesNothing: true } && ChangedPaths is null or { Count: 0 };

    /// <summary>Its files are taken: it is ready, at work or may be, or its work is not on main yet.</summary>
    [JsonIgnore]
    public bool HoldsFiles => State == BacklogStates.Ready || (IsActive && !IsFreed) || MayBeRunning || Landing == BacklogLanding.Waiting;

    /// <summary>It works by a plan, or its work is not on main yet: it can let go of files of that plan.</summary>
    [JsonIgnore]
    public bool MayReleaseFiles => Plan is not null && (State == BacklogStates.Running || Landing == BacklogLanding.Waiting);

    /// <summary>Its agent rests with its terminal open, and all it did is on main or was given up: it holds nothing until it goes on.</summary>
    [JsonIgnore]
    public bool IsFreed => State == BacklogStates.Running && Landing is (BacklogLanding.Landed or BacklogLanding.GivenUp);

    /// <summary>It is over, and nobody knows how it ended. Its task is neither closed nor given back until somebody says, or it is reopened.</summary>
    [JsonIgnore]
    public bool IsUnclosed => State == BacklogStates.Finished && Silence is { Step: BacklogSilenceStep.Unclosed };

    /// <summary>Its work was done: what completes its task in the source it came from, instead of giving that back.</summary>
    [JsonIgnore]
    public bool Succeeded => BacklogClosingWord.Solved(this);

    /// <summary>The configured source that imported it, when one did.</summary>
    [JsonIgnore]
    public string? SourceId => Source?.SourceId;

    /// <summary>
    /// The folder this item works in, or may (<see cref="MayBeRunning"/>), its checkout or its own worktree: another item
    /// there needs a worktree.
    /// </summary>
    [JsonIgnore]
    public string? WorksIn => IsActive || MayBeRunning ? Worktree?.Path ?? Checkout : null;

    public bool IsActive => State is BacklogStates.Starting or BacklogStates.Running;
}

internal static class BacklogStates
{
    /// <summary>In line, in a backlog that starts work without a plan.</summary>
    public const string Queued = "queued";
    /// <summary>Taken in, and not ready to run: <see cref="BacklogReadiness"/> says why.</summary>
    public const string Entered = "entered";
    /// <summary>Can start at any time, in any order, beside every other ready or running item.</summary>
    public const string Ready = "ready";
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Finished = "finished";
    public const string Failed = "failed";
}

/// <summary>Whether the work of an ended item, or of one whose agent rests, is on main: until then it holds its files.</summary>
internal static class BacklogLanding
{
    public const string Waiting = "waiting";
    public const string Landed = "landed";
    public const string GivenUp = "given-up";
}

internal static class BacklogPriority
{
    public const string Urgent = "urgent";
    public const string High = "high";
    public const string Normal = "normal";
    public const string Low = "low";

    public static readonly IReadOnlyList<string> All = [Urgent, High, Normal, Low];

    /// <summary>What other trackers call <see cref="Normal"/>.</summary>
    private const string Medium = "medium";

    /// <summary>The priority somebody told, by its name here; null: none of them.</summary>
    public static string? Named(string? told) => told == Medium ? Normal : told is not null && IsValid(told) ? told : null;

    /// <summary>Higher runs first.</summary>
    public static int Weight(string priority) => priority switch
    {
        Urgent => 3,
        High => 2,
        Normal => 1,
        _ => 0,
    };

    public static bool IsValid(string? p) => p is not null && All.Contains(p);
}

/// <summary>
/// Work left on a branch, for an item that merges or drops it. Such an item waits for no plan and for no other, nor for the leftovers of its
/// project: it is what ends them (statewalk model <c>branch-lifecycle</c>).
/// </summary>
/// <param name="Tip">The commit the branch was at: one item is made for each.</param>
internal sealed record BacklogSettles(string Branch, string Tip);

/// <summary>Why a queued item has not started, as the item's <c>waitingFor</c> says it.</summary>
internal static class BacklogWaits
{
    public const string Paused = "paused";
    public const string ProjectPaused = "project-paused";
    public const string Capacity = "capacity";
    public const string RunningCap = "running-cap";
    public const string NoSession = "no-session";
    public const string RetryLater = "retry-later";
    /// <summary>Its project has work left off main, and only what settles that starts.</summary>
    public const string Leftovers = "leftovers";
    /// <summary>Its start cannot be recorded; one that is not on record could be made again after a restart.</summary>
    public const string NotSaved = "not-saved";
    public const string Behind = "behind";
    /// <summary>No host was chosen for it (<see cref="BacklogItem.UnassignedHost"/>).</summary>
    public const string NoHost = "no-host";
    /// <summary>No agent was chosen for it, and this host has none to pick.</summary>
    public const string NoAgent = "no-agent";
    /// <summary>Held back on a backlog without plans, where only a move to another host does that.</summary>
    public const string Held = "held";
}
