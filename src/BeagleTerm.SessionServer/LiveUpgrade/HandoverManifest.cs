using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// What one daemon tells the next about the terminals it hands over (docs/design/live-upgrade.md §4,
/// §5.4). Format <see cref="Format"/>; fields are only ever added within a format, and a reader
/// ignores what it does not know. Never logged: it carries every terminal's tokens.
/// </summary>
internal sealed record HandoverManifest
{
    /// <summary>
    /// The format of a handover by descriptors (Linux), beside which an entry may name a host session
    /// (<see cref="FeatureMixedTerminals"/>). A newer build that still reads 1 keeps accepting it.
    /// </summary>
    internal const int Format = 1;

    /// <summary>
    /// The format of a handover whose terminals live in the PTY host (§10): entries name a host session
    /// and the offset to resume from (<see cref="HostTerminal"/>) instead of descriptor indexes. A new
    /// number because a format-1 reader would take the absent descriptors for real ones.
    /// </summary>
    internal const int HostFormat = 2;

    /// <summary>Every format this build can read, offered in its <c>hello</c>.</summary>
    internal static readonly int[] ReadableFormats = [Format, HostFormat];

    /// <summary>
    /// What an adopter says in its <c>hello</c> (<c>slots</c>) when it claims agent slots the donor hands it in
    /// place (<see cref="HandedAgentSlot.TmanId"/>). A donor moves a slot only to an adopter that says this: an
    /// older one would book the slot again beside the moved booking.
    /// </summary>
    internal const string SlotTransfer = "transfer";

    public int FormatVersion { get; init; } = Format;
    public string DonorInstanceId { get; init; } = "";
    /// <summary>
    /// The donor's own predecessors, newest first (<see cref="SessionServer.PredecessorInstanceIds"/>), so a
    /// window that was away across two upgrades (A → B → C) still finds A in C's lineage. Absent from an
    /// older donor: the lineage then starts at the donor.
    /// </summary>
    public List<string>? DonorLineage { get; init; }
    public int DonorPid { get; init; }
    public string? DonorBuild { get; init; }
    public List<HandedProcess> Processes { get; init; } = [];
    public List<HandedSession> Sessions { get; init; } = [];
    public List<HandedManager> Managers { get; init; } = [];

    /// <summary>
    /// Pipes processes (<c>process.spawn {usePty: false}</c>, a <c>/claude</c> chat) whose child the PTY host runs: each
    /// names its host session (<see cref="HandedProcess.Host"/>, attached from the offset this daemon had read to) and
    /// carries its line-protocol state (<see cref="HandedProcess.PipeState"/>). A list of its own, written only to an
    /// adopter that said it reads it (<see cref="FeaturePipes"/>): an older one would adopt them as terminals with a
    /// screen, or ignore them and leave them held by nobody.
    /// </summary>
    public List<HandedProcess>? Pipes { get; init; }

    /// <summary>The surfaces (and the user's acts queued on them) of every terminal and pipes process handed over.</summary>
    public List<HandedSurfaceOwner>? Surfaces { get; init; }

    /// <summary>A window showed the donor's surfaces, and will subscribe here. False from an older donor.</summary>
    public bool SurfaceWindow { get; init; }

    /// <summary>
    /// The status-bar items the moving terminals and pipes processes set, in the bar's order. Null from an older donor:
    /// each is then back when its program sets it again.
    /// </summary>
    public List<HandedStatusItem>? StatusItems { get; init; }

    /// <summary>The UI actions the moving terminals and pipes processes registered for themselves. Null from an older donor.</summary>
    public List<HandedUiAction>? UiActions { get; init; }

    /// <summary>What each tile was started as (<see cref="TileStarts"/>), so that a window which asks the successor does not start it again.</summary>
    public List<HandedStart>? Starts { get; init; }

    /// <summary>
    /// The terminals the donor saw end, and the leftover processes it ended (<see cref="Leftovers.LeftoverWatch"/>): without it, what a
    /// terminal left just before the upgrade has an owner the successor never heard of. Null from an older donor.
    /// </summary>
    public Leftovers.HandedLeftovers? Leftovers { get; init; }

