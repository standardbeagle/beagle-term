using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Agents;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer.WindowsShells;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A PTY process owned by a SessionManagerInstance. Wraps an IPtyConnection
/// and a ProcessModel, forwarding output to an attached client and firing
/// exit notifications via a callback.
///
/// <para>
/// Output delivery — the ring, the screen, attach/claim, paint, drain, drop markers, the pipes
/// transcript — is the <see cref="PtyOutputPump"/>'s, shared with <see cref="ManagedSession"/>.
/// This class owns the process: its model and state transitions, input, resize, exit.
/// </para>
/// </summary>
internal sealed class ManagedProcess : IExitedPtyHolder
{
    private readonly IPtyConnection _connection;
    private readonly Action<string, string, int>? _onExited;

    /// <summary>
    /// The output state machine. Screen mode when the child has a terminal; pipes mode when it
    /// speaks a line protocol (usePty: false) — feeding JSONL into a terminal emulator and
    /// reattaching by painting that "screen" would hand the client hard-wrapped fragments of what
    /// used to be parseable lines. For a pipe the ring is the transcript, replayed on attach.
    /// </summary>
    private readonly PtyOutputPump _pump;
    private readonly TerminalAnswerWriter? _answers;

    /// <summary>See <see cref="TerminalAnswerWriter.UnderWay"/>.</summary>
    internal int AnswersUnderWay => _answers?.UnderWay ?? 0;

    /// <summary>Id of the client currently holding this process, or null when detached.</summary>
    public string? AttachedClientId => _pump.AttachedClientId;

    /// <summary>
    /// The holder as the ownership rules must read it: <see cref="AttachedClientId"/> while that client
    /// is still a live holder (<see cref="ServerClient.IsLiveHolder"/>), null once its connection has
    /// ended or faulted. An attach already claimed from a dead holder without naming it
    /// (<see cref="PtyOutputPump.TryClaim"/>); input read the raw id, so the user's own window was
    /// refused keys as "held by another window" by a connection that no longer existed.
    /// </summary>
    public string? LiveHolderId => _pump.Client is { IsLiveHolder: true } holder ? holder.Id : null;

    /// <summary>What <see cref="OwnershipGuard"/> is asked with (<see cref="PtyOutputPump.GuardedBy"/>).</summary>
    public string? GuardedBy => _pump.GuardedBy;

    /// <summary>The same as <see cref="LiveHolderId"/> reads the holder (<see cref="PtyOutputPump.LiveGuardedBy"/>).</summary>
    public string? LiveGuardedBy => _pump.LiveGuardedBy;

    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private int _disposed;
    private int _exitConfirmed;
    private int _closes;
    private volatile bool _toldToEnd;

    /// <summary>Someone closed or killed this process, so nobody comes back for its last screen (<see cref="EndedScreens"/>).</summary>
    internal bool Closed => Volatile.Read(ref _closes) != 0;

    /// <summary>This server ended it, whoever asked: how it ended says nothing about its run (<see cref="RunOutcome.FromStoppedExit"/>).</summary>
    internal bool Stopped => _toldToEnd || Closed;

    /// <summary>A stop names this process and may take a while to come to it (<see cref="ClosingMarks"/>).</summary>
    internal void MarkClosing() => Interlocked.Increment(ref _closes);

    /// <summary>
    /// The stop is over. What it stopped counts for itself (<see cref="StopAsync"/>), and what ended before its turn was
    /// closed. One the stop never came to runs on, and was not.
    /// </summary>
    internal void UnmarkClosing()
    {
        if (Model.State != ProcessModelState.Exited) Interlocked.Decrement(ref _closes);
    }

    /// <summary>
    /// The exit code once known, and the exactly-once report (<see cref="PtyExitTracker"/>, shared
    /// with <see cref="ManagedSession"/>). Output that reached EOF while its child lived on — a
    /// shell that closed its stdout, a daemonising child — used to leave the exit unreported for
    /// good: no process.exited, an operation record stuck at Running, a suspension entry never
    /// removed. Whichever of the read loop and the exit event ends second reports, and only once.
    /// </summary>
    private readonly PtyExitTracker _exit = new();
    private int? PendingExitCode => _exit.Code;
    /// <summary>How long its output is still read once its program has ended.</summary>
    private ExitDrain _drain;

    /// <summary>The clock of that drain; tests set theirs before the read starts.</summary>
    internal TimeProvider DrainClock { set => _drain = new ExitDrain(value, MayFlood(_connection)); }

    /// <summary>A PTY host hands on what it collected, which ends by itself; anything else is still open to the program's children.</summary>
    internal static bool MayFlood(IPtyConnection connection) => connection is not PtyHost.HostPtyConnection;

    public ProcessModel Model { get; }
    public string Id => Model.Id;

    /// <summary>
    /// The byte feed behind a read-only terminal (<see cref="FeedConnection"/>), or null for a terminal
    /// with a real child. A read-only terminal refuses every input (<c>read-only</c>) and is fed only by
    /// the client that created it (<c>process.feed</c>).
    /// </summary>
    internal FeedConnection? Feed => _connection as FeedConnection;

    /// <summary>Fed by a client rather than run: nothing typed into it goes anywhere.</summary>
    internal bool IsReadOnly => _connection is FeedConnection;

    /// <summary>
    /// How the terminal's link to the other computer is, <c>{host, link: up|silent|lost, silentSince, silentBecause, signInRefused, reason, missing}</c>
    /// (<see cref="RemoteTerminals.RemotePtyConnection.State"/>); null for a terminal of this computer. A new object at each change.
    /// </summary>
    internal System.Text.Json.Nodes.JsonObject? RemoteLink => _connection switch
    {
        PtyHost.HostPtyConnection held => held.State,
        BeagleTerm.PtyHost.ITerminalWithState itself => itself.State,
        _ => null,
    };

    /// <summary>
    /// False when the code this process exited with is a placeholder, not its program's (an adopted
    /// terminal whose status this daemon could not collect — <see cref="IExitStatusKnowledge"/>).
    /// </summary>
    internal bool ExitCodeKnown => !NeverRan && (_connection is not IExitStatusKnowledge k || k.ExitCodeKnown);

    /// <summary>Why the exit code is not known: this system tells it to nobody after a live upgrade, or it was lost some other way.</summary>
    internal string UnknownExitCause => _connection is LiveUpgrade.AdoptedPtyConnection && LiveUpgrade.ExitTrial.SystemCannotTell
        ? RunOutcome.UntoldAfterUpdate : RunOutcome.ExitUnknown;
    public bool IsRunning => Model.State == ProcessModelState.Running;

    /// <summary>
    /// The directory it was started in (<c>process.spawn</c>'s decided cwd), when known. What a
    /// review panel it posts is filed under when its terminal has no pane to report a live cwd
    /// (a pipes process: <c>/claude</c>).
    /// </summary>
    public string? LaunchCwd { get; set; }

    /// <summary>The terminal's foreground process group, for <see cref="LiveCwd"/>: null for a pipe, or where none can be had.</summary>
    private PtyScreenOwners? _foreground;

    /// <summary>What the terminal's shell last said its directory is (<c>OSC 7</c> / <c>OSC 9;9</c>), or null.</summary>
    private OscSignals.CwdReport? _reportedCwd;

    /// <summary>How many directory reports have arrived, and when the last did (daemon clock): what voids a report
    /// from before the foreground program changed (<see cref="PlaceObserver"/>).</summary>
    private long _reportedCwdSeq;
    private DateTime? _reportedCwdAt;

    /// <summary>The directory the terminal's agent last said it works in (its hook's <c>cwd</c>), and when it arrived.</summary>
    private string? _agentCwd;
    private DateTime? _agentCwdAt;

    /// <summary>Where the terminal is, ranked and held (<see cref="ObservePlace"/>); guarded by itself.</summary>
    private readonly PlaceObserver _placeObserver = new();

    /// <summary>Which reader asks the OS where a process is: this host's, unless a test gives another.</summary>
    internal IProcessCwdReader CwdReader { get; set; } = ProcessCwd.Platform;

    /// <summary>
    /// Where the terminal is NOW (<see cref="ProcessCwd.Resolve"/>): what its shell reported, else the directory of
    /// the program in its foreground — the Claude a shell started after a <c>cd</c> — else of its own process (a pipe:
    /// <c>/claude</c>). Null when the host can say none of it. <see cref="LaunchCwd"/> is where it STARTED, which a
    /// shell that changed directory has long left; reading only that is how a terminal in a repository showed no project.
    /// </summary>
    internal string? LiveCwd()
    {
        int? front = null;
        try { front = _foreground?.Current()?.Pid; }
        catch (Exception) { front = null; }
        OscSignals.CwdReport? reported;
        lock (_activityLock) reported = _reportedCwd;
        // The job-control parent in front means its program is stopped: the terminal is where that program is.
        if (front == Model.Pid) front = null;
        return ProcessCwd.Resolve(CwdReader, reported, ProgramPid, front);
    }

    private int _programUnderParent;

    /// <summary>
    /// The terminal's own program (its shell): <see cref="ProcessModel.Pid"/>, or the job under it when that process is
    /// the <see cref="JobControlParent"/>, which a Linux terminal is started through. The parent never changes directory
    /// and is never at a prompt, so a place read from it took the shell itself for a program in front of the shell.
    /// </summary>
    private int? ProgramPid
    {
        get
        {
            if (Model.Pid is not (> 0 and var root)) return null;
            if (Volatile.Read(ref _programUnderParent) is > 0 and var known) return known;
            if (JobControlParent.ProgramOf(root) is not { } program) return root;
            Volatile.Write(ref _programUnderParent, program); // one job for the parent's whole life
            return program;
        }
    }

