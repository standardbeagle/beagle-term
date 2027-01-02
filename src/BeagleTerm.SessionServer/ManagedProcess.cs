using System.Collections.Concurrent;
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
///
/// <para>
/// This file holds its start, its chat turns, its read loop, who holds it, its suspension and its end. What it is doing
/// (<c>.Activity</c>), what the program says about itself (<c>.ProgramStatus</c>), what is typed into it (<c>.Input</c>), what is
/// kept of it on file (<c>.Records</c>) and its handover to the next daemon (<c>.LiveUpgrade</c>) have a file each.
/// </para>
/// </summary>
internal sealed partial class ManagedProcess : IExitedPtyHolder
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