    /// <summary>
    /// The donor keeps unheard answers on disk (<see cref="Posts.UnheardAnswers"/>), so the disk says what is still
    /// unheard. False from an older donor: what it hands over is then all there is.
    /// </summary>
    public bool AnswersOnDisk { get; init; }

    /// <summary>An adopter's <c>hello</c> lists this when it adopts <see cref="Pipes"/>.</summary>
    internal const string FeaturePipes = "pipes";

    /// <summary>
    /// An adopter's <c>hello</c> lists this when it keeps a PowerShell session on another computer as what it is. An older one
    /// makes a session of this computer of it, so it is handed none.
    /// </summary>
    internal const string FeatureRemoteManagers = "remote-managers";

    /// <summary>
    /// An adopter's <c>hello</c> lists this when it takes terminals by descriptor and terminals in the PTY host (or a holder)
    /// from one manifest. The donor hands an older one such a mix not at all.
    /// </summary>
    internal const string FeatureMixedTerminals = "mixed-terminals";

    /// <summary>What this build reads beyond its formats, offered in its <c>hello</c>.</summary>
    internal static readonly string[] ReadableFeatures = [FeaturePipes, FeatureRemoteManagers, FeatureMixedTerminals];

    /// <summary>How many descriptors follow the manifest, in the order the entries index them.</summary>
    public int FdCount { get; init; }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>A session manager that owns at least one handed-over terminal: rebuilt under the same id.</summary>
/// <param name="WindowHeld">As <see cref="HandedProcess.WindowHeld"/>, for the session itself.</param>
internal sealed record HandedManager(string Id, string? IndexKey, string ConnectionKind, string? ConnectionUri, string? Cwd, bool WindowHeld = false);

/// <summary>A <c>process.*</c> PTY terminal.</summary>
internal sealed record HandedProcess
{
    public required string Id { get; init; }
    public required string SessionManagerId { get; init; }
    public required int Pid { get; init; }
    /// <summary>Index of the PTY master in the descriptor array.</summary>
    public required int MasterFd { get; init; }
    /// <summary>Index of the pidfd in the descriptor array, or -1 when the donor could not open one.</summary>
    public int Pidfd { get; init; } = -1;
    public required string Command { get; init; }
    public string[] Args { get; init; } = [];
    public string? Name { get; init; }
    public int Cols { get; init; }
    public int Rows { get; init; }
    public double? CellWidth { get; init; }
    public double? CellHeight { get; init; }
    public DateTime StartedAt { get; init; }
    public string? LaunchCwd { get; init; }
    /// <summary>The user's window holds it: kept for that window (<see cref="PtyOutputPump.KeepForWindow"/>). An older donor says nothing.</summary>
    public bool WindowHeld { get; init; }
    /// <summary>The screen and scrollback as an attach paints them, base64 (<see cref="PtyScreen.TrySerialize"/>).</summary>
    public string? Screen { get; init; }
    public string? Token { get; init; }
    public string? QuestionToken { get; init; }
    public int? PaneNumber { get; init; }
    public int? PaneWindow { get; init; }
    public string? PaneTitle { get; init; }
    public string? PaneCwd { get; init; }
    /// <summary>
    /// What the terminal's shell last reported as its directory (<c>OSC 7</c> / <c>OSC 9;9</c>) and the host it named:
    /// where it is now, which a PowerShell's own process directory never says. Absent when it reported none, and from an
    /// older donor.
    /// </summary>
    public string? ReportedCwd { get; init; }
    public string? ReportedCwdHost { get; init; }
    /// <summary>The name someone chose for the terminal (<c>process.rename</c>): what it is called on every surface.</summary>
    public string? GivenName { get; init; }
    public List<string>? Tags { get; init; }
    /// <summary>
    /// The donor lets only itself set an add-on's tag, so one in <see cref="Tags"/> is its own word. An older donor let any
    /// client set it: what it hands over with one is a terminal somebody tagged, never an add-on to take back or end.
    /// </summary>
    public bool AddonTagsReserved { get; init; }
    /// <summary>The same of a service's tags, which a donor from before services let any client set.</summary>
    public bool ServiceTagsReserved { get; init; }
    /// <summary>The same of the tag of a test of a rebase draft's commit.</summary>
    public bool HistoryTestTagsReserved { get; init; }
    public string? ReportTo { get; init; }
    public string? ReportToCommand { get; init; }
    public string? ProvenParent { get; init; }
    /// <summary>The terminal whose program started this one, or null when none did (see <see cref="StartersRecorded"/>).</summary>
    public string? StartedBy { get; init; }
    /// <summary>The donor recorded who started what, so a null <see cref="StartedBy"/> means nobody; an older one did not.</summary>
    public bool StartersRecorded { get; init; }
    public string? EndWithParentLabel { get; init; }
    public bool RunOnce { get; init; }
    public bool Rerun { get; init; }
    public bool EndsWithParent { get; init; }
    public JsonElement? RelaunchSpec { get; init; }
    public int RelaunchAttempt { get; init; } = 1;
    public List<string>? PriorOperationIds { get; init; }
    public bool UnderJobParent { get; init; }
    /// <summary>The exit status, when the donor had already collected it.</summary>
    public int? ExitCode { get; init; }
    /// <summary>Format 2: where the terminal lives in the PTY host, and the offset its successor resumes from.</summary>
    public HostTerminal? Host { get; init; }
    /// <summary>
    /// The agent slot the terminal ran under (a tman hold of the donor's). Where tman can hand a hold to another pid
    /// (<c>tman hold transfer</c>) the donor moves it to the adopter and the adopter claims it; otherwise the adopter
    /// books it again once the donor has gone. Absent for a terminal with no slot, and from an older donor.
    /// </summary>
    public HandedAgentSlot? AgentSlot { get; init; }
    /// <summary>What the program said about itself (<see cref="HandedProgramState"/>); absent when it said nothing, and from an older donor.</summary>
    public HandedProgramState? Program { get; init; }
    /// <summary>What the daemon holds about the agent's activity (<see cref="HandedActivity"/>); absent when nothing, and from an older donor.</summary>
    public HandedActivity? Activity { get; init; }
    /// <summary>What the donor measured of its agent's rest (<see cref="HandedRest"/>); absent when nothing, and from an older donor.</summary>
    public HandedRest? Rest { get; init; }
    /// <summary>
    /// What the activity tick kept about the terminal's turns (<see cref="HandedTurn"/>). Always written, so its absence
    /// means an older donor: the adopter then says the times are unknown instead of taking the upgrade's.
    /// </summary>
    public HandedTurn? Turn { get; init; }
    /// <summary>Whether its parent was told it needs input (the note is sent once per wait); absent when it never waited.</summary>
    public HandedAttention? Attention { get; init; }
    /// <summary>The line that resumes its agent, while it is held (<see cref="HeldShellResume"/>); absent when none is, and from an older donor.</summary>
    public HandedShellResume? HeldResume { get; init; }
    /// <summary>A pipes process: its line-protocol state.</summary>
    public HandedPipeState? PipeState { get; init; }
    /// <summary>
    /// Which numbered keys it has taken (<see cref="SessionServer.TypedKeys"/>). Always written, so its absence means an older
    /// donor: a key a window sends again is then refused as unknown instead of typed a second time.
    /// </summary>
    public HandedTypedKeys? TypedKeys { get; init; }
}

/// <param name="Complete">Every terminal block that ever typed here is listed.</param>
internal sealed record HandedTypedKeys(bool Complete, List<HandedTypist> Typists);

/// <summary>One terminal block's last run of keys, and the last key of it that was taken.</summary>
internal sealed record HandedTypist(string Typist, long Run, long Through, bool Uncertain);

/// <summary>An agent's resume line not yet typed into its restarted shell: the ledger decision it came from, and the command.</summary>
internal sealed record HandedShellResume
{
    public required string ProcessId { get; init; }
    public string? Agent { get; init; }
    public bool Continue { get; init; }
    public string Why { get; init; } = "";
    public string Cut { get; init; } = "";
    public string Action { get; init; } = "";
    public string? Cwd { get; init; }
    public bool ByHandOnly { get; init; }
    /// <summary>It may have been typed already: the successor offers it, and does not type it by itself.</summary>
    public bool MayBeTyped { get; init; }
    /// <summary>The user closed its note: the successor does not put it back.</summary>
    public bool NoteClosed { get; init; }
    public List<string> Argv { get; init; } = [];
    /// <summary>The conversation this shell held before another agent was started in it by hand: offered once this one is resumed.</summary>
    public HandedShellResume? Then { get; init; }