    /// <summary>
    /// Records the directory the terminal's agent says it works in (the <c>cwd</c> of a hook event), stamped with the
    /// daemon's own clock — never the hook's. An unusable path (relative, too long, control characters) is ignored.
    /// </summary>
    internal void NoteAgentCwd(string? path, DateTime receivedAt)
    {
        if (path is not { Length: > 0 and <= 4096 } || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path)) return;
        lock (_activityLock)
        {
            _agentCwd = path;
            _agentCwdAt = receivedAt;
        }
    }

    /// <summary>
    /// Where the terminal is working now, by source rank and foreground generation (<see cref="PlaceObserver"/>): the
    /// place every surface shows. Null when nothing at all is known (the caller falls back to where it started).
    /// Touches the disk and the process table: never call it under the output lock.
    /// </summary>
    internal bool PlaceUnsettled
    {
        get { lock (_placeObserver) return _placeObserver.Unsettled; }
    }

    internal CwdObservation? ObservePlace(DateTime now)
    {
        int? shell = Model.Pid is > 0 ? Model.Pid : null;
        int? front = null;
        string? frontCwd = null;
        var transparent = false;
        // A terminal started AS a transparent program (a tile running `ssh devbox`) has no local shell: the program is
        // in front from the start, and only its far side's report says where the user is.
        if (shell is { } self && TransparentPrograms.Is(ActivityClassifier.ProgramName(Model.Command), Model.Args))
        {
            front = self;
            transparent = true;
            shell = null;
        }
        else if (shell is { } root)
        {
            try { front = _foreground is { } fg ? fg.Leader() : CwdReader.ForegroundChildOf(root); }
            catch (Exception) { front = null; }
            shell = ProgramPid ?? root;
            if (front == root) front = shell; // a job-control parent in front: its program is stopped
            if (front is { } f && f != root)
            {
                try
                {
                    var entry = ProcessTable().FirstOrDefault(p => p.Pid == f);
                    transparent = entry is not null && TransparentPrograms.Is(entry.Name, entry.Args);
                }
                catch (Exception) { transparent = false; }
                if (transparent)
                {
                    if (f == shell) shell = null; // `exec ssh box`: no local shell is left
                }
                else if (f != shell)
                {
                    try { frontCwd = CwdReader.CwdOf(f); }
                    catch (Exception) { frontCwd = null; }
                    // A group whose leader has gone (`a | b` after a ended) is still the youngest member's.
                    if (frontCwd is null && _foreground?.Current() is { } youngest && youngest.Pid != root && youngest.Pid != shell)
                    {
                        try { frontCwd = CwdReader.CwdOf(youngest.Pid); }
                        catch (Exception) { frontCwd = null; }
                    }
                }
            }
        }
        OscSignals.CwdReport? report;
        long seq;
        DateTime? reportAt, agentAt;
        string? agentCwd;
        lock (_activityLock)
        {
            report = _reportedCwd;
            seq = _reportedCwdSeq;
            reportAt = _reportedCwdAt;
            agentCwd = _agentCwd;
            agentAt = _agentCwdAt;
        }
        string? agent;
        try { agent = DetectedAgent; }
        catch (Exception) { agent = null; }
        string? local = null;
        try { local = ProcessCwd.AcceptReport(report, Directory.Exists); }
        catch (Exception) { local = null; }
        string? own = null;
        if (shell is { } pid)
        {
            try { own = CwdReader.CwdOf(pid); }
            catch (Exception) { own = null; }
        }
        var facts = new PlaceFacts(shell, front, transparent, frontCwd, local, report, seq, reportAt, agentCwd, agentAt,
            agent is not null, own);
        lock (_placeObserver) return _placeObserver.Observe(facts, now);
    }

    /// <summary>What the shell last reported as its directory (<c>OSC 7</c> / <c>OSC 9;9</c>), or null: handed to the next daemon in a live upgrade.</summary>
    internal OscSignals.CwdReport? ReportedCwd
    {
        get { lock (_activityLock) return _reportedCwd; }
    }

    /// <summary>
    /// The adopter's half of <see cref="ReportedCwd"/>: what the shell said before the upgrade. Without it an adopted
    /// PowerShell (whose <c>Set-Location</c> never moves the process's own directory) was placed back where it started
    /// until its next prompt, and a restart of it ran there. A report the shell has made since is kept.
    /// </summary>
    internal void RestoreReportedCwd(string? path, string? host)
    {
        if (path is not { Length: > 0 }) return;
        lock (_activityLock) _reportedCwd ??= new OscSignals.CwdReport(path, host);
    }

    /// <summary>The shell said it is in another directory. Called under the output lock: it may only set something going.</summary>
    internal Action? FolderChanged { get; set; }

    /// <summary>The command line of a program running in front of this terminal's shell.</summary>
    /// <param name="Partial">It is one part of what the user typed (<c>a | b</c>): run alone it would do something else.</param>
    internal sealed record FrontProgram(IReadOnlyList<string> Argv, bool Partial);

    /// <summary>
    /// What this terminal's shell is running in front of the user, or null: at its prompt, or where the host cannot say
    /// (macOS). Its command line can hold a secret. Reads the process table: never call it under the output lock.
    /// </summary>
    internal FrontProgram? ProgramInFront()
    {
        if (!_pump.HasScreen || Model.Pid is not (> 0 and var root) || ProgramPid is not { } shell) return null;
        // Without a foreground group (Windows) a program the shell left in the background looks the same as one in front.
        if (_foreground is null && ShellPrompt() == ShellPromptState.AtPrompt) return null;
        if ((_foreground is { } owners ? owners.Leader() : CwdReader.ForegroundChildOf(root)) is not { } front || front == root || front == shell) return null;
        var siblings = ProcessTable().Count(p => p.ParentPid == shell && p.Pid != front
            && (_foreground is null ? !IsConsoleHost(p.Name) : PtyScreenOwners.ReadStat(p.Pid)?.Group == front));
        // The group outlives its leader: `a | b` after a has ended is b, and nobody can say what a was.
        return CwdReader.ArgvOf(front) is { Count: > 0 } argv ? new(argv, siblings > 0) : null;

        static bool IsConsoleHost(string name) => name.StartsWith("conhost", StringComparison.OrdinalIgnoreCase) || name.StartsWith("OpenConsole", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A process's directory as this host's reader says, or null.</summary>
    internal static string? ProcCwd(int? pid) => pid is > 0 ? ProcessCwd.Platform.CwdOf(pid.Value) : null;

    /// <summary>
    /// Its spawn said it must not run twice (<c>process.spawn {once}</c>, <c>bctl op start --once</c>): a stop or
    /// replace that cuts it off does not start it again by itself (<see cref="Shutdown.ShutdownLedger"/>).
    /// </summary>
    public bool RunOnce { get; set; }

    /// <summary>
    /// Its starter asked for it to be run again after a stop or update cut it off (<c>process.spawn {rerun}</c>,
    /// <c>bctl op start --rerun</c>). Nothing else that is a command is (<see cref="Shutdown.ComesBack"/>).
    /// </summary>
    public bool Rerun { get; set; }

    /// <summary>
    /// An operation's spawn as it was asked (<c>bctl op start</c>, <c>run_command</c>: <c>launch: "operation"</c>), kept
    /// so the daemon after a replace can run it again by itself (<see cref="Shutdown.OperationRelaunch"/>). Null for anything else.
    /// </summary>
    public System.Text.Json.JsonElement? RelaunchSpec { get; set; }

    /// <summary>It ends with its parent (<c>process.spawn {endWithParent}</c>).</summary>
    public bool EndsWithParent { get; set; }

    /// <summary>Which run of its operation this is: 1, or one more than the run a replace cut off (<see cref="Shutdown.OperationRelaunch"/>).</summary>
    public int RelaunchAttempt { get; set; } = 1;

    /// <summary>The operation ids of the runs before this one, oldest first.</summary>
    public IReadOnlyList<string> PriorOperationIds { get; set; } = [];

    /// <summary>
    /// The <c>process.*</c> spelling of a final exit: the model is <see cref="ProcessModelState.Exited"/>, and the
    /// exit has been reported (<see cref="ExitReported"/>). The retention counts from that report, not from the
    /// program's end: a window far behind takes the last output for longer than the retention lasts, and the sweep
    /// ended the terminal under it. Detached and Backgrounded are alive — not
    /// <see cref="IsRunning"/>, and never reaped. The same rule for a pipes process (<c>/claude</c>)
    /// as for a PTY: disposing an exited pipe drops its in-memory ring, not its transcript file,
    /// which <c>process.transcript</c> still reopens.
    /// </summary>
    DateTime? IExitedPtyHolder.ExitFinalisedAt =>
        Model.State != ProcessModelState.Exited || (_readTask is not null && !ExitReported) ? null
        : Interlocked.Read(ref _exitReportedAt) is var at and > 0 ? new DateTime(at, DateTimeKind.Utc)
        : Model.ExitedAt;

    /// <summary>
    /// The exit has been REPORTED: the read loop has finished, so <c>onExited</c> has run (or
    /// never will), or the process was disposed. The model reads Exited earlier than this — the
    /// PTY's exit event flips it at once, and the read loop then reads the output that is left
    /// (<see cref="ExitDrain"/>), which takes as long as the window needs to take it. Anything that takes "Exited" to mean
    /// "everyone has been told" must ask this instead: the index prune did not, and a sweep landing
    /// in that window dropped the owner, so the process.exited that followed was addressed to
    /// nobody and the terminal stayed "running" after its shell had gone.
    /// </summary>
    internal bool ExitReported =>
        Volatile.Read(ref _disposed) == 1
        || Volatile.Read(ref _exitReported) == 1
        // The read loop ended without knowing an exit: nothing has been told and nothing is
        // pending to tell — until the exit event lands, which sets the code first, so this turns
        // false again until that report has run (see ReportExitOnce).
        || (_readTask is { IsCompleted: true } && PendingExitCode is null);

    private int _exitReported;
    private long _exitReportedAt; // UTC ticks
    private readonly TaskCompletionSource _exitSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the exit has been reported (its last output read, <c>onExited</c> run) or the process was
    /// disposed. <see cref="TerminateAsync"/> returns before that: it says the program is gone, not that the daemon has
    /// finished with it. A caller about to say the process ended waits for this, with a bound of its own: a program
    /// stuck in the kernel never exits.
    /// </summary>
    internal Task ExitSettled => _exitSettled.Task;

    /// <summary>
    /// How many 100ms polls the read loop spends, after EOF, waiting for the exit event (5s).
    /// Per instance so a test can shorten it without touching any other process.
    /// </summary>
    internal int ExitWaitPolls { get; set; } = 50;

    /// <summary>Decoded bytes currently held in the detach buffer (diagnostics/tests).</summary>
    internal long BufferedBytes => _pump.BufferedBytes;

    /// <summary>Chunks currently held in the detach buffer (diagnostics/tests).</summary>
    internal int BufferedChunkCount => _pump.BufferedChunkCount;

    /// <summary>The output pump (tests reach the deliver gate through it).</summary>
    internal PtyOutputPump Pump => _pump;

    // The expensive half of activity classification (reading the screen, matching rules) cached
    // against the output that produced it, so a poll of many panes only re-reads one whose output
    // changed since the last poll. The clock-dependent half is cheap and runs every time.
    private readonly object _activityLock = new();
    private long _activityForTicks = -1;
    /// <summary>Reads a screen (<see cref="ActivityClassifier.MatchPrompt"/>). Test seam.</summary>
    internal Func<string?, string?, string?, ActivityClassifier.Verdict> MatchPrompt { get; set; } = ActivityClassifier.MatchPrompt;
    private ActivityClassifier.Verdict _activityMatch = ActivityClassifier.Verdict.UnknownVerdict;
    private string? _activityForProgram;
    // The last verdict the screen classifier gave (never a reported one): a prompt that is still on
    // screen holds through its own repaints instead of flickering to working and back.
    private ActivityClassifier.Verdict? _lastClassified;
    // 1 while the last verdict handed out was needs-input: the next output may be the answer, and the
    // read loop nudges the publisher (once — it is cleared by the nudge and re-armed only by a verdict
    // that still says needs-input), so the light goes out with the answer instead of up to a poll later.
    private int _awaitingAnswer;

    /// <summary>
    /// Asks the activity publisher for an early tick (<see cref="ActivityPublisher.Nudge"/>). Set when
    /// the process is indexed; invoked from the read loop on the first output after a needs-input verdict.
    /// </summary>
    internal Action? ActivityNudge { get; set; }

    /// <summary>
    /// The user typed into this terminal: a key that types or edits (<see cref="UserDraft.UserInputSeq"/>
    /// moved), never a terminal's reply to a query, a mouse report or a focus event. Set when the process is
    /// indexed; what <see cref="InboxFollow.Acted"/> hears. Invoked on the input path, so it must be cheap.
    /// </summary>
    internal Action<ManagedProcess>? UserTyped { get; set; }

    /// <summary>Test seam: whether the next output will nudge.</summary>
    internal bool AwaitingAnswerForTest => Volatile.Read(ref _awaitingAnswer) == 1;

    /// <summary>A reader's verdict: recorded, and handed out with the record's mark. Under <c>_activityLock</c>.</summary>
    private ActivityClassifier.Verdict HandedLocked(ActivityClassifier.Verdict verdict, out ActivityChanges changes, bool stated = false)
    {
        Volatile.Write(ref _awaitingAnswer, verdict.State == ActivityClassifier.NeedsInput ? 1 : 0);
        RecordLocked(verdict.State, stated);
        changes = _activityChanges;
        return verdict;
    }

    /// <summary>
    /// How often the state in force has changed: <c>All</c>, and of those the ones recorded as something was said
    /// (<see cref="CountStatementLocked"/>), <c>Stated</c>. The rest a reading found, and may be as old as the last one.
    /// </summary>
    internal readonly record struct ActivityChanges(long All, long Stated);

    /// <summary>The count as it is, for a wait that begins now. Reads no screen; a feed's end nobody has looked at since is recorded first,
    /// so that it is not taken for a change after this.</summary>
    internal ActivityChanges ActivityChangesNow()
    {
        lock (_activityLock)
        {
            if (Feed is { IsEnded: true }) FeedOverLocked(out _);
            return _activityChanges;
        }
    }

    // The state in force, and the signal a writer waiting for this terminal to be ready parks on
    // (TerminalInputWriter's "when ready" mode). Every verdict passes HandedLocked, and the activity tick asks
    // for one each second, so a change of state wakes the waiter within a tick without it reading the
    // screen itself; a statement of the program's (CountStatementLocked) and the exit wake it at once.
    // The count goes up with every change of it, in the same critical section: a wait that compares two counts knows
    // that the state changed between them, also when it is the same state again (ActivityWait).
    private string? _handedState;
    private ActivityChanges _activityChanges;

    /// <summary>The one place the state in force changes. Under <c>_activityLock</c>.</summary>
    private void RecordLocked(string state, bool stated = false)
    {
        var had = _handedState;
        if (had == state) return;
        lock (_answeredBy)
        {
            if (state == ActivityClassifier.NeedsInput) AnotherQuestionLocked();
            Volatile.Write(ref _handedState, state);
        }
        // What a daemon before this one handed over is of the state it handed over, which is recorded here first.
        if (had is not null) (_lastAsk, _reportAsked) = (null, false);
        _activityChanges = new(_activityChanges.All + 1, _activityChanges.Stated + (stated ? 1 : 0));
        SignalActivityChange();
    }

    /// <summary>
    /// The program, its agent's hook or a wait on the user has just said something: the state that follows is recorded in
    /// the critical section the statement was made in. Left to the next reader, a turn that began and ended between two
    /// reads never happened, and a wait for "idle again" (<see cref="ActivityWait"/>) ran to its time limit.
    ///
    /// <para>
    /// The screen cannot be read here (lock order: see <see cref="CurrentActivity(DateTime, out ActivityChanges)"/>). Where it
    /// decides, its last reading stands in if nothing was printed since; otherwise the next reader records the state.
    /// Nothing but the record changes: what a reading settles is settled by a reading.
    /// </para>
    /// </summary>
    /// <param name="questionOver">A question the daemon held open has just ended. That state is over whatever the unread screen shows:
    /// it is unknown until the next reading, so that another question before it is a change.</param>
    /// <param name="asks">The program has just stated another question than the one it stated last. It changes no state where that one
    /// was still in force, and a key that waited for it is not for this one all the same (<see cref="TypingPlace"/>).</param>
    private void CountStatementLocked(DateTime utcNow, bool questionOver = false, bool asks = false)
    {
        var before = _asks;
        RecordStatementLocked(utcNow, questionOver);
        if (asks && _asks == before && _handedState == ActivityClassifier.NeedsInput) AnotherPlaceLocked();
        CardOverLocked(utcNow, before);
    }

    /// <summary>Another question, though the state is needs-input as it was: no change of it tells the window. Under <c>_activityLock</c>.</summary>
    private void AnotherPlaceLocked()
    {
        lock (_answeredBy) AnotherQuestionLocked();
        _typedEcho?.PlaceMayHaveMoved();
    }

    // Whether a card's question was open when the state was last recorded. The wait on it may have run out since, and nobody said so.
    private bool _cardAsked;

    /// <summary>Whether a card's open question has the terminal asking, whatever its program does. Under <c>_activityLock</c>.</summary>
    private bool CardAsksLocked(DateTime utcNow) => _cardAsked || UserWaitLocked(utcNow).Open;

    /// <summary>
    /// After the state was recorded: the card's question is over and the terminal still asks, so a dialog came up beside it. What
    /// was meant for the card's place is not for that one. One the program stated is another place already. Under <c>_activityLock</c>.
    /// </summary>
    /// <param name="before">The questions counted before the state was recorded.</param>
    private void CardOverLocked(DateTime utcNow, long before)
    {
        var open = UserWaitLocked(utcNow).Open;
        var over = _cardAsked && !open;
        _cardAsked = open;
        if (over && _asks == before && _handedState == ActivityClassifier.NeedsInput && !HasStatedAskLocked()) AnotherPlaceLocked();
    }

    /// <summary>Whether the program, or its agent's hook, has stated the question in force: it said nothing else since, and no key has answered it. Under <c>_activityLock</c>.</summary>
    private bool HasStatedAskLocked() =>
        (_lastAsk is not null && _lifecycle is { State: ActivityClassifier.NeedsInput } said && AnswersReadLocked <= said.AnswerMark)
        || SpokenLocked(_pump.LastOutputAt, settle: false).Verdict?.State == ActivityClassifier.NeedsInput;

    /// <summary>Under <c>_activityLock</c> and <c>_answeredBy</c>.</summary>
    private void AnotherQuestionLocked()
    {
        _asks++;
        _answered = 0;
        _answeredBy.Clear();
    }

    private void RecordStatementLocked(DateTime utcNow, bool questionOver)
    {
        if (Model.State == ProcessModelState.Exited || Feed is { IsEnded: true }) return;
        if (UserWaitLocked(utcNow).Open)
        {
            RecordLocked(ActivityClassifier.NeedsInput, stated: true);
            return;
        }
        var last = _pump.LastOutputAt;
        var (verdict, lifecycle, _) = SpokenLocked(last, settle: false);
        if (verdict is null)
        {
            var sinceOutput = last is null ? (TimeSpan?)null : utcNow - last.Value;
            // Nothing is unread where there is no screen, or nothing on it yet.
            var read = !_pump.HasScreen || last is null || _activityForTicks == last.Value.Ticks;
            // A question was on the screen when it was last read and no key has answered it: only the screen can say
            // whether it still is, whatever a hook (of another tool call, say) reports. Not once another state has been in
            // force since: that question is history.
            if (!read && _handedState == ActivityClassifier.NeedsInput && _activityMatch is { State: ActivityClassifier.NeedsInput, Generic: false } && AnswersReadLocked == _activityMatchAnswers) return;
            verdict = read && _pump.HasScreen
                ? ActivityClassifier.Decide(_activityMatch, sinceOutput, _lastClassified) : ActivityClassifier.Verdict.UnknownVerdict;
            if (lifecycle is not null) verdict = LifecycleVerdictLocked(lifecycle, verdict, sinceOutput, utcNow).Verdict;
            // An agent that did not say what it left running may show it in its footer, and that would be "working" still.
            if (!read && (verdict.State == ActivityClassifier.Unknown || (verdict.State == ActivityClassifier.Idle && !_hasReportedBackground)))
            {
                if (!questionOver) return;
                verdict = ActivityClassifier.Verdict.UnknownVerdict;
            }
        }
        RecordLocked(HeldForBackgroundLocked(verdict, utcNow).State, stated: true);
    }

    private TaskCompletionSource _activityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes at this process's next change of activity state (or report, or exit).</summary>
    internal Task NextActivityChange() => Volatile.Read(ref _activityChanged).Task;

    private void SignalActivityChange()
    {
        Interlocked.Exchange(ref _activityChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
        if (WatchSignal is { } signal)
        {
            try { signal(); }
            catch (Exception ex) { ServerLog.Log($"Process {Model.Id} watch signal failed: {ex.GetType().Name}"); }
        }
    }

    /// <summary>The activity state in force (needs-input, working, idle, unknown), or null before the first verdict or statement.</summary>
    internal string? HandedState => Volatile.Read(ref _handedState);

    /// <summary>
    /// Told that this terminal's screen or activity state may have changed: its <see cref="ScreenWatchHub"/>
    /// sets a flag and arms a timer. Must only signal — it runs on the read loop under the output lock, and
    /// on whatever thread handed out a verdict. Null while nobody watches.
    /// </summary>
    internal Action? WatchSignal
    {
        get => _watchSignal;
        set
        {
            _watchSignal = value;
            _pump.ScreenChanged = value;
        }
    }

    private volatile Action? _watchSignal;

    /// <summary>The screen as a watcher sees it, with the revision it reflects; null for a pipe.</summary>
    internal (WatchFrame Frame, long Revision)? WatchFrame(bool styles) => _pump.TryWatchFrame(styles);

    /// <summary>
    /// The text in this agent's input box — the rows between the last two horizontal rules, prompt glyph
    /// removed (<see cref="ActivityClassifier.InputBoxText"/>) — or null when it is not a recognised agent or
    /// no box is on screen. What "did the Enter submit it" is judged by.
    /// </summary>
    internal string? InputBoxText()
    {
        if (!_pump.HasScreen || DetectedAgent is null) return null;
        var (tail, _) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
        return ActivityClassifier.InputBoxText(tail);
    }

    /// <summary>
    /// What stands where this agent's input box would be, so that a line typed now would answer or choose something: a question
    /// or dialog, in its own words where the screen has them, or "" when there is only no box to see. Null: nothing does, or this is no
    /// agent. An agent that always draws its box (<see cref="AgentCatalog.Agent.DrawsInputBox"/>) is judged by the box alone, which
    /// outranks any report: with it on the screen, the keys go there.
    /// </summary>
    internal string? InTheWayOfALine(ActivityClassifier.Verdict verdict)
    {
        if (!_pump.HasScreen || DetectedAgent is not { } agent) return null;
        if (AgentCatalog.Find(agent) is not { DrawsInputBox: true })
            return verdict is { State: ActivityClassifier.NeedsInput, Generic: false } ? verdict.Evidence ?? "" : null;
        var (tail, _) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
        if (ActivityClassifier.ShowsInputBox(tail)) return null;
        // The screen's own words first: the agent's say no more than "dialog open".
        if (ActivityClassifier.MatchPrompt(agent, tail) is { State: ActivityClassifier.NeedsInput, Evidence: { Length: > 0 } asked }) return asked;
        return verdict.State == ActivityClassifier.NeedsInput ? verdict.Evidence ?? "" : "";
    }

    /// <summary>
    /// Whether the cursor's row is asking for a secret (<see cref="ActivityClassifier.IsSecretPrompt"/>): a sudo,
    /// ssh or gpg password, a PIN, a one-time code. False for a pipe and on the alternate screen.
    /// </summary>
    internal bool ShowsSecretPrompt()
    {
        if (!_pump.HasScreen) return false;
        var (_, cursorLine) = _pump.TryScreenTailAndCursor(1, 400);
        return ActivityClassifier.IsSecretPrompt(cursorLine);
    }

    /// <summary>What the kernel says about this terminal's shell: this host's, unless a test gives another.</summary>
    internal Func<int, ShellTty?> ShellTtyReader { get; set; } = ShellPromptProbe.Read;

    /// <summary><see cref="UserDraft.LineSeq"/> at the shell's last prompt mark (<c>OSC 133;A</c>), or -1: a key that can answer ends it.</summary>
    private long _promptMark = -1;

    /// <summary>Whether the shell itself is at its prompt now (<see cref="ShellPromptProbe"/>).</summary>
    internal ShellPromptState ShellPrompt()
    {
        if (!_pump.HasScreen || !IsRunning) return ShellPromptState.Busy;
        // Output that is here and not drawn may be a question, and the screen still shows a prompt. So the screen counts only
        // if it showed everything before it was read, and nothing came while it was.
        var hosted = _connection as PtyHost.HostPtyConnection;
        var drawn = hosted?.DrawnUpTo;
        if (hosted is not null && drawn is null) return ShellPromptState.Busy;
        var tty = ShellTtyReader(ProgramPid ?? 0);
        var (line, textAfter) = _pump.TryInputLine();
        if (hosted is not null && hosted.DrawnUpTo != drawn) return ShellPromptState.Busy;
        return ShellPromptProbe.Judge(Model.Command, line, tty, marked: Volatile.Read(ref _promptMark) == Draft.LineSeq, textAfter);
    }

    /// <summary>The agent's command line this restarted shell has not been given yet, while it is held.</summary>
    internal HeldShellResume? HeldResume { get; set; }

    /// <summary>Read loop: output arrived; if it may be an answer, ask for a tick now.</summary>
    private void NudgeIfAwaitingAnswer()
    {
        if (Volatile.Read(ref _awaitingAnswer) == 0 || Interlocked.Exchange(ref _awaitingAnswer, 0) == 0) return;
        try { ActivityNudge?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} activity nudge failed: {ex.GetType().Name}"); }
    }

    // The agent running under this pane's shell, found by walking its process tree. Re-checked every
    // AgentLookupInterval, because a snapshot of the process table is the one costly step and a user
    // starts or quits an agent a few times an hour.
    private static readonly TimeSpan AgentLookupInterval = TimeSpan.FromSeconds(2);
    /// <summary>
    /// The same lookup for a pane that has printed nothing since the last one: an agent starting or quitting draws
    /// (its screen, or the shell's prompt), so a silent pane runs what it ran. Every idle pane used to snapshot the
    /// process table every 2 s for as long as it was open.
    /// </summary>
    private static readonly TimeSpan SilentAgentLookupInterval = TimeSpan.FromSeconds(60);
    private string? _foundAgent;
    private DateTime _agentLookedUpAt = DateTime.MinValue;
    private DateTime? _agentLookupOutputAt;
    private bool _agentTableRead;

    /// <summary>Test hook: how the process table is read.</summary>
    internal Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> ProcessTable { get; set; } = AgentProcessDetector.SharedSnapshot;

    /// <summary>
    /// The clock a program-status record is stamped with as its report arrives (the age bound,
    /// <see cref="ProgramStatusSet.ExpireStaleWorking"/>, is measured from it). Test hook: a test host on a fake clock
    /// sets it, and reads activity at that clock's time.
    /// </summary>
    internal TimeProvider StatusClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// For a test whose <see cref="StatusClock"/> stands still: the same clock for the program's output. Whether it printed after
    /// a report compares the two (<see cref="PrintedPastLocked"/>), and on a slow machine the real clock runs ahead.
    /// </summary>
    internal TimeProvider OutputClock { init => _pump.OutputClock = value; }

    /// <summary>
    /// The agent CLI this pane runs, by the same rule the classifier uses (<see cref="EffectiveProgram"/>):
    /// its spawn command when that is an agent, else the agent last found under its shell; null for
    /// anything else. Published with the activity (<c>process.activity {agent}</c>) so a window can say
    /// WHICH agent a card is without keeping a list of agents of its own. Read after
    /// <see cref="CurrentActivity"/>, which is what refreshes the lookup.
    /// </summary>
    internal string? DetectedAgent
    {
        get
        {
            if (SpawnedAgent is { } spawned) return spawned;
            lock (_activityLock) return _foundAgent;
        }
    }

    /// <summary>The agents whose shims this terminal was started with (<see cref="AgentPluginEnvironment.ShimmedIn"/>). Not known after a live upgrade.</summary>
    internal IReadOnlyList<string> AgentShims { private get; init; } = [];

    /// <summary>Its agent runs without BeagleTerm's tools although the terminal offers them: its shell found the real program before the shim.</summary>
    internal bool AgentWentPastShim { get { lock (_activityLock) return _foundAgentWentPast; } }
    private bool _foundAgentWentPast;

    /// <summary>The agent this terminal was started as, by a name that is only that agent's; any other start is looked up in the process table.</summary>
    private string? SpawnedAgent => AgentCatalog.Named(ActivityClassifier.ProgramName(Model.Command))?.Program;

    /// <summary>
    /// What the classifier reads this terminal as while no agent is found in it: its command, or nothing it knows when that
    /// command has an agent's name and is not shown to be the agent (<see cref="AgentCatalog.Agent.SharesName"/>).
    /// </summary>
    private string UnprovenProgram =>
        AgentCatalog.Find(ActivityClassifier.ProgramName(Model.Command)) is { SharesName: true } ? "another-program" : Model.Command;

    /// <summary>
    /// Whether <see cref="DetectedAgent"/> says something when it is null: that no agent runs here. Until the first lookup, as
    /// right after a live upgrade, it only means that nobody has looked.
    /// </summary>
    internal bool AgentLookedUp
    {
        get
        {
            if (SpawnedAgent is not null) return true;
            lock (_activityLock) return _agentTableRead;
        }
    }

    /// <summary>
    /// Whether this terminal's agent — the one nearest its shell, looked up again now rather than from the last
    /// poll — is an agent other than <paramref name="agent"/>. A hook of <paramref name="agent"/>'s then belongs to an
    /// agent that terminal's agent started (a <c>claude -p</c> an agy runs as a tool), not to the terminal
    /// (<see cref="ClaudeHookScope"/>). False when no agent is found: that is no evidence of nesting.
    /// </summary>
    internal bool RunsAnotherAgentThan(string agent, DateTime utcNow)
    {
        // A hook's report is a few a turn, not a poll: look again so an agent the user swapped in a moment ago counts.
        lock (_activityLock) _agentLookedUpAt = DateTime.MinValue;
        _ = EffectiveProgram(utcNow);
        return DetectedAgent is { } found && !string.Equals(found, agent, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The program the classifier should treat this pane as: what it was spawned as when that is an agent,
    /// else an agent found under it, else the spawn command (so a plain shell stays unknown).
    /// </summary>
    /// <remarks>
    /// Called OUTSIDE <c>_activityLock</c>, and takes it only to claim and to publish: the scan is
    /// the one costly step (a full process-table snapshot), and the emulator's OSC callback takes
    /// that lock while the pump's lock is held — a scan under it stalled every PTY read.
    /// </remarks>
    private string? EffectiveProgram(DateTime utcNow)
    {
        if (SpawnedAgent is not null) return Model.Command;
        var pid = _connection.Pid;
        if (pid <= 0) return UnprovenProgram;
        var outputAt = _pump.LastOutputAt;
        lock (_activityLock)
        {
            var interval = _agentLookedUpAt != DateTime.MinValue && outputAt == _agentLookupOutputAt ? SilentAgentLookupInterval : AgentLookupInterval;
            if (utcNow - _agentLookedUpAt < interval) return _foundAgent ?? UnprovenProgram;
            _agentLookedUpAt = utcNow; // claimed: a concurrent poll uses the previous answer
            _agentLookupOutputAt = outputAt;
        }
        var table = ProcessTable();
        // A table that could not be read (AgentProcessDetector.Snapshot answers empty) is no evidence: the pane's own
        // shell would be in any real one. Keep the last answer, or every window drops the agent's name and project
        // until the next lookup and shows the bare program instead.
        var readable = table.Count > 0;
        var agentProcess = readable ? AgentProcessDetector.FindProcess(pid, table) : null;
        var found = agentProcess is null ? null : AgentProcessDetector.Match(agentProcess);
        lock (_activityLock)
        {
            if (readable)
            {
                _agentTableRead = true;
                // The agent under the shell has gone (quit, killed, swapped for another): what it said it was doing
                // went with it, as on the terminal's own exit — a shell with no shell integration shows no prompt
                // mark to drop it, and a quit claude left its working records up for days.
                var gone = false;
                if (_foundAgent is { } previous && !string.Equals(previous, found, StringComparison.OrdinalIgnoreCase))
                {
                    gone = true;
                    var dropped = _programStatus.DropTransient();
                    _promptHold.Gone();
                    _runningTaskIds = null;
                    // So does its account of the work it left running behind its turn: kept, it held the shell at
                    // "working · background" for as long as the terminal lived, with nothing left to run.
                    var heldBackground = _hasReportedBackground || _heldFor is not null;
                    _reportedBackground = null;
                    _hasReportedBackground = false;
                    _stopAccount = null;
                    _heldFor = null;
                    _agentSpoke = false;
                    // And what its hooks said was running: its tools and subagents went with it.
                    _work.Gone();
                    if (dropped || heldBackground)
                        ServerLog.Log($"activity: {Model.Id} {previous} is gone: its working/blocked/idle status records and background report dropped");
                }
                _foundAgent = found;
                _foundAgentWentPast = found is not null && AgentShims.Contains(found) && AgentPluginEnvironment.WentPastShim(found, agentProcess!.Args);
                // Another process is another run of the agent: its session is not the one before it, however that one ended.
                if (_foundAgentPid != 0 && _foundAgentPid != (agentProcess?.Pid ?? 0))
                {
                    _agentSession = null;
                    _sessionNotHanded = false;
                    _agentSpoke = false;
                    _promptHold.Gone();
                }
                _foundAgentPid = agentProcess?.Pid ?? 0;
                if (gone) CountStatementLocked(utcNow);
            }
            return _foundAgent ?? UnprovenProgram;
        }
    }

    // A program blocked on its own surface (an interview round, a plan to approve) is waiting for the
    // user, whatever its screen draws: claude's spinner runs for the whole tool call, which ended a
    // reported needs-input within a second. The daemon sees the wait itself (surface.waitEvent), so it
    // states it. The grace covers the gap between a caller's long-poll chunks; an answer ends it at once.
    internal static readonly TimeSpan UserWaitGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// One wait on the user's answer to the question <paramref name="Thread"/> names (a surface id, a notice's answer
    /// thread). The handle <see cref="BeginUserWait"/> returns and <see cref="EndUserWait"/> takes back.
    /// </summary>
    internal sealed record UserWait(string Thread, string Evidence);

    // The waits in flight, newest last. A wait leaves when its long-poll returns OR when its question is settled
    // (SettleUserWait) — whichever comes first: a long-poll can outlive the answer it waited for (a second wait
    // on the same surface, a caller that went away mid-poll), and it is no longer a question once answered.
    private readonly List<UserWait> _userWaits = [];
    // The last wait that ran out unanswered: the grace before the caller's next poll.
    private (UserWait Wait, DateTime At)? _userWaitLapsed;
    // Waits a donor daemon had open when it handed this terminal over (RestoreActivity): no long-poll of this daemon's
    // holds them, so each is held until its question is settled, its caller polls again, or HandedUserWaitHold passes.
    private readonly List<(UserWait Wait, DateTime Until)> _handedWaits = [];

    /// <summary>
    /// How long a wait handed over by a live upgrade keeps the terminal at needs-input with no caller polling here: the
    /// reconnect window of a caller that follows the daemon across a replace (bctl's 3 minutes), with room for its
    /// grace. A question still unanswered after that is asked again by the caller's next poll, as any lapsed wait is.
    /// </summary>
    internal static readonly TimeSpan HandedUserWaitHold = TimeSpan.FromMinutes(3);

    /// <summary>This process began waiting for the user's answer to the question in <paramref name="thread"/>.</summary>
    internal UserWait BeginUserWait(string thread, string evidence)
    {
        var wait = new UserWait(thread, evidence);
        lock (_activityLock)
        {
            _userWaits.Add(wait);
            // The caller's long-poll is back (on this daemon, after a live upgrade): it holds the question now.
            _handedWaits.RemoveAll(h => h.Wait.Thread == thread);
            CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
        return wait;
    }

    /// <summary>
    /// The wait returned: with the answer (<paramref name="answered"/>), or empty to be asked again. A wait whose
    /// question was settled meanwhile is already gone, and leaves no grace behind.
    /// </summary>
    internal void EndUserWait(UserWait wait, bool answered, DateTime now)
    {
        lock (_activityLock)
        {
            var open = UserWaitLocked(now).Open;
            if (!_userWaits.Remove(wait)) return;
            if (answered) { if (_userWaitLapsed?.Wait.Thread == wait.Thread) _userWaitLapsed = null; }
            else _userWaitLapsed = (wait, now);
            CountStatementLocked(now, questionOver: open);
        }
    }

    /// <summary>
    /// The question in <paramref name="thread"/> is no longer the user's to answer — answered or submitted, pressed,
    /// dismissed, withdrawn or closed (<see cref="Posts.AnswerDelivery"/>, at the moment it records that): every wait
    /// on it stops counting now, whether or not its long-poll has returned yet. The windows and the phone hear it with the
    /// answer, not at the next tick: until then they would list the terminal as still waiting, beside the answered question.
    /// </summary>
    internal void SettleUserWait(string thread)
    {
        bool settled;
        lock (_activityLock)
        {
            var now = StatusClock.GetUtcNow().UtcDateTime;
            var open = UserWaitLocked(now).Open;
            settled = _userWaits.RemoveAll(w => w.Thread == thread) + _handedWaits.RemoveAll(h => h.Wait.Thread == thread) > 0;
            if (_userWaitLapsed?.Wait.Thread == thread) (_userWaitLapsed, settled) = (null, true);
            CountStatementLocked(now, questionOver: open);
        }
        if (settled) NudgeActivity();
    }

    /// <summary>The activity evidence of a read-only terminal whose feeder has ended.</summary>
    internal const string FeedEndedEvidence = "feed ended";

    internal const int MaxReportedEvidenceChars = 200;
    // Output within this long of a report is the program drawing the very prompt it reported.
    private static readonly TimeSpan ReportGrace = TimeSpan.FromSeconds(1);
    private (string State, string? Evidence, DateTime At)? _reported;
    // A report has asked since the state in force became needs-input; it may be settled by now (SettleReported) and the state the same.
    private bool _reportAsked;
    // The last input that answered nothing (an arrow, a focus event). What the program prints right after it is that
    // key's effect — the choice redrawn one line down — not the program moving on from what it reported.
    // Being resumed counts as one too: what follows is the program drawing itself again.
    private DateTime? _movedAt;

    // Keys that can answer a question, written while job control had the program stopped: they wait in its terminal, and
    // count once it runs again (ReleaseUnreadLocked). ReadThrough is Draft.AnswerSeq before the first of them; At is when
    // the last one was written, null while none has turned out to be such a key.
    private (long ReadThrough, DateTime? At)? _unreadAnswers;

    /// <summary>How many keys that can answer a question the program has been able to read. Under _activityLock.</summary>
    private long AnswersReadLocked => _unreadAnswers?.ReadThrough ?? Draft.AnswerSeq;

    /// <summary><see cref="AnswersReadLocked"/> for who tells one ask from the next (<see cref="WaitAttention"/>).</summary>
    internal long AnswersRead { get { lock (_activityLock) return AnswersReadLocked; } }

    /// <summary>Whether output at <paramref name="output"/> says the program went on after what it stated at <paramref name="said"/>. Under _activityLock.</summary>
    private bool PrintedPastLocked(DateTime said, DateTime output) =>
        output > said + ReportGrace && !IsSuspended && !(_movedAt is { } moved && moved > said && output <= moved + ReportGrace);

    /// <summary>
    /// An explicit statement from the program (via its hook) of what it is doing. Wins over the
    /// screen classifier until someone presses a key that can answer it (<see cref="UserDraft.AnswerSeq"/>), or it
    /// prints something after the report that is not the redraw of an arrow key, or of being resumed.
    /// </summary>
    internal void ReportActivity(string state, string? evidence, DateTime now)
    {
        lock (_activityLock)
        {
            // The first one may only say what the screen has shown already; the same words with nothing printed since are the same question.
            var asks = state == ActivityClassifier.NeedsInput && (_reported is { State: ActivityClassifier.NeedsInput } had
                ? had.Evidence != evidence || _pump.LastOutputAt > had.At : _reportAsked || CardAsksLocked(now));
            _reported = (state, evidence, now);
            AgentSpokeLocked();
            CountStatementLocked(now, asks: asks);
            _reportAsked |= state == ActivityClassifier.NeedsInput && _handedState == state;
        }
        SignalActivityChange();
    }

    // What the agent needs the user to type at its prompt. Under _activityLock.
    private readonly PromptHold _promptHold = new();

    /// <summary>What the agent said it needs the user to do at its prompt, and has not got yet; null: nothing.</summary>
    internal PromptHold.Need? NeedsAtPrompt { get { lock (_activityLock) return _promptHold.Now; } }

    /// <summary><see cref="PromptHold.UserPromptAt"/>.</summary>
    internal DateTime? UserPromptAt { get { lock (_activityLock) return _promptHold.UserPromptAt; } }

    /// <summary>The terminal's own agent said, beside <see cref="ReportActivity"/>, what it is doing; not one of its hooks.</summary>
    internal void ReportOwnWord(string state, string? evidence, DateTime now)
    {
        if (state != ActivityClassifier.NeedsInput) return;
        lock (_activityLock) _promptHold.Said(evidence, now);
    }

    /// <summary>Whether keys go into a dialog the agent shows within its turn, and so are no prompt. Under <c>_activityLock</c>.</summary>
    private bool InDialogLocked(bool asked) => asked && (_stopAccount ?? AgyAccountLocked()) is null;

    // The agent's lifecycle, as its own hooks report it (AgentLifecycle): held until the next report, never
    // expired by output or input. Null until the agent reports one; then it is the authority on this terminal.
    private LifecycleReport? _lifecycle;

    // The hook's report that stated the question in force, not a repeat of it. It outlives a "working" that changes no state (the
    // screen shows a dialog, or was not read since: Claude reports one between any two of its permission questions), and ends
    // with the state: what a hook asked before that says nothing about the question that is in force now.
    private LifecycleReport? _lastAsk;

    /// <summary>
    /// Whether a hook that asks states another question than the one in force. With none stated by a hook yet, the screen may have
    /// shown its dialog before the hook arrived; but where a card's open question is what the terminal waits for, this one is the
    /// program's own. Under <c>_activityLock</c>.
    /// </summary>
    private bool AsksAnotherLocked(string source, string? evidence, DateTime now) =>
        _lastAsk is { } had ? !RepeatsLocked(had, source, evidence) : CardAsksLocked(now);

    /// <summary>After a hook's report was counted: remembers the one that stated the question in force. Under <c>_activityLock</c>.</summary>
    private void RememberAskLocked(bool another)
    {
        if (_lifecycle is { State: ActivityClassifier.NeedsInput } && _handedState == ActivityClassifier.NeedsInput && (another || _lastAsk is null))
            _lastAsk = _lifecycle;
    }

    /// <summary>
    /// The agent's lifecycle hook says where its turn is (<c>hook:Stop</c> → idle, <c>hook:UserPromptSubmit</c> →
    /// working, <c>hook:SessionStart</c> → idle …). Holds until the next report (<see cref="AgentLifecycle"/>).
    /// </summary>
    /// <param name="fired">When the hook fired (its own clock), or null when the sender does not say. A report that fired
    /// before the one in force — or before the agent's session ended — is older news and is ignored: each hook is its own
    /// process on its own connection and process.reportActivity is unordered, so a PostToolUse whose bctl was slow
    /// to dial landed after the Stop it preceded and held the terminal "working" until the next turn's Stop.</param>
    /// <param name="wakeUps">With a Stop: how many wake-ups the agent scheduled for itself; null when it did not say.</param>
    /// <param name="asked">With a Stop: whether its closing message ends on a question to the user; null when it did not say.</param>
    internal void ReportLifecycle(string state, string source, string? evidence, DateTime now, DateTime? fired = null,
        int? wakeUps = null, bool? asked = null, string? said = null)
    {
        lock (_activityLock)
        {
            var asks = state == ActivityClassifier.NeedsInput && AsksAnotherLocked(source, evidence, now);
            if (ReportLifecycleLocked(state, source, evidence, now, fired, wakeUps, asked, said))
            {
                CountStatementLocked(now, asks: asks);
                RememberAskLocked(asks);
            }
        }
        SignalActivityChange();
    }

    /// <summary>
    /// Whether a hook that asks speaks of the question in force, <paramref name="had"/>: Claude's reminder of the dialog it showed a
    /// moment ago, or the same words with nothing printed since. Not once a key has answered it. Under <c>_activityLock</c>.
    /// </summary>
    private bool RepeatsLocked(LifecycleReport had, string source, string? evidence)
    {
        if (had.AnswerMark != Draft.AnswerSeq) return false;
        var sameWords = had.Source == source && had.Evidence == evidence;
        return source == NotificationHookSource ? had.Source != source || sameWords : sameWords && !(_pump.LastOutputAt > had.At);
    }

    /// <summary>
    /// A hook that says both where the turn is and what still runs behind it (a Stop with its <c>background_tasks</c>): one
    /// report, applied whole or not at all. Taken as two, a Stop landing late lost its lifecycle half to the ordering rule
    /// while its background half stood, and a reader between the two saw "finished" before "a job still runs".
    /// </summary>
    internal void ReportTurnEnd(string state, string source, string? evidence, DateTime now, DateTime? fired,
        IReadOnlyList<ActivityClassifier.ReportedTask> tasks, string? agent, int? wakeUps, bool? asked, string? said = null)
    {
        var closed = false;
        lock (_activityLock)
            if (ReportLifecycleLocked(state, source, evidence, now, fired, wakeUps, asked, said))
            {
                // A newer list landed first: it stands, and this account spoke for another one.
                if (fired < _backgroundFired) _stopAccount = null;
                else
                {
                    var work = ActivityClassifier.FromReportedTasks(tasks);
                    closed = ApplyBackgroundLocked(work, tasks, agent, fired);
                    // Only here: a list alone, or a subagent's, is not the agent's account of its turn.
                    if (fired is { } at && source == StopHookSource && ActivityClassifier.RunningSubagents(tasks, work) is { } running)
                        _work.SubagentsAccounted(running, at);
                }
                if (fired <= _subagentSawWorkAt) _stopAccount = null; // the same moment: in doubt, there is work
                CountStatementLocked(now);
            }
        if (closed) NudgeActivity();
        SignalActivityChange();
    }

    // When the agent's session ended (its SessionEnd hook), by the hook's clock: nothing it fired before then lands.
    private DateTime? _sessionEndedAt;
    // When the newest report fired that says where the turn is: every one but the idle reminder, which only repeats that
    // the turn is over. What fired before it is of an earlier turn, or an earlier moment of this one.
    private DateTime? _turnFloor;
    private int _staleReportsLogged;

    /// <summary>
    /// Whether a report that fired at <paramref name="fired"/> is older news than what is in force. The idle reminder fires a
    /// minute after the Stop whose rest it repeats, and carries no account: a Stop that lands after it still counts, or an
    /// agent with a job behind its turn read as merely idle. Under <c>_activityLock</c>.
    /// </summary>
    private bool IsStaleLocked(DateTime? fired, bool stop)
    {
        if (fired is not { } f) return false;
        if (f < _sessionEndedAt || f < _turnFloor) return true;
        return _lifecycle?.Fired is { } inForce && f < inForce && !(stop && IsIdleReminder(_lifecycle));
    }

    private static bool IsIdleReminder(LifecycleReport report) =>
        report is { State: ActivityClassifier.Idle, Source: NotificationHookSource };

    /// <summary>False when the report is older news and nothing of it was applied.</summary>
    private bool ReportLifecycleLocked(string state, string source, string? evidence, DateTime now, DateTime? fired = null,
        int? wakeUps = null, bool? asked = null, string? said = null)
    {
        var had = _lifecycle;
        var stop = state == ActivityClassifier.Idle && source == StopHookSource;
        if (IsStaleLocked(fired, stop))
        {
            if (_staleReportsLogged++ < 16)
                ServerLog.Log($"activity: {Model.Id} ignored {state} ({source}): it fired before the report in force ({had?.Source ?? "session end"})");
            return false;
        }
        // A Stop landing after the idle reminder is the same rest, which began no later than the reminder. It is ordered by
        // its own time from here on: were it the Stop of the turn before, the hooks of the turn between the two still land.
        _lifecycle = had is not null && fired is { } f && f < had.Fired
            ? had with { Source = source, Evidence = evidence, Fired = f }
            : new LifecycleReport(state, source, evidence, now, InputCount, fired, Draft.AnswerSeq);
        AgentSpokeLocked();
        if (fired is { } at && (_turnFloor is not { } floor || at > floor)
            && !(state == ActivityClassifier.Idle && source == NotificationHookSource)) _turnFloor = at;
        // A Stop's account speaks for the rest it began, and only a Stop gives one: every Stop replaces it, with "did not
        // say" where it carries nothing. A new turn, a turn that was cut off (Interrupt, StopFailure) or a session started
        // anew ends it. Claude Code's idle reminder (Notification) is that same rest.
        if (stop) _stopAccount = new StopAccount(wakeUps, asked, _lifecycle.At, Said: said);
        else if (state != ActivityClassifier.Idle || source != NotificationHookSource) _stopAccount = null;
        if (had?.State != state || had.Source != source)
            ServerLog.Log($"activity: {Model.Id} reported {state} ({source})");
        return true;
    }

    // The Claude session whose hooks speak for this terminal, since when (by its hooks' clock), and the process the agent
    // was found as. Under _activityLock.
    private string? _agentSession;
    private DateTime _agentSessionSince;
    private int _foundAgentPid;
    private bool _otherSessionLogged;
    // A live upgrade handed over an agent whose session the donor did not name (an older build): until one is bound, a
    // session that starts while the agent works is one it started (_strangerSessions), not the terminal's.
    private bool _sessionNotHanded;
    private const int MaxStrangerSessions = 1024;
    private readonly List<string> _strangerSessions = [];

    /// <summary>
    /// Whether a hook of Claude session <paramref name="session"/> is the terminal's own agent speaking. The first session
    /// heard is the terminal's, until it ends, its process goes, or it rests with nothing running and another one speaks
    /// (its end was lost). While it works, or has work behind its turn, another session is one it started — a
    /// <c>claude -p</c> in a tool call inherits the terminal's identity and this plugin — and its Stop is not the
    /// terminal's: taken for it, a nested run's "nothing left to do" ended the turn of the agent that waited for it.
    /// </summary>
    /// <param name="startedBy">With a SessionStart: what started it (<c>startup</c>, <c>resume</c>, <c>clear</c>,
    /// <c>compact</c>); null when the sender does not say. Only the user's own hand at the prompt clears a session, or
    /// resumes one while no tool call runs: such a session is the terminal's though the one before it never said it ended.</param>
    internal bool SpeaksForSession(string session, string hookEvent, DateTime fired, string? startedBy = null)
    {
        lock (_activityLock)
        {
            var byTheUser = hookEvent == "SessionStart" && (startedBy == "clear" || (startedBy == "resume" && _work.ToolCount == 0));
            if (_agentSession is null && _sessionNotHanded && AgentHasWorkLocked())
            {
                var started = hookEvent == "SessionStart" && !byTheUser && startedBy != "compact";
                if (started && !_strangerSessions.Contains(session))
                {
                    // Full, the oldest goes: a tool call that starts them one after another has long ended that one.
                    if (_strangerSessions.Count >= MaxStrangerSessions) _strangerSessions.RemoveAt(0);
                    _strangerSessions.Add(session);
                }
                if (_strangerSessions.Contains(session)) return false;
            }
            if (_agentSession == session)
            {
                if (hookEvent == "SessionEnd") _agentSession = null;
                return true;
            }
            if (_agentSession is not null
                && (hookEvent == "SessionEnd" || fired < _agentSessionSince || (!byTheUser && AgentHasWorkLocked())))
            {
                if (!_otherSessionLogged)
                    ServerLog.Log($"activity: {Model.Id} ignores the hooks of a Claude session its agent started (first: {hookEvent})");
                _otherSessionLogged = true;
                return false;
            }
            // A straggler of the session that ended binds nothing; what it says is older news already.
            if (hookEvent == "SessionEnd" || fired < _sessionEndedAt) return true;
            if (_agentSession is not null) _stopAccount = null; // the account was the other session's
            _agentSession = session;
            _agentSessionSince = fired;
            _sessionNotHanded = false;
            _strangerSessions.Clear();
            return true;
        }
    }

    private bool AgentHasWorkLocked() =>
        _lifecycle is { State: not ActivityClassifier.Idle } || _work.ToolCount > 0 || _work.SubagentCount > 0
        || (_hasReportedBackground && _reportedBackground is { Any: true });

    // What the agent's hooks say is running (tools, subagents) and when one was last heard: the evidence that its
    // silence is expected (ActivityQuiet). Under _activityLock.
    private readonly AgentWork _work = new();

    // What the agent itself said that shows a turn of its, and whether it would say so at all (agy asks what this terminal
    // understands before it says anything). Under _activityLock.
    private bool _agentWorked;
    private bool _askedForStatus;

    /// <summary>
    /// Whether the agent has begun its work, by its own reports and never by its screen; null: that cannot be told now, because it
    /// thinks about its first prompt, or does not report such things.
    /// </summary>
    internal bool? HasBegun(bool agy)
    {
        lock (_activityLock)
        {
            // An account handed over by the daemon before this one is of a turn that ended.
            if (_agentWorked || (_stopAccount ?? AgyAccountLocked()) is not null) return true;
            if (agy)
            {
                var said = _programStatus.Snapshot.Where(r => AgentStatusApps.IsAgents(r.EffectiveApp)).Select(r => r.Record.State).ToList();
                return said.Any(s => s is ProgramStatusProtocol.Working or ProgramStatusProtocol.Done) ? true : _askedForStatus || said.Count > 0 ? false : null;
            }
            return _lifecycle is { State: not ActivityClassifier.Idle } ? null : false;
        }
    }

    /// <summary>Whether a hook of the agent's was heard at all.</summary>
    internal bool HasHookReport { get { lock (_activityLock) return _lifecycle is not null || _agentWorked; } }

    /// <summary>
    /// One hook of the agent's, as <c>bctl activity hook</c> relays it (<c>process.reportActivity {event}</c>): what it
    /// says starts or ends — a tool call, a subagent, the turn, the whole session. It decides no state on its own (the
    /// lifecycle report beside it does); it is what <see cref="QuietOf"/> reads.
    /// </summary>
    internal void ReportHook(AgentHook hook)
    {
        var gone = false;
        lock (_activityLock)
        {
            // The agent's own hook, or a subagent's (IsSubagentLocked): an agent_id alone does not say, since a session
            // started as `claude --agent x` carries one on every hook of its own.
            var main = !IsSubagentLocked(hook.AgentId);
            // Not UserPromptSubmit: a Claude that is not signed in sends that too, and StopFailure at once after it.
            if (hook.Event is "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "SubagentStart" or "PermissionRequest" or "Stop" or "Interrupt")
                _agentWorked = true;
            switch (hook.Event)
            {
                case "PreToolUse":
                    if (main) _work.ToolStarted(hook.ToolUseId, hook.ToolName, hook.At);
                    else _work.Heard(hook.At);
                    break;
                case "PostToolUse" or "PostToolUseFailure":
                    if (main) _work.ToolEnded(hook.ToolUseId, hook.At);
                    else _work.Heard(hook.At);
                    break;
                case "SubagentStart":
                    _work.SubagentStarted(hook.AgentId, hook.AgentType, hook.At);
                    break;
                case "SubagentStop":
                case "StopFailure" when !main: // an API error ended it: Claude Code sends this instead
                    _work.SubagentEnded(hook.AgentId, hook.At);
                    break;
                case "Stop" or "StopFailure" or "Interrupt" or "UserPromptSubmit":
                    if (main) _work.TurnEnded(hook.At);
                    else _work.Heard(hook.At);
                    if (main && hook.Event == "UserPromptSubmit") _promptHold.Prompted(hook.At);
                    break;
                case "SessionStart":
                    if (main) { _work.Gone(); _work.Heard(hook.At); }
                    break;
                case "SessionEnd":
                    if (main) gone = true;
                    break;
                default:
                    _work.Heard(hook.At);
                    break;
            }
            if (gone)
            {
                AgentSessionEndedLocked(hook.At);
                CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
            }
        }
        SignalActivityChange();
    }

    /// <summary>
    /// Whether a hook's <c>agent_id</c> is a subagent's: one SubagentStart announced. Any other — none, or the id a
    /// <c>claude --agent</c> session puts on every hook of its own — is the terminal's agent. Before, any agent_id was
    /// taken for a subagent's, and an <c>--agent</c> session's own tool calls never said it was working.
    /// </summary>
    internal bool IsSubagent(string? agentId) { lock (_activityLock) return IsSubagentLocked(agentId); }

    private bool IsSubagentLocked(string? agentId) => agentId is not null && _work.WasAnnounced(agentId);

    /// <summary>
    /// The agent's session ended (its SessionEnd hook: it quit, or was cleared away): nothing it said is still true. Its
    /// lifecycle report, its account of background work, its transient status records and what its hooks said was
    /// running all go — as when it leaves the process tree, but at once, without waiting for the next lookup. An
    /// exited agent must leave no working record behind. Under <c>_activityLock</c>.
    /// </summary>
    private void AgentSessionEndedLocked(DateTime fired)
    {
        if (_sessionEndedAt is not { } was || fired > was) _sessionEndedAt = fired;
        _lifecycle = null;
        _reportedBackground = null;
        _hasReportedBackground = false;
        _stopAccount = null;
        _heldFor = null;
        _runningTaskIds = null;
        _programStatus.DropTransient();
        _promptHold.Gone();
        _work.Gone(fired);
        ServerLog.Log($"activity: {Model.Id} its agent's session ended: lifecycle, background report and status records dropped");
    }

    // The last CPU total of the processes under this terminal, the table it came from, and when (ActivityQuiet).
    private (long Ticks, IReadOnlyList<AgentProcessDetector.ProcInfo> Table, DateTime At)? _childCpu;

    /// <summary>How old a CPU sample may be and still be compared with: older, and the next look starts again.</summary>
    internal static readonly TimeSpan ChildCpuSampleAge = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether this working terminal has gone quiet (<see cref="ActivityQuiet"/>), given the verdict just read. The
    /// process table is read only once it has been silent for <see cref="ActivityQuiet.After"/>, and from the daemon's
    /// shared snapshot, so a busy fleet of terminals costs nothing here.
    /// </summary>
    internal ActivityQuiet.Quiet? QuietOf(ActivityClassifier.Verdict? verdict, DateTime utcNow)
    {
        if (IsService) return null; // it may be silent for days
        ActivityQuiet.Facts facts;
        lock (_activityLock)
            facts = new ActivityQuiet.Facts(_pump.LastOutputAt, _work.LastHeardAt, _work.Running(), IsSuspended,
                _lifecycle is not null || _work.LastHeardAt is not null);
        if (!ActivityQuiet.Silent(verdict, facts, utcNow))
        {
            lock (_activityLock) { _childCpu = null; _childBusyAt = null; _childCompared = false; }
            return null;
        }
        return ActivityQuiet.Decide(verdict, facts, SampleChildCpu(utcNow), utcNow);
    }

    /// <summary>Whether this working terminal's activity is flowing (<see cref="ActivityFlow"/>), given the verdict just read.</summary>
    internal bool FlowingAt(ActivityClassifier.Verdict? verdict, DateTime utcNow)
    {
        ActivityQuiet.Facts facts;
        lock (_activityLock)
            facts = new ActivityQuiet.Facts(_pump.LastOutputAt, _work.LastHeardAt, null, IsSuspended, false);
        return ActivityFlow.IsFlowing(verdict, facts, utcNow);
    }

    /// <summary>
    /// What the why-line reads of this terminal beyond its verdict and quiet (<see cref="ActivityWhy.Facts"/>): the
    /// newest sign of life (output, a hook of its agent's, the report behind its verdict), what its hooks say runs,
    /// and whether a process under it used CPU in the quiet rule's last sample.
    /// </summary>
    internal (DateTime? LastActivityAt, string? RunningTool, int Tools, int Subagents, bool ChildBusy, (int Done, int Total)? Steps) WhyFacts(
        ActivityClassifier.Verdict? verdict, DateTime utcNow)
    {
        lock (_activityLock)
        {
            DateTime? last = _pump.LastOutputAt;
            if (_work.LastHeardAt is { } heard && (last is null || heard > last)) last = heard;
            if (verdict?.ReportedAt is { } reported && (last is null || reported > last)) last = reported;
            var busy = _childBusyAt is { } b && utcNow - b < ChildBusyHold;
            return (last, _work.Running()?.What, _work.ToolCount, _work.SubagentCount, busy, Steps);
        }
    }

    /// <summary>
    /// The agent's task list as progress (its TodoWrite, counted by bctl): steps completed of how many; null before it
    /// reports one, or after a nonsense count. A fact, never a time guess.
    /// </summary>
    internal (int Done, int Total)? Steps => _steps is { } st ? (st.Done, st.Total) : null;
    private sealed record StepCount(int Done, int Total);
    private volatile StepCount? _steps;

    internal void ReportSteps(int done, int total)
    {
        _steps = total is > 0 and <= 500 && done >= 0 && done <= total ? new StepCount(done, total) : null;
    }

    /// <summary>The why-line the activity tick last decided for this terminal (<see cref="ActivityWhy"/>); null before.</summary>
    internal ActivityWhy.Why? LastWhy { get => Volatile.Read(ref _lastWhy); set => Volatile.Write(ref _lastWhy, value); }
    private ActivityWhy.Why? _lastWhy;

    // When a process under this terminal was last seen using CPU (ActivityQuiet): busy holds for ChildBusyHold after
    // it, so a build that pauses on the network for a second does not flip the terminal quiet and back.
    private DateTime? _childBusyAt;

    /// <summary>How long a process under the terminal counts as busy after it was last seen using CPU.</summary>
    internal static readonly TimeSpan ChildBusyHold = TimeSpan.FromSeconds(30);

    private ActivityQuiet.ChildCpu SampleChildCpu(DateTime utcNow)
    {
        var pid = _connection.Pid;
        if (pid <= 0) return ActivityQuiet.ChildCpu.Unavailable;
        var table = ProcessTable();
        if (table.Count == 0 || AgentProcessDetector.DescendantCpu(pid, table) is not { } ticks)
            return ActivityQuiet.ChildCpu.Unavailable;
        lock (_activityLock)
        {
            var previous = _childCpu;
            if (previous is not { } p || utcNow - p.At > ChildCpuSampleAge)
            {
                // A first look, or one too old to mean "since then": a baseline, and the answer waits a look.
                _childCpu = (ticks, table, utcNow);
                _childCompared = false;
            }
            else if (!ReferenceEquals(p.Table, table))
            {
                if (ticks > p.Ticks) _childBusyAt = utcNow;
                _childCpu = (ticks, table, utcNow);
                _childCompared = true;
            }
            if (_childBusyAt is { } b && utcNow - b < ChildBusyHold) return ActivityQuiet.ChildCpu.Busy;
            return _childCompared ? ActivityQuiet.ChildCpu.Idle : ActivityQuiet.ChildCpu.Pending;
        }
    }

    private bool _childCompared;

    /// <summary>How many tool calls and subagents the agent's hooks say are running (<see cref="AgentWork"/>). Test seam.</summary>
    internal (int Tools, int Subagents, DateTime? LastHeardAt) AgentWorkForTest
    {
        get { lock (_activityLock) return (_work.ToolCount, _work.SubagentCount, _work.LastHeardAt); }
    }

    /// <summary>Every write to this terminal so far, by anyone (the user's keys and every other writer's).</summary>
    private long InputCount => Draft.UserInputSeq + Draft.OtherInputSeq;

    /// <summary>The lifecycle report in force, if any. Test seam.</summary>
    internal LifecycleReport? LifecycleForTest { get { lock (_activityLock) return _lifecycle; } }

    // The state and source last logged, so a transition is logged once with what decided it.
    private string? _loggedActivity;

    /// <summary>Logs a change of this terminal's verdict with its source (hook:…, osc, report, heuristic:…, screen). Under _activityLock.</summary>
    private void LogTransitionLocked(ActivityClassifier.Verdict verdict, string source)
    {
        var key = verdict.State + "|" + source;
        if (key == _loggedActivity) return;
        var was = _loggedActivity;
        _loggedActivity = key;
        // The screen classifier's flips are not logged (they are the guess, and frequent) unless the terminal has an
        // agent that reports its lifecycle, where a screen reading that overrides the report is exactly the line to see.
        if (source == "screen" && _lifecycle is null) return;
        ServerLog.Log($"activity: {Model.Id} {(was is null ? "-" : was.Split('|')[0])} -> {verdict.State} ({source})");
    }

    // Screen reads made for the activity verdict, daemon-wide: the tick's costly step, counted for the scale test.
    private static long s_screenReads;
    internal static long ScreenReadsForTest => Interlocked.Read(ref s_screenReads);

    /// <summary>Test seam: output arrived at <paramref name="at"/> (the screen is left as it is).</summary>
    internal void NoteOutputForTest(DateTime at) => _pump.NoteOutputAtForTest(at);

    /// <summary>When this process last wrote anything, or null if never.</summary>
    internal DateTime? LastOutputAt => _pump.LastOutputAt;

    // What the agent said it has running behind its turn (its Stop / SubagentStop hook, see
    // ReportBackground), and whether its screen has shown the turn over since: a busy marker AFTER that is
    // a new turn, whose own Stop will say again, so the report is dropped then and not before — the Stop
    // hook runs while the spinner of the turn it ends is still drawn.
    private ActivityClassifier.BackgroundWork? _reportedBackground;
    private bool _hasReportedBackground;
    private bool _turnOverSinceReport;
    // When the hook of that report fired: one that fired before it is older news (the late Stop of the turn before).
    private DateTime? _backgroundFired;
    // When a subagent that stopped last saw work still running: a Stop older than that did not know of it.
    private DateTime? _subagentSawWorkAt;
    // What the Stop in force said (see StopAccount): gone with the next turn, or with the agent.
    private StopAccount? _stopAccount;
    // The last background work this process was held working for, and when: the grace after it ends.
    private ActivityClassifier.BackgroundWork? _heldFor;
    private DateTime _heldAt = DateTime.MinValue;

    /// <summary>
    /// What the agent's Stop said about the turn it ended, beside the tasks still running: how many wake-ups it scheduled
    /// for itself, whether its closing message ends on a question to the user, that message (<c>Said</c>, no token in it), and when. Null members: it did not say.
    /// Only its <c>hook:Stop</c> lifecycle report makes one (<see cref="ReportLifecycle"/>), never a background report alone;
    /// for agy, its program status does (<see cref="AgyAccountLocked"/>).
    /// </summary>
    internal sealed record StopAccount(int? WakeUps, bool? Asked, DateTime At, bool NeverSaysAsked = false, string? Said = null);

    /// <summary>The agent's Stop account in force and what its hooks say still runs (<see cref="Backlog.BacklogSlotRule"/>).</summary>
    internal (StopAccount? Stop, int Subtasks, int Subagents) RestAccount
    {
        get { lock (_activityLock) return (_stopAccount ?? AgyAccountLocked(), _work.ToolCount + _work.SubagentCount, _work.SubagentCount); }
    }

    /// <summary>Whether its hooks say that its turn is inside commands it runs in a shell, and in nothing else.</summary>
    internal bool RunsOnlyCommands
    {
        get { lock (_activityLock) return _work.RunsOnlyCommands; }
    }

    /// <summary>
    /// The account agy's own <c>done</c> gives. agy has no Stop hook here: it stays at <c>working</c> while anything it left runs
    /// or is scheduled, and says <c>idle</c>, not <c>done</c>, for a turn stopped with Esc (measured on 1.6.4). Its message is only
    /// the first line of the answer: a question there was asked, none there says nothing about the rest. It stands until agy says
    /// something else, whatever a redraw prints meanwhile. Under <c>_activityLock</c>.
    /// </summary>
    private StopAccount? AgyAccountLocked()
    {
        if (_programStatus.Count == 0) return null;
        foreach (var v in _programStatus.Snapshot)
            if (v.Record is { State: ProgramStatusProtocol.Done, Source: ProgramStatusProtocol.SourceOsc7501 } r
                && string.IsNullOrEmpty(r.Id) && v.EffectiveApp == AgentStatusApps.Agy
                // Reported to be at work since, by whatever means.
                && !(_reported is { } later && later.State != ActivityClassifier.Idle && later.At > r.UpdatedAt))
                return new StopAccount(WakeUps: 0, Asked: Posts.TextQuestion.Find(r.Msg) is null ? null : true, r.UpdatedAt, NeverSaysAsked: true);
        return null;
    }

    /// <summary>
    /// The agent's own account of the work still running behind its turn — the authoritative one, which the
    /// screen's reading of its footer only stands in for. Null work means "nothing is running"; it is still a
    /// report, and it outranks a footer that says otherwise.
    /// </summary>
    /// <param name="work">What still runs, as counted (<see cref="ActivityClassifier.FromReportedTasks"/>).</param>
    /// <param name="tasks">The tasks the report listed, with their ids: what closes the child status records the agent
    /// opened for tasks that have since ended (<see cref="ProgramStatusSet.CloseEndedTasks"/>); null when not known.</param>
    /// <param name="agent">Whose hook reported (<c>claude</c>): whose records those are (<see cref="AgentStatusApps"/>).</param>
    /// <param name="fired">When the hook fired, or null when the sender does not say. A report that fired before the one in
    /// force, or before the agent's session ended, is ignored, as a lifecycle report is (<see cref="ReportLifecycle"/>).</param>
    internal void ReportBackground(ActivityClassifier.BackgroundWork? work,
        IReadOnlyList<ActivityClassifier.ReportedTask>? tasks = null, string? agent = null, DateTime? fired = null)
    {
        var closed = false;
        lock (_activityLock)
        {
            if (fired is { } f && (f < _backgroundFired || f < _sessionEndedAt || f < _turnFloor))
            {
                ServerLog.Log($"activity: {Model.Id} ignored a background report: it fired before the one in force");
                return;
            }
            // It says what runs, not how the turn ended: the account of an earlier Stop spoke for another list.
            _stopAccount = null;
            closed = ApplyBackgroundLocked(work, tasks, agent, fired);
            CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
        if (closed) NudgeActivity();
    }

    /// <summary>Puts a background report in force; true when it closed status records. Under <c>_activityLock</c>.</summary>
    private bool ApplyBackgroundLocked(ActivityClassifier.BackgroundWork? work, IReadOnlyList<ActivityClassifier.ReportedTask>? tasks,
        string? agent, DateTime? fired)
    {
        _backgroundFired = fired;
        _reportedBackground = work is { Any: true } ? work : null;
        _hasReportedBackground = true;
        _turnOverSinceReport = false;
        if (tasks is null) return false;
        AnnounceReportedSubagentsLocked(tasks);
        // A subagent the agent lists as ended has ended, though its SubagentStop never arrived.
        foreach (var t in tasks)
            if (t.Id is { Length: > 0 } && ActivityClassifier.IsSubagentTask(t.Type) && ActivityClassifier.IsEndedStatus(t.Status))
                _work.SubagentEnded(t.Id, fired ?? StatusClock.GetUtcNow().UtcDateTime);
        var states = tasks.Select(t => new ProgramStatusSet.ReportedTaskState(t.Id, !ActivityClassifier.IsEndedStatus(t.Status))).ToList();
        _runningTaskIds = states.Where(t => t.Running && t.Id is not null).Select(t => t.Id!).ToHashSet(StringComparer.Ordinal);
        if (AgentStatusApps.For(agent) is not { } apps || !_programStatus.CloseEndedTasks(states, apps)) return false;
        ServerLog.Log($"activity: {Model.Id} closed status records of background tasks that ended ({agent} hook)");
        return true;
    }

    /// <summary>
    /// A SubagentStop's <c>background_tasks</c>: what a subagent saw when it stopped. It is not the agent's account of its
    /// turn — that is the main Stop's (<see cref="ReportBackground"/>) — so it never replaces that account. A subagent's
    /// empty list used to overwrite "2 shells still running" from the Stop before it, and the terminal read as finished
    /// while its shells ran. It may only close the status records of tasks it names as ended, and stop vouching for them.
    /// Work it saw running is news to a Stop that fired before it, or in the same millisecond: that Stop's account no longer says all there is.
    /// </summary>
    internal void ReportSubagentBackground(IReadOnlyList<ActivityClassifier.ReportedTask> tasks, string? agent = null, DateTime? fired = null)
    {
        var closed = false;
        lock (_activityLock)
        {
            if (fired is { } at && !(at <= _subagentSawWorkAt) && tasks.Any(t => !ActivityClassifier.IsEndedStatus(t.Status)))
            {
                _subagentSawWorkAt = at;
                // The Stop's own time, never the lifecycle's: that is the idle reminder's once it has come.
                if (!(at < _backgroundFired)) _stopAccount = null;
            }
            AnnounceReportedSubagentsLocked(tasks);
            var ended = tasks.Where(t => t.Id is not null && ActivityClassifier.IsEndedStatus(t.Status))
                .Select(t => new ProgramStatusSet.ReportedTaskState(t.Id, false)).ToList();
            if (ended.Count == 0) return;
            _runningTaskIds?.ExceptWith(ended.Select(t => t.Id!));
            // An anonymous running task keeps CloseEndedTasks to the records named as ended: it never closes the unlisted.
            ended.Add(new ProgramStatusSet.ReportedTaskState(null, true));
            if (AgentStatusApps.For(agent) is { } apps && _programStatus.CloseEndedTasks(ended, apps))
            {
                closed = true;
                CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
                ServerLog.Log($"activity: {Model.Id} closed status records of background tasks a subagent saw end ({agent} hook)");
            }
        }
        if (closed) NudgeActivity();
    }

    /// <summary>
    /// A subagent the agent's own report lists (its <c>background_tasks</c>, running or ended) is a subagent, whether or not
    /// this daemon saw its SubagentStart: its tool calls are not the terminal's turn. The hook may predate the plugin, or
    /// the SubagentStart a previous daemon heard before a live upgrade. Under <c>_activityLock</c>.
    /// </summary>
    private void AnnounceReportedSubagentsLocked(IReadOnlyList<ActivityClassifier.ReportedTask> tasks)
    {
        foreach (var t in tasks)
            if (t.Id is { Length: > 0 } id && ActivityClassifier.IsSubagentTask(t.Type)) _work.Announce(id);
    }

    // The ids of the tasks the agent's last background report said still run: the records it opened for them are
    // vouched for, and are not aged out (ProgramStatusSet.ExpireStaleWorking).
    private HashSet<string>? _runningTaskIds;

    /// <summary>
    /// The agent's Stop report, when its turn is over and the same Stop said background work still runs; null
    /// otherwise. Under <c>_activityLock</c>.
    /// </summary>
    private LifecycleReport? TurnEndedWithBackgroundLocked() =>
        _lifecycle is { State: ActivityClassifier.Idle, Source: StopHookSource } stop
        && _hasReportedBackground && _reportedBackground is { Any: true }
            ? stop
            : null;

    /// <summary>The lifecycle source of Claude Code's Stop hook (<c>bctl activity hook stop</c>).</summary>
    internal const string StopHookSource = "hook:Stop";

    /// <summary>The lifecycle source of Claude Code's Notification hook (its reminder that it sits idle, among others).</summary>
    internal const string NotificationHookSource = "hook:Notification";

    /// <summary>Applies <see cref="ActivityClassifier.HoldForBackground"/> with this process's report and grace. Under <c>_activityLock</c>.</summary>
    private ActivityClassifier.Verdict WithBackground(ActivityClassifier.Verdict verdict, DateTime utcNow)
    {
        if (_hasReportedBackground)
        {
            if (!verdict.Busy) _turnOverSinceReport = true;
            else if (_turnOverSinceReport)
            {
                _hasReportedBackground = false;
                _reportedBackground = null;
                _stopAccount = null;
            }
        }
        var held = HeldForBackgroundLocked(verdict, utcNow);
        if (held.InBackground && held.Background is { Any: true } work)
        {
            _heldFor = work;
            _heldAt = utcNow;
        }
        else if (verdict.Busy)
        {
            // The agent woke: the grace was for exactly this, and is spent.
            _heldFor = null;
        }
        return held;
    }

    /// <summary>What <see cref="WithBackground"/> makes of a verdict, changing nothing. Under <c>_activityLock</c>.</summary>
    private ActivityClassifier.Verdict HeldForBackgroundLocked(ActivityClassifier.Verdict verdict, DateTime utcNow)
    {
        var inForce = _hasReportedBackground && !(verdict.Busy && _turnOverSinceReport);
        var reported = inForce ? _reportedBackground ?? new ActivityClassifier.BackgroundWork(0, 0, 0) : null;
        var ending = utcNow - _heldAt < ActivityClassifier.BackgroundEndGrace ? _heldFor : null;
        return ActivityClassifier.HoldForBackground(verdict, reported, ending);
    }

    /// <summary>
    /// The question the daemon itself holds open on the terminal (a surface or notice wait, still unanswered), if any. A wait
    /// whose question has been answered, withdrawn or closed is not here at all (<see cref="SettleUserWait"/>), however long
    /// its long-poll lingers. Under <c>_activityLock</c>.
    /// </summary>
    private (bool Open, string? Evidence) UserWaitLocked(DateTime utcNow)
    {
        if (_userWaits.Count > 0) return (true, _userWaits[^1].Evidence);
        // A wait the donor held open at a live upgrade counts until its question is settled, its caller's
        // long-poll comes back here, or the hold runs out — never longer than a reconnect could take.
        for (var i = _handedWaits.Count - 1; i >= 0; i--)
            if (utcNow < _handedWaits[i].Until) return (true, _handedWaits[i].Wait.Evidence);
        return _userWaitLapsed is { } lapsed && utcNow - lapsed.At < UserWaitGrace ? (true, lapsed.Wait.Evidence) : (false, null);
    }

    /// <summary>
    /// The program's own word: its program-status records (OSC 7501 and the aliases) and an RPC report, the newest statement
    /// winning — the precedence is written once, in <see cref="ProgramStatusActivity"/>. Its verdict, or null with the
    /// agent's lifecycle report when that is newer than any other statement and decides with the screen, or neither: then
    /// the screen decides alone. Under <c>_activityLock</c>.
    /// </summary>
    /// <param name="settle">Drop the statements the program has printed past, as a reading does; false: only leave them out.</param>
    private (ActivityClassifier.Verdict? Verdict, LifecycleReport? Lifecycle, string Source) SpokenLocked(DateTime? last, bool settle = true)
    {
        if (settle && last is { } l0) ExpireLegacyStateLocked(l0);
        var records = _programStatus.Snapshot;
        if (!settle && last is { } l1) records = [.. records.Where(v => !IsPrintedPastLegacyLocked(v.Record, l1))];
        var spoken = ProgramStatusActivity.Decide(records, last, ReportGrace);
        var source = "osc";
        // The agent's turn is over (its Stop hook) and it reported work still running behind it: a `working` its
        // program says over OSC 7501 after that is the background work, not a new turn — Claude Code keeps its own
        // records at working while a subagent runs. A new turn reports itself (UserPromptSubmit, PreToolUse), which
        // replaces the Stop. So the program's word is read as the turn at rest, and the hold below makes it
        // "working · background", which tells the user nothing is being done for them right now.
        // It decides as the Stop itself would (AgentLifecycle's idle), not through the screen: a draft the user has
        // typed and not sent is input, and must not read as a turn starting.
        var turnAtRest = false;
        if (spoken is { Verdict.State: ActivityClassifier.Working } busy && TurnEndedWithBackgroundLocked() is { } stop)
        {
            spoken = (new ActivityClassifier.Verdict(ActivityClassifier.Idle, stop.Evidence, Marked: true,
                Source: stop.Source, ReportedAt: stop.At), busy.At);
            turnAtRest = true;
        }
        if (_reported is { } r)
        {
            if (last is { } l && PrintedPastLocked(r.At, l)) { if (settle) _reported = null; }
            else if (spoken is null || r.At >= spoken.Value.At) { spoken = (new ActivityClassifier.Verdict(r.State, r.Evidence), r.At); source = "report"; turnAtRest = false; }
        }
        if (_lifecycle is { } lc && (spoken is null || lc.At >= spoken.Value.At)) return (null, lc, "");
        if (spoken is not { } said) return (null, null, "");
        // The program's own statement (OSC 7501 and its aliases) is stamped as such: it is the agent saying
        // where it is, not a reading of its screen, so what acts on "at its prompt" may trust it as it trusts
        // a lifecycle hook (ActivityClassifier.IsOwnWord) — agy has no prompt rules and says so this way.
        var own = source == "osc" && !turnAtRest ? said.Verdict with { Source = ActivityClassifier.OwnWordOsc, ReportedAt = said.At } : said.Verdict;
        return (own, null, turnAtRest ? StopHookSource + "+background" : source);
    }

    private (ActivityClassifier.Verdict Verdict, string Source) LifecycleVerdictLocked(LifecycleReport lifecycle,
        ActivityClassifier.Verdict screen, TimeSpan? sinceOutput, DateTime utcNow) =>
        AgentLifecycle.Decide(lifecycle, screen, sinceOutput, InputCount != lifecycle.InputMark, AnswersReadLocked > lifecycle.AnswerMark, utcNow);

    /// <summary>
    /// What this process is doing right now (see <see cref="ActivityClassifier"/>), or null once it
    /// has exited. A pipes process (a /claude chat) has no screen to read and reports unknown: its
    /// own protocol says when it wants input, and the chat surface already shows that.
    /// </summary>
    internal ActivityClassifier.Verdict? CurrentActivity(DateTime utcNow) => CurrentActivity(utcNow, out _);

    /// <param name="changes">How often the state in force has changed, this verdict's included: two readings with the same
    /// count saw the same state with no other between them (<see cref="ActivityWait"/>).</param>
    /// <inheritdoc cref="CurrentActivity(DateTime)"/>
    internal ActivityClassifier.Verdict? CurrentActivity(DateTime utcNow, out ActivityChanges changes)
    {
        // Also when its own word decides below: whether an agent runs in it decides where it is listed (StaysOn).
        if (StartedToStayOn && Model.State != ProcessModelState.Exited) EffectiveProgram(utcNow);
        long reading;
        lock (_activityLock)
        {
            changes = _activityChanges;
            if (Model.State == ProcessModelState.Exited) return null;
            // A read-only terminal whose feeder is done is over in every sense but its screen, which stays
            // for the user to read until they close it: idle, saying why.
            if (Feed is { IsEnded: true }) return FeedOverLocked(out changes);
            _handedWaits.RemoveAll(h => utcNow >= h.Until);
            if (_programStatus.ExpireStaleWorking(utcNow, ProgramStatusSet.StaleWorkingAge, _runningTaskIds))
                ServerLog.Log($"activity: {Model.Id} expired working status records older than {ProgramStatusSet.StaleWorkingAge.TotalHours:0}h");
            if (!_pump.HasScreen || IsService || SpokenLocked(_pump.LastOutputAt).Verdict is not null)
                return DecidedLocked(ActivityClassifier.Verdict.UnknownVerdict, utcNow, out changes);
            reading = ++_screenReadings;
        }

        // Lock order: the pump's lock is held while it feeds the emulator, and the emulator's OSC
        // callback (OnOsc) takes _activityLock. Reading the screen tail UNDER _activityLock here
        // takes the two in the opposite order and deadlocks the reader against the poller, so the
        // tail is read between two short critical sections, never inside one.
        var ticks = _pump.LastOutputAt?.Ticks ?? 0;
        var program = EffectiveProgram(utcNow);
        bool stale;
        long answers;
        lock (_activityLock) (stale, answers) = (ticks != _activityForTicks || program != _activityForProgram, AnswersReadLocked);

        ActivityClassifier.Verdict? computed = null;
        if (stale)
        {
            Interlocked.Increment(ref s_screenReads);
            var (tail, cursorLine) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
            computed = MatchPrompt(program, tail, cursorLine);
        }

        lock (_activityLock)
        {
            var match = _activityMatch;
            // A reading that began later may have finished first: its match stands, and this older one is dropped.
            if (computed is not null && reading > _activityMatchReading)
            {
                _activityMatch = match = computed;
                _activityForTicks = ticks;
                _activityForProgram = program;
                _activityMatchReading = reading;
                _activityMatchAnswers = answers;
            }
            return DecidedLocked(match, utcNow, out changes);
        }
    }

    // Screen readings begun, and the one whose match is in force with the count of answering keys when it began.
    private long _screenReadings;
    private long _activityMatchReading;
    private long _activityMatchAnswers;
    // When the newest verdict was handed out, by its reader's clock.
    private DateTime _decidedAt = DateTime.MinValue;

    /// <summary>How far a reader's clock may be behind the newest verdict's and still be an older reading, not a clock set back.</summary>
    private static readonly TimeSpan SlowReading = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The verdict of one reading, from what has been said by NOW and the screen as <paramref name="match"/> gives it. Reading a
    /// screen takes time: decided from the statements at its start, a slow reading recorded a state that was already over, and
    /// the next one its end — a turn that never was. Under <c>_activityLock</c>.
    /// </summary>
    private ActivityClassifier.Verdict DecidedLocked(ActivityClassifier.Verdict match, DateTime utcNow, out ActivityChanges changes)
    {
        if (Feed is { IsEnded: true }) return FeedOverLocked(out changes);
        if (utcNow < _decidedAt && _decidedAt - utcNow < SlowReading) utcNow = _decidedAt;
        else _decidedAt = utcNow;
        var last = _pump.LastOutputAt;
        var (verdict, lifecycle, source) = SpokenLocked(last);
        if (verdict is null)
        {
            var sinceOutput = last is null ? (TimeSpan?)null : utcNow - last.Value;
            verdict = match;
            if (_pump.HasScreen && !IsService)
            {
                // The screen's own verdict is what holds a prompt or an idle through its repaints; the
                // background hold goes on top, so an idle footer's ticking timers do not unsettle it.
                verdict = _lastClassified = ActivityClassifier.Decide(match, sinceOutput, _lastClassified);
                source = "screen";
            }
            if (lifecycle is not null) (verdict, source) = LifecycleVerdictLocked(lifecycle, verdict, sinceOutput, utcNow);
            else if (!_pump.HasScreen) return HandedLocked(OverUserWaitLocked(verdict, utcNow), out changes);
        }
        verdict = OverUserWaitLocked(WithBackground(verdict, utcNow), utcNow);
        LogTransitionLocked(verdict, source);
        var before = _asks;
        verdict = HandedLocked(verdict, out changes);
        CardOverLocked(utcNow, before);
        return verdict;
    }

    /// <summary>The feeder said it is done: a statement, though it is recorded by whoever looks first.</summary>
    private ActivityClassifier.Verdict FeedOverLocked(out ActivityChanges changes) =>
        HandedLocked(new ActivityClassifier.Verdict(ActivityClassifier.Idle, FeedEndedEvidence), out changes, stated: true);

    /// <summary>
    /// A question the daemon itself holds open is laid over the rest of the verdict, last (<see cref="ActivityClassifier.OverUserWait"/>):
    /// needs-input, with any background work the agent has running named beside it. Under <c>_activityLock</c>.
    /// </summary>
    private ActivityClassifier.Verdict OverUserWaitLocked(ActivityClassifier.Verdict verdict, DateTime utcNow) =>
        UserWaitLocked(utcNow) is { Open: true } wait ? ActivityClassifier.OverUserWait(verdict, wait.Evidence) : verdict;

    public ManagedProcess(ProcessModel model, IPtyConnection connection,
        Action<string, string, int>? onExited, bool hasScreen = true)
        : this(model, connection, onExited,
            // With a screen, the ring is a hand-off buffer and a fallback — attach paints the
            // emulator instead, so ProcessMaxBytes suffices. WITHOUT one (a pipes process
            // speaking a line protocol) the ring IS the reattach mechanism and its bytes ARE the
            // transcript, so it gets the same replay budget a ManagedSession ring has.
            hasScreen ? DetachBufferLimits.ProcessMaxBytes : DetachBufferLimits.MaxBytes,
            hasScreen ? DetachBufferLimits.ProcessMaxChunks : DetachBufferLimits.MaxChunks,
            hasScreen)
    {
    }

    /// <summary>Test seam: lets a test drive overflow without an MB-scale fixture.</summary>
    internal ManagedProcess(ProcessModel model, IPtyConnection connection,
        Action<string, string, int>? onExited, long detachBufferMaxBytes, int detachBufferMaxChunks,
        bool hasScreen = true)
    {
        Model = model;
        _connection = connection;
        _drain = new ExitDrain(TimeProvider.System, MayFlood(connection));
        _onExited = onExited;
        if (OperatingSystem.IsLinux() && connection is LiveUpgrade.AdoptedPtyConnection adopted)
        {
            StoppedProbe = _ => JobControlParent.IsStopped(adopted);
            ResumeSignal = _ => JobControlParent.Resume(adopted);
        }
        var id = model.Id;
        _pump = new PtyOutputPump($"Process {id}", hasScreen, model.Cols, model.Rows,
            detachBufferMaxBytes, detachBufferMaxChunks,
            new OutputNotificationFrame("process.output", "processId", id));

        _connection.ProcessExited += OnProcessExited;
        // Which secrets it starts with (SPEC §5.5/§8.2): names only, for the key badge and the
        // "still running with the old value" list. Forgotten on exit and dispose.
        // A read-only terminal has no environment, so it holds no secret.
        // An agent's terminal says which it was not given, so a missing variable has a reason on the tile.
        // A command's terminal in the PowerShell runspace has the runspace's environment, `auto` secrets included.
        var agent = connection is not CommandTerminal && Secrets.AgentStart.Agent(model.Command, model.Args) is not null;
        SecretNames = hasScreen && connection is not FeedConnection ? Secrets.SecretUsage.AutoNamesNow(agent: agent) : [];
        SecretsWithheld = agent && hasScreen && connection is not FeedConnection ? Secrets.SecretUsage.WithheldNamesNow() : [];
        Secrets.SecretUsage.Process.Track(id, SecretNames, new DateTimeOffset(DateTime.SpecifyKind(model.StartedAt, DateTimeKind.Utc)));
        if (hasScreen && connection is not FeedConnection) Unread = new UnreadTyping();
        if (hasScreen)
        {
            _pump.OscObserver = OnOsc;
            _pump.BellObserver = OnBell;
            _pump.ResetObserver = OnFullReset;
            // A read-only terminal has no program that reads.
            if (connection is not FeedConnection)
                _pump.Answer = (_answers = new TerminalAnswerWriter($"Process {id}", bytes =>
                {
                    if (Model.State == ProcessModelState.Exited) return;
                    lock (_inputWriteLock) WriteLocked(bytes, typist: null);
                })).Write;
            // Nested alternate screens stack only for genuine nesting, which needs to know who is
            // drawing (Terminal.AltScreenStack.cs); null where that cannot be known.
            _pump.ScreenOwners = _foreground = PtyScreenOwners.For(connection);
        }
        else
        {
            // A pipes process may be a /claude chat: it gets a turn count (B11). A PTY never does,
            // and never constructs the line assembler either.
            _turns = new AgentTurnState();
            _turnSink = SendTurn;
        }
    }

    // ── Agent turns (B11): pipes processes only ─────────────────────────────────────────────

    private readonly AgentTurnState? _turns;

    /// <summary>
    /// Told when a pipes process's turn ends (B11), on the turn drainer's thread — it must only start work, never
    /// wait. What a <c>/claude</c> chat's place re-reads on (ProcessRpcHandler.ChatPlace).
    /// </summary>
    internal Action<ManagedProcess>? TurnEnded { get; set; }
    private readonly Action<AgentTurnAnnouncement>? _turnSink;
    /// <summary>Built by the read loop once a turnStart has asked for it; touched only there.</summary>
    private ResultLineAssembler? _assembler;
    private int _turnTrackingRequested;
    /// <summary>Whether the last chunk read ended a line (read loop only), so tracking starts clean.</summary>
    private bool _atLineStart = true;
    private readonly object _turnChainLock = new();
    private Task _turnChain = Task.CompletedTask;
    private bool _turnChainClosed;

    /// <summary>The daemon's count of this pipes process's turns, or null for a PTY.</summary>
    internal AgentTurnState? Turns => _turns;

    /// <summary>Test seam: the per-process process.turn chain's tail, to await delivery.</summary>
    internal Task TurnChainForTest { get { lock (_turnChainLock) return _turnChain; } }

    /// <summary>
    /// <c>process.input {turnStart: true}</c> (B11). Never refused: every prompt reaches stdin.
    /// For a pipes process the start is marked pending under the turn state's lock, the bytes are
    /// written OUTSIDE it — a blocked stdin write must never hold the lock the read loop needs to
    /// end a turn — and the outcome is committed after. On a PTY the flag means nothing and the
    /// turn state is never touched.
    /// <para>Throws as <see cref="WriteInput"/> does, plus <see cref="InputDeliveryUncertainException"/>
    /// when the write or flush threw: some bytes may have reached the agent, and it is never retried.</para>
    /// </summary>
    /// <param name="recorded">The prompt is in the record already, as the user typed it (<see cref="RecordPrompt"/>).</param>
    public void WriteTurnStart(string base64Data, bool recorded = false)
    {
        if (_turns is null)
        {
            WriteInput(base64Data);
            return;
        }

        // Before the write, so the read loop is assembling lines by the time an answer can exist.
        Volatile.Write(ref _turnTrackingRequested, 1);
        var overlapped = _turns.PrepareTurnStart();
        // After the start was marked, as TryBeginRest looks for the mark after its flag: one of the two sees the other.
        if (IsResting)
        {
            _turns.AbortTurnStart();
            throw new ChatRestingException();
        }

        byte[] bytes;
        try
        {
            bytes = DecodeInput(base64Data);
        }
        catch
        {
            // Before any byte reached the pipe: nothing began.
            _turns.AbortTurnStart();
            throw;
        }

        if (!recorded)
        {
            PromptTaken?.Invoke(bytes, overlapped);
            if (ClaudeTerminalToChat.PromptIn(bytes) is { } prompt) RecordPrompt(prompt);
        }
        var said = ReportedNow();
        try
        {
            WriteBytes(bytes, out _);
        }
        catch (Exception ex)
        {
            _turns.TurnStartDeliveryUncertain(Model.State == ProcessModelState.Exited, _turnSink);
            throw new InputDeliveryUncertainException(ex);
        }

        _turns.CommitTurnStart(overlapped, _turnSink);
        // A prompt is an answer to whatever the program had asked.
        SettleReported(said.Reported, said.Records, answered: true, unreadSince: null);
    }

    /// <summary>
    /// A prompt of the user's goes into the chat's record, ahead of its answer. Claude's CLI does not repeat what it was told, so a
    /// window that opened the chat again had its answers and none of the user's words.
    /// </summary>
    internal void RecordPrompt(string text)
    {
        if (_turns is not null) Saved = _pump.AppendOwnLine(ClaudeTerminalToChat.PromptLine(text, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Completes when what the user said last in this chat, a prompt or an answer, is in its record on file; faults when it could not
    /// be written. Nobody tells the user it was sent before this.
    /// </summary>
    internal Task Saved { get => Volatile.Read(ref _saved); private set => Volatile.Write(ref _saved, value); }
    private Task _saved = Task.CompletedTask;

    /// <summary>
    /// What the user answered Claude (<see cref="ClaudeTerminalToChat.AnswerIn"/>) goes into the record behind the question. Claude's
    /// CLI does not repeat it either.
    /// </summary>
    private void RecordAnswer(ReadOnlySpan<byte> input)
    {
        if (ClaudeTerminalToChat.AnswerIn(input, DateTimeOffset.UtcNow) is { } line) Saved = _pump.AppendOwnLine(line);
    }

    /// <summary>
    /// Feeds one chunk to the line assembler (read loop, after the ring append, outside its lock).
    /// </summary>
    private void FeedTurnLines(ReadOnlySpan<byte> chunk, long seq)
    {
        if (_turns is null || chunk.IsEmpty) return;
        var assembler = _assembler;
        if (assembler is null)
        {
            if (Volatile.Read(ref _turnTrackingRequested) == 0)
            {
                _atLineStart = chunk[^1] == (byte)'\n';
                return;
            }
            assembler = _assembler = new ResultLineAssembler(startMidStream: !_atLineStart);
        }
        var turns = _turns;
        var sink = _turnSink;
        assembler.Feed(chunk,
            outcome => turns.OnResult(outcome, seq, sink),
            () => turns.MarkUncertain(sink));
    }

    /// <summary>
    /// Sends a turn announcement to the process's holder on this process's own ordered chain
    /// (spec §3.7: one outbound chain per process for <c>process.turn</c>). Called by the turn
    /// state's drainer — outside its lock, in state-version order — and only APPENDS a link: the
    /// socket write runs on the chain, never on the caller. No holder: nothing is sent, and the next
    /// attach reports the state. Dropped once the process is disposed.
    /// </summary>
    private void SendTurn(AgentTurnAnnouncement a)
    {
        // The daemon's own listener (a /claude chat's prompt queue) hears every announcement, held or not.
        if (TurnObserved is { } observed)
        {
            try { observed(this, a); }
            catch (Exception ex) { ServerLog.Log($"Process {Id} turn observer failed: {ex.GetType().Name}"); }
        }
        // A turn's end is when what the agent did to its working tree is worth reading (a chat's place, §6.3).
        if (a.Kind == AgentTurnKinds.Ended && TurnEnded is { } ended)
        {
            try { ended(this); }
            catch (Exception ex) { ServerLog.Log($"Process {Id} turn-end hook failed: {ex.GetType().Name}"); }
        }
        var client = _pump.Client;
        if (client is null) return;

        var payload = a.State.ToWire(("processId", Id), ("kind", a.Kind));
        if (a.OutputSeq is { } outputSeq) payload["outputSeq"] = outputSeq;
        var line = JsonRpcProtocol.SerializeNotification("process.turn", payload);

        lock (_turnChainLock)
        {
            if (_turnChainClosed) return;
            _turnChain = _turnChain.ContinueWith(
                    async _ =>
                    {
                        try { await client.WriteLineAsync(line, CancellationToken.None).ConfigureAwait(false); }
                        catch (Exception ex) { ServerLog.Log($"Process {Id} process.turn not delivered: {ex.Message}"); }
                    },
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
                .Unwrap();
        }
    }

    /// <summary>
    /// Told each turn announcement of a pipes process, in state-version order and outside the turn state's lock,
    /// whether or not a client holds it (<see cref="ClaudeChatQueueAgent"/>). Must not block.
    /// </summary>
    internal Action<ManagedProcess, AgentTurnAnnouncement>? TurnObserved { get; set; }
    /// <summary>A client's prompt that every guard let through, just before its bytes go in, and whether a turn was running then.</summary>
    internal Action<byte[], bool>? PromptTaken { get; set; }

    /// <summary>
    /// Fed every chunk a pipes process writes, from the read loop, outside the ring's lock (a /claude chat's stream
    /// facts: its init, a permission prompt and its withdrawal). Set before reading starts. Must not block.
    /// </summary>
    internal ClaudeStreamWatcher? StreamWatcher { get; set; }

    /// <summary>
    /// Sends <paramref name="line"/> to <paramref name="holder"/> on this process's ordered notification chain — the
    /// one <c>process.turn</c> rides — so it keeps its place among this process's turn announcements. With
    /// <paramref name="aheadOfOutput"/> it also goes ahead of all output delivered from here on. The
    /// <paramref name="onlookers"/> (the other windows) are told in the same order, and nobody waits for them: one that does
    /// not read keeps neither the holder's notices nor its output back. Dropped once the process is disposed.
    /// </summary>
    internal void SendOrdered(string line, ServerClient? holder, IReadOnlyList<ServerClient> onlookers, bool aheadOfOutput = false)
    {
        lock (_turnChainLock)
        {
            if (_turnChainClosed) return;
            var holds = aheadOfOutput && holder is not null;
            if (holds) _pump.HoldForNotice();
            _turnChain = _turnChain.ContinueWith(
                    async _ =>
                    {
                        try
                        {
                            // Started here, so each client gets its lines in the chain's order, and bounded by its own write budget.
                            foreach (var client in onlookers) _ = SendNoticeAsync(client, line);
                            if (holder is not null) await SendNoticeAsync(holder, line).ConfigureAwait(false);
                        }
                        finally { if (holds) _pump.NoticeSent(); }
                    },
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
                .Unwrap();
        }
    }

    private async Task SendNoticeAsync(ServerClient client, string line)
    {
        try { await client.WriteLineAsync(line, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"Process {Id} notification not delivered: {ex.Message}"); }
    }

    // ── What the program says about itself, in-band (see OscSignals) ───────────────────────

    internal const int MaxPendingNotifications = 8;
    private readonly Queue<(string Title, string Body)> _notifications = new();
    private string? _status;
    private string? _title;
    private (string State, int? Percent)? _progress;
    private readonly Osc99Assembler _osc99 = new();
    private readonly UserVarMap _userVars = new();
    private System.Collections.Immutable.ImmutableList<ProcessBadge> _badges = System.Collections.Immutable.ImmutableList<ProcessBadge>.Empty;

    /// <summary>Test seam: feeds one OSC payload as the screen would.</summary>
    internal void OnOscForTest(string payload) => OnOsc(payload);

    /// <summary>
    /// Called from the screen feed, under the output lock: parse, record, return. Notifications queue
    /// (bounded; the oldest is dropped) for the publisher to deliver once, so a program that prints a
    /// thousand of them costs a queue of eight, never a thousand toasts and never a stalled read loop.
    /// A kitty notification sent in pieces is joined first (<see cref="Osc99Assembler"/>), and user
    /// variables are kept in a bounded map (<see cref="UserVarMap"/>) that rides the activity push.
    /// </summary>
    private void OnOsc(string payload)
    {
        if (OscSignals.ParseTitle(payload) is { } title)
        {
            lock (_activityLock) _title = title.Length == 0 ? null : title;
            return;
        }
        if (OscSignals.Parse(payload) is not { } signal) return;
        var (statusChanged, asks) = (false, false);
        lock (_activityLock)
        {
            switch (signal)
            {
                case OscSignals.Notify n:
                    (statusChanged, asks) = NotifiedLocked(n);
                    break;
                case OscSignals.NotifyPart part:
                    if (_osc99.Feed(part, DateTime.UtcNow) is { } joined) (statusChanged, asks) = NotifiedLocked(joined);
                    break;
                case OscSignals.UserVar v:
                    _userVars.Apply(v);
                    break;
                case OscSignals.CwdReport cwd:
                    // Read on the next activity push (ProcessRpcHandler.CurrentCwdOf), never resolved here: this runs
                    // under the output lock, and checking the path touches the disk.
                    // A shell's own report of a new directory is a visit for the smart cd (behind this lock: queued).
                    var moved = _reportedCwd?.Path != cwd.Path;
                    if (moved && (cwd.Host is not { Length: > 0 } reportHost || ProcessCwd.IsThisHost(reportHost)))
                        SmartCd.SmartCdEngine.Current?.NoteVisit(cwd.Path);
                    _reportedCwd = cwd;
                    _reportedCwdSeq++;
                    _reportedCwdAt = DateTime.UtcNow;
                    if (moved) FolderChanged?.Invoke();
                    break;
                case OscSignals.Progress p:
                    _progress = p.State == "clear" ? null : (p.State, p.Percent);
                    statusChanged = _programStatus.ApplyAlias(ProgramStatusActivity.FromConEmuProgress(p.State, p.Percent),
                        ProgramStatusProtocol.SourceOsc94, StatusClock.GetUtcNow().UtcDateTime, carriesProgress: true);
                    break;
                case OscSignals.State s:
                    // An alias of OSC 7501 (see ProgramStatusSet): the same records, the same precedence.
                    statusChanged = _programStatus.ApplyAlias(ProgramStatusActivity.FromBeagleState(s.Value, s.Evidence),
                        ProgramStatusProtocol.SourceBeagleState, StatusClock.GetUtcNow().UtcDateTime, carriesProgress: false);
                    // BeagleState is what the documented agent hooks print (Claude's, Codex's notify, Gemini's): a
                    // lifecycle statement, held until the next one rather than until the program next prints.
                    if (AgentLifecycle.StateOf(s.Value) is { } lifecycleState)
                    {
                        asks = lifecycleState == ActivityClassifier.NeedsInput && (_lastAsk is not null || CardAsksLocked(StatusClock.GetUtcNow().UtcDateTime));
                        ReportLifecycleLocked(lifecycleState, "hook:beagle-state", s.Evidence, DateTime.UtcNow);
                        statusChanged = true;
                    }
                    break;
                case OscSignals.Status st:
                    _status = st.Text.Length == 0 ? null : st.Text;
                    statusChanged = _programStatus.ApplyStatusAlias(st.Text, StatusClock.GetUtcNow().UtcDateTime);
                    break;
                case OscSignals.ProgramStatus { Parsed: ProgramStatusProtocol.Query }:
                    _askedForStatus = true;
                    ReplyToStatusQuery();
                    return;
                case OscSignals.ProgramStatus { Parsed: ProgramStatusProtocol.Report report }:
                    // In doubt it is another one: what was printed between the two is not known here.
                    asks = report.State == ProgramStatusProtocol.Blocked
                        && (_programStatus.Snapshot.Any(known => known.Record.State == ProgramStatusProtocol.Blocked)
                            || CardAsksLocked(StatusClock.GetUtcNow().UtcDateTime));
                    var saidAt = StatusClock.GetUtcNow().UtcDateTime;
                    // A clear leaves no record to ask.
                    var had = AppOf(_promptHold.All.Record ?? report.Id);
                    statusChanged = _programStatus.Apply(report, saidAt);
                    var app = report.State == ProgramStatusProtocol.Clear ? had : AppOf(report.Id) ?? report.App;
                    _promptHold.Reported(report, app, saidAt);
                    // A record with another app is a program's that the agent ran.
                    if (AgentStatusApps.IsWordOf(DetectedAgent, app)) AgentSpokeLocked();
                    if (report.State is ProgramStatusProtocol.Working or ProgramStatusProtocol.Done && AgentStatusApps.IsAgents(app)) _agentWorked = true;
                    // An agent without hooks says only by this that a turn began.
                    if (_lifecycle is null && report.State == ProgramStatusProtocol.Working && AgentStatusApps.IsAgents(app)) _promptHold.Prompted(saidAt);
                    break;
                case OscSignals.PromptStart:
                    statusChanged = _programStatus.DropTransient();
                    _promptHold.Gone();
                    Volatile.Write(ref _promptMark, Draft.LineSeq);
                    break;
            }
            if (statusChanged) CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime, asks: asks);
            if (signal is OscSignals.State) RememberAskLocked(asks);
        }
        // A changed record is pushed on an early tick (bounded by ActivityPublisher.MinNudgeSpacing, which is
        // also what rate-limits anything a record causes outside the terminal).
        if (statusChanged) NudgeActivity();
    }

    // The agent in this terminal has said what it is doing (OSC 7501, a hook, an RPC report), so its notifications and its
    // bell say nothing more about that. Of this run of the agent: the next one may be another agent. Under _activityLock.
    private bool _agentSpoke;
    // When anything was last written to the program. Under _activityLock.
    private DateTime? _inputAt;

    /// <summary>The agent reported its state itself, which outranks what was read from its notification or bell. Under _activityLock.</summary>
    private void AgentSpokeLocked()
    {
        _agentSpoke = true;
        _programStatus.ClearNotification();
    }

    private (bool Changed, bool Asks) NotifiedLocked(OscSignals.Notify n)
    {
        EnqueueNotificationLocked(n);
        return NeedsYouLocked(ProgramStatusProtocol.SourceNotification, n, StatusClock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// A notification or bell of an agent that does not report its state: it needs the user (<see cref="ProgramStatusSet.ApplyNotification"/>).
    /// Any other program's is only a notification. Under _activityLock.
    /// </summary>
    private (bool Changed, bool Asks) NeedsYouLocked(string source, OscSignals.Notify said, DateTime now)
    {
        if (_agentSpoke || IsReadOnly || IsService || DetectedAgent is not { } agent) return (false, false);
        var asks = _programStatus.Snapshot.Any(known => known.Record.State == ProgramStatusProtocol.Blocked) || CardAsksLocked(now);
        return (_programStatus.ApplyNotification(source, agent, said.Title, said.Body, now), asks);
    }

    /// <summary>The program rang the bell. Right after input it is the answer to a key that does nothing there, and asks nothing.</summary>
    private void OnBell()
    {
        lock (_activityLock)
        {
            var now = StatusClock.GetUtcNow().UtcDateTime;
            if (_inputAt is { } typed && now - typed <= ReportGrace) return;
            var (changed, asks) = NeedsYouLocked(ProgramStatusProtocol.SourceBell, new OscSignals.Notify("", ""), now);
            if (!changed) return;
            CountStatementLocked(now, asks: asks);
        }
        NudgeActivity();
    }

    // ── Program status (OSC 7501, ProgramStatus.cs) ──────────────────────────────────────

    private readonly ProgramStatusSet _programStatus = new();
    private readonly object _inputWriteLock = new();
    /// <summary>Feature-detection replies in flight at once; a program asking faster than they drain is not answered more.</summary>
    internal const int MaxPendingStatusReplies = 4;
    private int _pendingStatusReplies;

    /// <summary>
    /// <c>OSC 7501 ; ? ST</c>: writes <see cref="ProgramStatusProtocol.QueryReply"/> to the program's input. Off the
    /// read loop (this runs under the output lock, and a program not reading its stdin must never stall it), under
    /// the input write lock so it cannot land inside a user's keystrokes, and bounded.
    /// </summary>
    private void ReplyToStatusQuery()
    {
        if (IsReadOnly || Model.State == ProcessModelState.Exited) return;
        if (Interlocked.Increment(ref _pendingStatusReplies) > MaxPendingStatusReplies)
        {
            Interlocked.Decrement(ref _pendingStatusReplies);
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                var bytes = Encoding.ASCII.GetBytes(ProgramStatusProtocol.QueryReply);
                lock (_inputWriteLock) WriteLocked(bytes, typist: null);
            }
            catch (Exception ex) { ServerLog.Log($"Process {Model.Id} program-status reply failed: {ex.GetType().Name}"); }
            finally { Interlocked.Decrement(ref _pendingStatusReplies); }
        });
    }

    /// <summary>RIS: every record goes (DECSTR and a screen switch never reach here).</summary>
    private void OnFullReset()
    {
        bool changed;
        lock (_activityLock)
        {
            changed = _programStatus.Reset();
            if (changed) CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
        if (changed) NudgeActivity();
    }

    /// <summary>A record that ends when answered also ends when the program prints after it (<see cref="ProgramStatusProtocol.EndsWhenAnswered"/>). Under _activityLock.</summary>
    private void ExpireLegacyStateLocked(DateTime lastOutputAt) =>
        _programStatus.RemoveWhere(r => IsPrintedPastLegacyLocked(r, lastOutputAt));

    private bool IsPrintedPastLegacyLocked(ProgramStatusRecord r, DateTime lastOutputAt) =>
        ProgramStatusProtocol.EndsWhenAnswered(r.Source) && PrintedPastLocked(r.UpdatedAt, lastOutputAt);

    /// <summary>The program's status records, root first, with inherited apps; empty when none.</summary>
    internal IReadOnlyList<ProgramStatusView> ProgramStatus
    {
        get { lock (_activityLock) return _programStatus.Snapshot; }
    }

    private void NudgeActivity()
    {
        try { ActivityNudge?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} activity nudge failed: {ex.GetType().Name}"); }
    }

    private void EnqueueNotificationLocked(OscSignals.Notify n)
    {
        if (_notifications.Count >= MaxPendingNotifications) _notifications.Dequeue();
        _notifications.Enqueue((n.Title, n.Body));
    }

    /// <summary>Records a notification raised over RPC (the same queue the OSC path feeds).</summary>
    internal void Notify(string title, string body)
    {
        lock (_activityLock)
            EnqueueNotificationLocked(new OscSignals.Notify(
                OscSignals.Clean(title, OscSignals.MaxTitleChars), OscSignals.Clean(body, OscSignals.MaxTextChars)));
    }

    /// <summary>Sets the status line and progress over RPC. A null <paramref name="status"/> leaves it; empty clears.</summary>
    internal void SetSurface(string? status, string? progressState, int? percent)
    {
        lock (_activityLock)
        {
            if (status is not null) _status = status.Length == 0 ? null : OscSignals.Clean(status, OscSignals.MaxTextChars);
            if (progressState is not null)
                _progress = progressState == "clear" ? null : (progressState, percent is { } p ? Math.Clamp(p, 0, 100) : null);
        }
    }

    /// <param name="Title">
    /// The window title the program set (OSC 0/2), activity glyph removed — Claude Code titles its
    /// terminal with what the session is about. Null when it set none.
    /// </param>
    /// <param name="UserVars">
    /// The user variables the program set (OSC 1337 SetUserVar), bounded and sanitized; null when none.
    /// An immutable snapshot replaced only on change, so two surfaces of an unchanged map are equal.
    /// </param>
    /// <param name="Badges">
    /// The status badges the program set over RPC (<see cref="ProcessBadges"/>); null when none. An
    /// immutable list replaced only on change, so two surfaces of unchanged badges are equal.
    /// </param>
    /// <param name="ProgramStatus">
    /// The program's status records (OSC 7501 and its aliases, <see cref="ProgramStatusSet"/>); null when none.
    /// Immutable and replaced only on change, so two surfaces of unchanged records are equal.
    /// </param>
    /// <param name="Inferred">A model's guess from the screen (<see cref="StateSummary.ScreenStateSummarizer"/>), only while
    /// nothing the program said is newer: its own word always wins.</param>
    internal sealed record Surface(string? Status, string? ProgressState, int? Progress, string? Title = null,
        IReadOnlyDictionary<string, string>? UserVars = null, IReadOnlyList<ProcessBadge>? Badges = null,
        IReadOnlyList<ProgramStatusView>? ProgramStatus = null, StateSummary.InferredStatus? Inferred = null);

    /// <summary>The program's own status line, progress, title, user variables and badges, as last stated.</summary>
    internal Surface CurrentSurface()
    {
        lock (_activityLock)
            return new Surface(_status, _progress?.State, _progress?.Percent, _title, _userVars.Snapshot,
                _badges.IsEmpty ? null : _badges, _programStatus.Count == 0 ? null : _programStatus.Snapshot,
                CurrentInferredLocked());
    }

    // The summarizer's last guess (StateSummary), and AnswersRead before its screen was read. Kept until replaced; shown
    // only while it is the newest word.
    private (StateSummary.InferredStatus Guess, long Answers)? _inferred;

    /// <summary>
    /// When the program last said what it is doing — its newest program-status record, RPC report or lifecycle hook —
    /// or null when it never has. What the summarizer measures "missing or stale" by, and what hides a guess.
    /// </summary>
    internal DateTime? OwnWordAt
    {
        get { lock (_activityLock) return OwnWordAtLocked(); }
    }

    private DateTime? OwnWordAtLocked()
    {
        DateTime? at = null;
        static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
        foreach (var v in _programStatus.Snapshot) at = Max(at, v.Record.UpdatedAt);
        at = Max(at, _reported?.At);
        at = Max(at, _lifecycle?.At);
        return at;
    }

    /// <summary>
    /// The guess, while nothing the program said is newer than the screen it was made from. A guessed question also ends
    /// with a key that can answer it, whether that came before the model's answer or after.
    /// </summary>
    private StateSummary.InferredStatus? CurrentInferredLocked() =>
        IsService || _inferred is not var (guess, answers) || OwnWordAtLocked() is { } said && guess.At <= said
            || guess.State == StateSummary.InferredStatus.NeedsInput && AnswersReadLocked > answers ? null : guess;

    /// <summary>
    /// The program that spoke has ended and another copy of it runs in this terminal (tman starts a service again): nothing said
    /// up to then holds.
    /// </summary>
    internal void ForgetSaidUntil(DateTime until)
    {
        lock (_activityLock)
        {
            var changed = _programStatus.RemoveWhere(r => r.UpdatedAt <= until);
            if (_reported is { } said && said.At <= until) (_reported, changed) = (null, true);
            if (_lifecycle is { } report && report.At <= until) (_lifecycle, changed) = (null, true);
            if (!changed) return;
        }
        NudgeActivity();
    }

    /// <summary>Takes a guess for this terminal. False (and nothing kept) once it has exited.</summary>
    /// <param name="guess">What the model made of the screen.</param>
    /// <param name="answers"><see cref="AnswersRead"/> as it was before that screen was read.</param>
    internal bool SetInferredStatus(StateSummary.InferredStatus guess, long answers)
    {
        if (Model.State == ProcessModelState.Exited) return false;
        lock (_activityLock) _inferred = (guess, answers);
        NudgeActivity();
        return true;
    }

    /// <summary>Whether this terminal has a screen the summarizer can read (a PTY; not a pipe, not a read-only feed).</summary>
    internal bool HasScreenForSummary => _pump.HasScreen && !IsReadOnly;

    /// <summary>The visible screen's last <paramref name="lines"/> rows as text, or null; unredacted — the caller redacts.</summary>
    internal string? ScreenTextForSummary(int lines) =>
        _pump.HasScreen ? _pump.TryScreenTailAndCursor(lines, StateSummary.ScreenRedactor.MaxChars * 2).Tail : null;

    /// <summary>The same with each line whole that the terminal wrapped, so that a secret in it can be told; unredacted too.</summary>
    internal string? ScreenLinesUnwrapped(int lines) => _pump.TryScreenTail(lines, StateSummary.ScreenRedactor.MaxChars * 2, joinWrapped: true);

    /// <summary>The status badges the program set, in order; empty when none.</summary>
    internal IReadOnlyList<ProcessBadge> Badges
    {
        get { lock (_activityLock) return _badges; }
    }

    /// <summary>
    /// Applies a badge change (<see cref="ProcessBadges.Apply"/>) under the activity lock: all of it, or —
    /// when it would exceed the bound — none of it and the reason. The caller has proved the request is
    /// this process's own.
    /// </summary>
    internal string? ApplyBadges(ProcessBadges.Change change)
    {
        lock (_activityLock)
        {
            var (next, error) = ProcessBadges.Apply(_badges, change);
            if (error is null) _badges = next;
            return error;
        }
    }

    /// <summary>The badge the user may press under <paramref name="key"/>, or null.</summary>
    internal ProcessBadge? BadgeOf(string key)
    {
        lock (_activityLock) return _badges.Find(b => b.Key == key);
    }

    /// <summary>The user variables the program set; null when none. See <see cref="UserVarMap"/>.</summary>
    internal IReadOnlyDictionary<string, string>? UserVars()
    {
        lock (_activityLock) return _userVars.Snapshot;
    }

    /// <summary>How many notifications are waiting to be taken (tests).</summary>
    internal int PendingNotificationCount { get { lock (_activityLock) return _notifications.Count; } }

    /// <summary>Notifications raised since the last call, oldest first. Each is returned exactly once.</summary>
    internal IReadOnlyList<(string Title, string Body)> TakeNotifications()
    {
        lock (_activityLock)
        {
            if (_notifications.Count == 0) return [];
            var list = _notifications.ToArray();
            _notifications.Clear();
            return list;
        }
    }

    /// <summary>A terminal (a PTY with a screen), as opposed to a pipes process speaking a line protocol.</summary>
    internal bool HasScreen => _pump.HasScreen;

    /// <summary>A full-screen program is in front (<see cref="PtyOutputPump.IsFullScreen"/>).</summary>
    internal bool IsFullScreen => _pump.IsFullScreen;

    /// <summary>The last few lines the terminal shows, for a card that is not showing the terminal.</summary>
    internal string? Preview() =>
        _pump.HasScreen ? _pump.TryScreenTail(PreviewLines, PreviewChars) : null;

    /// <summary>The whole visible screen at its real geometry, for a proportional miniature.</summary>
    internal ScreenViewport? PreviewScreen() =>
        _pump.HasScreen ? _pump.TryScreenViewport() : null;

    internal const int PreviewLines = 4;
    internal const int PreviewChars = 480;

    internal const string TranscriptKind = ChatRecord.ClaudeKind;

    /// <summary>The record the ring is mirrored into. Pipes processes only.</summary>
    private ChatRecord? _record;

    /// <summary>
    /// Mirrors every chunk this process emits into <paramref name="store"/> under its own id, as
    /// the same base64 lines the ring holds. A restarted daemon cannot reattach the process, but
    /// it can hand the stream back through <c>process.transcript</c>, which is what lets a
    /// /claude conversation be read after the CLI that produced it is gone.
    /// <paramref name="continued"/>: the same chat started again under its own id
    /// (docs/design/chat-threads.md §4.3). The file keeps what it holds, and mirroring starts only once
    /// <see cref="ContinuePipeTranscript"/> has put those same lines into the ring.
    /// </summary>
    internal void BindTranscriptPersistence(TranscriptStore store, TranscriptHeader header, bool continued = false)
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process persists its ring");
        var record = ChatRecord.OfClaude(store, Model.Id);
        if (continued) record.Continue(header, []);
        else record.Begin(header);
        _record = record;
        // Where this process's stream begins in the file, which may hold an earlier one's.
        if (_connection is PtyHost.HostPtyConnection) _streamMarked = record.MarkAsync(0);
        if (!continued) _pump.Stored = MirrorToTranscript;
    }

    /// <summary>Before the first read: this chat goes on from <paramref name="from"/>'s record (<see cref="ChatRecord.CarryAsync"/>).</summary>
    internal Task<string?> CarryRecordAsync(string from) => _record?.CarryAsync(from) ?? Task.FromResult<string?>(null);

    /// <summary>The first mark of this process's stream on its way into the transcript. Until it is there no crash note names the chat.</summary>
    private Task _streamMarked = Task.CompletedTask;

    /// <summary>
    /// One stored chunk into the transcript as a base64 line. Enqueue only — the store's writer
    /// does the I/O, so a slow disk never stalls the ring. Fed with what the RING kept, never the
    /// read buffer: the ring's copy has had the daemon's leased secrets replaced.
    /// </summary>
    private void MirrorToTranscript(ReadOnlySpan<byte> bytes, long? through, TaskCompletionSource? saved)
    {
        if (_record is { } record) record.AppendOutput(bytes, through, saved);
        else saved?.TrySetResult();
    }

    /// <summary>
    /// A <c>/claude</c> chat coming back from a terminal (D8): the conversation so far — the previous chat process's
    /// stream — goes into this process's ring and transcript ahead of anything its CLI writes, so an attach replays the
    /// whole chat from the top, as for any pipes chat. Before <see cref="AttachAndStartReading"/>; nothing a seeded
    /// chunk says reaches the turn count, the init reader or the queue's facts (only the read loop feeds those).
    /// </summary>
    internal void SeedPipeTranscript(IEnumerable<byte[]> chunks)
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process has a line-protocol transcript");
        if (_readTask is not null) throw new InvalidOperationException("Seed before the read loop starts");
        foreach (var chunk in chunks)
            if (chunk.Length > 0) _pump.Append(chunk, chunk.Length);
    }

    /// <summary>
    /// The seed of a chat started again under its own id: its transcript already holds these lines, so they go into the
    /// ring alone, and what the CLI writes from here is mirrored after them.
    /// </summary>
    internal void ContinuePipeTranscript(IEnumerable<byte[]> chunks)
    {
        SeedPipeTranscript(chunks);
        _pump.Stored = MirrorToTranscript;
    }

    /// <summary>
    /// The daemon ended this process, or is starting it again, to bring its conversation back later: its exit is not
    /// the end of the program, so its resume record stays (<see cref="ReportExitOnce"/>).
    /// </summary>
    internal bool KeepsResumeOnExit
    {
        get => Volatile.Read(ref _keepsResumeOnExit);
        set => Volatile.Write(ref _keepsResumeOnExit, value);
    }
    private bool _keepsResumeOnExit;

    /// <summary>The daemon is stopping this finished thread: no input goes in any more (docs/design/chat-threads.md §4.3).</summary>
    internal bool IsResting => Volatile.Read(ref _resting) == 1;
    private int _resting;

    /// <summary>Closes the chat's input, unless a turn runs or a prompt is being written.</summary>
    internal bool TryBeginRest()
    {
        Interlocked.Exchange(ref _resting, 1);
        if (_turns is not { RunningOrStarting: true }) return true;
        EndRest();
        return false;
    }

    internal void EndRest() => Interlocked.Exchange(ref _resting, 0);

    /// <summary>What the spawner added to a chat's environment, so it can be started again the same way. Never logged.</summary>
    internal IReadOnlyDictionary<string, string>? LaunchEnv { get; set; }

    private Action? _whenEnded;

    /// <summary>
    /// Calls <paramref name="ended"/> once, when the program has ended and its exit is reported, or now when that has already
    /// come (a program may end before whoever started it gets to ask). Not for a process this daemon only lets go of
    /// (<see cref="Dispose"/>): it stops, its program did not come to an end.
    /// </summary>
    internal void WhenEnded(Action ended)
    {
        Interlocked.Exchange(ref _whenEnded, ended);
        if (Volatile.Read(ref _exitReported) == 1) TellEnded();
    }

    private void TellEnded()
    {
        if (Interlocked.Exchange(ref _whenEnded, null) is { } ended && Volatile.Read(ref _disposed) == 0) ended();
    }

    /// <summary>Connects a reader to every chunk this process's ring stores (post-redaction). One at a time.</summary>
    internal void ObserveOutput(PtyOutputPump.StoredChunkSink sink) => _pump.Observed = sink;

    /// <summary>
    /// This terminal's OSC 7577 state (<see cref="ProgramResumeTracker"/>): PTY processes on a host that
    /// can verify owners only. Its record is forgotten when the user ends the terminal (the transcript
    /// deletes below, which every user-initiated end runs) or the terminal exits on its own
    /// (<see cref="ReportExitOnce"/>), and KEPT when the daemon lets it go (<see cref="Dispose"/>) —
    /// what a restart keeps is the record, never the process.
    /// </summary>
    private ProgramResumeTracker? _resume;

    /// <summary>Binds the tracker whose token this process was spawned with; its root is this process.</summary>
    internal void BindResume(ProgramResumeTracker tracker)
    {
        _resume = tracker;
        if (Model.Pid is { } pid) tracker.SetRoot(pid);
    }

    private ClaudeInitScanner? _claudeInit;
    // What BindClaudeResume was given, so a live upgrade can bind the same record on the next daemon.
    private string[]? _claudeArgv;
    private string? _claudeCwd;

    /// <summary>
    /// A <c>/claude</c> pipes chat's resume record, synthesised by the daemon: the CLI writes its
    /// conversation id in its first stream-json line (<c>system/init</c>), and the record is the same
    /// argv — stream-json protocol, the user's flags — with <c>--resume &lt;id&gt;</c>
    /// (<see cref="ClaudeResumeArgv"/>), in the directory it was started in. The chat restarts from it like
    /// every other surface restarts from its record. Lifecycle is the tracker's: forgotten when the user
    /// closes the chat, after a grace when the CLI exits on its own, kept when the daemon goes down.
    /// </summary>
    internal void BindClaudeResume(ProgramResumeTracker tracker, IReadOnlyList<string> spawnArgv, string? cwd)
    {
        _resume = tracker;
        var argv = spawnArgv.ToArray();
        _claudeArgv = argv;
        _claudeCwd = cwd;
        _claudeInit = new ClaudeInitScanner(id =>
        {
            if (ClaudeResumeArgv.Build(argv, id, keepPrint: true) is { } resume)
                tracker.Synthesize(new ResumeCommand(resume, cwd));
        });
    }

    /// <summary>The resume command this terminal's programs have recorded, or null: what names its conversation.</summary>
    internal ResumeCommand? CurrentResume => _resume?.Current;

    /// <summary>
    /// The conversation the daemon found for this terminal's agent, where no program reported one. Not kept where
    /// nothing is (no transcript store).
    /// </summary>
    internal void RecordResume(ResumeCommand command) => _resume?.Synthesize(command);

    /// <summary>The process that reported <see cref="CurrentResume"/> (verified by the tracker), or null when none did.</summary>
    internal ProcIdentity? CurrentResumeOwner => _resume?.CurrentOwner;

    /// <summary>What a program of this terminal reported of itself, with its pid, or null when none did.</summary>
    internal (int Pid, IReadOnlyList<string> Argv)? ReportedResume => _resume?.Reported;

    /// <summary>
    /// The name someone chose for this terminal (<c>process.rename</c>), or null. The first thing
    /// <see cref="TerminalNaming"/> reads; handed over in a live upgrade.
    /// </summary>
    internal string? GivenName
    {
        get => Volatile.Read(ref _givenName);
        set => Volatile.Write(ref _givenName, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }
    private string? _givenName;

    /// <summary>Test seam: the resume command this terminal's programs have recorded.</summary>
    internal ResumeCommand? ResumeCommandForTest => _resume?.Current;

    /// <summary>Drops the persisted stream — the user closed the chat, so there is nothing to come back to.</summary>
    internal void DeleteTranscript()
    {
        _resume?.Forget();
        _record?.Delete();
        _record = null;
    }

    /// <summary>
    /// <see cref="DeleteTranscript"/> that completes when the file is gone and throws if it could
    /// not be removed. The record is kept on failure, so a retry can still delete it.
    /// </summary>
    internal async Task DeleteTranscriptAsync(CancellationToken ct)
    {
        _resume?.Forget();
        if (_record is not { } record) return;
        await record.DeleteAsync(ct);
        _record = null;
    }

    /// <summary>
    /// Attaches a client and starts reading PTY output. Call once after creation.
    /// </summary>
    /// <param name="client">
    /// The initial holder, or null to start reading with nobody attached — used when the spawn
    /// reply could not be delivered, so the process must not be bound to a client that never
    /// learned its id. Output then buffers into the ring until someone attaches. Whoever has attached
    /// already (it is in the list before this) stays the holder, whatever is given here.
    /// </param>
    /// <param name="holdsSeed"><paramref name="client"/> already shows what the ring was seeded with.</param>
    public void AttachAndStartReading(ServerClient? client, bool holdsSeed = false)
    {
        _pump.BindInitial(client, holdsSeed);
        StartReading();
    }

    /// <summary>
    /// Makes <paramref name="client"/> the holder before it hears of this process, so that whatever it answers the reply with
    /// (an acknowledgement, a detach) finds it as the holder. Nothing is delivered before <see cref="StartReading"/>.
    /// Someone who found it in the list and took it already keeps it (<see cref="TellIfTaken"/>).
    /// </summary>
    public void HoldFor(ServerClient client) => _pump.HoldIfFree(client);

    /// <summary>
    /// The window has heard of this process by now. Someone else may have taken it before: it is told so now, as what it was
    /// told of a process it did not know yet went unheard.
    /// </summary>
    public void TellIfTaken(ServerClient client)
    {
        if (AttachedClientId is { } holder && holder != client.Id) TellDisplaced(client, holder);
    }

    /// <summary>It never heard of this process: nobody holds it, unless someone else has taken it since.</summary>
    public void NeverHeard(ServerClient client) => _pump.ReleaseIf(client);

    /// <summary>Starts reading for whoever holds it now. Call once.</summary>
    public void StartReading()
    {
        _readCts = new CancellationTokenSource();
        _pump.ReaderStops = _readCts.Token;
        // Indexed, with its pane and its owner: what its program asked meanwhile is answered now.
        ProcessTokens.Started(Model.Id);
        SettleEarlierExit();
        _readTask = ReadOutputAsync(_readCts.Token);
        if (_pump.HasScreen && Volatile.Read(ref _start) == StartOpen)
            _startCheck = StartClock.CreateTimer(CallbackGuard.ForTimer("terminal start check", m => ServerLog.Log(m), CheckStarted),
                null, ProgramNeverRan.Limit, Timeout.InfiniteTimeSpan);
    }

    // How the start turned out: the program's end or the check that it never ran, whichever comes first, for good.
    private const int StartOpen = 0, StartEnded = 1, StartNeverRan = 2;
    private int _start;
    // Calling a start failed, or freezing the terminal to hand it over: never both.
    private readonly Lock _startOrFreeze = new();
    private bool _startSuspect;
    private ITimer? _startCheck;

    /// <summary>The clock the start check goes by (tests).</summary>
    internal TimeProvider StartClock { get; set; } = TimeProvider.System;

    /// <summary>Whether the program was never started (<see cref="ProgramNeverRan.Is"/>); a seam for tests.</summary>
    internal Func<Porta.Pty.IPtyConnection, bool> NeverRanProbe { get; set; } = ProgramNeverRan.Is;

    /// <summary>It was ended because its program never started: its exit is no program's.</summary>
    internal bool NeverRan => Volatile.Read(ref _start) == StartNeverRan;

    /// <summary>
    /// <see cref="ProgramNeverRan.Limit"/> after the start, once, or twice when it looks stuck: a program that has not started by now is ended and reported as
    /// a failed start (tests/Statewalk/models/checked/start-never-ran.kdl). One that starts between the last look and the kill is
    /// ended too: it did not start in time, and that is what is said.
    /// </summary>
    private void CheckStarted()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _start) != StartOpen) return;
        if (IsFrozen)
        {
            // Being handed to another daemon, which does not judge it. If that is called off, this one does.
            _startCheck?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            return;
        }
        if (!NeverRanProbe(_connection)) return;
        // The job-control parent makes copies of itself as well when its program ends, for a moment: only one that is still
        // there a second later is a start that got stuck.
        if (!_startSuspect)
        {
            _startSuspect = true;
            _startCheck?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            return;
        }
        lock (_startOrFreeze)
        {
            if (IsFrozen)
            {
                _startCheck?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                return;
            }
            if (Interlocked.CompareExchange(ref _start, StartNeverRan, StartOpen) != StartOpen) return;
        }
        ServerLog.Log($"process {Id}: {CommandLog.Program(Model.Command)} (pid {Model.Pid}) never started; ending it");
        PtyTermination.Terminate(_connection, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
        // A process that waits for a drive in the kernel cannot be killed, and its end may never come. The terminal's does.
        OnExited(-1);
    }

    /// <summary>
    /// The read is about to start: a program that ended before anyone listened is ended now, and its output is still read
    /// (<see cref="ExitDrain"/>) as if it had ended later.
    /// </summary>
    private void SettleEarlierExit()
    {
        if (_exit.MissedExit(_connection) is { } missed) OnExited(missed);
    }

    /// <summary>
    /// Writes input. <paramref name="fromUser"/>: it came from the user's window, so it feeds the
    /// user's <see cref="Draft"/>; anything else (an agent, a typed message) can only end one.
    /// <paramref name="typist"/>: the terminal block of the window that typed it, which gets back what the program never
    /// read (<see cref="Unread"/>); null for anyone else.
    /// Null when all of it was written; otherwise what was not (<see cref="InputOutcome.ProgramStopped"/>).
    /// </summary>
    /// <param name="answers">The question this answers, when it is a window's automatic reply. Only the first reply to it is written.</param>
    /// <param name="meant">The only place it may be typed into (<see cref="TypingPlace"/>), for a key that waited. Asked again here,
    /// with the terminal's input held: what was in front, or asked, when the key was let through may be over.</param>
    /// <param name="fromDevice">The user typed it on a paired device: not a line of the window's, and still theirs (<see cref="PromptHold"/>).</param>
    internal InputOutcome? WriteInput(string base64Data, bool fromUser = false, string? typist = null, AnswerName? answers = null, string? meant = null, bool fromDevice = false)
    {
        if (answers is not { } name)
        {
            if (meant is null || typist is null) return WriteInputUnless(null, base64Data, fromUser, typist, fromDevice: fromDevice);
            long? began = null;
            while (true)
            {
                var outcome = WriteInputUnless(() => IsStillAt(meant, typist) ? null : InputOutcome.Refused(InputRefusalCodes.TypedElsewhere), base64Data, fromUser, typist, fromDevice: fromDevice);
                if (outcome is not { Reason: InputOutcome.DraftPresent }) return outcome;
                // Another input is under way, and what it leaves the program asking is known in a moment.
                // Counted from here: the wait for the terminal's input to be free is not part of it.
                began ??= System.Diagnostics.Stopwatch.GetTimestamp();
                var left = OtherInputWait - System.Diagnostics.Stopwatch.GetElapsedTime(began.Value);
                if (left <= TimeSpan.Zero || !SpinWait.SpinUntil(() => Volatile.Read(ref _inputsUnderWay) == 0, left))
                    return InputOutcome.Refused(InputRefusalCodes.TypedElsewhere);
            }
        }
        lock (_answeredQuestions)
        {
            if (!_answeredQuestions.Take(name)) return null;
        }
        if (_pump.ReplyTo(name) is not { } reply) return null; // the daemon has answered it (TerminalQuestions)
        if (reply != name.Text) base64Data = Convert.ToBase64String(Encoding.ASCII.GetBytes(reply));
        var written = false;
        try
        {
            var outcome = WriteInputUnless(null, base64Data, fromUser, typist, named: true);
            written = outcome is null;
            return outcome;
        }
        finally
        {
            if (!written) lock (_answeredQuestions) _answeredQuestions.GiveBack(name);
        }
    }

    /// <summary>How long a key that waited lets another input finish before its user is asked where it goes.</summary>
    internal TimeSpan OtherInputWait { get; set; } = TimeSpan.FromSeconds(1);

    private readonly AnsweredQuestions _answeredQuestions = new();

    /// <summary>The questions so far, and who has typed how many answering keys since the last one began (<see cref="TypingPlace"/>).</summary>
    private readonly Dictionary<string, long> _answeredBy = new(StringComparer.Ordinal);
    private long _asks, _answered;

    /// <param name="asked">Whether a question was in force before they were written; its program may have read them since.</param>
    private void ObserveKeys(ReadOnlySpan<byte> bytes, bool fromUser, string? typist, bool asked)
    {
        lock (_answeredBy)
        {
            var before = Draft.AnswerSeq;
            if (fromUser) Draft.ObserveUser(bytes);
            else Draft.ObserveOther(bytes);
            var answers = Draft.AnswerSeq - before;
            var own = typist is null ? 0 : _answeredBy.GetValueOrDefault(typist);
            // Nothing was asked, and it was not they who ended the last question: these are for the program that goes on.
            var towards = asked || _handedState == ActivityClassifier.NeedsInput || (own > 0 && own == _answered);
            _answered += answers;
            if (typist is null || answers == 0 || !towards) return;
            // Forgotten, a block's own keys count as another's: it is asked, and nothing goes astray.
            if (_answeredBy.Count >= TypedKeys.MaxTypists && !_answeredBy.ContainsKey(typist)) _answeredBy.Clear();
            _answeredBy[typist] = own + answers;
        }
    }

    /// <summary>
    /// The question <paramref name="typist"/> is typing at, another one once anybody else has answered it. It stays theirs when
    /// their own keys end it: they arrive in order, and the rest of a word belongs with its first letter. The count is mixed, or it
    /// would tell how long somebody's password was.
    /// </summary>
    private string AsksNow(string? typist)
    {
        lock (_answeredBy)
        {
            var asks = _handedState == ActivityClassifier.NeedsInput;
            if (typist is null) return asks ? "asks" : "runs";
            var own = _answeredBy.GetValueOrDefault(typist);
            return asks || (_asks > 0 && own > 0 && own == _answered) ? $"asks{HashCode.Combine(_asks, _answered - own):x}" : "runs";
        }
    }

    /// <summary>Inputs between their first byte and the <see cref="Draft"/> knowing of them.</summary>
    private int _inputsUnderWay;

    /// <summary>
    /// Writes the line unless <paramref name="refuse"/> says no. It is asked where nothing can be typed between its answer
    /// and the write, and not while another input is under way: what that one leaves in the terminal is not known yet.
    /// </summary>
    internal InputOutcome? WriteInputUnless(Func<InputOutcome?> refuse, string base64Data) => WriteInputUnless(refuse, base64Data, false, null);

    private InputOutcome? WriteInputUnless(Func<InputOutcome?>? refuse, string base64Data, bool fromUser, string? typist, bool named = false, bool fromDevice = false)
    {
        Interlocked.Increment(ref _inputsUnderWay);
        try { return WriteCounted(refuse, base64Data, fromUser, typist, named, fromDevice); }
        finally { Interlocked.Decrement(ref _inputsUnderWay); }
    }

    private InputOutcome? WriteCounted(Func<InputOutcome?>? refuse, string base64Data, bool fromUser, string? typist, bool named, bool fromDevice)
    {
        byte[] bytes;
        try { bytes = DecodeInput(base64Data); }
        catch (InvalidOperationException) when (typist is not null && Model.State == ProcessModelState.Exited)
        {
            RefuseTyping(typist, base64Data);
            throw;
        }
        if (!named) _pump.NoteTyped(bytes);
        // What was in force before the key: a question the program asks in reply to it is a new one, and stays.
        var (reported, records) = ReportedNow();
        var asked = HandedState == ActivityClassifier.NeedsInput;
        var at = StatusClock.GetUtcNow().UtcDateTime;
        if (WriteBytes(bytes, out var written, typist, refuse) is { } refused) return refused;
        // A key a stopped program never got answered nothing and cleared no line. Pressing it was still an act.
        if (written.Length < bytes.Length && _pump.HasScreen) Draft.ObserveThrownAway(fromUser);
        if (written.Length == 0 && bytes.Length > 0) return InputOutcome.Refused(InputOutcome.ProgramStopped);
        var partly = written.Length < bytes.Length ? new InputOutcome(true) { SignalKeysDropped = true } : null;
        bytes = written;
        // Before the keys are counted: counted first, a reading in between would see the question answered, then asked again.
        var waits = WaitsUnread();
        if (!_pump.HasScreen)
        {
            // No screen, so no keys to tell apart: whatever is written answers.
            SettleReported(reported, records, answered: true, waits ? at : null);
            return partly;
        }
        var (answers, interrupts, sent) = (Draft.AnswerSeq, Draft.InterruptSeq, Draft.SentSeq);
        if (!fromUser)
        {
            ObserveKeys(bytes, fromUser: false, typist, asked);
            if (Draft.InterruptSeq != interrupts) _pump.StopWaitingForBacklog();
            NoteTypedAtPrompt(byUser: fromDevice, answers, sent, asked);
            SettleReported(reported, records, Draft.AnswerSeq != answers, waits ? at : null);
            return partly;
        }
        var before = Draft.UserInputSeq;
        ObserveKeys(bytes, fromUser: true, typist, asked);
        if (Draft.InterruptSeq != interrupts) _pump.StopWaitingForBacklog();
        NoteTypedAtPrompt(byUser: true, answers, sent, asked);
        SettleReported(reported, records, Draft.AnswerSeq != answers, waits ? at : null);
        if (Draft.UserInputSeq == before || UserTyped is not { } typed) return partly;
        try { typed(this); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} user-typed observer failed: {ex.GetType().Name}"); }
        return partly;
    }

    private string? AppOf(string? record) => _programStatus.Snapshot.FirstOrDefault(v => (v.Record.Id ?? "") == (record ?? ""))?.EffectiveApp;

    private void NoteTypedAtPrompt(bool byUser, long answersBefore, long sentBefore, bool asked)
    {
        // The user's Esc, or a line they have only begun, is no prompt of theirs; anything of another's makes the next one not theirs.
        if (byUser ? Draft.SentSeq == sentBefore : Draft.AnswerSeq == answersBefore) return;
        lock (_activityLock)
            if (!InDialogLocked(asked)) _promptHold.Typed(byUser);
    }

    private ((string, string?, DateTime)? Reported, IReadOnlyList<ProgramStatusView> Records) ReportedNow()
    {
        lock (_activityLock) return (_reported, _programStatus.Snapshot);
    }

    /// <summary>
    /// Input reached the program. A key that can answer (<see cref="UserDraft.AnswerSeq"/>) ends what it had reported
    /// before that key: the RPC report, and a record of a sequence that nothing else ends (<see cref="ProgramStatusProtocol.EndsWhenAnswered"/>).
    /// An OSC 7501 record does not: the program that set it replaces it. Any other input — an arrow that moves the
    /// choice, a focus event, a terminal's reply — leaves the question asked, and so does the redraw it causes.
    /// </summary>
    /// <param name="unreadSince">When the input was written to a stopped program: it answers once the program runs again.</param>
    private void SettleReported((string, string?, DateTime)? reported, IReadOnlyList<ProgramStatusView> records, bool answered, DateTime? unreadSince)
    {
        lock (_activityLock)
        {
            _inputAt = StatusClock.GetUtcNow().UtcDateTime;
            if (!answered) { _movedAt = _inputAt; return; }
            // None unread any more: it was resumed since the write, and has the key.
            if (unreadSince is { } at && _unreadAnswers is { } unread) { _unreadAnswers = unread with { At = at }; return; }
            if (_reported == reported) _reported = null;
            _programStatus.RemoveWhere(rec => ProgramStatusProtocol.EndsWhenAnswered(rec.Source)
                && records.Any(had => ReferenceEquals(had.Record, rec)));
            CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>Whether what was just written waits in the terminal of a stopped program; if so, no key counted from now on is read.</summary>
    private bool WaitsUnread()
    {
        if (!UnderJobParent) return false;
        lock (_suspendLock)
        {
            if (Model.State == ProcessModelState.Exited || !StoppedProbe(_connection.Pid)) return false;
            lock (_activityLock) _unreadAnswers ??= (Draft.AnswerSeq, null);
        }
        RefreshSuspended();
        return true;
    }

    /// <summary>
    /// The program runs again, so what was typed at it while it was stopped counts as read: it answers what the program had
    /// stated by then. (One that empties its terminal's input as it resumes never sees the key, and nothing here can tell.)
    /// Under _activityLock.
    /// </summary>
    private void ReleaseUnreadLocked()
    {
        if (_unreadAnswers is not { } unread) return;
        _unreadAnswers = null;
        if (unread.At is not { } typed) return;
        if (_reported is { } said && said.At <= typed) _reported = null;
        _programStatus.RemoveWhere(rec => ProgramStatusProtocol.EndsWhenAnswered(rec.Source) && rec.UpdatedAt <= typed);
        CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// The user's unfinished line in this terminal, which a typed send waits for
    /// (<see cref="UserDraft"/>). Meaningful only for a process with a screen.
    /// </summary>
    internal UserDraft Draft { get; private set; } = new();

    /// <summary>
    /// The last question on this terminal's screen that a press answered (<c>process.answerPrompt</c>). Kept so that the same
    /// press from a second device is told so, and so that a question which stays up after its answer is not offered again.
    /// A live upgrade hands it over while its question has not left the screen.
    /// </summary>
    internal AnsweredPrompt? AnsweredPrompt { get => Volatile.Read(ref _answeredPrompt); set => Volatile.Write(ref _answeredPrompt, value); }
    private AnsweredPrompt? _answeredPrompt;

    /// <summary>
    /// The arrow a refused press left behind, while nothing shows that the program has read it. No press types anything until it
    /// is gone (<c>process.answerPrompt</c>); a press sets it, holding the terminal's lock for typed input, and
    /// <see cref="ForgetArrow"/> clears it. A live upgrade hands it over.
    /// </summary>
    internal UnseenArrow? UnseenArrow { get => Volatile.Read(ref _unseenArrow); set => Interlocked.Exchange(ref _unseenArrow, value); }
    private UnseenArrow? _unseenArrow;
    /// <summary>The program has read <paramref name="arrow"/>; one typed since stays.</summary>
    internal void ForgetArrow(UnseenArrow arrow) => Interlocked.CompareExchange(ref _unseenArrow, null, arrow);

    /// <summary>Test seam: a draft tracker on a fake clock.</summary>
    internal void UseDraftForTest(UserDraft draft) => Draft = draft;

    /// <summary>The checks that refuse an input before any byte reaches the program.</summary>
    private byte[] DecodeInput(string base64Data)
    {
        // A read-only terminal takes nothing, from anyone (TerminalInputWriter refuses it first).
        if (IsReadOnly) throw new ReadOnlyTerminalException();

        if (Model.State == ProcessModelState.Exited)
            throw new InvalidOperationException("Process has exited");

        try { return Convert.FromBase64String(base64Data); }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Invalid base64 input: {ex.Message}", nameof(base64Data));
        }
    }

    /// <param name="written">What of <paramref name="bytes"/> is for the program: a stopped one gets no signal keys.</param>
    private InputOutcome? WriteBytes(byte[] bytes, out byte[] written, string? typist = null, Func<InputOutcome?>? refuse = null)
    {
        written = bytes;
        // Whoever wrote it, and whatever it looks like: only this daemon's own fixed answer is known to hold nothing of
        // the user's. Before the write, as its echo can end the program and be logged at once.
        if (!ReferenceEquals(bytes, OpeningCursorQuery.Answer)) _screenHoldsMore = true;
        if (UnderJobParent)
        {
            // Under a job-control parent the stop is real; ShelllessSuspend would read the parent as
            // a shell-less leader in a cooked terminal and SIGCONT it — undoing the suspend at once.
            var kept = JobControlParent.WithoutSignalKeys(bytes);
            if (kept.Length != bytes.Length && StoppedProbe(_connection.Pid))
            {
                RefreshSuspended();
                written = bytes = kept;
                if (kept.Length == 0) return null;
            }
            if (bytes.AsSpan().IndexOf(CtrlZ) >= 0) _ = WatchForSuspendAsync();
        }
        else
        {
            ShelllessSuspend.WatchIfSuspendKey(_connection.Pid, bytes, $"Process {Id}");
        }
        lock (_inputWriteLock)
        {
            if (refuse is not null
                && (Volatile.Read(ref _inputsUnderWay) > 1 ? InputOutcome.Refused(InputOutcome.DraftPresent) : refuse()) is { } refused) return refused;
            // Behind the last thing that can refuse it, and ahead of what Claude says to it.
            if (_pump.StampedBy is not null) RecordAnswer(bytes);
            WriteLocked(bytes, typist);
            return null;
        }
    }

    /// <summary>
    /// What was typed here and never read (<see cref="UnreadTyping"/>); null for a pipe and a read-only terminal, which
    /// nobody types into.
    /// </summary>
    internal UnreadTyping? Unread { get; }

    /// <summary>The numbered keys this terminal has taken.</summary>
    internal TypedKeys TypedKeys { get; } = new();

    /// <summary>The terminal block whose current line began at the shell's proven prompt, and has been letters only since.</summary>
    private string? _lineAtPrompt;
    private string? _lineBegunBy;
    /// <summary>Lines that have ended, whoever ended them: a proof begun before the last end is not one.</summary>
    private long _linesEnded;
    private readonly Lock _line = new();

    /// <summary>An Enter ends the line, and any other key that acts may.</summary>
    private void EndLine()
    {
        lock (_line)
        {
            _linesEnded++;
            _lineBegunBy = _lineAtPrompt = null;
        }
    }

    /// <summary>Which of them its program has shown (<see cref="TypedEcho"/>).</summary>
    internal TypedEchoWatch TypedEcho => _typedEcho ?? Interlocked.CompareExchange(ref _typedEcho, new(Id, new Typing(this), StatusClock), null) ?? _typedEcho!;
    private TypedEchoWatch? _typedEcho;

    /// <summary>Test seam: how many typed bytes the program has not read, instead of the kernel's word.</summary>
    internal Func<int?>? UnreadReader { get; set; }

    private sealed class Typing(ManagedProcess process) : ITypedTerminal
    {
        public TypingField? Field() => process.TypingFieldNow();
        public int? Unread() => process.UnreadNow();
        public bool EchoesItself() => UnreadTerminal.Mode(process._connection) is { Visible: true } or { HidesLine: true } || !process.IsRunning;
        public string Shows() => process.TypingShows(process.LineIsProven(process._lineBegunBy));
        public string? Place(string? typist) => process.TypingPlace(typist);
        public Task TellAsync(string notification) =>
            process._pump.Client is { } client ? client.WriteLineAsync(notification, CancellationToken.None) : Task.CompletedTask;
    }

    private int? UnreadNow() => UnreadReader is { } read ? read() : UnreadTerminal.Unread(_connection);

    /// <summary>
    /// The shell is at its prompt, and nothing typed is on its way to it: behind an Enter it has not answered yet, the prompt on
    /// the screen is an old one, and what follows may go to a program that asks for a password.
    /// </summary>
    private bool AtPromptNow() =>
        !TypedEcho.ActsPending && UnreadNow() is 0 && ReadsLineEditor() && ShellPrompt() == ShellPromptState.AtPrompt
        && !RowAboveMentionsSecret();

    /// <summary>
    /// "Enter your token" in the row above, and what looks like a prompt under it: a <c>read -e</c> of the shell's own may draw one.
    /// Not where the shell itself marked its prompt.
    /// </summary>
    private bool RowAboveMentionsSecret() =>
        Volatile.Read(ref _promptMark) != Draft.LineSeq
        && _pump.TryScreenTailAndCursor(2, 2000).Tail?.Split('\n') is { Length: > 1 } rows && ActivityClassifier.MentionsSecret(rows[0]);

    private TypingField? TypingFieldNow() =>
        DetectedAgent is { } agent && _pump.TryTypingField(agent) is { } box ? box
            : ReadsLineEditor() ? _pump.TryTypingField(agent: null) : null;

    /// <summary>Before <paramref name="name"/> is written: whether a line it begins, begins at the shell's own prompt.</summary>
    internal void BeforeTypedKey(TypedName name, ReadOnlySpan<byte> bytes)
    {
        var typist = name.Typist;
        long ended;
        bool begins;
        lock (_line) (ended, begins) = (_linesEnded, _lineBegunBy != typist);
        if (begins)
        {
            var proven = AtPromptNow();
            lock (_line) (_lineBegunBy, _lineAtPrompt) = (typist, proven && ended == _linesEnded ? typist : null);
        }
        // The shell may have read an Enter, and started a program, before the write returns.
        if (bytes.IndexOfAnyInRange((byte)0, (byte)0x1f) >= 0) EndLine();
        TypedEcho.Typed(name, bytes);
    }

    /// <summary>
    /// After it was written: what the terminal shows of what is typed next. <c>shown</c> only while the shell itself is reading a
    /// command line begun at its proven prompt, and has not just left a letter out; <c>box</c> in the message box of an agent whose box BeagleTerm knows, with no word for a
    /// secret near it, once that box has shown a typed letter; <c>other</c> in any other box; <c>hidden</c> while it asks for a secret; else <c>unknown</c>, always so where
    /// the kernel cannot be asked (Windows, macOS). A line that ended may have started anything, a password prompt too.
    /// </summary>
    internal string AfterTypedKey(string typist) => TypingShows(LineIsProven(typist));

    /// <summary>What is typed now goes to the shell's own command line: one begun at its prompt, or the prompt with nothing typed at it.</summary>
    private bool LineIsProven(string? typist)
    {
        string? begunBy, atPrompt;
        lock (_line) (begunBy, atPrompt) = (_lineBegunBy, _lineAtPrompt);
        return begunBy is null ? AtPromptNow() : atPrompt is not null && atPrompt == typist;
    }

    /// <summary>The same with no key typed: at a prompt with nothing on its line, or with the line <paramref name="typist"/> has begun there.</summary>
    internal string TypingShowsNow(string? typist) => TypingShows((typist is not null && LineIsProven(typist)) || AtPromptNow());

    /// <summary>And where.</summary>
    internal TypingPoint? TypingPointNow(string shows) => TypingPoint.Of(shows, TypingFieldNow());

    private string TypingShows(bool atPrompt)
    {
        var mode = UnreadTerminal.Mode(_connection);
        if (mode.HidesLine || ShowsSecretPrompt()) return "hidden";
        // An Enter the program has not answered: what comes next may go to whatever it starts.
        if (TypedEcho.ActsPending || (!TypedEcho.Pending && UnreadNow() > 0)) return "unknown";
        if (atPrompt && ReadsLineEditor() && !TypedEcho.LineHides && TypingFieldNow() is not null) return "shown";
        // An agent's message box: it has shown letters typed before, and no question stands in its place. Any other box may be for a secret.
        var field = TypingFieldNow();
        if (field is { Box: true, Message: false }) return "other";
        if (!mode.Visible && _lastClassified?.State != ActivityClassifier.NeedsInput && TypedEcho.BoxShows(field)) return "box";
        // It shows something else for them: unlike a box that is only half drawn, that takes back the letters already in the window.
        return TypedEcho.BoxDiffers ? "other" : "unknown";
    }

    /// <summary>The kernel's word that the shell is in front with its line editor on.</summary>
    private bool ReadsLineEditor() =>
        ShellTtyReader(ProgramPid ?? 0) is { Readable: true, OwnForeground: true, Canonical: false, Echo: false, MapsEnter: false };

    /// <summary>Test seam: which program is in front, instead of the kernel's word.</summary>
    internal Func<int?>? ForegroundReader { get; set; }

    /// <summary>
    /// What a key typed now would go to: the program in front, and whether it is asking something. Null where that cannot be told.
    /// Keys that waited are typed only into the place they were meant for. For a <paramref name="typist"/> it also says which question.
    /// </summary>
    internal string? TypingPlace(string? typist = null)
    {
        if (!IsRunning || (ForegroundReader is { } read ? read() : _foreground?.Leader()) is not { } leader) return null;
        // As it is reported, not as the screen reads: an agent may state its questions itself.
        var asks = ShowsSecretPrompt() ? "secret" : AsksNow(typist);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{leader}.{asks}");
    }

    /// <summary>
    /// Whether a key meant for <paramref name="meant"/> may be typed now. A question is only reported once it has stood for a moment;
    /// one that is on the screen already keeps the key back too. So does one the screen shows beside a card's open question: that card
    /// has the terminal asking whatever the program draws.
    /// </summary>
    internal bool IsStillAt(string meant, string typist)
    {
        // Nobody has looked since this daemon took the terminal over.
        if (HandedState is null) CurrentActivity(StatusClock.GetUtcNow().UtcDateTime);
        // Read before the place: a question reported in between then changes the place or is found on the screen.
        var reported = HandedState == ActivityClassifier.NeedsInput && !OnlyACardAsks();
        return TypingPlace(typist) == meant && (reported || !AsksUnreported());
    }

    /// <summary>Whether a card's question is open, and the program has stated none of its own.</summary>
    private bool OnlyACardAsks()
    {
        lock (_activityLock)
            return CardAsksLocked(StatusClock.GetUtcNow().UtcDateTime) && !HasStatedAskLocked();
    }

    private bool AsksUnreported()
    {
        if (!_pump.HasScreen) return false;
        lock (_activityLock)
            if (SpokenLocked(_pump.LastOutputAt, settle: false).Verdict?.State == ActivityClassifier.NeedsInput) return true;
        // Outside the lock, as in CurrentActivity.
        var (tail, cursorLine) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
        return MatchPrompt(EffectiveProgram(StatusClock.GetUtcNow().UtcDateTime), tail, cursorLine).State == ActivityClassifier.NeedsInput;
    }

    /// <summary>Keys for a program that has ended. What is not base64 is nobody's typing.</summary>
    private void RefuseTyping(string typist, string base64Data)
    {
        var keys = new byte[base64Data.Length];
        if (Convert.TryFromBase64String(base64Data, keys, out var length)) Unread?.Refused(typist, keys[..length]);
    }

    /// <summary>The terminal has been read back (<see cref="CloseTyping"/>): a key written now would be lost.</summary>
    private bool _typingClosed;

    /// <summary>Largest write that a terminal takes whole or not at all, as far as a failure can tell.</summary>
    private const int WholeWrite = 1024;

    private void WriteLocked(byte[] bytes, string? typist)
    {
        // What a terminal says by itself ends no line. A window's numbered key has ended its own already (BeforeTypedKey).
        var acts = TypedEchoWatch.Acts(bytes);
        if (acts) EndLine();
        if (typist is null) _typedEcho?.TypedByAnother(acts);
        if (_typingClosed)
        {
            if (typist is not null) Unread?.Refused(typist, bytes);
            throw new InvalidOperationException("Process has exited");
        }
        if (Unread is not { } unread)
        {
            _connection.WriterStream.Write(bytes);
            _connection.WriterStream.Flush();
            return;
        }

        // Read on both sides of the write: a program that hides its input is caught whichever way the two fall.
        var before = typist is null ? TypingMode.Unknown : UnreadTerminal.Mode(_connection);
        var visible = before.Visible && !HidesTyping(1);
        var write = unread.Writing(visible ? typist : null, bytes, before);
        try
        {
            _connection.WriterStream.Write(bytes);
            _connection.WriterStream.Flush();
        }
        catch
        {
            // The program closed the terminal first (EIO): not taken, so it is refused like any later key.
            if (bytes.Length > WholeWrite || typist is null) unread.Uncertain(typist, bytes, write);
            else
            {
                unread.NotWritten(write);
                unread.Refused(typist, bytes);
            }
            throw;
        }
        visible = visible && UnreadTerminal.Mode(_connection) == before && !HidesTyping(1);
        unread.Written(typist, bytes, write, before, visible);
    }

    /// <summary>A full-screen program is on the screen, or one of its last rows asks for a secret.</summary>
    private bool HidesTyping(int rows)
    {
        var (tail, cursorLine) = _pump.TryScreenTailAndCursor(rows, 400 * rows);
        return cursorLine is null || ActivityClassifier.IsSecretPrompt(cursorLine)
            || rows > 1 && tail is not null && tail.Split('\n').Any(ActivityClassifier.IsSecretPrompt);
    }

    /// <summary>
    /// The program has ended: takes what its terminal still holds out of it. <paramref name="released"/>: the read ended
    /// because nobody holds the terminal any more; otherwise a program may still read those keys, and none come back.
    /// </summary>
    private void CloseTyping(bool released)
    {
        _typedEcho?.End();
        if (Unread is not { } unread) return;
        // A write to a terminal nobody holds fails at once, so the lock is free; never let the exit wait for it.
        var locked = Monitor.TryEnter(_inputWriteLock, TimeSpan.FromSeconds(1));
        try
        {
            _typingClosed = true;
            // How the program left it. Where that cannot be read (Windows, macOS, a PTY host) nothing comes back: the
            // screen alone cannot tell a password prompt from any other text.
            var mode = UnreadTerminal.Mode(_connection);
            var returnsRefused = mode.Visible && !HidesTyping(3);
            var held = locked && released && Volatile.Read(ref _disposed) == 0 ? UnreadTerminal.Drain(_connection) : null;
            if (held is { } h) unread.Output(h.Output);
            unread.Close(held?.Unread, returnsRefused, !mode.Known || mode.Utf8);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Process {Id}: what was typed ahead could not be read back: {ex.GetType().Name}");
            unread.Close(null, returnsRefused: false);
        }
        finally { if (locked) Monitor.Exit(_inputWriteLock); }
    }

    /// <summary>
    /// Resizes the PTY and the screen. <paramref name="cell"/>, when the window sent one, is the
    /// cell size in CSS pixels: it becomes the PTY's pixel size on Unix and the screen's image
    /// measure (<see cref="CellPixelSize"/>), and is kept for later resizes that do not repeat it.
    /// </summary>
    public void Resize(int cols, int rows, CellPixelSize? cell = null)
    {
        if (Model.State == ProcessModelState.Exited)
            throw new InvalidOperationException("Process has exited");
        if (!TerminalGeometry.IsValid(cols, rows))
            throw new ArgumentOutOfRangeException(nameof(cols), TerminalGeometry.InvalidMessage);

        if (cell is not null) _cell = cell;
        CellPixelSize.Resize(_connection, cols, rows, _cell);
        Model.Cols = cols;
        Model.Rows = rows;
        _pump.ResizeScreen(cols, rows, cell);
    }

    /// <summary>The last cell size a window reported for this terminal, or null.</summary>
    private CellPixelSize? _cell;

    /// <summary>
    /// A cell size arriving without a geometry (a spawn, which sized the PTY already): the PTY's
    /// pixel size and the screen's image measure follow it.
    /// </summary>
    public void ApplyCellSize(CellPixelSize cell)
    {
        if (Model.State == ProcessModelState.Exited) return;
        try
        {
            Resize(Model.Cols, Model.Rows, cell);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            // Exited, or a geometry the model never validated: the spawn's own size stands.
        }
    }

    /// <summary>
    /// <c>process.kill</c>: ends the child for certain — the polite kill, then a hard one if it is
    /// ignored (<see cref="PtyTermination"/>) — off the caller's thread.
    /// </summary>
    /// <param name="closed">Someone closed it; false when it only ends because its parent is gone.</param>
    public Task<PtyTermination.Outcome> TerminateAsync(bool closed = true, TimeSpan? grace = null)
    {
        if (closed) Interlocked.Increment(ref _closes);
        EndHeldReadIfClosed();
        if (Model.State == ProcessModelState.Exited)
            return Task.FromResult(PtyTermination.Outcome.Exited);
        _toldToEnd = true;
        // A stopped parent holds the polite SIGHUP until it is continued, which would turn closing a
        // suspended terminal into the full grace and a hard kill. Continued, it hands the job the
        // terminal and then dies of the hangup, which reaches the job as well.
        if (UnderJobParent && StoppedProbe(_connection.Pid)) ResumeSignal(_connection.Pid);
        // It blocks for the whole grace. Many services with a long one, all asked at once, would hold up the pool.
        return Task.Factory.StartNew(() => PtyTermination.Terminate(_connection, grace ?? KillGrace, KillHardWait), CancellationToken.None,
            grace is null ? TaskCreationOptions.DenyChildAttach : TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    // ── Suspension (Ctrl+Z under a job-control parent; see JobControlParent) ─────────────────

    private const byte CtrlZ = 0x1A;
    private static readonly TimeSpan SuspendPoll = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan SuspendWatchWindow = TimeSpan.FromSeconds(3);

    /// <summary>The PTY's session leader is a <see cref="JobControlParent"/>, not the program itself.</summary>
    internal bool UnderJobParent { get; set; }

    /// <summary>
    /// It runs a declared service (docs/features/services.md): its state is what it says itself, never read off its screen, and
    /// a turn of its that ends is no news to the user.
    /// </summary>
    internal bool IsService { get => Volatile.Read(ref _isService); set => Volatile.Write(ref _isService, value); }
    private bool _isService;

    /// <summary>
    /// Every surface lists it with the services, in their one quiet line, until it waits for the user: a declared service, or a
    /// program started to stay on (<c>bctl op start --service</c>) that has no entry. Never an agent, which is work to follow, nor
    /// one of which nobody knows yet whether an agent runs in it.
    /// Read after <see cref="CurrentActivity"/>, which refreshes the agent lookup.
    /// </summary>
    internal bool StaysOn => IsService || StartedToStayOn && AgentLookedUp && DetectedAgent is null;

    private bool StartedToStayOn => RelaunchSpec is { ValueKind: JsonValueKind.Object } spec
        && spec.TryGetProperty("longLived", out var longLived) && longLived.ValueKind == JsonValueKind.True;

    /// <summary>What a Windows shell's terminal is called, its computer included (<c>WindowsShellCommand.TitleOf</c>); null for any other.</summary>
    internal string? ShellTitle { get; init; }

    /// <summary>
    /// Its command line as <see cref="TerminalNaming.CommandLine"/> writes it. Fixed at the start, so it is put together
    /// once: an agent started with its whole prompt as an argument has one of many kilobytes, read every second.
    /// </summary>
    internal string CommandLine => _commandLine ??= TerminalNaming.CommandLine(Model.Command, Model.Args);
    private string? _commandLine;

    /// <summary>The screen can hold more than this start printed: something was written to it, or a screen was restored.</summary>
    private volatile bool _screenHoldsMore;

    /// <summary>
    /// For the log, how a Windows shell that failed as it started ended; null for any other end. Why it ended is only on
    /// its own screen (interop's error, a policy's refusal), which the window may never have drawn, so the screen is
    /// quoted. But only while it can hold nothing except what the shell itself printed: anything written to it (keys, a
    /// paste, another agent's text, a line BeagleTerm types) is echoed there, and a command given as arguments
    /// (<c>cmd /k …</c>, a Rerun) is run and quoted there. Then only the exit code, the time and the number of lines are given.
    /// </summary>
    internal string? EndedAsItStarted(int exitCode, DateTime now)
    {
        var ran = now - Model.StartedAt;
        if (ShellTitle is null || exitCode == 0 || ran >= TimeSpan.FromSeconds(3)) return null;
        var ended = $"{CommandLog.Program(Model.Command)} ended as it started, in {Model.Cols}x{Model.Rows}: ";
        if (!_screenHoldsMore && CommandLog.Args(Model.Command, Model.Args) == 0) return ended + (Preview()?.ReplaceLineEndings(" | ") ?? "(nothing on its screen)");
        var lines = _pump.TryScreenTail(ProcessRpcHandler.MaxLastScreenLines, ProcessRpcHandler.MaxLastScreenChars)?.Split('\n').Length ?? 0;
        return ended + $"exit code {exitCode} after {(int)ran.TotalMilliseconds} ms, {lines} line(s) on its screen, not quoted: it can show what was written or passed to it";
    }

    /// <summary>For a Windows shell: interop's opening question, which this daemon answers (<see cref="OpeningCursorQuery"/>).</summary>
    internal OpeningCursorQuery? OpeningQuery { get; init; }

    private int _suspended;
    // One look at whether the program is stopped, with what follows from it. Taken before _activityLock.
    private readonly Lock _suspendLock = new();

    /// <summary>The program is stopped by job control (Ctrl+Z) and waiting to be resumed.</summary>
    public bool IsSuspended => Volatile.Read(ref _suspended) == 1;

    /// <summary>
    /// Called with every change of <see cref="IsSuspended"/>, in the order they were noted, from whichever thread gets to
    /// it. The change is passed, not read again: by then the program may have stopped once more.
    /// </summary>
    internal Action<ManagedProcess, bool>? SuspensionChanged { get; set; }

    // Changes noted under _suspendLock and not told yet. Told one at a time, under _tellLock, so none overtakes another.
    private readonly ConcurrentQueue<bool> _suspensionNews = new();
    private readonly Lock _tellLock = new();

    /// <summary>
    /// How a stopped parent is recognised, and how it is continued: as this daemon's child, or by its
    /// pidfd when it was adopted (set in the constructor). Replaced by tests.
    /// </summary>
    internal Func<int, bool> StoppedProbe { get; set; } = JobControlParent.IsStopped;
    internal Func<int, bool> ResumeSignal { get; set; } = JobControlParent.Resume;

    /// <summary>
    /// Re-reads whether the program is suspended and reports a change. Polled by the activity
    /// publisher (a stop from anywhere — a typed <c>kill -TSTP</c>, vim's <c>:suspend</c>) and right
    /// after a Ctrl+Z, so the common case is reported in tens of milliseconds, not a poll later.
    /// </summary>
    internal bool RefreshSuspended()
    {
        if (!UnderJobParent) return false;
        bool now;
        lock (_suspendLock)
        {
            now = Model.State != ProcessModelState.Exited && StoppedProbe(_connection.Pid);
            lock (_activityLock)
            {
                var was = Interlocked.Exchange(ref _suspended, now ? 1 : 0) == 1;
                if (was && !now) _movedAt = StatusClock.GetUtcNow().UtcDateTime;
                if (!now) ReleaseUnreadLocked();
                if (was == now) return false;
            }
            _suspensionNews.Enqueue(now);
        }
        TellSuspension();
        return true;
    }

    private void TellSuspension()
    {
        lock (_tellLock)
        {
            while (_suspensionNews.TryDequeue(out var suspended))
            {
                ServerLog.Log($"Process {Id}: {(suspended ? "suspended (job control stop)" : "resumed")}");
                SuspensionChanged?.Invoke(this, suspended);
            }
        }
        SignalActivityChange(); // a watcher's state line (ProcessRpcHandler.Watch) says suspended
    }

    private async Task WatchForSuspendAsync()
    {
        try
        {
            var deadline = DateTime.UtcNow + SuspendWatchWindow;
            while (DateTime.UtcNow < deadline && Model.State != ProcessModelState.Exited)
            {
                await Task.Delay(SuspendPoll).ConfigureAwait(false);
                RefreshSuspended();
                if (IsSuspended) return;
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Process {Id}: suspend watch failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// <c>process.resume</c>: continues a suspended program (the parent's <c>fg</c> gives it the
    /// terminal back). False when it was not suspended. A delivered SIGCONT is the resume, noted here and not by looking
    /// for a running program: one that stops itself again at once is never seen running, and the user was told that
    /// Resume did nothing (tests/Statewalk/models/checked/resume-stops-again.kdl).
    /// </summary>
    internal bool Resume()
    {
        if (!UnderJobParent || Model.State == ProcessModelState.Exited) return false;
        var pid = _connection.Pid;
        // Noted before it is continued: how it draws itself again is told by the stop having been seen.
        if (!RefreshSuspended() && !IsSuspended) return false;
        // Under the same lock as a look, so no look falls between the signal and the note and reports the resume twice.
        lock (_suspendLock)
        {
            if (!ResumeSignal(pid)) return false;
            lock (_activityLock)
            {
                Volatile.Write(ref _suspended, 0);
                _movedAt = StatusClock.GetUtcNow().UtcDateTime;
                ReleaseUnreadLocked();
            }
            _suspensionNews.Enqueue(false);
        }
        TellSuspension();
        _ = WatchForSuspendAsync(); // a program that stops itself again is told of as soon as one that Ctrl+Z stopped
        return true;
    }

    internal static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan KillHardWait = TimeSpan.FromSeconds(5);

    /// <summary>Its program is over: seen to exit, or confirmed by a stop, which is known before the exit is noted.</summary>
    internal bool HasEnded => Volatile.Read(ref _exitConfirmed) != 0 || Model.State == ProcessModelState.Exited;

    /// <summary>Explicit shutdown requires a transport-confirmed exit, not best-effort disposal.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _exitConfirmed) != 0) return;
        Interlocked.Increment(ref _closes);
        try
        {
            await StopConnectionAsync(_connection, cancellationToken);
        }
        catch
        {
            // It may run on, and end by itself later. Another close may still be under way, and counts for itself.
            Interlocked.Decrement(ref _closes);
            throw;
        }
        Volatile.Write(ref _exitConfirmed, 1);
    }

    internal static Task StopConnectionAsync(IPtyConnection connection, CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopConnection(connection);
    }, cancellationToken);

    /// <summary>
    /// The synchronous kill-and-confirm behind <see cref="StopConnectionAsync"/>, for a caller that
    /// is already synchronous (<c>SessionManagerInstance.Dispose</c>) — it used to block on
    /// <c>StopConnectionAsync(...).GetAwaiter().GetResult()</c>, which also needed a free thread-pool
    /// thread to make progress. Bounded: 10s in all — a polite kill, and after 3s of being ignored a
    /// hard one (<see cref="PtyTermination"/>). A refused polite kill is still reported, not pressed
    /// past: a strict stop says what failed.
    /// </summary>
    internal static void StopConnection(IPtyConnection connection)
    {
        if (PtyTermination.Terminate(connection, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7),
                rethrowRefusedKill: true) == PtyTermination.Outcome.Unconfirmed)
            throw new TimeoutException("The process did not confirm its exit");
    }

    /// <summary>
    /// Transitions to Backgrounded state. Output is buffered on the server
    /// instead of forwarded to the attached client.
    /// </summary>
    public bool Background()
    {
        if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Backgrounded))
            return false;

        _pump.PauseForwarding();
        return true;
    }

    /// <summary>
    /// Transitions from Backgrounded back to Running, repaints the screen for the attached
    /// client, and resumes live forwarding.
    /// </summary>
    public async Task<bool> ForegroundAsync()
    {
        if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Running))
            return false;

        await _pump.ResumeForwardingAsync();
        return true;
    }

    /// <summary>
    /// Releases <paramref name="client"/>'s hold on this process, iff it is the one attached.
    ///
    /// <para>
    /// Id-checked for the same reason <c>ManagedSession.DetachIf</c> is: disconnect cleanup runs
    /// asynchronously after the socket dies, and a reconnecting GUI can attach in between. An
    /// unconditional detach here would then tear down the FRESH client's attachment moments after
    /// it was established — the terminal would connect and immediately go dead again.
    /// </para>
    /// <para>
    /// Without this being called on disconnect at all, the state stayed <c>Running</c> with a
    /// dead client: the model claimed someone was attached and receiving output when nobody was.
    /// </para>
    /// </summary>
    public bool DetachIf(ServerClient client)
    {
        if (!_pump.ReleaseIf(client)) return false;

        // Best effort: a process mid-exit cannot go to Detached, and does not need to.
        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Detached);
        NudgeHolderChanged();
        return true;
    }

    /// <summary>
    /// Transitions to Detached state. Clears the attached client and buffers
    /// output on the server. The process stays alive for later reattach.
    /// </summary>
    public bool Detach()
    {
        if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Detached))
            return false;

        _pump.Release();
        NudgeHolderChanged();
        return true;
    }

    /// <summary>
    /// The holder changed: every window hears it on the next activity tick (<see cref="ProcessHolding"/>), soon rather
    /// than at the next second, so a "held in another window" card in another window goes as the hold does.
    /// </summary>
    private void NudgeHolderChanged()
    {
        try { ActivityNudge?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} activity nudge failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// Reattaches a client to a process, brings it up to date, and optionally resizes the PTY.
    ///
    /// <para>
    /// Accepts two cases. The clean one is a state transition into Running (from Detached or
    /// Backgrounded). The other is a process ALREADY marked Running whose attached client is gone
    /// or dead — a takeover. That case is not an edge: <c>Running -> Running</c> is not a legal
    /// transition, so without it every reattach after an app restart or a hard GUI kill failed
    /// with "Cannot attach process in state 'Running'". The client is nulled when a send faults
    /// but the state is not always corrected first, and a reconnecting GUI can beat the old
    /// connection's disconnect cleanup to the punch.
    /// </para>
    /// <para>
    /// A live, healthy client is never displaced unless <paramref name="takeover"/> NAMES it: the
    /// refusal stops a SECOND GUI from silently stealing a terminal, and a takeover has to be
    /// informed — the caller passes the daemon-side client id of the holder it expects to displace
    /// (its own lost bridge's id, learned from <c>health</c>), and a name that does not match the
    /// current holder is refused like no name at all. A bare flag was honoured unconditionally,
    /// and on the shared default instance two windows restoring the same desktop stole every PTY
    /// from each other on every reload. The case this exists for: after an SSH VPN drop the
    /// host's sshd keeps the forwarded socket open, so the lost bridge's daemon-side client stays
    /// un-faulted and a plain re-attach from the replacement bridge would be refused. The
    /// displaced holder is detached (it stops receiving output) and told so with a
    /// <c>process.displaced</c> notification; the process is not touched. On refusal,
    /// <see cref="AttachedClientId"/> tells the caller who does hold it.
    /// </para>
    /// </summary>
    public async Task<bool> AttachAsync(ServerClient client, int? cols, int? rows, string? takeover = null)
    {
        if (!TryClaim(client, cols, rows, takeover)) return false;
        await ResumeAfterAttachAsync();
        return true;
    }

    private void TellDisplaced(ServerClient displaced, string byClientId) =>
        _ = displaced.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.displaced", new
        {
            processId = Model.Id,
            sessionManagerId = Model.SessionManagerId,
            reason = "takeover",
            byClientId
        }), CancellationToken.None);

    /// <summary>
    /// The claim half of <see cref="AttachAsync"/>: everything except bringing the client up to
    /// date. Paired with <see cref="ResumeAfterAttachAsync"/>, which must be called after it
    /// succeeds — the claim holds ALL delivery (paint, transcript replay, live output) until then.
    ///
    /// <para>
    /// Split because the caller has to write its attach RESPONSE between the two: the GUI binds
    /// its processId on the reply and drops notifications for processes it has not heard of, so
    /// anything that overtook the reply — a pipes process's replayed transcript, or a live chunk
    /// that woke the drain — was discarded silently. <c>session.attach</c> and <c>acp.attach</c>
    /// order it the same way.
    /// </para>
    /// </summary>
    /// <param name="onClaimed">
    /// What the caller records about its holder, run with the claim, under the pump's lock: another window's claim, or the
    /// program's end, comes before both or after both.
    /// </param>
    public bool TryClaim(ServerClient client, int? cols, int? rows, string? takeover = null, CellPixelSize? cell = null,
        Action? onClaimed = null, Action<string?>? onNewestPage = null)
    {
        // A program that has ended is still attached to while its last output is on its way: the window that comes back in
        // that moment gets the rest and then the end. After that there is nothing to hold (EndedScreens has the screen).
        // The state transition is the claim's own admission, decided under the pump's lock after
        // the holder check, so a refused transition leaves the holder untouched. Ownership is
        // checked independently of state: Background() keeps the holder, so a Backgrounded
        // process is still held, and gating the holder check on Running let a second client
        // claim it without naming the holder.
        if (!_pump.TryClaim(client, takeover, holdForPaint: true,
                admit: () =>
                {
                    if (Model.State != ProcessModelState.Running
                        && !(Model.State == ProcessModelState.Exited && !_pump.Ended && Volatile.Read(ref _disposed) == 0)
                        && !ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Running))
                        return false;
                    onClaimed?.Invoke();
                    return true;
                },
                out var displaced, onNewestPage))
        {
            return false;
        }

        if (displaced is not null)
        {
            ServerLog.Log($"Process {Model.Id}: client {client.Id} took over from live holder {displaced.Id}");
            // Tell the displaced side, or it just stops receiving output and reads as stalled.
            // Fire-and-forget: a dead holder faults on the write rather than throwing here.
            TellDisplaced(displaced, client.Id);
        }

        if (TerminalGeometry.IsValid(cols, rows) && Model.State != ProcessModelState.Exited)
        {
            try
            {
                Resize(cols!.Value, rows!.Value, cell);
            }
            catch { /* Process may have exited between state check and resize */ }
        }

        NudgeHolderChanged();
        return true;
    }

    /// <summary>
    /// The catch-up half of <see cref="AttachAsync"/>. Call after <see cref="TryClaim"/> returned
    /// true and — for a request/response attach — after the response has been written. Paints
    /// the screen (or, for a pipe, replays the transcript from the top) to the holder, releases
    /// the claim's hold, and drains whatever followed.
    /// </summary>
    public Task ResumeAfterAttachAsync() => _pump.ResumeAsync();

    /// <summary>The holder consumed more output (<see cref="PtyOutputPump.AckOutput"/>).</summary>
    public bool AckOutput(ServerClient client, long bytes) => _pump.AckOutput(client, bytes);

    /// <summary>The holder will ack no more (<see cref="PtyOutputPump.StopOutputAcks"/>).</summary>
    public bool StopOutputAcks(ServerClient client) => _pump.StopOutputAcks(client);

    /// <summary>Largest single PTY read (see the read loop).</summary>
    internal const int ReadBufferBytes = 32 * 1024;

    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        // 32 KB (one ring page): a read returns whatever is ready up to this, so an idle prompt
        // still gets its few bytes at once, while a flood arrives as an eighth as many chunks —
        // and as many notifications, each of which costs the page a dispatch whatever its size.
        var buffer = new byte[ReadBufferBytes];
        // The stream itself ended: every program that held the terminal has closed it.
        var released = false;
        // False once nobody will ask for what is left: it was closed while its output waited for secrets.
        var wanted = true;
        // Bare ReadAsync ignores ct on Porta.Pty's blocking FileStream (dotnet/runtime#85560); CancellablePtyRead bounds
        // the await. Dispose() Kills+disposes _connection, closing the master fd so the orphaned read unblocks.
        // A connection whose reads honour the token is read directly: a cancel can then only land before a read, never
        // after one has taken bytes — which is what lets a live upgrade freeze the terminal without losing a chunk
        // (FreezeAsync). The race wrapper is for the blocking streams that ignore it.
        Func<CancellationToken, ValueTask<int>> read = _connection.SupportsCancellableRead
            ? ct => _connection.ReaderStream.ReadAsync(buffer, ct)
            : ct => new(BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(_connection.ReaderStream, buffer, ct));

        var hosted = _connection as PtyHost.HostPtyConnection;
        if (hosted is not null) hosted.Overfull = _pump.StopWaitingForBacklog;
        // From here on it is this chat's own: what it was seeded with has the times it came with.
        if (ProcessRpcHandler.IsClaudeChat(this)) _pump.StampedBy = TimeProvider.System;

        try
        {
#if STATEWALK_SEAMS
            await Task.Yield(); // a park holds a thread of the loop's own, not the one that starts it and has yet to keep _readTask
#endif
            if (_unreadBefore is { Count: > 0 } secrets)
            {
                wanted = await WaitForSecretsAsync(secrets, cancellationToken).ConfigureAwait(false);
                if (wanted) _unreadBefore = null;
            }
            while (wanted && !cancellationToken.IsCancellationRequested)
            {
#if STATEWALK_SEAMS
                StatewalkSeams.At("process.output.read");
                if (IsFrozen) break; // stopped while it was held there: a read that has not begun takes nothing
#endif
                int bytesRead;
                try
                {
                    // Flow control: while the attached terminal is too far behind on acks, wait,
                    // so a flood backs up into the program rather than into its window (PtyOutputPump).
                    // Once the program has ended this wait is not timed against it: only the read is (ExitDrain).
                    await _pump.WaitForOutputWindowAsync(cancellationToken);
                    // A slow disk holds the agent back too, rather than costing a line of the chat.
                    if (_record is { } record) await record.RoomAsync(cancellationToken).ConfigureAwait(false);
                    _typedEcho?.Listens(true);
                    bytesRead = await _drain.ReadAsync(read, cancellationToken);
                    _typedEcho?.Listens(false);
                }
                catch (OperationCanceledException) { break; }
                // A dispose that lands on a parked read (UseAsyncIo) is the end of the stream, like EOF.
                catch (ObjectDisposedException) { break; }
                catch (IOException) { released = true; break; }

                if (hosted?.TakeLost() is > 0 and var lost)
                {
                    lock (_chunkLock)
                    {
                        _pump.OutputMissing(lost);
                        // Unless the readers know what is behind the gap already.
                        if (!_pump.HasScreen && hosted.Consumed - bytesRead > _readThrough) LosePlaceInStream();
                    }
                }
                if (bytesRead == 0) { released = true; break; }

                if (OpeningQuery is { } opening)
                {
                    bytesRead = opening.Filter(buffer, bytesRead, out var answer);
                    if (answer) WriteBytes(OpeningCursorQuery.Answer, out _);
                    if (bytesRead == 0)
                    {
                        hosted?.Stored();
                        continue;
                    }
                }

                // Every chunk goes through the ring (and the screen), then is drained to the
                // attached client, if any — see PtyOutputPump.
                // One step to a crash note (CheckpointPipeState): the chunk is in the ring AND has been judged, or neither.
                lock (_chunkLock)
                {
                    var seq = _pump.Append(buffer, bytesRead, hosted?.Consumed ?? 0);
                    // Before the delivery, which may wait for the window: what the host waits for is this.
                    hosted?.Stored();
                    // What the readers knew when the last session server crashed is not read to them twice.
                    var alreadyRead = hosted is null || _readThrough == 0 ? 0
                        : (int)Math.Clamp(_readThrough - (hosted.Consumed - bytesRead), 0, bytesRead);
                    if (alreadyRead < bytesRead) ReadToReaders(buffer.AsSpan(alreadyRead, bytesRead - alreadyRead), seq);
                }
                // Before the delivery: the window takes its own copy of a letter away before the program's arrives.
                if (_typedEcho is { } typed) await typed.OutputAsync();
                // The transcript is fed by the pump (Stored), with the bytes the ring kept.
                await _pump.DeliverAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ServerLog.Log($"Process {Id} read error: {ex.Message}");
        }

        // Frozen for a live upgrade: the read stopped, the stream did not end. Nothing is concluded
        // about the exit here — the adopter, or a thaw, reads on from exactly this point.
        if (Volatile.Read(ref _frozen) == 1) return;

        // Waits for the exit (taking the connection's own code when the event was raised before
        // this class subscribed), then publishes "the read has ended" — see PtyExitTracker.
        var known = await _exit.OnReadEndedAsync(_connection, ExitWaitPolls,
            waitForEvent: !cancellationToken.IsCancellationRequested,
            // Before an exit event may report: it would take every key typed ahead for read.
            beforeReport: () => CloseTyping(released));

        if (known is { } exitCode)
        {
            // The code before the state, here and in OnProcessExited: a model seen Exited carries
            // its code. The event used to transition first, so this loop could see Exited, skip
            // the write, and report the exit while Model.ExitCode was still null.
            Model.ExitCode ??= exitCode;
            if (Model.State != ProcessModelState.Exited)
                ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
            await EndThenReportAsync(exitCode);
        }
    }

    /// <summary>One chunk to everything that reads what this process says, under <see cref="_chunkLock"/> and outside the ring's lock.</summary>
    private void ReadToReaders(ReadOnlySpan<byte> chunk, long seq)
    {
        // OSC 7577 frames from the raw bytes (a report split across reads still frames), and
        // never the ring's copy: it is not shown, kept or sent anywhere.
        _resume?.Feed(chunk);
        Unread?.Output(chunk);
        // A /claude pipes chat: its init line names the conversation the resume record resumes.
        _claudeInit?.Feed(chunk);
        // ...and its prompt queue's facts (a permission prompt, the init a resume is proven by).
        StreamWatcher?.Feed(chunk);
        // After the append, so the tick it asks for sees this chunk's LastOutputAt.
        NudgeIfAwaitingAnswer();
        // B11: a pipes process's lines are judged for a /claude turn's end, here, on the
        // loop's own buffer and outside the ring's lock.
        FeedTurnLines(chunk, seq);
    }

    /// <summary>
    /// Output is missing here. The line protocol's readers begin at the next line: what they hold and what follows are parts
    /// of two different ones. The end of a turn may have been in between.
    /// </summary>
    private void LosePlaceInStream()
    {
        _claudeInit?.LosePlace();
        StreamWatcher?.LosePlace();
        _atLineStart = false;
        if (_assembler is not null) _assembler = new ResultLineAssembler(startMidStream: true);
        // Also with no output judged yet: the turn may have begun and ended in what is missing.
        if (Volatile.Read(ref _turnTrackingRequested) == 1 && _turns is { } turns && _turnSink is { } sink) turns.MarkUncertain(sink);
    }

    /// <summary>The stream up to here is known to the readers, though the transcript has less of it (<see cref="RestorePipeState"/>).</summary>
    private long _readThrough;
    /// <summary>Chunks the transcript has and the readers have not: given to them before the first read.</summary>
    private List<RingChunk>? _toReaders;
    private bool _placeLost;
    /// <summary>Secrets the last server replaced in this output. Nothing is read before this one can.</summary>
    private volatile IReadOnlyList<string>? _unreadBefore;

    /// <summary>How long a chat waits for its secrets before the user is told, and between the looks whether somebody would see it.</summary>
    internal static TimeSpan SecretsNoticeAfter { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Told when this process's output waits for secrets this server does not hold (names), and with null when it goes on.</summary>
    internal Action<ManagedProcess, IReadOnlyList<string>?>? WaitsForSecrets { get; set; }

    /// <summary>
    /// The output not read yet is raw, and the values the last server replaced in it are not known here: a daemon keeps none
    /// on disk, and a remote one is lent them by the window. Read now, they would go into the transcript. So it waits;
    /// the program does too, for a minute once the host's buffer is full (<c>RingRoom</c>). Then the oldest of it is given up,
    /// and said to be missing. False when someone closed the process and it has ended (<see cref="EndHeldReadIfClosed"/>):
    /// its transcript goes with it, so nothing may be read and nobody waits for it.
    /// </summary>
    private async Task<bool> WaitForSecretsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        var ready = Secrets.SecretLeaseCache.Process.CanReplaceAsync(names, ct);
        if (!ready.IsCompleted) ServerLog.Log($"Process {Id}: its output waits for {names.Count} secret(s) this server does not hold yet");
        var hosted = _connection as PtyHost.HostPtyConnection;
        var told = false;
        try
        {
            if (hosted is not null) hosted.ReadingWaits = true;
            while (!ready.IsCompleted && await Task.WhenAny(ready, _closedAndEnded.Task, Task.Delay(SecretsNoticeAfter, ct)).ConfigureAwait(false) != ready)
            {
                ct.ThrowIfCancellationRequested();
                if (_closedAndEnded.Task.IsCompleted) return false;
                if (told || _pump.Client is null) continue; // with no window there is nobody to lend them, or to tell
                told = true;
                WaitsForSecrets?.Invoke(this, names);
            }
            await ready.ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (hosted is not null) hosted.ReadingWaits = false;
            if (told) WaitsForSecrets?.Invoke(this, null);
        }
    }

    private readonly TaskCompletionSource _closedAndEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Closed by someone, and its program has ended: a read that waits for secrets ends, or the exit would never be reported.
    /// A program that ended by itself is read once they come: its last words may matter to somebody.
    /// </summary>
    private void EndHeldReadIfClosed()
    {
        if (Closed && Model.State == ProcessModelState.Exited) _closedAndEnded.TrySetResult();
    }

    /// <summary>The window takes what is left, and only then hears of the end.</summary>
    private async Task EndThenReportAsync(int exitCode)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { await _pump.EndAsync(); }
            catch (Exception ex) { ServerLog.Log($"Process {Id}: its last output was not delivered: {ex.GetType().Name}: {ex.Message}"); }
        }
        ReportExitOnce(exitCode);
    }

    /// <summary>The secret names this process was started with (empty for none).</summary>
    public IReadOnlyList<string> SecretNames { get; }

    /// <summary>The <c>auto</c> secrets this terminal was started without, because it was started as an agent (names only).</summary>
    public IReadOnlyList<string> SecretsWithheld { get; init; }

    // ── Live upgrade (docs/design/live-upgrade.md) ──────────────────────────────────────────

    private int _frozen;

    /// <summary>The terminal's connection, for a live upgrade to hand its master on.</summary>
    internal IPtyConnection Connection => _connection;

    /// <summary>The last cell size a window reported, for the manifest.</summary>
    internal CellPixelSize? CellSize => _cell;

    /// <summary>The exit code for the manifest (<see cref="PtyExitTracker.CodeToHand"/>).</summary>
    internal int? ExitCodeToHand(bool nobodyToAsk) => NeverRan ? null : _exit.CodeToHand(_connection, nobodyToAsk);

    /// <summary>Whether its read loop is frozen for a handover.</summary>
    internal bool IsFrozen => Volatile.Read(ref _frozen) == 1;

    private int _typedRecordMoves;

    /// <summary>
    /// The record of the numbered keys taken (<see cref="TypedKeys"/>) is on its way to the next session server: none is written here.
    /// Over as soon as the hand-over is called off, also when the read loop cannot be started again.
    /// </summary>
    internal bool TypedRecordMoves => Volatile.Read(ref _typedRecordMoves) == 1;

    /// <summary>
    /// Stops reading the PTY without ending anything: the read loop is cancelled and awaited, so no
    /// byte is read after this returns true, and what was read is on the screen. Only a connection
    /// whose reads honour cancellation can be frozen (a blocking read would take the next chunk after
    /// the snapshot); false otherwise, or when the loop did not stop within <paramref name="timeout"/>
    /// — then the caller thaws it.
    /// </summary>
    internal async Task<bool> FreezeAsync(TimeSpan timeout)
    {
        if (!_connection.SupportsCancellableRead || _readTask is null || Volatile.Read(ref _disposed) == 1) return false;
        lock (_startOrFreeze)
        {
            if (NeverRan) return false; // it is being ended, which is not for another daemon to finish
            Volatile.Write(ref _typedRecordMoves, 1);
            Volatile.Write(ref _frozen, 1);
        }
        _readCts?.Cancel();
        return await ReadLoopStop.WithinAsync(_readTask, timeout).ConfigureAwait(false);
    }

    /// <summary>Undoes <see cref="FreezeAsync"/>: the read loop starts again from where it stopped.</summary>
    internal async Task ThawAsync()
    {
        Volatile.Write(ref _typedRecordMoves, 0);
        if (Volatile.Read(ref _frozen) == 0) return;
        if (_readTask is { } previous)
        {
            try { await previous.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Still inside a delivery to a wedged client: it ends on its own (the token is
                // cancelled); a second loop beside it would split the stream, so it is left to.
                ServerLog.Log($"Process {Id}: read loop did not stop for the thaw; leaving it frozen");
                return;
            }
        }
        Volatile.Write(ref _frozen, 0);
        if (Volatile.Read(ref _disposed) == 1) return;
        var old = _readCts;
        _readCts = new CancellationTokenSource();
        _pump.ReaderStops = _readCts.Token;
        old?.Dispose();
        SettleEarlierExit();
        _readTask = ReadOutputAsync(_readCts.Token);
    }

    /// <summary>
    /// The donor's last act for a terminal another daemon now serves: let go of it WITHOUT signalling
    /// the child or closing anything — no exit is reported, no transcript or resume record is
    /// touched, and a later <see cref="Dispose"/> is a no-op. The connection's copy of the master is
    /// left to the process's exit.
    /// </summary>
    internal void ReleaseForHandover()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _connection.ProcessExited -= OnProcessExited;
        Secrets.SecretUsage.Process.Forget(Model.Id);
        // A PTY-host terminal is told to stop routing here, so this daemon's exit never closes it.
        (_connection as PtyHost.HostPtyConnection)?.Release();
        lock (_turnChainLock) _turnChainClosed = true;
    }

    /// <summary>Output that follows the seeded screen, shown but not observed (<see cref="PtyOutputPump.SeedReplay"/>).</summary>
    internal void SeedReplay(IReadOnlyList<ReplayPiece> pieces)
    {
        _screenHoldsMore = true;
        foreach (var piece in pieces) _pump.SeedReplay(piece.Output, piece.Lost);
    }

    /// <summary>The adopter's half: the donor's screen, before the first live byte.</summary>
    internal void SeedScreen(string? snapshot)
    {
        if (snapshot is null) return;
        _screenHoldsMore = true;
        _pump.SeedScreenFromHandover(snapshot);
    }

    /// <summary>
    /// The donor's half: what the program said about itself (<see cref="HandedProgramState"/>), or null when it said
    /// nothing. The title is not here: it is on the screen, which the snapshot carries.
    /// </summary>
    internal LiveUpgrade.HandedProgramState? DescribeProgramState()
    {
        lock (_activityLock)
        {
            var vars = _userVars.Snapshot;
            var records = _programStatus.Count == 0 ? null : _programStatus.RecordsOldestFirst();
            if (_status is null && _progress is null && vars is null && _badges.IsEmpty && records is null && !_programStatus.AliasesMuted
                && !_agentSpoke && _title is null)
                return null;
            return new LiveUpgrade.HandedProgramState
            {
                Status = _status,
                ProgressState = _progress?.State,
                Progress = _progress?.Percent,
                UserVars = vars is null ? null : new Dictionary<string, string>(vars, StringComparer.Ordinal),
                Badges = _badges.IsEmpty ? null : _badges.ToList(),
                StatusRecords = records,
                AliasesMuted = _programStatus.AliasesMuted,
                AgentSpoke = _agentSpoke,
                Title = _title,
            };
        }
    }

    /// <summary>
    /// The adopter's half, after the screen is seeded (a snapshot can carry a reset, which clears the records) and
    /// before the first live byte. The donor's limits are re-applied: it is another build.
    /// </summary>
    internal void RestoreProgramState(LiveUpgrade.HandedProgramState? state)
    {
        if (state is null) return;
        lock (_activityLock)
        {
            _status = string.IsNullOrEmpty(state.Status) ? null : OscSignals.Clean(state.Status, OscSignals.MaxTextChars);
            _progress = string.IsNullOrEmpty(state.ProgressState) ? null
                : (state.ProgressState, state.Progress is { } p ? Math.Clamp(p, 0, 100) : null);
            _userVars.Clear();
            foreach (var (name, value) in state.UserVars ?? [])
                if (!string.IsNullOrEmpty(name) && value is not null) _userVars.Apply(new OscSignals.UserVar(name, value));
            var badges = (state.Badges ?? [])
                .Where(b => b is not null && ProcessBadges.IsName(b.Key, ProcessBadges.MaxKeyChars))
                .Take(ProcessBadges.MaxBadges)
                .Select(b => b with { Value = ProcessBadges.CleanValue(b.Value) });
            _badges = System.Collections.Immutable.ImmutableList.CreateRange(badges);
            _programStatus.Restore(state.StatusRecords ?? [], state.AliasesMuted);
            _agentSpoke = state.AgentSpoke ?? state.AliasesMuted;
            // After the screen seed: the donor's title stands even when its snapshot set none (or reset it).
            if (OscSignals.ParseTitle("2;" + (state.Title ?? "")) is { Length: > 0 } title) _title = title;
        }
    }

    /// <summary>
    /// The donor's half of what the daemon holds about this terminal's activity and that nothing re-derives: the
    /// agent's lifecycle report with how much input has come since it (the mark is a per-process counter, so it moves
    /// as a distance), an RPC report, the background work the agent reported and the hold it is under, the questions
    /// waiting on the user, and when output last came. Null when there is none of it.
    /// </summary>
    internal LiveUpgrade.HandedActivity? DescribeActivity()
    {
        var lastOutput = _pump.LastOutputAt;
        lock (_activityLock)
        {
            var waits = _userWaits.Select(w => new LiveUpgrade.HandedUserWait(w.Thread, w.Evidence))
                .Concat(_handedWaits.Select(h => new LiveUpgrade.HandedUserWait(h.Wait.Thread, h.Wait.Evidence)))
                .ToList();
            var activity = new LiveUpgrade.HandedActivity
            {
                Lifecycle = _lifecycle is { } lc
                    ? new LiveUpgrade.HandedLifecycle(lc.State, lc.Source, lc.Evidence, lc.At, Math.Max(0, InputCount - lc.InputMark), lc.Fired, Math.Max(0, Draft.AnswerSeq - lc.AnswerMark))
                    : null,
                Reported = _reported is { } r ? new LiveUpgrade.HandedReport(r.State, r.Evidence, r.At, _movedAt) : null,
                NeedsAtPrompt = _promptHold.Now is null ? null : _promptHold.All,
                HasReportedBackground = _hasReportedBackground,
                ReportedBackground = _reportedBackground,
                TurnFloor = _turnFloor,
                BackgroundFired = _backgroundFired,
                SubagentSawWorkAt = _subagentSawWorkAt,
                AgentSession = _agentSession,
                AgentSessionSince = _agentSession is null ? null : _agentSessionSince,
                Stop = _stopAccount is { } stop ? new LiveUpgrade.HandedStop(stop.WakeUps, stop.Asked, stop.At, stop.Said) : null,
                TurnOverSinceReport = _turnOverSinceReport,
                HeldFor = _heldFor,
                HeldAt = _heldFor is null ? null : _heldAt,
                UserWaits = waits.Count == 0 ? null : waits,
                LapsedWait = _userWaitLapsed is { } lapsed ? new LiveUpgrade.HandedUserWait(lapsed.Wait.Thread, lapsed.Wait.Evidence, lapsed.At) : null,
                LastOutputAt = lastOutput,
                Tools = _work.ToolsForHandover() is { Count: > 0 } tools ? tools.Select(t => new LiveUpgrade.HandedWork(t.Id, t.What, t.Since)).ToList() : null,
                Subagents = _work.SubagentsForHandover() is { Count: > 0 } subs ? subs.Select(t => new LiveUpgrade.HandedWork(t.Id, t.What, t.Since)).ToList() : null,
                LastHookAt = _work.LastHeardAt,
                TurnEndedAt = _work.FloorsForHandover.TurnEndedAt == DateTime.MinValue ? null : _work.FloorsForHandover.TurnEndedAt,
                SessionEndedAt = _sessionEndedAt,
                Announced = _work.AnnouncedForHandover() is { Count: > 0 } announced ? announced.ToList() : null,
                EndedSubagents = _work.EndedSubagentsForHandover() is { Count: > 0 } over ? over.Select(e => new LiveUpgrade.HandedEnd(e.Id, e.At)).ToList() : null,
                SubagentAccount = _work.AccountForHandover is { } account ? new LiveUpgrade.HandedSubagentAccount(account.At, [.. account.Running]) : null,
                Screen = _lastClassified is { } read ? new LiveUpgrade.HandedReading(read.State, read.Evidence) : null,
                Steps = _steps is { } steps ? new LiveUpgrade.HandedSteps(steps.Done, steps.Total) : null,
                RunningTasks = _runningTaskIds?.ToList(),
                Draft = Draft.ForHandover(),
                Suspended = IsSuspended,
                Unread = _unreadAnswers is { } unread ? new LiveUpgrade.HandedUnread(Math.Max(0, Draft.AnswerSeq - unread.ReadThrough), unread.At) : null,
                Arrow = UnseenArrow is { } arrow ? new LiveUpgrade.HandedArrow(arrow.Fingerprint, arrow.From, arrow.SeenAt) : null,
                Worked = _agentWorked,
                AskedForStatus = _askedForStatus,
                Answer = AnsweredPrompt is { Left: false } answer ? new LiveUpgrade.HandedAnswer(answer.PromptId, answer.Fingerprint, answer.SeenAt) : null,
            };
            return activity.IsEmpty ? null : activity;
        }
    }

    /// <summary>
    /// What an older donor, which names no account of the subagents, still tells: the Stop in force listed nothing that runs. Without
    /// it an agent that rests behind a lost subagent would keep its slot through the upgrade, until somebody prompts it.
    /// </summary>
    private static (DateTime At, IReadOnlyCollection<string> Running)? OlderDonorsAccount(LiveUpgrade.HandedActivity state) =>
        state is { Stop.WakeUps: not null, HasReportedBackground: true, ReportedBackground: null, BackgroundFired: { } at } ? (at, []) : null;

    /// <summary>
    /// The adopter's half, before the first live byte: the agent keeps the verdict it had (working, needs-input, held
    /// for background work) instead of being read from its screen until its next hook. A question that was waiting on
    /// the user still is (see <see cref="HandedUserWaitHold"/>); its answer settles it here as it would have there.
    /// </summary>
    internal void RestoreActivity(LiveUpgrade.HandedActivity? state, DateTime now)
    {
        if (state is null) return;
        _pump.RestoreLastOutputAt(state.LastOutputAt);
        if (state.Arrow is { Fingerprint: not null } arrow) UnseenArrow = new UnseenArrow(arrow.Fingerprint, arrow.From, arrow.OutputAt);
        if (state.Answer is { PromptId: not null, Fingerprint: not null } answer) AnsweredPrompt = new AnsweredPrompt(answer.PromptId, answer.Fingerprint, answer.OutputAt);
        lock (_activityLock)
        {
            if (state.Lifecycle is { } lc && !string.IsNullOrEmpty(lc.State))
                _lifecycle = new LifecycleReport(lc.State, lc.Source ?? "handover", Clip(lc.Evidence), lc.At, InputCount - Math.Max(0, lc.InputSinceMark), lc.Fired,
                    Draft.AnswerSeq - Math.Max(0, lc.AnswersSinceMark ?? lc.InputSinceMark));
            if (_lifecycle is { State: ActivityClassifier.NeedsInput }) _lastAsk = _lifecycle;
            _work.Restore(state.Tools?.Select(t => (t.Id, t.What, t.Since)), state.Subagents?.Select(t => (t.Id, t.What, t.Since)),
                state.LastHookAt, state.TurnEndedAt, state.Announced, state.EndedSubagents?.Select(e => (e.Id, e.At)),
                state.SubagentAccount is { } account ? (account.At, account.Running ?? []) : OlderDonorsAccount(state));
            if (state.SessionEndedAt is { } ended) _sessionEndedAt = ended;
            (_agentWorked, _askedForStatus) = (state.Worked, state.AskedForStatus);
            if (state.Reported is { } r && !string.IsNullOrEmpty(r.State)) (_reported, _movedAt) = ((r.State, Clip(r.Evidence), r.At), r.MovedAt);
            _promptHold.Restore(state.NeedsAtPrompt);
            _hasReportedBackground = state.HasReportedBackground;
            _reportedBackground = state.ReportedBackground is { Any: true } work ? work : null;
            _turnOverSinceReport = state.TurnOverSinceReport;
            _stopAccount = state.Stop is { } stop ? new StopAccount(stop.WakeUps, stop.Asked, stop.At, Said: stop.Said) : null;
            // An older donor names neither: its report in force is the only time known, and nothing older than that lands.
            _turnFloor = state.TurnFloor ?? _lifecycle?.Fired;
            _backgroundFired = state.BackgroundFired
                ?? (state.HasReportedBackground && _lifecycle is { Source: StopHookSource } lastStop ? lastStop.Fired : null);
            _subagentSawWorkAt = state.SubagentSawWorkAt;
            if (AgentHook.Id(state.AgentSession) is { } session) (_agentSession, _agentSessionSince) = (session, state.AgentSessionSince ?? DateTime.MinValue);
            else _sessionNotHanded = true;
            if (state.HeldFor is { } held && state.HeldAt is { } heldAt) { _heldFor = held; _heldAt = heldAt; }
            foreach (var w in state.UserWaits ?? [])
                if (!string.IsNullOrEmpty(w.Thread) && !_handedWaits.Any(h => h.Wait.Thread == w.Thread))
                    _handedWaits.Add((new UserWait(w.Thread, Clip(w.Evidence) ?? ""), now + HandedUserWaitHold));
            if (state.LapsedWait is { At: { } at } lapsed && !string.IsNullOrEmpty(lapsed.Thread))
                _userWaitLapsed = (new UserWait(lapsed.Thread, Clip(lapsed.Evidence) ?? ""), at);
            if (state.Screen is { } read && !string.IsNullOrEmpty(read.State))
                _lastClassified = new ActivityClassifier.Verdict(read.State, read.Evidence);
            if (state.Unread is { } unread) _unreadAnswers = (Draft.AnswerSeq - Math.Max(0, unread.Count), unread.At);
            if (UnderJobParent && state.Suspended) Volatile.Write(ref _suspended, 1);
            if (state.RunningTasks is { } running) _runningTaskIds = running.ToHashSet(StringComparer.Ordinal);
        }
        if (state.Steps is { } steps) ReportSteps(steps.Done, steps.Total);
        Draft.Restore(state.Draft);
        RefreshSuspended(); // it may have been resumed while nobody looked
        SignalActivityChange();

        static string? Clip(string? s) => s is null ? null : s.Length > MaxReportedEvidenceChars ? s[..MaxReportedEvidenceChars] : s;
    }

    /// <summary>
    /// A pipes process's line-protocol state for a live upgrade (docs/design/live-upgrade.md §4): its ring — the
    /// retained transcript, every chunk under its sequence — the /claude turn count, the partial line the turn reader
    /// holds, and the claude init reader with the conversation id it found. Taken frozen: the adopter's first read is
    /// the next byte of the same stream.
    /// </summary>
    internal LiveUpgrade.HandedPipeState DescribePipeState()
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process has line-protocol state");
        var (ring, lastOutput) = _pump.RingForHandover();
        return PipeStateWith(ring, lastOutput) with { ReadThrough = _readThrough };
    }

    /// <summary>Held by the read loop while it takes one chunk in, and by a crash note while it reads what the chunks left.</summary>
    private readonly object _chunkLock = new();

    /// <summary>
    /// A RUNNING pipes process's state for a crash note, with the offset in the PTY host's stream it is exact for. The ring
    /// goes as its counts only: its chunks are in the transcript, each with the offset it ends at
    /// (<see cref="PtyHost.PipeStreamMark"/>). The file may be behind this offset or ahead of it when the server crashes; the
    /// next one reads the two apart. Null when there is no transcript to come back from, or a secret's possible start is
    /// held back this instant.
    /// </summary>
    internal (LiveUpgrade.HandedPipeState State, long Offset)? CheckpointPipeState()
    {
        if (_pump.HasScreen || _record is not { } record) return null;
        lock (_chunkLock)
        {
            if (_pump.CheckpointPipe() is not { } now) return null;
            if (!_streamMarked.IsCompletedSuccessfully)
            {
                if (_streamMarked.IsFaulted) _streamMarked = record.MarkAsync(now.Offset);
                return null;
            }
            return (PipeStateWith(now.Counts, now.LastOutputAt), Math.Max(now.Offset, _readThrough));
        }
    }

    /// <summary>Whether <paramref name="offset"/> is still where <see cref="CheckpointPipeState"/> would be: nothing was read since.</summary>
    internal bool StandsAt(long offset)
    {
        lock (_chunkLock) return _pump.CheckpointPipe() is { } now && Math.Max(now.Offset, _readThrough) == offset;
    }

    private LiveUpgrade.HandedPipeState PipeStateWith(RingHandover ring, DateTime? lastOutput)
    {
        var assembler = _assembler?.ExportForHandover();
        var watcher = StreamWatcher?.ExportForHandover();
        var secrets = Secrets.SecretLeaseCache.Process.Snapshot().Select(l => l.Name).Concat(_unreadBefore ?? [])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new LiveUpgrade.HandedPipeState
        {
            Ring = ring,
            LastOutputAt = lastOutput,
            Turns = _turns?.ExportForHandover(),
            TurnTrackingRequested = Volatile.Read(ref _turnTrackingRequested) == 1,
            AtLineStart = _atLineStart,
            AssemblerTail = assembler is { } a ? Convert.ToBase64String(a.Tail) : null,
            AssemblerDiscarding = assembler?.Discarding ?? false,
            ClaudeInit = _claudeInit?.ExportForHandover(),
            ClaudeArgv = _claudeArgv,
            ClaudeCwd = _claudeCwd,
            TranscriptBound = _record is not null,
            WatcherTail = watcher is { } w ? Convert.ToBase64String(w.Tail) : null,
            WatcherDiscarding = watcher?.Discarding ?? false,
            Secrets = secrets.Count > 0 ? secrets : null,
        };
    }

    /// <summary>
    /// The adopter's half, before the first read. The ring is refilled under the donor's sequences without touching the
    /// transcript file (it has those bytes); later chunks append to the same file. <paramref name="claudeResume"/> is
    /// the record a /claude chat's conversation id is kept in, as at spawn.
    /// </summary>
    internal void RestorePipeState(LiveUpgrade.HandedPipeState state, TranscriptStore? transcripts, ProgramResumeTracker? claudeResume)
    {
        if (_pump.HasScreen) throw new InvalidOperationException("Only a pipes process has line-protocol state");
        if (state.Ring is { } ring) _pump.RestoreRingFromHandover(ring, state.LastOutputAt);
        if (state.Turns is { } turns) _turns?.RestoreFromHandover(turns);
        Volatile.Write(ref _turnTrackingRequested, state.TurnTrackingRequested ? 1 : 0);
        _atLineStart = state.AtLineStart;
        if (state.AssemblerTail is { } tail)
            _assembler = ResultLineAssembler.FromHandover(Convert.FromBase64String(tail), state.AssemblerDiscarding);
        if (claudeResume is not null && state.ClaudeArgv is { Length: > 0 } argv)
        {
            BindClaudeResume(claudeResume, argv, state.ClaudeCwd);
            if (state.ClaudeInit is { } init)
            {
                _claudeInit!.RestoreFromHandover(init);
                if (_claudeInit.SessionId is { } id && ClaudeResumeArgv.Build(argv, id, keepPrint: true) is { } resume)
                    claudeResume.Synthesize(new ResumeCommand(resume, state.ClaudeCwd));
            }
        }
        if (state.TranscriptBound && transcripts is not null)
        {
            // Not Begin: that rewrites the file, and the file is this conversation.
            _record = ChatRecord.OfClaude(transcripts, Model.Id);
            _pump.Stored = MirrorToTranscript;
        }
        _unreadBefore = state.Secrets;
        _readThrough = state.ReadThrough;
        _placeLost = state.AtUnknownPlace;
        if (state.Unread is { } first && state.Ring is { } held) _toReaders = held.Chunks[first..];
        if (state.LeftOut > 0) _pump.OutputMissing(state.LeftOut, through: (_connection as PtyHost.HostPtyConnection)?.Consumed);
    }

    /// <summary>
    /// What the transcript holds behind the state this process was restored with goes to its readers: once they are all
    /// wired, and before the first read.
    /// </summary>
    internal void ReadStoredToReaders()
    {
        lock (_chunkLock)
        {
            if (_placeLost) LosePlaceInStream();
            foreach (var chunk in _toReaders ?? [])
            {
                var said = Convert.FromBase64String(chunk.Data);
                // Output the file could not take: what ended there is not known. The line that says so ends the one cut there,
                // so what follows it is read from its start.
                if (PtyHost.PipeStreamMark.IsGap(said)) LosePlaceInStream();
                ReadToReaders(said, chunk.Seq);
            }
            _toReaders = null;
        }
    }

    /// <summary>The cell size the donor's window last reported, without a resize (the PTY already has it).</summary>
    internal void RestoreCellSize(CellPixelSize cell) => _cell = cell;

    private void OnProcessExited(object? sender, PtyExitedEventArgs e) => OnExited(UnheardExit.Of(e));

    /// <summary>Its program has ended. Runs twice when the event comes as the missed exit is found; the second changes nothing.</summary>
    private void OnExited(int exitCode)
    {
        Secrets.SecretUsage.Process.Forget(Model.Id);
        Interlocked.CompareExchange(ref _start, StartEnded, StartOpen);
        _startCheck?.Dispose();
        var readEnded = _exit.OnExitEvent(exitCode);
        Model.ExitCode = exitCode;
        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
        EndHeldReadIfClosed();
        SignalActivityChange();
        _pump.ProgramEnded();
        // The output may never end by itself (a Windows pseudoconsole keeps it open), so from now on its silence ends it.
        _drain.Known();

        // The read loop already ended without a code, so it reported nothing and never will.
        if (readEnded && Volatile.Read(ref _disposed) == 0)
            _ = EndThenReportAsync(exitCode);
    }

    private void ReportExitOnce(int exitCode)
    {
        if (!_exit.TryClaimReport()) return;
        // An exit the read loop did not see to its end: the keys the terminal took may have been read.
        Unread?.Close(null, returnsRefused: false);
        // The attached process exited (OSC 7501 lifetime): working, blocked and idle records go, done and error
        // stay. Here, after the read loop has ended, so a report written just before the exit is already applied.
        lock (_activityLock) _programStatus.DropTransient();
        SignalActivityChange();
        // The terminal ended while the daemon still held it: its program exited, so nothing is left
        // to resume — after the grace, unless the daemon is stopping by then (a child it takes down
        // with it is the terminal ending). A disposal never gets here with _disposed clear.
        // Nor is one that went with the PTY host the program's exit: how to resume it is what the window offers now.
        // Nor is a thread's that the daemon stopped to start again later.
        if (Volatile.Read(ref _disposed) == 0 && !KeepsResumeOnExit
            && _connection is not PtyHost.HostPtyConnection { HostLost: true }) _resume?.ForgetAfterGrace();
        // After the read loop has ended, so a result line written just before exit has already
        // ended its turn: the exit ends only what is still open.
        _turns?.OnExited(_turnSink);
        try
        {
            _onExited?.Invoke(Model.SessionManagerId, Id, exitCode);
        }
        finally
        {
            // Set only after the callback: ExitReported gates the index prune, and a prune
            // landing between the claim and the callback would drop the owner it notifies.
            Interlocked.Exchange(ref _exitReportedAt, DateTime.UtcNow.Ticks);
            Interlocked.Exchange(ref _exitReported, 1); // a full fence: WhenEnded writes its callback, then reads this
            TellEnded();
            _exitSettled.TrySetResult();
            // A holder of remote terminals runs, and keeps the sign-in, while a session server has one of its terminals. An ended
            // one has nothing left to give: not kept until the sweep, which knows none without a session.
            if (_connection is PtyHost.HostPtyConnection { Client.LeavesWithLast: true } held) held.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Secrets.SecretUsage.Process.Forget(Model.Id);
        _resume?.Dispose();
        _startCheck?.Dispose();

        _readCts?.Cancel();
        _connection.ProcessExited -= OnProcessExited;
        // The process is gone from here on: its turn chain is dropped, and an open turn ends.
        lock (_turnChainLock) _turnChainClosed = true;
        _turns?.OnExited(null);

        if (Model.State != ProcessModelState.Exited)
        {
            // Escalates past an ignored SIGHUP (PtyTermination); no wait after the hard kill —
            // SIGKILL is not refusable, and the connection is closed next regardless.
            try { PtyTermination.Terminate(_connection, TimeSpan.FromSeconds(1), TimeSpan.Zero); }
            catch { }
        }

        try { _readTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch { }

        _readCts?.Dispose();
        _drain.Dispose();
        _connection.Dispose();
        // The pump's deliver gate is dropped, never disposed (see PtyOutputPump): a waiter parked
        // behind an in-flight drain takes it, finds no client or a dead process, and returns.

        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
        _exitSettled.TrySetResult();
    }
}

/// <summary>
/// A <c>process.input</c> write that threw from the write or the flush (B11): some bytes may have
/// reached the program. Never retried; answered with the refusal code <c>delivery-uncertain</c>.
/// </summary>
internal sealed class InputDeliveryUncertainException(Exception inner)
    : IOException("The input may not have been delivered", inner);
