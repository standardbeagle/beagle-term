using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tells a process's owner AND every window when its activity (see <see cref="ActivityClassifier"/>)
/// changes, as a <c>process.activity</c> notification — the push half of what <c>process.list</c>
/// reports on pull.
///
/// <para>
/// Windows, not only the owner, because ownership is a tile's attach and the rail shows every
/// terminal: a disconnect detaches every process from the client that held it, and a terminal on
/// a desktop nobody is looking at is never attached again, so an owner-only push left the window
/// with no word on it for good — its Working row said "running" hours after it went idle. A window
/// that heard a process is told it is gone (state <c>unknown</c>, which the window reads as
/// "forget"), since <c>process.exited</c> goes to the owner alone.
/// </para>
///
/// <para>
/// The classifier is clock-dependent (a prompt only counts after the output has been quiet), so
/// nothing happens at the moment the state changes; a poll is the honest mechanism. It is bounded
/// by the classifier's own cache: a pane whose output has not changed since the last tick costs a
/// timestamp comparison, not a screen read, and nothing is sent unless the verdict moved. The
/// first verdict of a process is reported only if it is not <c>unknown</c>, so a plain shell
/// produces no traffic at all.
/// </para>
///
/// <para>
/// The one change that cannot wait for the poll is a prompt being answered: the answer's output
/// reaches the page at once, and a lit "needs input" that outlives it by up to a second is long
/// enough for the GUI to relight a desktop the user just left — a flash, a chime and a taskbar
/// flash for a question already answered. So a process that was last classified as waiting on the
/// user <see cref="Nudge"/>s the publisher on its next output, and a tick runs within
/// <see cref="NudgeDelay"/> instead of at the next second.
/// </para>
/// </summary>
internal sealed class ActivityPublisher : IDisposable
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    /// <summary>How soon after a nudge the early tick runs: long enough to take a burst as one tick.</summary>
    internal static readonly TimeSpan NudgeDelay = TimeSpan.FromMilliseconds(30);
    /// <summary>
    /// The closest an early tick may follow the previous one. A prompt that repaints in place (a
    /// spinner beside a question) re-arms its nudge on every tick that still finds it waiting; this
    /// bounds that to a few ticks a second rather than one per frame.
    /// </summary>
    internal static readonly TimeSpan MinNudgeSpacing = TimeSpan.FromMilliseconds(100);

    private readonly ProcessRpcHandler _processes;
    private readonly TimeSpan _interval;
    private int _nudgePending;
    private long _lastPollStartedMs = long.MinValue / 2;
    // processId -> the state last sent and to whom (or last seen, for a first-time unknown). Per owner:
    // a GUI that reconnects is a new owner and has heard nothing, so it is told the current state
    // again — a prompt that went unanswered while the GUI was closed must still be there on reopen.
    private static readonly ManagedProcess.Surface EmptySurface = new(null, null, null);
    // Heard: the clients that have been told this state; a client in the audience that is not in it (a
    // new window, a new owner) is told on the next tick, and a change resets it to the audience.
    private readonly Dictionary<string, (string State, bool InBackground, ManagedProcess.Surface Surface, ActivityClassifier.BackgroundWork? Background, TurnOutcome? Outcome, string? Agent, bool Ended, TerminalNaming.Result Name, string? Holder, TerminalPlace Place, int? Mail, ActivityQuiet.Quiet? Quiet, ActivityWhy.Why? Why, WaitAttention.View? Attention, System.Text.Json.Nodes.JsonObject? Remote, bool Service, string? Prompt, HashSet<string> Heard)> _sent = new();

    /// <summary>
    /// A turn shorter than this is not news. The classifier reports working on ANY output, including the echo of
    /// the user's own typing; a few seconds of that ending is not "it finished".
    /// </summary>
    internal static readonly TimeSpan MinTurn = TimeSpan.FromSeconds(5);

    /// <summary>
    /// An agent's turn that ended and has not been read: the Inbox's "To review" row. Kept here, not in the page,
    /// because the page is the part that goes away — a window closed, reloaded or replaced by an update came back
    /// to an empty Inbox while the agents it was waiting on had finished. A reconnecting owner hears it with the
    /// rest of the replayed activity; it goes when the user reads it (<see cref="Settle"/>), or when the process
    /// starts another turn, asks a question, or is gone.
    /// </summary>
    internal sealed record TurnOutcome(DateTime At, string? Said)
    {
        /// <summary>
        /// <c>asked</c> when its last reply ends on a question ("Want me to commit it?") — the agent is asking
        /// the user something although its prompt is idle — else <c>finished</c>. Decided here, once, for every
        /// window and for <see cref="InboxRule"/>: a question is not cleared by a glance, a finished turn is.
        /// </summary>
        public string Kind => Said is { } s && s.TrimEnd().EndsWith('?') ? AskedKind : FinishedKind;
    }

    internal const string FinishedKind = "finished";
    internal const string AskedKind = "asked";

    /// <summary>
    /// Asked about every outcome as it appears, before anyone is told of it: true when the user is reading it
    /// already (<see cref="InboxFollow.ReadsAsItAppears"/> — a window has been looking at the terminal it ended
    /// in), so it is settled at once and no window ever lists it. Null asks nothing.
    /// </summary>
    internal Func<string, TurnOutcome, bool>? ReadOnArrival { get; set; }

    /// <summary>
    /// When the process's current turn began — the moment it went from idle or waiting on the user to working — or
    /// null when it is not working, or when nobody knows: the turn was already running when a live upgrade brought the
    /// terminal here from a daemon that did not say since when. What "time on task" is measured from (docs/design/terminal-names.md).
    /// </summary>
    internal DateTime? TurnStartedAt(string processId)
    {
        lock (_turnsLock) return _turns.TryGetValue(processId, out var t) && !t.SinceUnknown ? t.WorkingSince : null;
    }

    /// <summary>
    /// When the process entered <paramref name="state"/>, for the listing and the push (unix ms, <c>stateSince</c>); null
    /// when nobody knows (<see cref="Capabilities.ProjectView.ActivityLedger"/>), or when the tick has yet to see it in
    /// that state. A client keeps the time it had for the same state then, and never makes one up as if it were known.
    /// </summary>
    internal long? StateSince(string processId, string state) =>
        Ledger?.Get(processId) is { StateSince: { } since } totals && totals.State == state ? WireMs(since) : null;

    private sealed class Turn
    {
        /// <summary>The state last tracked; null before the first.</summary>
        public string? State;
        public DateTime? WorkingSince;
        /// <summary>
        /// Adopted from a daemon that did not say whether a turn ran: one seen working before anything else began at a time
        /// nobody here knows, so <see cref="WorkingSince"/> is only when it was first seen.
        /// </summary>
        public bool SinceUnknown;
        /// <summary>When this daemon adopted it not knowing: a turn the agent reports beginning after that began here, seen.</summary>
        public DateTime? UnknownAt;
        public TurnOutcome? Outcome;
    }

    /// <summary>The lifecycle source of the agent's own report that a turn begins (Claude Code's UserPromptSubmit).</summary>
    internal const string TurnBeginsSource = "hook:UserPromptSubmit";

    /// <summary>The daemon's event bus, once wired; null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    /// <summary>The optional state summarizer (<see cref="StateSummary.ScreenStateSummarizer"/>); null when it is off.</summary>
    internal StateSummary.ScreenStateSummarizer? Summarizer { get => Volatile.Read(ref _summarizer); set => Volatile.Write(ref _summarizer, value); }
    private StateSummary.ScreenStateSummarizer? _summarizer;

    // processId -> (state, outcome) last EMITTED as an event. Independent of owners: an event is about the
    // process, and is raised once per change whether or not any window is attached.
    // Concurrent, because an adoption seeds it (Restore): what the last daemon emitted is not news from this one.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string State, TurnOutcome? Outcome)> _emitted = new();

    private readonly object _turnsLock = new();
    private readonly Dictionary<string, Turn> _turns = new();
    // What the user cleared or ignored of the terminals that need them (it has its own lock).
    private readonly WaitAttention _waits = new();
    // The terminals whose activity flowed at the last tick (ActivityFlow), and the windows that have been told so.
    private readonly HashSet<string> _flowing = new();
    private readonly HashSet<string> _flowWindows = new();

    /// <summary>The flow notification: <c>{flowing: [ids], stopped: [ids]}</c>, the changes since the last tick.</summary>
    internal const string FlowMethod = "process.flow";

    private Timer? _timer;
    private int _polling;

    /// <summary>An agent runs in a terminal, told at each tick: its name, and whether it was started past its shim (<see cref="ManagedProcess.AgentWentPastShim"/>).</summary>
    internal Action<string, bool>? AgentSeen { get; set; }

    /// <param name="pollInterval">Test seam: the regular tick (default <see cref="PollInterval"/>).</param>
    public ActivityPublisher(ProcessRpcHandler processes, TimeSpan? pollInterval = null)
    {
        _processes = processes;
        _interval = pollInterval ?? PollInterval;
        processes.ActivityNudge = Nudge;
        processes.SettleOutcome = Settle;
        processes.OutcomeOf = OutcomeOf;
        processes.DescribeTurn = Describe;
        processes.RestoreTurn = Restore;
        processes.AttentionOf = id => _waits.Of(id);
        processes.ClearAsk = (id, ask) => { var cleared = _waits.Clear(id, ask); if (cleared) Nudge(); return cleared; };
        processes.IgnoreWaits = (id, ignored) => { _waits.Ignore(id, ignored); Nudge(); };
    }

    /// <summary>What this daemon keeps of a terminal's turns, for the daemon a live upgrade hands it to; null when never seen.</summary>
    internal LiveUpgrade.HandedTurn? Describe(string processId)
    {
        var totals = Ledger?.Get(processId);
        var wait = _waits.Describe(processId, _processes.AnswersReadBy(processId));
        lock (_turnsLock)
        {
            if (!_turns.TryGetValue(processId, out var turn)) return wait is null ? null : new LiveUpgrade.HandedTurn { Wait = wait };
            return new LiveUpgrade.HandedTurn
            {
                State = turn.State,
                StateSince = totals?.StateSince,
                LastNeedsInputAt = totals?.LastNeedsInputAt,
                WorkingSince = turn.WorkingSince,
                WorkingSinceUnknown = turn.SinceUnknown,
                Outcome = turn.Outcome is { } o ? new LiveUpgrade.HandedOutcome(o.At, o.Said) : null,
                Wait = wait,
            };
        }
    }

    /// <summary>
    /// The adopter's half, under <see cref="HoldTicks"/> and before the terminal is indexed. A null <paramref name="handed"/>
    /// is a donor that says nothing of turns: what it was doing began at a time this daemon does not know, and says so.
    /// </summary>
    /// <param name="answers">The adopted terminal's own count of answering keys (<see cref="ManagedProcess.AnswersRead"/>).</param>
    internal void Restore(string processId, LiveUpgrade.HandedTurn? handed, DateTime now, long answers)
    {
        _waits.Restore(processId, handed?.Wait, answers);
        var outcome = handed?.Outcome is { } o ? new TurnOutcome(o.At, o.Said) : null;
        lock (_turnsLock)
            _turns[processId] = new Turn
            {
                State = handed?.State,
                WorkingSince = handed?.WorkingSince,
                SinceUnknown = handed is null || handed.WorkingSinceUnknown,
                UnknownAt = handed is null || handed.WorkingSinceUnknown ? now : null,
                Outcome = outcome,
            };
        // No state and nothing unknown: the donor had not seen it yet, so this daemon is the first to.
        if (handed is null || handed.State is not null || handed.WorkingSinceUnknown) Ledger?.Restore(processId, handed?.State, handed?.StateSince, handed?.LastNeedsInputAt, now);
        if (handed?.State is { } state && (state != ActivityClassifier.Unknown || outcome is not null)) _emitted[processId] = (state, outcome);
    }

    /// <summary>How long an adoption waits for a running tick.</summary>
    private static readonly TimeSpan HoldWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// No tick runs until the result is disposed. A tick lists the terminals first and forgets at its end what it did
    /// not list, so one already running when terminals are adopted would drop what they were handed with.
    /// </summary>
    /// <param name="bound">Test seam: how long it waits (default <see cref="HoldWait"/>).</param>
    internal IDisposable HoldTicks(TimeSpan? bound = null)
    {
        var until = Environment.TickCount64 + (long)(bound ?? HoldWait).TotalMilliseconds;
        while (Interlocked.Exchange(ref _polling, 1) == 1)
        {
            if (Environment.TickCount64 >= until)
            {
                ServerLog.Log("Activity tick still running; terminals are adopted beside it");
                return new TickHold(null);
            }
            Thread.Sleep(1);
        }
        return new TickHold(this);
    }

    private sealed class TickHold(ActivityPublisher? held) : IDisposable
    {
        public void Dispose()
        {
            if (held is null) return;
            Volatile.Write(ref held._polling, 0);
            held.Nudge();
        }
    }

    /// <summary>
    /// The user read this process's ended turn. False when it had none to settle — or when the one it has is not the one
    /// that was read (<paramref name="readAtMs"/>, the outcome's <c>at</c> as the reader was shown it): a read decided in a
    /// window lands later, and a turn that ended meanwhile is news nobody has seen. Clearing whatever was there took that
    /// second outcome out of every Inbox at once. Null (an older client) settles whatever is there, as before.
    /// </summary>
    internal bool Settle(string processId, long? readAtMs = null)
    {
        lock (_turnsLock)
        {
            if (!_turns.TryGetValue(processId, out var turn) || turn.Outcome is null) return false;
            if (readAtMs is { } read && read != WireMs(turn.Outcome.At)) return false;
            turn.Outcome = null;
        }
        Nudge();
        return true;
    }

    /// <summary>A time as the wire carries it (unix ms): what a reader names an outcome by.</summary>
    internal static long WireMs(DateTime at) => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    /// <summary>The process's unread ended turn, or null.</summary>
    internal TurnOutcome? OutcomeOf(string processId)
    {
        lock (_turnsLock) return _turns.TryGetValue(processId, out var turn) ? turn.Outcome : null;
    }

    /// <summary>Follows one verdict through the turn it belongs to; the process's unread outcome after it.</summary>
    internal TurnOutcome? TrackTurn(string processId, ActivityClassifier.Verdict verdict, DateTime now, bool service = false)
    {
        lock (_turnsLock)
        {
            if (!_turns.TryGetValue(processId, out var turn)) _turns[processId] = turn = new Turn();
            turn.State = verdict.State;
            switch (verdict.State)
            {
                case ActivityClassifier.Working:
                    // A new turn supersedes the outcome of the last one.
                    turn.Outcome = null;
                    turn.WorkingSince ??= now;
                    // The agent said a turn began, after this daemon took the terminal over: that start is known.
                    if (turn.SinceUnknown && verdict is { Source: TurnBeginsSource, ReportedAt: { } prompted } && prompted >= turn.UnknownAt)
                    {
                        turn.WorkingSince = prompted;
                        turn.SinceUnknown = false;
                    }
                    break;
                case ActivityClassifier.NeedsInput:
                    // So does a question it is blocked on: that is the row now, and it is not "finished".
                    turn.Outcome = null;
                    turn.WorkingSince = null;
                    turn.SinceUnknown = false;
                    break;
                case ActivityClassifier.Idle:
                    if (turn.WorkingSince is { } began && now - began >= MinTurn)
                    {
                        var said = verdict.Evidence?.Trim();
                        turn.Outcome = new TurnOutcome(now, string.IsNullOrEmpty(said) ? null : said);
                    }
                    turn.WorkingSince = null;
                    turn.SinceUnknown = false;
                    break;
            }
            if (service) turn.Outcome = null; // also one from before it was a service
            return turn.Outcome;
        }
    }

    /// <summary>Each terminal's time by activity state (the project view's timing); fed once per tick, never throws into it.</summary>
    internal Capabilities.ProjectView.ActivityLedger? Ledger { get; init; }

    public void Start() => _timer ??= new Timer(_ => Poll(DateTime.UtcNow), null, _interval, _interval);

    /// <summary>
    /// Asks for a tick soon (see the class remarks). Called from a process's read loop, so it costs a
    /// flag exchange: a nudge already pending absorbs the rest of the burst, and rescheduling only
    /// once is also what keeps a stream of output from pushing the tick out forever.
    /// </summary>
    internal void Nudge()
    {
        if (Interlocked.Exchange(ref _nudgePending, 1) == 1) return;
        var sinceLast = Environment.TickCount64 - Volatile.Read(ref _lastPollStartedMs);
        var dueMs = Math.Max(NudgeDelay.TotalMilliseconds, MinNudgeSpacing.TotalMilliseconds - sinceLast);
        Reschedule(TimeSpan.FromMilliseconds(dueMs));
    }

    private void Reschedule(TimeSpan due)
    {
        try { _timer?.Change(due, _interval); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>One tick. Public to tests so they control the clock instead of waiting on a timer.</summary>
    internal void Poll(DateTime now)
    {
        // A slow tick must not stack a second one on top of it. A nudged tick that lands on a running
        // one may come after the output it was for, so it is tried again rather than dropped.
        if (Interlocked.Exchange(ref _polling, 1) == 1)
        {
            if (Volatile.Read(ref _nudgePending) == 1) Reschedule(NudgeDelay);
            return;
        }
        Volatile.Write(ref _nudgePending, 0);
        Volatile.Write(ref _lastPollStartedMs, Environment.TickCount64);
        try
        {
            var seen = new HashSet<string>();
            var flowingNow = new HashSet<string>();
            // Every window hears every terminal: listed once a tick, not once per terminal.
            var windows = _processes.WindowClients().ToList();
            foreach (var process in _processes.LiveProcesses())
            {
                var id = process.Model.Id;
                seen.Add(id);
                // A stop that no key started (SIGTSTP from `kill`, a program suspending itself) is found
                // here; a change publishes from RefreshSuspended, an unchanged one re-checks the owner.
                if (process.UnderJobParent && !process.RefreshSuspended()) _processes.PublishSuspension(process);
                _processes.TryGetOwnerClient(id, out var owner);

                // A notification is news once: taken (and so forgotten) even when nobody is attached,
                // because replaying a stale "build finished" to a GUI that reconnects an hour later is noise.
                // Before the verdict: a process that exited since the listing has no verdict, and
                // skipping it here dropped the notification it raised on its way out.
                var notes = ProcessRpcHandler.DeliverNotifications(process, owner);
                if (Bus is { } bus)
                    foreach (var (title, body) in notes)
                        bus.Emit(Events.EventTypes.ProcessNotify, _processes.EventSubjectOf(process),
                            new { title = Events.EventTypes.Bound(title, 256), body = Events.EventTypes.Bound(body) });

                // Before the verdict: a key read in between then ends this ask at the next tick, never joins the next one to it.
                var answers = process.AnswersRead;
                if (process.CurrentActivity(now) is not { } verdict) continue;

                if (process.FlowingAt(verdict, now)) flowingNow.Add(id);
                var surface = process.CurrentSurface();
                EmitProgramStatus(process, surface.ProgramStatus);
                // Which agent CLI runs here (claude, codex, …), decided by the daemon's own rule.
                var agent = process.DetectedAgent;
                if (agent is not null) AgentSeen?.Invoke(agent, process.AgentWentPastShim);
                var outcome = TrackTurn(id, verdict, now, process.StaysOn);
                // Whether its wait still asks for the user's attention: what they cleared or ignored (WaitAttention).
                var attention = _waits.Observe(id, verdict, answers, now);
                // How the terminal's time goes, by state, for the project view (ActivityLedger).
                Ledger?.Observe(id, verdict.State, agent, now);
                // An outcome nobody has heard yet that the user is reading as it lands: settled before it is sent.
                if (outcome is not null && !HeardOutcome(id, outcome) && ReadOnArrival?.Invoke(id, outcome) == true)
                {
                    lock (_turnsLock)
                        if (_turns.TryGetValue(id, out var t) && t.Outcome == outcome) t.Outcome = null;
                    outcome = null;
                }
                EmitChanges(process, verdict, outcome);
                // A terminal whose own word is missing or stale may get a model's guess from its screen (off the tick).
                try { if (!process.IsService) Summarizer?.Observe(process, verdict, now); }
                catch (Exception ex) { ServerLog.Log($"state summary observe failed: {ex.GetType().Name}"); }
                // A linked child that started waiting on someone tells its parent (once per wait).
                _processes.ObserveLinkedActivity(process, verdict, surface, now);
                // An agent that became idle with mail owed is told so (MailboxPing). Never throws into the tick.
                try { _processes.MailboxActivity?.Invoke(process, verdict); }
                catch (Exception ex) { ServerLog.Log($"Mailbox ping observe failed: {ex.GetType().Name}"); }
                var audience = Audience(windows, owner);
                var had = _sent.TryGetValue(id, out var previous);
                // A read-only terminal's feed ending is news even when its state was already idle.
                var ended = process.Feed is { IsEnded: true };
                // A silence of the other computer, or its end, is news whatever the program says.
                var remote = process.RemoteLink;
                // What it is called is part of the record: a rename, or a title the agent sets, is news on its own.
                var name = _processes.TerminalNameOf(process);
                // Who holds it (ProcessHolding): a window refused it ("held in another window") is told when that ends.
                var holder = process.LiveHolderId;
                // Where it works (project · branch, else folder), from the same read as the name. Part of the record: a
                // shell that cd's into another repository is news, and a silent one is announced for it at all.
                var place = _processes.PlaceWireOf(process);
                // Unread messages in its mailbox: an arrival or a read is news whatever the program is doing.
                var mail = _processes.UnreadMailOf?.Invoke(process);
                // Gone quiet while working, decided here (ActivityQuiet): stable while it holds, so it is news once.
                var quiet = process.QuietOf(verdict, now);
                // Is it stuck, and on what (ActivityWhy): decided once here for every window, kept for the listings.
                var why = _processes.WhyOf(process, verdict, quiet, now);
                process.LastWhy = why;
                var service = process.StaysOn;
                // The account question with its choices. Its id changes with every key typed there, so it is compared by that.
                var prompt = _processes.AccountPromptOf(process, verdict);
                // A surface that differs only in when a status record was last re-stated is the same surface (SaysTheSame):
                // it is kept as it was, so the next comparison is against what the window was told.
                if (had && previous.Surface != surface && SameSurface(previous.Surface, surface)) surface = previous.Surface;
                var same = had && previous.State == verdict.State && previous.InBackground == verdict.InBackground && previous.Surface == surface
                    && previous.Background == verdict.Background && previous.Outcome == outcome && previous.Agent == agent
                    && previous.Ended == ended && previous.Name == name && previous.Holder == holder && previous.Place == place
                    && previous.Mail == mail && previous.Quiet == quiet && previous.Attention == attention && previous.Service == service && previous.Prompt == prompt?.Id && ReferenceEquals(previous.Remote, remote) && ActivityWhy.SameShown(previous.Why, why, now);
                // A read-only terminal is announced before it draws anything: the window marks it read-only. A terminal
                // that has said nothing is still announced once it is somewhere: a shell started after a window's listing
                // (`/x pwsh` running a silent command) was never pushed, so the window never learned its name or project.
                if (!had && verdict.State == ActivityClassifier.Unknown && surface == EmptySurface && agent is null && !process.IsReadOnly
                    && place.Project is null && place.Folder is null && attention is null && remote is null && mail is null or 0) continue;
                List<ServerClient> targets;
                if (same)
                {
                    previous.Heard.IntersectWith(audience.Select(c => c.Id));
                    targets = audience.Where(c => !previous.Heard.Contains(c.Id)).ToList();
                    if (targets.Count == 0) continue;
                    foreach (var c in targets) previous.Heard.Add(c.Id);
                }
                else
                {
                    targets = audience;
                    _sent[id] = (verdict.State, verdict.InBackground, surface, verdict.Background, outcome, agent, ended, name, holder, place, mail, quiet, why, attention, remote, service, prompt?.Id, audience.Select(c => c.Id).ToHashSet());
                }
                if (targets.Count == 0) continue;
                // One frame per way a recipient sees the holder: the rest of it is the same for all.
                string Frame(string held, string? holderClientId) => JsonRpcProtocol.SerializeNotification("process.activity", new
                {
                    processId = id,
                    // you / other / none, and the other holder's id for a window (ProcessHolding).
                    held,
                    holderClientId,
                    sessionManagerId = process.Model.SessionManagerId,
                    // A program that stays on (ManagedProcess.StaysOn), which a client lists with the services.
                    service,
                    state = verdict.State,
                    // "background": the turn is over and the agent waits on work it started, which will
                    // wake it (ActivityClassifier.HoldForBackground). Still working — never "finished".
                    phase = PhaseOf(verdict),
                    evidence = verdict.Evidence,
                    lastOutputAt = process.LastOutputAt,
                    // Gone quiet while working (ActivityQuiet): {since, why}, or null. The window's "no output for a while"
                    // is this and only this — lastOutputAt above is as of this frame, and frames are sent on change.
                    quiet = ActivityQuiet.Wire(quiet),
                    // Is it stuck, and on what (ActivityWhy): level, headline, detail, and the time its age is measured
                    // from — the window formats the age on its own shared tick, so this is sent on change only.
                    why = why?.Wire(now),
                    // Whether its wait still asks for attention (WaitAttention): the ask's id, and what the user cleared or
                    // ignored. `state` stays needs-input either way. Null when it neither waits nor is ignored.
                    attention = attention?.Wire(),
                    // "This session belongs to another account", with its choices (PromptView): a window lists every terminal that
                    // stands there as one entry and answers them together (process.answerPrompt). Null for any other question.
                    prompt,
                    status = surface.Status,
                    progress = surface.Progress,
                    progressState = surface.ProgressState,
                    title = surface.Title,
                    // What every surface calls this terminal (TerminalNaming), where that came from, and the raw command
                    // line as detail. A client renders the name and never makes its own.
                    name = name.Name,
                    nameSource = name.Source,
                    commandLine = name.CommandLine,
                    // Where it is now (the same read the name used, from where it is): project {key, name, branch}, else a
                    // folder label — the listing's shape. A terminal started after a window's listing is in no listing, so
                    // without this its card never learns its project.
                    project = place.Project is { } projectName && place.ProjectKey is { } projectKey
                        ? new { key = projectKey, name = projectName, branch = place.Branch } : null,
                    folder = place.Project is null ? place.Folder : null,
                    // The directory itself and which fact said it (PlaceObserver): the running program's own place first,
                    // the shell's report only while the shell is in front, a far host's report behind ssh, else unknown.
                    cwd = place.Where?.Cwd,
                    cwdSource = place.Where?.Source,
                    cwdHost = place.Where?.Host,
                    cwdObservedAgoMs = place.Where?.AgoMs(DateTime.UtcNow),
                    startedIn = place.Where?.StartedIn,
                    // When the current turn began ("time on task"); null when it is not working.
                    turnStartedAt = TurnStartedAt(id) is { } began
                        ? new DateTimeOffset(DateTime.SpecifyKind(began, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : (long?)null,
                    // When it entered `state`; null when nobody knows.
                    stateSince = StateSince(id, verdict.State),
                    // The agent CLI the pane runs (AgentProcessDetector), or null: what the dock card's
                    // mark names. The window keeps no list of agents; it shows this word.
                    agent,
                    // How many messages wait unread in its mailbox (ProcessMailboxes): 0 says it has read them all.
                    mail = ProcessRpcHandler.MailWire(mail),
                    // OSC 1337 SetUserVar, kept by the daemon (UserVarMap): display-only text.
                    userVars = surface.UserVars,
                    // A read-only terminal (process.createReadonly): input is refused, and `ended` once its
                    // feed has ended (its screen kept). Absent for every other terminal.
                    @readonly = process.IsReadOnly ? true : (bool?)null,
                    ended = ended ? true : (bool?)null,
                    // A terminal on another computer: how its link is (ManagedProcess.RemoteLink). Absent for every other.
                    remote,
                    // The program's own status badges (ProcessBadges): bounded, sanitized display text; a
                    // badge with an action is pressable (process.pressBadge). Never an attention state.
                    badges = ProcessBadges.Wire(surface.Badges),
                    // The program's own status records (OSC 7501 and its aliases; ProgramStatus.cs): the documented
                    // public shape, root first. Untrusted display text — never markup.
                    programStatus = ProgramStatusActivity.Wire(surface.ProgramStatus),
                    // A model's guess from the screen, marked inferred; absent whenever the program's own word is newer.
                    inferred = surface.Inferred?.Wire(),
                    background = BackgroundPayload(verdict.Background),
                    outcome = outcome is null ? null : new
                    {
                        at = new DateTimeOffset(DateTime.SpecifyKind(outcome.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                        said = outcome.Said,
                        kind = outcome.Kind,
                    },
                });
                var frames = new Dictionary<(string, string?), string>();
                foreach (var c in targets)
                {
                    var key = (ProcessHolding.HeldFor(holder, c), ProcessHolding.HolderIdFor(holder, c));
                    if (!frames.TryGetValue(key, out var notification)) frames[key] = notification = Frame(key.Item1, key.Item2);
                    _ = c.WriteLineAsync(notification, CancellationToken.None);
                }
            }

            PublishFlow(flowingNow, windows);

            // A process that is gone must not keep an entry for the daemon's lifetime, and a window that
            // heard it is told so (the owner hears process.exited; this covers everyone else).
            foreach (var id in _sent.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                Summarizer?.Forget(id);
                var gone = JsonRpcProtocol.SerializeNotification("process.activity", new { processId = id, state = ActivityClassifier.Unknown, gone = true, held = ProcessHolding.None });
                foreach (var c in _processes.WindowClients())
                    if (_sent[id].Heard.Contains(c.Id)) _ = c.WriteLineAsync(gone, CancellationToken.None);
                _sent.Remove(id);
            }
            Ledger?.Retain(seen);
            _processes.Waits.Retain(seen);
            _waits.Retain(seen);
            foreach (var id in _emitted.Keys.Where(k => !seen.Contains(k)).ToList()) _emitted.TryRemove(id, out _);
            foreach (var id in _statusEmitted.Keys.Where(k => !seen.Contains(k)).ToList()) _statusEmitted.Remove(id);
            lock (_turnsLock)
            {
                foreach (var id in _turns.Keys.Where(k => !seen.Contains(k)).ToList()) _turns.Remove(id);
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Activity poll failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    /// <summary>
    /// <c>process.flow</c> to every window (ActivityFlow): the terminals that started and stopped flowing since the last
    /// tick, in one frame per tick and none when nothing changed. A window that has not heard from this daemon yet is told
    /// what flows now, even nothing (so it knows this daemon speaks of flow); its listing (<c>process.listActivity {flowing}</c>) covers the moment before its first tick.
    /// </summary>
    private void PublishFlow(HashSet<string> flowingNow, List<ServerClient> windows)
    {
        var started = flowingNow.Where(id => !_flowing.Contains(id)).ToList();
        var stopped = _flowing.Where(id => !flowingNow.Contains(id)).ToList();
        _flowing.Clear();
        _flowing.UnionWith(flowingNow);
        string? delta = started.Count + stopped.Count > 0
            ? JsonRpcProtocol.SerializeNotification(FlowMethod, new { flowing = started, stopped })
            : null;
        string? current = null;
        _flowWindows.IntersectWith(windows.Select(w => w.Id));
        foreach (var w in windows)
        {
            if (_flowWindows.Add(w.Id))
            {
                current ??= JsonRpcProtocol.SerializeNotification(FlowMethod, new { flowing = flowingNow.ToList(), stopped = Array.Empty<string>() });
                _ = w.WriteLineAsync(current, CancellationToken.None);
            }
            else if (delta is not null)
                _ = w.WriteLineAsync(delta, CancellationToken.None);
        }
    }

    /// <summary>Two surfaces that differ at most in when their status records were last re-stated.</summary>
    internal static bool SameSurface(ManagedProcess.Surface a, ManagedProcess.Surface b) =>
        a with { ProgramStatus = null } == b with { ProgramStatus = null } && ProgramStatusView.SameContent(a.ProgramStatus, b.ProgramStatus);

    private bool HeardOutcome(string processId, TurnOutcome outcome) =>
        (_sent.TryGetValue(processId, out var sent) && sent.Outcome == outcome)
        || (_emitted.TryGetValue(processId, out var emitted) && emitted.Outcome == outcome);

    /// <summary>Who hears a process's activity: its owner, if any, and every window.</summary>
    private static List<ServerClient> Audience(List<ServerClient> windows, ServerClient? owner)
    {
        if (owner is null || windows.Any(c => c.Id == owner.Id)) return windows;
        var list = new List<ServerClient>(windows.Count + 1);
        list.AddRange(windows);
        list.Add(owner);
        return list;
    }

    /// <summary>
    /// <c>process.state</c> on every change of verdict, and <c>process.turnEnded</c> when a turn's outcome
    /// appears. A process's first verdict is news only if it is not <c>unknown</c>, as for the push: a plain
    /// shell raises nothing.
    /// </summary>
    private void EmitChanges(ManagedProcess process, ActivityClassifier.Verdict verdict, TurnOutcome? outcome)
    {
        if (Bus is not { } bus) return;
        var id = process.Model.Id;
        var had = _emitted.TryGetValue(id, out var last);
        if (!had && verdict.State == ActivityClassifier.Unknown && outcome is null) return;
        _emitted[id] = (verdict.State, outcome);
        if (!had || last.State != verdict.State)
            bus.Emit(Events.EventTypes.ProcessState, _processes.EventSubjectOf(process), new
            {
                from = had ? last.State : null,
                to = verdict.State,
                evidence = Events.EventTypes.Bound(verdict.Evidence),
            });
        if (outcome is not null && (!had || last.Outcome != outcome))
            bus.Emit(Events.EventTypes.ProcessTurnEnded, _processes.EventSubjectOf(process),
                new { said = Events.EventTypes.Bound(outcome.Said) });
    }

    /// <summary>
    /// A program-status record changed (OSC 7501 or an alias; <see cref="ProgramStatusRecord"/>): one event per record
    /// that is new or different since the last tick, and <c>state: "clear"</c> for one that is gone. THE extension
    /// point for anything that reacts to a program's own word — the posts system reads a
    /// <c>blocked kind=question</c> record from here. Emitted from the tick, so it is rate-limited with the push:
    /// a program flipping state faster than the tick is seen at the tick's rate, and at most
    /// <see cref="MaxStatusEventsPerTick"/> records per process per tick.
    /// </summary>
    [Events.DaemonEventType]
    internal const string ProgramStatusEventType = "process.programStatus";

    internal const int MaxStatusEventsPerTick = 16;

    private readonly Dictionary<string, IReadOnlyList<ProgramStatusView>> _statusEmitted = new();

    private void EmitProgramStatus(ManagedProcess process, IReadOnlyList<ProgramStatusView>? records)
    {
        var id = process.Model.Id;
        records ??= [];
        _statusEmitted.TryGetValue(id, out var last);
        last ??= [];
        if (ReferenceEquals(last, records) || (last.Count == 0 && records.Count == 0)) return;
        // Re-stated, not changed: renewed records are no event (SaysTheSame), and what was emitted stays the baseline.
        if (ProgramStatusView.SameContent(last, records)) return;
        _statusEmitted[id] = records;
        if (Bus is not { } bus) return;
        var before = last.ToDictionary(v => v.Record.Id ?? "", StringComparer.Ordinal);
        var now = records.Select(v => v.Record.Id ?? "").ToHashSet(StringComparer.Ordinal);
        var sent = 0;
        foreach (var v in records)
        {
            if (before.TryGetValue(v.Record.Id ?? "", out var was) && was.SaysTheSame(v)) continue;
            if (sent++ >= MaxStatusEventsPerTick) return;
            bus.Emit(ProgramStatusEventType, _processes.EventSubjectOf(process), ProgramStatusEventData(v));
        }
        foreach (var gone in before.Keys.Where(k => !now.Contains(k)))
        {
            if (sent++ >= MaxStatusEventsPerTick) return;
            bus.Emit(ProgramStatusEventType, _processes.EventSubjectOf(process),
                new { id = gone.Length == 0 ? null : gone, state = ProgramStatusProtocol.Clear });
        }
    }

    /// <summary>A record as the event carries it: the wire shape, its text bounded for the event stream.</summary>
    internal static object ProgramStatusEventData(ProgramStatusView v) => new
    {
        id = v.Record.Id,
        state = v.Record.State,
        kind = v.Record.Kind,
        progress = v.Record.Progress,
        app = v.EffectiveApp,
        title = Events.EventTypes.Bound(v.Record.Title, ProgramStatusProtocol.MaxTitleDecoded),
        msg = Events.EventTypes.Bound(v.Record.Msg, ProgramStatusProtocol.MaxMsgDecoded),
        source = v.Record.Source,
    };

    /// <summary>The verdict's phase on the wire: <c>background</c>, or null for an ordinary verdict.</summary>
    internal static string? PhaseOf(ActivityClassifier.Verdict? verdict) => verdict is { InBackground: true } ? "background" : null;

    /// <summary>What the agent still has running behind its turn, on the wire; null when nothing.</summary>
    internal static object? BackgroundPayload(ActivityClassifier.BackgroundWork? work) =>
        work is { Any: true } w
            ? new
            {
                agents = w.Agents, shells = w.Shells, monitors = w.Monitors, other = w.Other,
                subagents = w.Subagents.Select(a => new { kind = a.Kind, doing = a.Doing, waitingOn = a.WaitingOn }).ToArray(),
            }
            : null;

    public void Dispose() { _timer?.Dispose(); _timer = null; }
}