    /// <summary>How many conversations one shell keeps waiting behind each other.</summary>
    internal const int MaxWaiting = 8;

    /// <summary>
    /// For a daemon that can't know whether it was typed already: only the user's press types it. A note closed while the
    /// line would still have been typed by itself comes back, for now it takes a press.
    /// </summary>
    internal HandedShellResume LeftToUser() => this with { MayBeTyped = true, NoteClosed = NoteClosed && (MayBeTyped || ByHandOnly) };

    /// <summary>For the time another agent runs in the shell: the user's to resume, with a note of its own.</summary>
    internal HandedShellResume Waiting() => this with { ByHandOnly = true, NoteClosed = false, Then = Shorten(Then, MaxWaiting - 1) };

    /// <summary>The user turned auto-continue off: resumed when they press, and told nothing then. Those behind it too.</summary>
    internal HandedShellResume NotContinued() => this with { Continue = false, Then = Then?.NotContinued() };

    private static HandedShellResume? Shorten(HandedShellResume? then, int left)
    {
        if (then is null) return null;
        if (left > 0) return then with { Then = Shorten(then.Then, left - 1) };
        for (var gone = then; gone is not null; gone = gone.Then)
            ServerLog.Log($"shellResume: more than {MaxWaiting} conversations wait for one shell: {gone.Agent} {Shutdown.ShellAgentResume.ConversationId(gone.Argv) ?? "-"} is not kept");
        return null;
    }
}

/// <summary>
/// What the processes behind an agent had used of this host, and what it was seen to wait for. It takes two looks to tell a quiet
/// agent, so without the donor's last one every agent that only waits took its slot again after an upgrade.
/// The slot itself is in <c>backlog.db</c> (<see cref="Backlog.RestingAgent"/>).
/// </summary>
/// <param name="SlotKept">Of a chat: what <c>backlog.db</c> says of its slot is the donor's last word. Null from an older build, which
/// keeps none: a row there is from before it had the chat, and the chat may have worked since.</param>
internal sealed record HandedRest(Backlog.HostUse.Look? Host, Backlog.BacklogWaitWatch.Seen? Waits, bool? SlotKept = null)
{
    /// <summary>
    /// How old the looks in a crash note may get. The next daemon allows no more CPU for a long gap than for two minutes
    /// (<see cref="Backlog.HostUse.LongestGap"/>), and an agent that waits uses that much in about an hour.
    /// </summary>
    internal static readonly TimeSpan NoteAge = TimeSpan.FromMinutes(10);

    /// <summary>What of this is a reason to write a crash note: since when it is quiet, and a look in another <see cref="NoteAge"/> than the noted one's.</summary>
    internal HandedRest ForNoteFacts()
    {
        var looks = new[] { Host?.At, Waits?.Beside?.At }.Concat(Waits?.Uses?.Values.Select(u => (DateTime?)u.At) ?? []);
        var last = looks.Max() ?? default;
        return new(new(TimeSpan.Zero, new DateTime(last.Ticks - last.Ticks % NoteAge.Ticks, DateTimeKind.Utc), Host?.QuietSince),
            new(new(TimeSpan.Zero, default, Waits?.Beside?.QuietSince), null, null, null), SlotKept);
    }
}

/// <summary>
/// What the daemon holds about an agent's activity that no output re-derives (docs/design/live-upgrade.md §4): its
/// lifecycle report and the input since it, an RPC report, the background work it reported and the hold that work put
/// the verdict under, and the questions waiting on the user. Without it an adopted agent was read from its screen until
/// its next hook, and an open question read "working" behind a spinner.
/// </summary>
internal sealed record HandedActivity
{
    public HandedLifecycle? Lifecycle { get; init; }
    public HandedReport? Reported { get; init; }
    /// <summary>What the agent said it needs the user to do at its prompt; null also from a build that did not keep it.</summary>
    public PromptHold.Needs? NeedsAtPrompt { get; init; }
    /// <summary>When a step of the agent's was last refused, unless the user has given it more to do since; null also from a build that did not keep it.</summary>
    public DateTime? StepRefusedAt { get; init; }
    public bool HasReportedBackground { get; init; }
    public ActivityClassifier.BackgroundWork? ReportedBackground { get; init; }
    /// <summary>The rest of the agent's Stop account; null from a build that did not keep it: "not told".</summary>
    public HandedStop? Stop { get; init; }
    /// <summary>When the newest report that says where the turn is fired, and the background report in force; null from an
    /// older build. A hook that fired before the upgrade and lands after it is ordered against these.</summary>
    public DateTime? TurnFloor { get; init; }
    public DateTime? BackgroundFired { get; init; }
    /// <summary>When a subagent that stopped last saw work still running: the account of a Stop older than that says too little.</summary>
    public DateTime? SubagentSawWorkAt { get; init; }
    /// <summary>The Claude session whose hooks speak for the terminal, and since when.</summary>
    public string? AgentSession { get; init; }
    public DateTime? AgentSessionSince { get; init; }
    public bool TurnOverSinceReport { get; init; }
    public ActivityClassifier.BackgroundWork? HeldFor { get; init; }
    public DateTime? HeldAt { get; init; }
    /// <summary>Questions a wait was open on (a surface, a notice's answer thread).</summary>
    public List<HandedUserWait>? UserWaits { get; init; }
    /// <summary>The last wait that ran out unanswered, with when: the grace before its caller's next poll.</summary>
    public HandedUserWait? LapsedWait { get; init; }
    public DateTime? LastOutputAt { get; init; }
    /// <summary>
    /// What the agent's hooks said is running (AgentWork): its open tool calls and subagents, when a hook was last heard,
    /// and the turn's and session's ends by the hooks' clock. Without them an adopted agent in the middle of a long Bash
    /// call read as quiet a minute after the upgrade, and a hook that fired before the upgrade's Stop could land after it.
    /// </summary>
    public List<HandedWork>? Tools { get; init; }
    public List<HandedWork>? Subagents { get; init; }
    public DateTime? LastHookAt { get; init; }
    public DateTime? TurnEndedAt { get; init; }
    public DateTime? SessionEndedAt { get; init; }
    /// <summary>
    /// Every subagent id the agent announced (AgentWork's bounded set), running or ended: whose hooks are a subagent's.
    /// An ended subagent's late hooks, and every hook of one still running, would otherwise be read as the terminal's
    /// own turn after the upgrade.
    /// </summary>
    public List<string>? Announced { get; init; }
    /// <summary>The subagents said to have ended, with when: a start of one that lands late starts nothing.</summary>
    public List<HandedEnd>? EndedSubagents { get; init; }
    /// <summary>The agent's last full account of its subagents: a start from before it counts only for one it listed.</summary>
    public HandedSubagentAccount? SubagentAccount { get; init; }
    /// <summary>
    /// What the screen was last read as. A prompt or an idle footer holds through its own repaints only against the reading
    /// before it: without that an idle agent that had just drawn read "working" after the upgrade, which began a turn and
    /// took the finished one out of the Inbox.
    /// </summary>
    public HandedReading? Screen { get; init; }
    /// <summary>The agent's task list as progress.</summary>
    public HandedSteps? Steps { get; init; }
    /// <summary>The background tasks its last report said still run: their status records are not aged out. Empty is a report of none.</summary>
    public List<string>? RunningTasks { get; init; }
    /// <summary>The user's unsent line in the terminal, which a typed message waits for: how long it is and their last key, never its text.</summary>
    public HandedDraft? Draft { get; init; }
    /// <summary>Job control had the program stopped: what it prints as it is resumed is it drawing itself again.</summary>
    public bool Suspended { get; init; }
    /// <summary>Keys typed at the stopped program, which can answer its question once it reads them.</summary>
    public HandedUnread? Unread { get; init; }
    /// <summary>An arrow an answer button typed that the program has not reacted to: an Enter behind it would take another choice.</summary>
    public HandedArrow? Arrow { get; init; }
    /// <summary>A question an answer button answered that has not left the screen: it is not offered again. Absent from an older donor.</summary>
    public HandedAnswer? Answer { get; init; }
    /// <summary>The agent's reports showed work, and it asked which status records the terminal understands: whether it has begun. False from an older donor.</summary>
    public bool Worked { get; init; }
    public bool AskedForStatus { get; init; }

    [JsonIgnore]
    internal bool IsEmpty => Lifecycle is null && Reported is null && NeedsAtPrompt is null && StepRefusedAt is null && !HasReportedBackground && HeldFor is null
        && UserWaits is null && LapsedWait is null && LastOutputAt is null && Tools is null && Subagents is null
        && LastHookAt is null && SessionEndedAt is null && Announced is null && EndedSubagents is null && SubagentAccount is null && SubagentSawWorkAt is null && Screen is null && Steps is null
        && RunningTasks is null && Draft is null && !Suspended && Unread is null && Arrow is null && Answer is null && !Worked && !AskedForStatus;
}

internal sealed record HandedReading(string State, string? Evidence);

internal sealed record HandedSteps(int Done, int Total);

internal sealed record HandedDraft(int Count, DateTimeOffset LastKey);

/// <summary>How many keys that can answer a question a stopped program has not read, and when the last was typed (null: none was one).</summary>
internal sealed record HandedUnread(long Count, DateTime? At);

/// <summary>The question an arrow was typed at, its highlighted choice then, and when the program had last printed as the question was last seen.</summary>
internal sealed record HandedArrow(string Fingerprint, int From, DateTime? OutputAt);

/// <summary>The id and the words of an answered question, and when the program had last printed as it was last seen.</summary>
internal sealed record HandedAnswer(string PromptId, string Fingerprint, DateTime? OutputAt);

/// <summary>
/// What the daemon's activity tick kept about a terminal's turns (<see cref="ActivityPublisher"/>), none of which any
/// output says again: since when it is working or waiting, and the ended turn nobody has read. A null time is one this
/// daemon does not know (<see cref="WorkingSinceUnknown"/>: an older donor did not say), never "now".
/// </summary>
internal sealed record HandedTurn
{
    /// <summary>The state last seen, and since when. Null state: the tick had not seen the terminal yet.</summary>
    public string? State { get; init; }
    public DateTime? StateSince { get; init; }
    public DateTime? LastNeedsInputAt { get; init; }
    /// <summary>When the current turn began, or was first seen when <see cref="WorkingSinceUnknown"/>; null when no turn runs.</summary>
    public DateTime? WorkingSince { get; init; }
    public bool WorkingSinceUnknown { get; init; }
    /// <summary>The ended turn the user has not read: the Inbox's "To review" row.</summary>
    public HandedOutcome? Outcome { get; init; }
    /// <summary>What the user cleared or ignored of its waits (<see cref="WaitAttention"/>); null when nothing was seen.</summary>
    public HandedWait? Wait { get; init; }
}

/// <summary>A terminal's <see cref="WaitAttention"/>: whether it is ignored, the newest ask id given, and the ask it waits on.</summary>
internal sealed record HandedWait
{
    public bool Ignored { get; init; }
    public long LastAsk { get; init; }
    public HandedAsk? Ask { get; init; }
}

/// <summary>One ask; <see cref="AnswersSince"/> is how many keys that can answer it were read after it began.
/// <see cref="Screen"/> and <see cref="LeftAt"/> (when it was first seen not waiting) are absent from an older donor.</summary>
internal sealed record HandedAsk(long Ask, string? Words, string? Reported, long AnswersSince, bool Cleared,
    string? Screen = null, DateTime? LeftAt = null);

internal sealed record HandedOutcome(DateTime At, string? Said);

/// <summary>A linked child's needs-input note: whether it waits, whether this wait was told, and when the last note went.</summary>
internal sealed record HandedAttention(bool Waiting, bool Noted, DateTime? LastNoteAt);

/// <summary>A subagent that ended, and when the hook that said so fired.</summary>
internal sealed record HandedEnd(string Id, DateTime At);

/// <summary>When the agent's Stop fired, and the ids of the subagents it listed as running.</summary>
internal sealed record HandedSubagentAccount(DateTime At, List<string>? Running);

/// <summary>One tool call or subagent the agent's hooks said is running: its id, what it is, and since when.</summary>
internal sealed record HandedWork(string Id, string What, DateTime Since);

/// <summary>
/// A lifecycle report; <see cref="InputSinceMark"/> is how many writes reached the terminal after it, and
/// <see cref="AnswersSinceMark"/> how many keys that can answer a question (null from a donor that did not count them:
/// any write then counts as an answer, as it did there).
/// </summary>
internal sealed record HandedLifecycle(string State, string Source, string? Evidence, DateTime At, long InputSinceMark, DateTime? Fired = null, long? AnswersSinceMark = null);

/// <summary>What the agent's Stop said beside its background tasks (<c>ManagedProcess.StopAccount</c>).</summary>
internal sealed record HandedStop(int? WakeUps, bool? Asked, DateTime At, string? Said = null);

/// <summary>An RPC report; <see cref="MovedAt"/> is the last key that moved about its question without answering it.</summary>
internal sealed record HandedReport(string State, string? Evidence, DateTime At, DateTime? MovedAt = null);

internal sealed record HandedUserWait(string Thread, string Evidence, DateTime? At = null);

/// <summary>A pipes process's line-protocol state (<see cref="ManagedProcess.DescribePipeState"/>).</summary>
internal sealed record HandedPipeState
{
    /// <summary>The retained transcript: every chunk under its sequence, and the counters behind it.</summary>
    public RingHandover? Ring { get; init; }
    public DateTime? LastOutputAt { get; init; }
    public BeagleTerm.Agents.AgentTurnHandover? Turns { get; init; }
    public bool TurnTrackingRequested { get; init; }
    public bool AtLineStart { get; init; } = true;
    /// <summary>The partial line the turn reader holds (base64), or null when it has not started.</summary>
    public string? AssemblerTail { get; init; }
    public bool AssemblerDiscarding { get; init; }
    public HandedClaudeInit? ClaudeInit { get; init; }
    /// <summary>The argv a /claude chat's resume record is built from, and its directory.</summary>
    public string[]? ClaudeArgv { get; init; }
    public string? ClaudeCwd { get; init; }
    /// <summary>The ring is mirrored into a transcript file (kind <c>pipes</c>, keyed by the process id).</summary>
    public bool TranscriptBound { get; init; }
    /// <summary>The partial line a /claude chat's prompt queue holds (base64); null when it was not said (an older donor).</summary>
    public string? WatcherTail { get; init; }
    public bool WatcherDiscarding { get; init; }
    /// <summary>The names of the secrets whose values were replaced in its output: it is not read on before they can be again.</summary>
    public List<string>? Secrets { get; init; }
    /// <summary>
    /// The state above stands for the stream up to here. What is read before it goes to the ring and the transcript only.
    /// Zero, or behind what was read, when a server has caught up. A crash note leaves it out: its own offset says it.
    /// </summary>
    public long ReadThrough { get; init; }

    // ---- What a crash recovery found out from the transcript (SessionServer.CrashRecovery): never on a wire ----

    /// <summary>The first chunk of <see cref="Ring"/> the state above does not know: its readers are given it, and what follows, first.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int? Unread { get; init; }
    /// <summary>The state does not fit the stream any more: its readers begin at the next line.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool AtUnknownPlace { get; init; }
    /// <summary>Output in front of what is read next that neither the transcript has nor will be read.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public long LeftOut { get; init; }
}

/// <summary>One owner's surfaces and the user's acts queued on them, as a live upgrade carries them.</summary>
internal sealed record HandedSurfaceOwner(string OwnerProcessId, List<Surfaces.SurfaceRecord> Records, List<Surfaces.SurfaceEvent> Events)
{
    /// <summary>Masked values whose act was heard as mail and no wait has returned yet. Null from an older donor.</summary>
    public List<Surfaces.HeldValue>? Values { get; init; }

    /// <summary>Waits for ticked rows that have ended, for a program that has not heard yet. Null from an older donor.</summary>
    public List<Surfaces.SurfaceStore.EndedPick>? EndedPicks { get; init; }
}

/// <summary>
/// A status-bar item a program pushed (<c>status.set</c>). <paramref name="UpdatedAt"/> is when the program last set it, not
/// when it moved, so an old item does not look fresh.
/// </summary>
internal sealed record HandedStatusItem(string OwnerProcessId, string Key, string Text, string? Title, string? Tone, string? Click,
    string ClickAction, DateTimeOffset UpdatedAt, long Order, StatusItems.StatusItemRich? Rich = null);

/// <summary>A UI action a terminal registered for itself (<c>action.register</c> without <c>install</c>).</summary>
internal sealed record HandedUiAction(string OwnerProcessId, string? OwnerName, Capabilities.UiActions.UiActionSpec Spec);

/// <summary>
/// What a terminal's program said about itself in-band and the daemon holds for it: its status line and progress,
/// its OSC 1337 user variables, its badges, and its OSC 7501 status records. None of it is on the screen, so a
/// handover that carried only the screen came back with none of it: an agent's task lines and badges vanished from
/// its dock card on every deploy, until the program happened to say each one again.
/// </summary>
internal sealed record HandedProgramState
{
    public string? Status { get; init; }
    public string? ProgressState { get; init; }
    public int? Progress { get; init; }
    public Dictionary<string, string>? UserVars { get; init; }
    public List<ProcessBadge>? Badges { get; init; }
    /// <summary>The OSC 7501 records, oldest first (the order the set evicts in).</summary>
    public List<ProgramStatusRecord>? StatusRecords { get; init; }
    /// <summary>A real OSC 7501 report had muted the alias sequences.</summary>
    public bool AliasesMuted { get; init; }
    /// <summary>The agent has reported its state itself, so its notifications and bell say nothing about it. Null from an older donor.</summary>
    public bool? AgentSpoke { get; init; }
    /// <summary>
    /// The window title the program set (OSC 0/2) — an agent's session title, what its terminal is named by. The screen
    /// snapshot carries it too, but a snapshot can be skipped or reset; the name must not ride on that.
    /// </summary>
    public string? Title { get; init; }
}

/// <summary>
/// What an agent terminal's slot was booked for: what the adopter books it again with. <see cref="TmanId"/> and
/// <see cref="HoldLabel"/> name the donor's booking itself (a <c>tman hold --wait</c>, by its tman id and its
/// <c>bthold</c> label), which a donor and adopter that both know how hand over in place
/// (<see cref="HandoverManifest"/>'s hello: <c>slots: "transfer"</c>) instead of releasing and rebooking it. Absent
/// from an older donor, and for a booking a <c>tman hold</c> process keeps. <see cref="Resting"/>: the agent rests and its
/// slot was given back, so nothing is booked until it goes on (an older adopter books it). <see cref="Origin"/>: where its
/// terminal was started from.
/// </summary>
internal sealed record HandedAgentSlot(string Program, string? AgentLabel, string? Parent, string? TmanId = null, string? HoldLabel = null,
    bool Resting = false, string? Origin = null);

/// <summary>One of <see cref="TileStarts"/>: what was started, as which process, the digest of its command line, and how it ended.</summary>
internal sealed record HandedStart(string Name, string ProcessId, string Argv, string? Replaced = null, bool Ended = false,
    int? ExitCode = null, string? Instance = null, IReadOnlyList<string>? Before = null);

/// <summary>A <c>session.*</c> PTY session.</summary>
internal sealed record HandedSession
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Cwd { get; init; }
    public required int Pid { get; init; }
    public required int MasterFd { get; init; }
    public int Pidfd { get; init; } = -1;
    public int Cols { get; init; }
    public int Rows { get; init; }
    public string? Screen { get; init; }
    public int? ExitCode { get; init; }
    /// <summary>As <see cref="HandedProcess.WindowHeld"/>.</summary>
    public bool WindowHeld { get; init; }
    /// <summary>Format 2: where the terminal lives in the PTY host, and the offset its successor resumes from.</summary>
    public HostTerminal? Host { get; init; }
    /// <summary>When it was started (UTC). Null from an older donor.</summary>
    public DateTime? Created { get; init; }
}

/// <summary>
/// A terminal held by the PTY host: its pipe, its session there, and the absolute output offset of the
/// first byte the donor's screen does not include — the successor attaches from exactly there.
/// </summary>
internal sealed record HostTerminal(string Pipe, uint Session, long Offset);
