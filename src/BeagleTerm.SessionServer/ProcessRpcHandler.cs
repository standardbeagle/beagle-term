using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles process.* RPC methods: run (standalone), spawn, list, kill, input, resize.
/// process.spawn creates PTY processes owned by a SessionManagerInstance.
/// </summary>
internal sealed partial class ProcessRpcHandler : RpcHandlerBase, IHandoverParticipant
{
    private static readonly TimeSpan ProcessRunTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;

    /// <summary>
    /// Global index of all managed processes by processId for O(1) lookup.
    ///
    /// Keyed to PROCESS lifetime, not client lifetime: a spawned process belongs to its session
    /// manager, which outlives the connection under the tmux model, so the entry must survive a
    /// disconnect or a reconnecting client could never resolve its own process again. Pruned when
    /// the process exits (<see cref="OnProcessExited"/>) and by <see cref="PruneExitedProcesses"/>
    /// for processes torn down without an exit event (e.g. their session manager was swept).
    /// </summary>
    private readonly ConcurrentDictionary<string, ManagedProcess> _processIndex = new();

    /// <summary>
    /// The wire shape of a process's activity, or null once it has exited. Optional on the wire: an
    /// older daemon omits it and a client treats absence as "unknown", never as "idle".
    /// </summary>
    internal static object? ActivityWire(ManagedProcess process, DateTime now) =>
        process.CurrentActivity(now) is { } v ? new { state = v.State, evidence = v.Evidence } : null;

    /// <summary>
    /// A process that is still alive, for operation.cancel. Alive is "not Exited", not "Running": a
    /// backgrounded or detached process is alive and is exactly what a headless client wants to stop.
    /// </summary>
    internal bool TryGetLiveProcess(string processId, out ManagedProcess managed) =>
        _processIndex.TryGetValue(processId, out managed!) && managed.Model.State != ProcessModelState.Exited;

    /// <summary>This daemon has the process: it runs, or has exited and is still being retired (its last output read, its exit told).</summary>
    internal bool HasProcess(string processId) => _processIndex.ContainsKey(processId);

    /// <summary>
    /// The process runs, or has ended and its end is still to be told (<see cref="ExitObserved"/>), with its exit code. Who keeps a
    /// record of how it ended waits for that: a process whose last output is still being read already counts as exited.
    /// </summary>
    internal bool RunsOrEndIsUntold(string processId) =>
        _processIndex.TryGetValue(processId, out var managed) && (managed.Model.State != ProcessModelState.Exited || !managed.ExitReported);

    /// <summary>Every indexed process that is not over, for the activity publisher's poll.</summary>
    internal IEnumerable<ManagedProcess> LiveProcesses() =>
        _processIndex.Values.Where(p => p.Model.State != ProcessModelState.Exited);

    /// <summary>The connected clients that declared themselves the user's window.</summary>
    internal IEnumerable<ServerClient> WindowClients() => _clients.Values.Where(c => c.IsWindow);

    /// <summary>The connected client currently holding a process's exit notifications, if any.</summary>
    internal bool TryGetOwnerClient(string processId, out ServerClient client)
    {
        client = null!;
        return _processOwners.TryGetValue(processId, out var ownerId) && _clients.TryGetValue(ownerId, out client!);
    }

    /// <summary>The id of the connected client holding <paramref name="processId"/>, or null.</summary>
    internal string? HolderClientIdOf(string processId) =>
        TryGetOwnerClient(processId, out var owner) ? owner.Id : null;

    /// <summary>Test seam: name the client that owns an indexed process.</summary>
    /// <summary>
    /// Sends <paramref name="process"/>'s pending OSC notifications to <paramref name="owner"/> as
    /// <c>process.notify</c>, or forgets them when nobody owns it — a notification is news once.
    /// The one place they are sent: the activity tick and the exit path both call it.
    /// </summary>
    internal static IReadOnlyList<(string Title, string Body)> DeliverNotifications(ManagedProcess process, ServerClient? owner)
    {
        var notes = process.TakeNotifications();
        if (owner is null) return notes;
        foreach (var (title, body) in notes)
        {
            _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.notify", new
            {
                processId = process.Model.Id,
                sessionManagerId = process.Model.SessionManagerId,
                title,
                body,
            }), CancellationToken.None);
        }
        return notes;
    }

    internal void SeedOwnerForTest(string processId, string clientId) => _processOwners[processId] = clientId;

    /// <summary>
    /// The clock process.listActivity reads activity at, and a process.reportActivity report is stamped with. Test
    /// hook: a test host on a fake clock sets it (with <see cref="ManagedProcess.StatusClock"/>).
    /// </summary>
    internal TimeProvider ActivityClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Set by the <see cref="ActivityPublisher"/>: asks it for an early tick. Every indexed process is
    /// wired to it (<see cref="ManagedProcess.ActivityNudge"/>) through a forwarder, so a process
    /// indexed before the publisher exists is still heard.
    /// </summary>
    internal Action? ActivityNudge { get; set; }

    /// <summary>Settles a process's unread ended turn (<see cref="ActivityPublisher.Settle"/>), once wired.</summary>
    internal Func<string, long?, bool>? SettleOutcome { get; set; }

    /// <summary>A process's unread ended turn (<see cref="ActivityPublisher.OutcomeOf"/>), once wired: listed with its row.</summary>
    internal Func<string, ActivityPublisher.TurnOutcome?>? OutcomeOf { get; set; }

    /// <summary>
    /// The project a directory is in on this host (<c>PostRpcHandler.ProjectFor</c>: its repository, else its folder),
    /// or null when it is in none; once wired. A listed row carries the project its terminal was started in, so a
    /// client can group terminals by project without reading a path.
    /// </summary>
    internal Func<string?, (string Key, string Name)?>? ProjectOfCwd { get; set; }

    /// <summary>
    /// The branch a directory's checkout is on (<see cref="TerminalPlaceFacts.BranchOf"/>), or null; once wired. A listed
    /// row's project carries it, so two terminals in one repository on different branches are told apart.
    /// </summary>
    internal Func<string?, string?>? BranchOfCwd { get; set; }

    /// <summary>The home directory a terminal's folder label is relative to (<see cref="TerminalPlaceFacts.FolderLabel"/>).</summary>
    internal string? HomeDirectory { get; set; } = SafeHome();

    private static string? SafeHome()
    {
        try { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } h ? h : null; }
        catch (Exception) { return null; }
    }

    private void NudgeActivity() => ActivityNudge?.Invoke();

    /// <summary>
    /// The user typed into a terminal (<see cref="ManagedProcess.UserTyped"/>), by process id; set by the
    /// daemon to <see cref="InboxFollow"/>. Every indexed process is wired to it through a forwarder.
    /// </summary>
    internal Action<string>? UserActed { get; set; }

    private void OnUserTyped(ManagedProcess process) => UserActed?.Invoke(process.Model.Id);

    /// <summary>The environment variable a spawner names its parent in (<c>op start --report-to</c>).</summary>
    internal const string ReportToEnvVar = "BEAGLE_REPORT_TO";

    /// <summary>What a linked process's exit is reported with: who it was, what ran, how it ended.</summary>
    internal sealed record ExitReport(
        string ProcessId, string? PaneId, string Name, string ReportTo, string Command, int? ExitCode, string? Tail, bool NeverRan = false)
    {
        /// <summary>What it says instead of an exit code: a server stop cut the process off (<see cref="ReportCutOff"/>).</summary>
        public string? CutOff { get; init; }
    }

    /// <summary>
    /// Set by <see cref="MessageRpcHandler"/>: delivers a linked process's exit to the parent it was
    /// started to report to. Invoked BEFORE the process leaves the index, so its pane still resolves.
    /// </summary>
    internal Action<ExitReport>? ExitReported { get; set; }

    /// <summary>
    /// Set by <see cref="MessageRpcHandler"/>: hears each live process's verdict from the activity tick,
    /// for the idle mailbox ping (<see cref="MailboxPing.Observe"/>).
    /// </summary>
    internal Action<ManagedProcess, ActivityClassifier.Verdict>? MailboxActivity { get; set; }

    /// <summary>
    /// Set by <see cref="MessageRpcHandler"/>: how many messages wait unread in a process's mailbox. The daemon's word,
    /// said on every <c>process.activity</c> and listing row (<see cref="MailWire"/>); no client counts for itself.
    /// </summary>
    internal Func<ManagedProcess, int>? UnreadMailOf { get; set; }

    /// <summary>The <c>mail</c> field of an activity frame or row; null only where nothing keeps mailboxes.</summary>
    internal static object? MailWire(int? unread) => unread is { } n ? new { unread = n } : null;

    /// <summary>
    /// Raised once a process leaves the index, by exit (<see cref="OnProcessExited"/>) or by the
    /// backstop (<see cref="PruneExitedProcesses"/>). Set by <see cref="Surfaces.SurfaceRpcHandler"/>:
    /// its surfaces close with it.
    /// </summary>
    internal Action<string>? ProcessGone { get; set; }

    private void RaiseProcessGone(string processId)
    {
        // Its watchers are told it ended (a no-op after OnProcessExited, which ends them with the code).
        EndWatches(processId, exitCode: null);
        // Its token goes with it: a leftover tool still holding it acts as nobody.
        ProcessTokens.Revoke(processId);
        _lastScreenSinks.TryRemove(processId, out _);
        // An agent terminal disposed without an exit of its own still ends for its chat (a no-op after OnProcessExited).
        ReportAgentTerminalExit(processId, null, null);
        // Its end-with-parent children go with it — every way out of the index passes here.
        EndChildrenOf(processId);
        _provenParent.TryRemove(processId, out _);
        PassOnStarted(processId);
        _hostUse.Forget(processId);
        OnlyWaits.Forget(processId);
        ForgetLineage(processId);
        AutoContinue?.Forget(processId);
        RestartFactsChanged?.Invoke();
        try { ProcessGone?.Invoke(processId); }
        catch (Exception ex) { ServerLog.Log($"process.gone: {processId} subscriber failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// processId -> (parent, command line) for processes spawned with <see cref="ReportToEnvVar"/>.
    /// Only an agent's own hook ever read that variable (<c>bctl activity report</c>), so an
    /// operation that was a build or a test run — `op start --report-to self -- tman gate` — told its
    /// parent nothing when it finished, which is the one thing the flag promised. The daemon sees every
    /// exit and outlives the bctl that started it, so the report is made here.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Parent, string Command)> _reportTo = new();

    /// <summary>
    /// child processId -> parent processId, for a report-to link the SPAWNER proved it is the parent of
    /// (its token named the parent, or a window spawned it). <see cref="IsRelated"/> reads only these: a
    /// <c>reportTo</c> is otherwise just text, and an unproven one would let any client make itself
    /// "related" to a terminal the user holds.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _provenParent = new(StringComparer.Ordinal);

    /// <summary>
    /// child processId -> the terminal whose own program started it, proven by its token (<see cref="CallerIdentity"/>),
    /// whether or not it asked for a parent link: what still runs under an agent (<see cref="LiveUnder"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _startedBy = new(StringComparer.Ordinal);

    internal void RecordStarter(string childId, string? starterId)
    {
        if (starterId is not null && starterId != childId) _startedBy[childId] = starterId;
    }

    /// <summary>The terminals and operations that <paramref name="processId"/>'s program started, and those started from them, that still run.</summary>
    private List<ManagedProcess> LiveUnder(string processId)
    {
        var links = _startedBy.ToArray();
        var live = new List<ManagedProcess>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { processId };
        var open = new Queue<string>([processId]);
        while (open.TryDequeue(out var parent))
            foreach (var (child, starter) in links)
            {
                if (starter != parent || !seen.Add(child)) continue;
                open.Enqueue(child);
                if (TryGetLiveProcess(child, out var p)) live.Add(p);
            }
        return live;
    }

    /// <summary>
    /// The terminals over a process, nearest first: the one whose program started it, the one that started that, and so on. Only links
    /// recorded from a token (<see cref="RecordStarter"/>).
    /// </summary>
    internal IReadOnlyList<string> StartersOf(string processId)
    {
        var over = new List<string>();
        for (var at = processId; ; at = over[^1])
        {
            if (_startedBy.TryGetValue(at, out var up)) { if (up == processId || over.Contains(up)) return over; over.Add(up); continue; }
            if (_endedStarters.TryGetValue(at, out var before)) over.AddRange(before.Where(id => id != processId && !over.Contains(id)));
            return over;
        }
    }

    /// <summary>
    /// Who started a process that has ended: its run can outlive it (an operation that was stopped, and the run it waited for), and is
    /// still theirs. The last <see cref="MaxEndedStarters"/> are kept.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _endedStarters = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _endedOrder = new();
    internal const int MaxEndedStarters = 4096;

    /// <summary>
    /// The agent to tell about what <paramref name="processId"/> runs: itself, or, when no agent is at work in it (an operation that only
    /// waits for a run), the nearest live agent over it. Itself when there is none.
    /// </summary>
    internal string AgentOver(string processId)
    {
        return RunsAgent(processId) ? processId : StartersOf(processId).FirstOrDefault(RunsAgent) ?? processId;
    }

    /// <summary>Whether an agent is at work in a terminal, and not a person at its prompt.</summary>
    internal bool RunsAgent(string processId) =>
        TryGetLiveProcess(processId, out var p) && p.CurrentActivity(DateTime.UtcNow) is not null && p.DetectedAgent is not null;

    /// <summary>What a terminal that has gone had started goes on under the one that started it.</summary>
    private void PassOnStarted(string processId)
    {
        if (!_startedBy.TryGetValue(processId, out var starter)) return;
        // Kept, and its children moved, before the link goes: whoever asks meanwhile finds the way up.
        if (_endedStarters.TryAdd(processId, StartersOf(processId))) _endedOrder.Enqueue(processId);
        while (_endedStarters.Count > MaxEndedStarters && _endedOrder.TryDequeue(out var oldest)) _endedStarters.TryRemove(oldest, out _);
        foreach (var (child, by) in _startedBy)
            if (by == processId) _startedBy.TryUpdate(child, starter, by);
        _startedBy.TryRemove(processId, out _);
    }

    /// <summary>
    /// A process's name for a log or an event. A command adopted from a shell is named after its first word, which can
    /// be an assignment (<c>TOKEN=… npm</c>): such a name is replaced by the program's.
    /// </summary>
    private static string LogNameOf(ManagedProcess managed) =>
        managed.Model.Name is { Length: > 0 } name && !managed.Model.Command.StartsWith(name, StringComparison.Ordinal)
            ? name : CommandLog.Program(managed.Model.Command);

    /// <summary>The per-process callbacks every indexed process carries.</summary>
    private void WireIndexed(ManagedProcess managed)
    {
        Indexed?.Invoke(managed.Id);
        managed.SuspensionChanged = (process, suspended) => PublishSuspension(process, suspended);
        managed.ActivityNudge = NudgeActivity;
        managed.FolderChanged = RestartFactsChanged;
        RestartFactsChanged?.Invoke();
        managed.UserTyped = OnUserTyped;
        // The program, never its arguments: a command line can carry a token, and events are logged.
        Bus?.Emit(Events.EventTypes.ProcessStarted, EventSubjectOf(managed), new
        {
            command = CommandLog.Program(managed.Model.Command),
            args = CommandLog.Args(managed.Model.Command, managed.Model.Args),
            name = Events.EventTypes.Bound(LogNameOf(managed), 128),
            kind = managed.Model.Kind.ToString().ToLowerInvariant(),
        });
    }

    /// <summary>What to tell when a terminal has ended, when the person started it (FirstTaskRpcHandler.WatchFor); set by the server.</summary>
    internal Func<ServerClient, JsonRpcRequest, Action?>? PersonsTask { get; set; }

    /// <summary>A process of this daemon's is in the index, live: spawned, or taken over from another daemon.</summary>
    internal Action<string>? Indexed { get; set; }

    /// <summary>The daemon's event bus, once wired (<see cref="SessionServer"/>); null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    /// <summary>Recognises build/test/lint commands and follows them to their outcome (docs/features/checks.md); null in tests that do not care.</summary>
    internal Checks.CheckTracker? Checks { get; set; }

    /// <summary>What an event about <paramref name="managed"/> names: the process, its pane and session manager.</summary>
    internal Events.EventSubject EventSubjectOf(ManagedProcess managed) => new(
        ProcessId: managed.Id,
        PaneId: _panes.TryGet(managed.Id, out var pane) ? PaneRegistry.PaneId(pane.Number) : null,
        SessionManagerId: managed.Model.SessionManagerId,
        Tags: TagsOf(managed.Id) is { Count: > 0 } tags ? tags : null);

    /// <summary>
    /// Publishes a command's terminal (<see cref="SessionHostTerminal"/>) as a process of <paramref name="sm"/>, owned by
    /// the session's client - <c>process.attach</c>, input, resize and <c>process.exited</c> then treat it as any spawned
    /// PTY. Returns its process id, or null when the session will not take it.
    /// </summary>
    internal string? AdoptCommandTerminal(SessionManagerInstance sm, CommandTerminal terminal, string command,
        Action<string?>? onLastScreen = null)
    {
        var managed = sm.AdoptCommandTerminal(terminal, command, OnProcessExited);
        if (managed is null) return null;
        if (onLastScreen is not null) WhenExitedReadLastScreen(managed.Id, onLastScreen);
        _commandTerminals[managed.Id] = 0;
        _processIndex.TryAdd(managed.Id, managed);
        if (sm.ClientId is { Length: > 0 } owner) _processOwners[managed.Id] = owner;
        WireIndexed(managed);
        // The command line as the session ran it: a build typed at a PowerShell prompt is a check too.
        if (Checks?.Start(managed.Id, sm.Id, command, null, sm.Cwd) is { } check) managed.ObserveOutput(check.Feed);
        ServerLog.Log($"process.adopt: id={managed.Id} sm={sm.Id} terminal={terminal.SlavePath} command={CommandLog.Name(command)}");
        return managed.Id;
    }

    /// <summary>
    /// processId -> what to do with its last screen. A command's terminal closes with its command, and its process with it;
    /// what the terminal showed is all the record of what the command's programs printed (none of it reached the console
    /// timeline), so its last screen is handed over at exit, while the screen can still be read.
    /// </summary>
    private readonly ConcurrentDictionary<string, Action<string?>> _lastScreenSinks = new(StringComparer.Ordinal);

    /// <summary>The most of a terminal's last screen (scrollback included) handed to a last-screen sink.</summary>
    internal const int MaxLastScreenLines = 1000;
    internal const int MaxLastScreenChars = 128 * 1024;

    /// <summary>
    /// Calls <paramref name="sink"/> with <paramref name="processId"/>'s last screen as plain text (null when it has no
    /// screen or it cannot be read) when the process exits. Once: a pruned process never calls it.
    /// </summary>
    internal void WhenExitedReadLastScreen(string processId, Action<string?> sink) => _lastScreenSinks[processId] = sink;

    private void DeliverLastScreen(string processId, ManagedProcess? exiting)
    {
        if (!_lastScreenSinks.TryRemove(processId, out var sink)) return;
        var screen = exiting?.Pump.TryScreenTail(MaxLastScreenLines, MaxLastScreenChars);
        try { sink(screen); }
        catch (Exception ex) { ServerLog.Log($"process.exited: {processId} last screen not recorded: {ex.GetType().Name}"); }
    }

    /// <summary>Test seam: index a process without spawning one.</summary>
    internal void SeedProcessForTest(ManagedProcess process)
    {
        _processIndex[process.Model.Id] = process;
        process.ActivityNudge = NudgeActivity;
        process.UserTyped = OnUserTyped;
    }

    /// <summary>Test seam: what a process leaving the index does (token revoked, surfaces closed).</summary>
    internal void RaiseProcessGoneForTest(string processId) => RaiseProcessGone(processId);

    // processId -> currently-owning clientId. Of the connections that are no window, process.exited reaches the owner alone,
    // so this is re-pointed on every attach and dropped when that client disconnects.
    // Unlike the index, this IS client-scoped.
    private readonly ConcurrentDictionary<string, string> _processOwners = new();

    // Where a pipes process's stream outlives the daemon; null when persistence is off.
    private readonly TranscriptStore? _transcripts;

    // How each spawned process ended, readable by id from any client. Null in tests that do not care.
    private readonly OperationStore? _operations;

    public ProcessRpcHandler(
        ConcurrentDictionary<string, SessionManagerInstance> sessionManagers,
        ConcurrentDictionary<string, ServerClient> clients,
        TranscriptStore? transcripts = null,
        OperationStore? operations = null)
    {
        _sessionManagers = sessionManagers;
        _clients = clients;
        _transcripts = transcripts;
        _operations = operations;
        TileStarts.IsLive = id => TryGetLiveProcess(id, out _);
        Register("process.transcript", RpcWork.Plumbing, HandleProcessTranscript);
        Register("chat.history", RpcWork.Plumbing, HandleChatHistory);

        Register("process.run", RpcWork.NewWork, HandleProcessRun);
        Register("process.spawn", RpcWork.NewWork, HandleProcessSpawn);
        RegisterTemplateMethods();
        RegisterWindowsShellMethods();
        Register("process.list", RpcWork.Plumbing, HandleProcessList);
        Register("process.kill", RpcWork.Plumbing, HandleProcessKill);
        Register("process.input", RpcWork.Plumbing, HandleProcessInput);
        Register("process.takeUnread", RpcWork.Plumbing, HandleTakeUnread);
        Register(TypingMethod, RpcWork.Plumbing, HandleTyping);
        // W5: `device: true` on process.input and msg.send holds a paired phone's typing to the device rules (agent
        // terminals unless fullTerminal, never a secret prompt, never beside a desktop draft). A relay types for a
        // phone only into a daemon that says so: an older one would ignore the flag and take the W1 rules.
        Feature(DeviceInputFeature);
        Feature(AtPromptInputFeature);
        Register("process.resize", RpcWork.Plumbing, HandleProcessResize);
        Register("process.ackOutput", RpcWork.Plumbing, HandleProcessAckOutput);
        Register("process.background", RpcWork.Plumbing, HandleProcessBackground);
        Register("process.foreground", RpcWork.Plumbing, HandleProcessForeground);
        Register("process.resume", RpcWork.Plumbing, HandleProcessResume);
        Register("process.detach", RpcWork.Plumbing, HandleProcessDetach);
        Register("process.attach", RpcWork.Plumbing, HandleProcessAttach);
        Register("process.reportActivity", RpcWork.Plumbing, HandleReportActivity);
        Register("process.openUrl", RpcWork.Plumbing, HandleOpenUrl);
        Register("process.followUrl", RpcWork.Plumbing, HandleFollowUrl);
        Register("process.listActivity", RpcWork.Plumbing, HandleListActivity);
        RegisterWhyMethods();
        RegisterPromptMethods();
        Register("process.waitActivity", RpcWork.Plumbing, HandleWaitActivity);
        Register("process.settleOutcome", RpcWork.Plumbing, HandleSettleOutcome);
        Register("process.pressBadge", RpcWork.Plumbing, HandlePressBadge);
        // process.reportActivity {badges, clearBadges}: a terminal's own status badges (ProcessBadges), pressed
        // through process.pressBadge and delivered as process.badgeClicked.
        Feature("process.reportActivity.badges");
        Register("process.preview", RpcWork.Plumbing, HandlePreview);
        RegisterWatchMethods();
        RegisterPaneMethods();
        RegisterUnplacedMethods();
        RegisterResolvePathMethods();
        RegisterTagMethods();
        RegisterReadonlyMethods();
        RegisterLookMethods();
        RegisterWaitAttentionMethods();
        RegisterProjectTerminalMethods();
        RegisterNameMethods();
        InitChatQueue();
        RegisterClaudeTerminalMethods();
        RegisterChatPlaceMethods();
        _panes.Changed = (processId, pane, opened) => Bus?.Emit(
            opened ? Events.EventTypes.PaneOpened : Events.EventTypes.PaneClosed,
            new Events.EventSubject(ProcessId: processId, PaneId: PaneRegistry.PaneId(pane.Number),
                Tags: TagsOf(processId) is { Count: > 0 } tags ? tags : null),
            new { window = PaneRegistry.WindowId(pane.Window), title = Events.EventTypes.Bound(pane.Title, 128) });
    }

    /// <summary>The daemon's repository identities, as <see cref="SmRpcHandler.Repos"/>; shared when wired.</summary>
    internal RepoIdentityCache Repos { get; set; } = new();

    /// <summary>A program was started in a directory: its project is recorded as opened there (ProjectRegistry).</summary>
    internal Action<string?, RepoIdentity>? Opened { get; set; }

    private RepoIdentity ReadRepo(string? cwd)
    {
        try
        {
            var identity = Repos.Get(cwd);
            Opened?.Invoke(cwd, identity);
            return identity;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"repo identity read for a spawn cwd failed: {ex.GetType().Name}");
            return RepoIdentity.Failed;
        }
    }

    private async Task HandleProcessSpawn(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionManagerId = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionManagerId' parameter", cancellationToken);
            return;
        }

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, sessionManagerId, cancellationToken);
            return;
        }

        // "Start again" on a spawn whose agent-slot wait ended without starting: the request is the one
        // this daemon kept (RefusedSpawns), with this request's own correlation id, geometry, caller and
        // session manager (looked up first, so a refusal for a manager this daemon
        // lost keeps the record for the resend) — and from here it is an ordinary spawn, so it waits for a slot again.
        // Read from the request as sent: a respawn's recorded params never carry it.
        var autoContinueAsk = request;
        if (request.GetStringParam("respawnOf") is { } respawnOf)
        {
            if (respawnOf.Length > 64 || RefusedSpawns.Take(respawnOf, client.Id, request.Params) is not { } recorded)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "That start is no longer remembered here; run the command again", new { reason = "respawn-gone" }, cancellationToken);
                return;
            }
            request = request with { Params = recorded };
        }

        // Decided before the start is claimed for what it continues: a refused one must not stand in the user's way (Run again).
        if (ContinueOf(autoContinueAsk) is { } named)
        {
            client.TryDeclareWindow(autoContinueAsk);
            if (Ledger?.Peek(named) is { } record
                && !record.MayBeTakenBy(client.IsWindow || client.IsReturningWindow || client.IsDaemonSelf, request.GetStringParam("command") ?? "", ArgsOf(request)))
            {
                ServerLog.Log($"process.spawn: {client.Id} may not go on as {named}: another command, and not from a window; its record stays");
                autoContinueAsk = WithoutContinueOf(autoContinueAsk);
                request = WithoutContinueOf(request);
            }
        }

        // A tile's command is started once, whichever window asks, and however many (TileStarts).
        var asked = request;
        // An inline terminal: the console process it is for, so that a shutdown before its window has recorded it ends it too.
        using var inline = TileStarts.StartingInline(asked.GetStringParam("ownerProcessId"));
#if STATEWALK_SEAMS
        if (inline is not null) StatewalkSeams.At("process.spawn.inline");
#endif
        await StartOnceAsync(client, asked, ContinueOf(autoContinueAsk),
            start => StartForThreadAsync(client, asked,
                (ask, begun, account) => StartProcessAsync(client, ask, autoContinueAsk, sessionManagerId, sm, start, inline, cancellationToken, begun, account),
                cancellationToken), cancellationToken);
    }

    private async Task StartProcessAsync(ServerClient client, JsonRpcRequest request, JsonRpcRequest autoContinueAsk,
        string sessionManagerId, SessionManagerInstance sm, TileStarts.Start? start, TileStarts.InlineStart? inline, CancellationToken cancellationToken,
        Action<ManagedProcess>? begun = null, string? account = null)
    {
        // Non-positive means "not measured yet" (a terminal spawned before layout) and gets the
        // default, as a missing value does; only an oversized geometry is refused.
        var cols = GetIntParam(request, "cols") is int c and > 0 ? c : 80;
        var rows = GetIntParam(request, "rows") is int r and > 0 ? r : 24;
        if (!TerminalGeometry.IsValid(cols, rows))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                TerminalGeometry.InvalidMessage, cancellationToken);
            return;
        }

        if (AsksForRemoteTerminal(request))
        {
            await StartRemoteTerminalAsync(client, request, ContinueOf(autoContinueAsk), sm, start, inline, cols, rows, begun, cancellationToken);
            return;
        }

        // An agent template (ProcessRpcHandler.Templates) stands in for command/args, cwd and env.
        var (templateRefused, templated) = await ResolveTemplateAsync(client, request, "command", cancellationToken);
        if (templateRefused) return;

        string[]? args = templated?.Expanded.Args;
        if (templated is null && request.GetParam("args") is { } argsEl && argsEl.ValueKind == JsonValueKind.Array)
        {
            args = argsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
        }

        // Default TRUE: every existing caller spawns something that draws (/x, shells), and a
        // client that predates this parameter must keep getting a terminal.
        var usePty = request.GetParam("usePty") is { } ptyEl && ptyEl.ValueKind == JsonValueKind.False
            ? false
            : true;
        var command = templated?.Expanded.Command ?? ResolveSpawnCommand(request.GetStringParam("command"), usePty);
        // The bound its desktop keeps it by (DesktopRpcHandler): said now, not found missing after a reload.
        if (!LaunchLimits.Fits(command, args))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "The command line is too long to start", new { reason = "command-too-long" }, cancellationToken);
            return;
        }

        // Optional working directory, so an operation can start somewhere other than where the session
        // happens to be. Absent keeps the session's cwd (every existing caller).
        // A restart of a terminal a stop or replace cut off starts where its work WAS (the ledger's record), and a split
        // or new pane opened from a terminal starts where that terminal IS: facts the caller cannot have (WorkCwd).
        // Either one stands in for the caller's cwd, which only says where the terminal was first started.
        string? cwd = WorkCwd.ForSpawn(
            ContinueOf(autoContinueAsk) is { } restartOf
                ? RestartRecord?.Peek(restartOf) is { } lost ? lost.FolderInsteadOf(request.GetStringParam("cwd")) : Ledger?.Peek(restartOf)?.Cwd : null,
            BesideCwd(request.GetStringParam("cwdOf")));
        if (cwd is null && request.GetStringParam("cwd") is { Length: > 0 } requestedCwd)
        {
            if (!Path.IsPathRooted(requestedCwd) || !Directory.Exists(requestedCwd))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "cwd must be an existing absolute directory", new { reason = "bad-cwd" }, cancellationToken);
                return;
            }
            cwd = requestedCwd;
        }

        // Optional extra environment, BEAGLE_-prefixed names only: it exists so a spawner can link a child
        // to itself (BEAGLE_REPORT_TO), not to reshape the child's environment.
        Dictionary<string, string>? extraEnv = null;
        if (request.GetParam("env") is { ValueKind: JsonValueKind.Object } envEl)
        {
            extraEnv = new Dictionary<string, string>();
            foreach (var prop in envEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String || prop.Value.GetString() is not { Length: <= 512 } val
                    || !prop.Name.StartsWith("BEAGLE_", StringComparison.Ordinal) || prop.Name.Length > 64
                    || prop.Name == SessionManagerInstance.ProcessIdEnvVar
                    || prop.Name == ProcessTokens.EnvVar || val.Contains('\0'))
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                        "env accepts only BEAGLE_* string values", new { reason = "bad-env" }, cancellationToken);
                    return;
                }
                extraEnv[prop.Name] = val;
            }
        }

        // Named secrets this host holds (docs/design/secrets/SPEC.md §5.3), resolved HERE from the
        // daemon's own leases so a value never crosses the wire on its way to a child: `bctl op
        // start --secret`, `run_command {secrets}`. A name this host does not hold refuses the spawn —
        // starting without the key the command asked for would fail later and less clearly.
        if (request.GetParam("secrets") is { ValueKind: JsonValueKind.Array } secretsEl)
        {
            var names = new List<string>();
            foreach (var item in secretsEl.EnumerateArray().Take(Secrets.SecretRules.MaxScopes))
            {
                var name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (name is null || !Secrets.SecretRules.IsValidName(name))
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                        "secrets must be secret or variable names", new { reason = "bad-secrets" }, cancellationToken);
                    return;
                }
                names.Add(name);
            }
            var (found, missing, conflicts) = Secrets.SecretLeaseCache.Process.Resolve(names);
            if (conflicts.Count > 0)
            {
                // Two named secrets would set one variable (or a name is an alias two share): refuse,
                // naming both, rather than start the command with whichever came last.
                await Secrets.SecretRpcHandler.ConflictAsync(client, request, conflicts, cancellationToken);
                return;
            }
            foreach (var lease in found)
                foreach (var variable in lease.Variables)
                    (extraEnv ??= new Dictionary<string, string>())[variable] = lease.Value;
            if (missing.Count > 0)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "Not held on this host: " + string.Join(", ", missing), new { reason = "secret-not-held", missing }, cancellationToken);
                return;
            }
        }

        // A headless operation asks for no job-control parent (JobControlParent): Ctrl+Z is a terminal
        // user's key, and for a process nobody resumes, an honoured stop is a hang.
        var jobControl = request.GetParam("jobControl") is not { ValueKind: JsonValueKind.False };

        // Labels for the tag: selector (op start --tag), set before process.started so that event carries them.
        var (tags, tagsError) = ReadTags(request, "tags", daemonSelf: client.IsDaemonSelf);
        if (tags is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, tagsError!, new { reason = "bad-tags" }, cancellationToken);
            return;
        }

        extraEnv = MergeTemplateEnv(templated, extraEnv);
        tags = WithTemplateTag(tags, templated);

        // The parent link, decided BEFORE anything runs: an `endWithParent` the daemon could not honour
        // (no parent, an unproven one, one already gone) is refused, never started and left to outlive it.
        var endWithParent = request.GetParam("endWithParent") is { ValueKind: JsonValueKind.True };
        var link = DecideLink(
            extraEnv is not null && extraEnv.TryGetValue(ReportToEnvVar, out var namedParent) ? namedParent : null,
            CallerIdentity.Of(client, request), endWithParent);
        if (link.Refusal is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, link.RefusalMessage!,
                new { reason = link.Refusal }, cancellationToken);
            return;
        }
        // A parent the daemon chose (the spawner itself) is named in the child's environment too, so its
        // own `bctl activity report` hook tells the same parent.
        if (link.ReportTo is { } parentRef && (extraEnv is null || !extraEnv.ContainsKey(ReportToEnvVar)))
            (extraEnv ??= new Dictionary<string, string>())[ReportToEnvVar] = parentRef;

        // Where it starts, decided here rather than inside the spawn, so the reply can say: a
        // restart has to start it in the same place, and the session's cwd may have moved by then.
        cwd ??= templated?.Expanded.Cwd ?? sm.Cwd;

        // Fleet allocation (docs/features/fleet-allocation.md): an agent program waits for an agent slot
        // in this host's tman BEFORE it starts; a launcher-started command runs under `tman run`.
        // Auto-continue's evidence (the conversation's turn at the cut), read before the program can write.
        var autoContinue = AutoContinueBeforeSpawn(autoContinueAsk, command, args, cwd);
        // A restart of a terminal a stop or replace cut off names it: the ledger's record is taken once the program runs.
        var continueOf = ContinueOf(autoContinueAsk);

        // The chat and the terminal never run one conversation at once (D8): a /claude --resume of one in a terminal waits.
        var handoverRefusal = ReserveForSpawn(command, args, usePty, out var conversationStart);
        using var reserved = conversationStart;
        if (handoverRefusal is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, handoverRefusal,
                new { reason = HandoverRefusals.ConversationInTerminal }, cancellationToken);
            return;
        }

        // Before the wait for room: what it says of its output is refused at once.
        var (output, outputProblem) = await DeclareJobAsync(request, continueOf, cwd, cancellationToken);
        if (outputProblem is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, outputProblem, new { reason = "bad-output" }, cancellationToken);
            return;
        }

        var admission = await AdmitThroughFleetAsync(client, request, sessionManagerId, command, args, extraEnv, cancellationToken);
        if (admission.Refused)
        {
            if (start is not null) start.Refusal = admission.Refusal;
            return;
        }
        if (admission.NoResume) (extraEnv ??= new Dictionary<string, string>())["TMAN_NO_RESUME"] = "1";
        if (account is not null) (extraEnv ??= new Dictionary<string, string>())[ClaudeConversationAccount.Variable] = account;
        var processId = SessionManagerInstance.NewProcessId();
        if (start is not null)
        {
            // The last moment at which a window that went away has started nothing.
            if (cancellationToken.IsCancellationRequested)
            {
                admission.Abandon();
                return;
            }
            // On disk before there is a process: a daemon that is killed right after still leaves word of it.
            if (!start.Begin(processId))
            {
                admission.Abandon();
                start.Refusal = ("not-saved", null, StartNotSaved);
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, StartNotSaved, new { reason = "not-saved" }, cancellationToken);
                return;
            }
#if STATEWALK_SEAMS
            StatewalkSeams.At("process.spawn.recorded");
#endif
        }
        inline?.Begin(processId);
        var bound = false;
        var unsure = false;

        try
        {
            if (output is not null)
            {
                await ClearRunBeforeAsync(continueOf);
                await Jobs!.HandledAsync(output, cancellationToken);
            }
            var folder = output is null ? null : Jobs!.Open(processId, ActivityClassifier.ProgramName(command) ?? "", cwd, output, admission.WrapToken).Folder;
            // Every terminal is a tmux pane of its own window (PaneRegistry, FakeTmuxEnvironment).
            var pane = _panes.Allocate();
            var managed = await sm.SpawnProcessAsync(admission.Command, admission.Args, cols, rows,
                OnProcessExited, cancellationToken, usePty, cwd, InJobFolder(extraEnv, folder),
                tmuxPane: usePty ? PaneRegistry.PaneId(pane) : null, jobControl: jobControl, processId: processId,
                cell: CellPixelSize.FromRequest(request));
            bound = true;
            inline?.Keep();
            admission.Bind(managed.Id);
            // A title the caller or its template gave wins; a command wrapped in tman is otherwise named
            // for what it runs, not for the tman in front of it.
            if (usePty) _panes.Bind(managed.Id, pane, window: pane,
                title: Title(request) ?? templated?.TitleFor(pane) ?? (admission.Wrapped ? ActivityClassifier.ProgramName(command) : null), cwd: cwd);
            managed.LaunchCwd = cwd;
            if (!usePty) managed.LaunchEnv = extraEnv;
            if (PersonsTask?.Invoke(client, request) is { } done) managed.WhenEnded(done);
            managed.RunOnce = request.GetParam("once") is { ValueKind: JsonValueKind.True };
            managed.Rerun = request.GetParam("rerun") is { ValueKind: JsonValueKind.True };
            managed.EndsWithParent = endWithParent;
            // An operation (op start, run_command) is kept as it was asked, for the daemon's own re-run after a replace.
            if (request.GetStringParam("launch") == "operation") managed.RelaunchSpec = Shutdown.OperationRelaunch.SpecOf(request.Params);

            var pastOf = ShowPastOf(continueOf, managed, rows);

            // Before it can be found: whoever takes it from then on is its owner.
            _processOwners[managed.Id] = client.Id;
            // Add to global process index for fast lookup
            _processIndex.TryAdd(managed.Id, managed);
            if (start is not null) start.StartedAs(managed.Id);
            else if (usePty) TileStarts.Unnamed(SessionManagerRegistry.SessionKeyOf(sm.IndexKey), managed.Id, TileStarts.DigestOf(command, args));
            RecordLink(managed.Id, args is { Length: > 0 } ? command + " " + string.Join(' ', args) : command, link);
            RecordStarter(managed.Id, CallerIdentity.Of(client, request).ProcessId);
            SetInitialTags(managed, tags);
            WireIndexed(managed);
            // A restart of what a stop or replace cut off takes its ledger record now, once (ShutdownLedger).
            // Whoever has mail for that one finds this one from here on: with the record gone it would count as gone for good.
            if (continueOf is not null && Ledger?.Peek(continueOf) is not null) _successors.TryAdd(continueOf, managed.Id);
            var continued = TakeContinuation(continueOf, AutoContinueOff(request), heldBy: managed.Id, heldByShell: IsPlainShell(managed), pastOf);
            // What its first start asked for still holds, whoever starts it again.
            if (continued is not null) KeepWhatItsStartAskedFor(managed, continued, request);
            _operations?.Begin("process", managed.Id, sessionManagerId, command, cwd, launched: managed.RelaunchSpec is not null);
            if (continued is { Relaunch: not null } cutOperation) ContinueOperation(managed, cutOperation);
            // Before the read loop starts (it starts after the reply), so the check reads every byte.
            if (Checks?.Start(managed.Id, sessionManagerId, command, args, cwd) is { } check)
                managed.ObserveOutput(check.Feed);
            // A /claude chat keeps a prompt queue (design §6.1): its facts are read from the first byte, and a restart
            // of a recovered chat takes over that chat's queue once its CLI says which conversation it runs.
            var queues = IsClaudeChat(managed);
            if (queues)
            {
                WireChatQueue(managed, midStream: false);
                ExpectQueueAdoption(managed, request.GetStringParam("adoptQueueOf"), command, args);
            }
            var past = queues ? await CarryChatRecordAsync(managed, request.GetStringParam("adoptQueueOf"), command, args) : null;

            ServerLog.Log($"process.spawn: id={managed.Id} pid={managed.Model.Pid} sm={sessionManagerId} pty={usePty} command={CommandLog.Name(command, args)} cwd={cwd}");

            // What was started, as started: the client records it and a restart replays it,
            // instead of re-deriving a directory from whatever the session holds later.
            var replyLanded = await AnswerStartAsync(client, request, managed, () => new
            {
                processId = managed.Id,
                pid = managed.Model.Pid,
                sessionManagerId,
                command,
                args = args ?? Array.Empty<string>(),
                cwd,
                // The repository the program was started in. A terminal is grouped by
                // where IT runs, and a launch straight into a directory (a restart, a tile)
                // is somewhere no shell may have reported: without this the Projects
                // lens could only call it "Unknown repository".
                repo = ReadRepo(cwd),
                // Names of the secrets it started with (the tile's key badge). Never values.
                secretNames = managed.SecretNames.Count > 0 ? managed.SecretNames : null,
                secretsWithheld = managed.SecretsWithheld.Count > 0 ? managed.SecretsWithheld : null,
                // The agent template it was started from, when it was.
                template = templated?.Name,
                // The agent slot it took or the tman queue it runs in; absent when neither.
                fleet = admission.Wire,
                // A pipes chat a replace cut off mid-turn: the words its window sends to continue (ShutdownLedger).
                @continue = ContinueFor(continued, usePty),
                // A /claude chat: this host keeps its prompt queue (process.queue). Absent otherwise.
                queues = queues ? true : (bool?)null,
                // It goes on from another chat's record: whether that is in its own now, and where it ends (chat.history).
                carried = past?.Carried,
                before = past?.Before,
                // A pipes chat's place (§6.3), as it stands; a background read follows with git. Absent for a PTY.
                place = ChatPlaceNow(managed),
            }, cancellationToken);

            if (!replyLanded)
            {
                // The client never learned this processId, so it must not become the holder: a
                // process bound to a dead client is what a later attach then has to fight, and
                // a second reply to a client whose first write just failed is noise. It is NOT
                // an error path for the process — the read loop still starts (this is the only
                // place it is ever started, and a process with no reader is a silent leak) and
                // output buffers into the ring for whoever attaches next.
                //
                // Known consequences, deliberate: the process is left Running with no holder
                // and no owner, so process.list reports it as reattachable (correct — it is),
                // and if it exits before anyone attaches its process.exited is addressed to
                // nobody. The exit is not lost: the exit code lands in the model and Reconcile
                // / process.list report it to the next client that asks; only the push
                // notification has no recipient.
                NobodyHeard(client, managed);
                managed.StartReading();
                begun?.Invoke(managed);
                ArmAutoContinue(managed, autoContinue, continueOf, continued);
                return;
            }

            managed.TellIfTaken(client);
            managed.StartReading();
            begun?.Invoke(managed);
            RefreshChatPlaceInBackground(managed);
            if (queues) _chatQueue.AnnounceJudge(managed.Id);
            ArmAutoContinue(managed, autoContinue, continueOf, continued);

            LetGoIfDisconnected(client, managed);
        }
        catch (ExecutableNotFoundException notFound)
        {
            // Allowlisted: fixed text around the name the client sent, and it says what to do —
            // "Internal error" left a /claude panel with nothing to act on.
            RpcErrorScrub.LogFault("process.spawn", notFound.InnerException ?? notFound);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = notFound.Reason }, cancellationToken);
        }
        catch (JobOutputException refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused.Message, new { reason = "bad-output" }, cancellationToken);
        }
        catch (PtyHost.PtyHostSpawnUnsureException untold)
        {
            unsure = true;
            RpcErrorScrub.LogFault("process.spawn", untold);
            start?.Unsure(untold.Message);
            inline?.Keep();
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, untold.Message,
                new { reason = PtyHost.PtyHostSpawnUnsureException.Reason }, cancellationToken);
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.spawn", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("process.spawn", ex);
        }
        finally
        {
            // A slot taken for a program that never started is given back.
            if (!bound) admission.Abandon();
            // One that may run keeps its folder: the next server finds it, or not.
            if (!bound && output is not null)
            {
                if (unsure) Jobs!.Unsure(processId);
                else Jobs!.NotStarted(processId);
            }
        }
    }

    /// <summary>Holds a process that was just started for its client, and tells the client. False when it did not hear.</summary>
    private static async Task<bool> AnswerStartAsync(ServerClient client, JsonRpcRequest request, ManagedProcess managed, Func<object> reply, CancellationToken ct)
    {
        // Reply BEFORE reading, as session.create does: a fast child's first
        // process.output must not overtake the spawn reply that tells the client which
        // processId those bytes belong to. But hold it for the client first: what it sends
        // on that reply can be handled before this method goes on, and from a client that
        // did not hold the process yet an acknowledgement changed nothing, and a detach was undone.
        var replyLanded = true;
        if (request.IsNotification) managed.HoldFor(client);
        else
        {
            try
            {
                var words = reply();
                managed.HoldFor(client);
                await client.WriteResponseAsync(request.Id, words, ct);
                // WriteLineAsync swallows transport errors and marks the client faulted
                // instead of throwing, so a "successful" write can still have gone nowhere.
                replyLanded = !client.IsFaulted;
            }
            catch (OperationCanceledException)
            {
                // The connection was cancelled while the spawn ran (a disconnect). This used
                // to escape to the outer catch, which skipped AttachAndStartReading below —
                // the ONLY place the read loop starts — so the process ran with no reader:
                // its exit was never reported, its operation stayed "running", and its index
                // entry was never pruned. It is the failed-reply case, not an error.
                replyLanded = false;
            }
            catch (Exception ex)
            {
                replyLanded = false;
                RpcErrorScrub.LogFault("process.spawn reply", ex);
            }
        }
        return replyLanded;
    }

    private void NobodyHeard(ServerClient client, ManagedProcess managed)
    {
        // By value: someone else may have taken it since.
        _processOwners.TryRemove(new KeyValuePair<string, string>(managed.Id, client.Id));
        ServerLog.Log($"process.spawn: reply to {client.Id} failed; {managed.Id} left unattached");
        managed.NeverHeard(client);
    }

    /// <summary>
    /// The spawn can outlast the disconnect drain, so this client's cleanup may already have walked the owners and detached its
    /// processes — and this one was claimed for a dead connection after it looked. Cleanup raises its flag before it walks, so
    /// whichever runs second sees the other. Undo by value: a reconnecting client may already hold it.
    /// </summary>
    private void LetGoIfDisconnected(ServerClient client, ManagedProcess managed)
    {
        if (!client.DisconnectCleanupStarted) return;
        _processOwners.TryRemove(new KeyValuePair<string, string>(managed.Id, client.Id));
        managed.DetachIf(client);
    }

    private async Task HandleProcessList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionManagerId = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionManagerId' parameter", cancellationToken);
            return;
        }

        if (!_sessionManagers.TryGetValue(sessionManagerId, out var sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, sessionManagerId, cancellationToken);
            return;
        }

        var processes = new List<object>();
        var now = DateTime.UtcNow;
        foreach (var managed in sm.GetAllProcesses())
        {
            var m = managed.Model;
            processes.Add(new
            {
                processId = m.Id,
                sessionManagerId = m.SessionManagerId,
                pid = m.Pid,
                kind = m.Kind.ToString(),
                command = m.Command,
                name = m.Name,
                state = m.State.ToString(),
                exitCode = m.ExitCode,
                cols = m.Cols,
                rows = m.Rows,
                startedAt = m.StartedAt.ToString("O"),
                exitedAt = m.ExitedAt?.ToString("O"),
                lastOutputAt = managed.LastOutputAt?.ToString("O"),
                activity = ActivityWire(managed, now),
                suspended = managed.IsSuspended,
                // B11: a pipes process's turn state (fields only; never waits on a write). Absent for a PTY.
                turnState = managed.Turns?.Snapshot().ToWire(),
                secretNames = managed.SecretNames.Count > 0 ? managed.SecretNames : null,
                secretsWithheld = managed.SecretsWithheld.Count > 0 ? managed.SecretsWithheld : null,
                @readonly = ReadonlyFlag(managed),
                ended = FeedEndedFlag(managed),
            });
        }

        // daemonInstanceId on the LIST, not only on health/sm.connect. "A recorded session
        // missing from the live list means one of two opposite things" (it exited -> forget it;
        // or the daemon that owned it is gone -> keep it and say so), and correlating a separate
        // health call with this reply cannot decide that: a daemon restarting BETWEEN the two
        // answers a fresh instance id and then a list that legitimately lacks the session, and
        // the client concludes "exited". One field makes the answer atomic.
        await client.WriteResponseAsync(request.Id,
            new { processes, daemonInstanceId = SessionServer.InstanceId }, cancellationToken);
    }

    /// <summary>
    /// Every live process on this daemon with its activity, across session managers — the fleet's
    /// question ("what is waiting on me?") which <c>process.list</c> cannot answer because it is
    /// per manager. Read-only; <c>needsInput: true</c> narrows it to what is blocked on the user.
    /// </summary>
    private async Task HandleListActivity(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var onlyWaiting = request.GetParam("needsInput") is { ValueKind: JsonValueKind.True };
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        var rows = new List<object>();
        // One project read per start directory per listing: many terminals share a checkout.
        var projects = new Dictionary<string, (string Key, string Name, string? Branch)?>(StringComparer.Ordinal);
        foreach (var managed in LiveProcesses())
        {
            var verdict = managed.CurrentActivity(now);
            if (onlyWaiting && verdict?.State != ActivityClassifier.NeedsInput) continue;
            rows.Add(ActivityRow(managed, verdict, projects, client));
        }
        // hostName: the computer these terminals run on, as it calls itself (ComputerName) — a CLI prints it beside them.
        await client.WriteResponseAsync(request.Id,
            new { processes = rows, daemonInstanceId = SessionServer.InstanceId, hostName = BeagleTerm.Utilities.ComputerName.Current }, cancellationToken);
    }

    /// <summary>When a process's current turn began (<see cref="ActivityPublisher.TurnStartedAt"/>), once wired.</summary>
    internal Func<string, DateTime?>? TurnStartedAt { get; set; }

    /// <summary>When a process entered the state it is in (<see cref="ActivityPublisher.StateSince"/>), once wired.</summary>
    internal Func<string, string, long?>? StateSince { get; set; }

    /// <summary>One process's activity row: the shape of process.listActivity and process.waitActivity.</summary>
    private object ActivityRow(ManagedProcess managed, ActivityClassifier.Verdict? verdict,
        Dictionary<string, (string Key, string Name, string? Branch)?>? projects = null, ServerClient? viewer = null)
    {
        var m = managed.Model;
        var outcome = OutcomeOf?.Invoke(m.Id);
        string? paneId = null, paneCwd = null;
        if (_panes.TryGet(m.Id, out var pane)) { paneId = PaneRegistry.PaneId(pane.Number); paneCwd = pane.Cwd; }
        // Where it is now, not only where it started: a shell that cd'd into a repository is in that repository.
        var cwd = CurrentCwdOf(managed) ?? paneCwd;
        var where = CwdFactsOf(managed);
        var project = projects is null ? null : ProjectOfRow(cwd, projects);
        var surface = managed.CurrentSurface();
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        var quiet = managed.QuietOf(verdict, now);
        var why = WhyOf(managed, verdict, quiet, now);
        var whyFacts = managed.WhyFacts(verdict, now);
        // The listing has read the project for this folder already: the name uses that read, never a second one.
        var name = TerminalNameOf(managed, projects is null ? null
            : (project?.Key, project?.Name, project is null ? TerminalPlaceFacts.FolderLabel(cwd, HomeDirectory) : null));
        return new
        {
            processId = m.Id,
            sessionManagerId = m.SessionManagerId,
            // The OS process on the daemon's host, so a tool there can read its resources
            // (bctl top). Meaningless to a caller on another machine.
            pid = m.Pid,
            command = m.Command,
            // What every surface calls it (TerminalNaming): the user's name, the agent's session title, "<agent> · <project>",
            // a short command, or the shell. The spawn name it had before is `spawnName`; the raw line is `commandLine`.
            name = name.Name,
            nameSource = name.Source,
            commandLine = name.CommandLine,
            spawnName = m.Name,
            // A service's terminal, as process.activity says it.
            service = managed.StaysOn,
            state = verdict?.State ?? ActivityClassifier.Unknown,
            phase = ActivityPublisher.PhaseOf(verdict),
            // When the current turn began (the agent went from idle or waiting to working): "time on task", never the
            // process's age. Null when it is not working.
            turnStartedAt = TurnStartedAt?.Invoke(m.Id) is { } began
                ? new DateTimeOffset(DateTime.SpecifyKind(began, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : (long?)null,
            // When it entered `state`, as process.activity says it; null when nobody knows.
            stateSince = StateSince?.Invoke(m.Id, verdict?.State ?? ActivityClassifier.Unknown),
            startedAt = m.StartedAt.ToString("O"),
            evidence = verdict?.Evidence,
            background = ActivityPublisher.BackgroundPayload(verdict?.Background),
            lastOutputAt = managed.LastOutputAt?.ToString("O"),
            // Gone quiet while working, as the daemon decides it (ActivityQuiet): when the last sign of life was and what
            // was checked. Null when it is not quiet. A window never decides this from lastOutputAt.
            quiet = ActivityQuiet.Wire(quiet),
            // Its activity is flowing (ActivityFlow): the working ring turns. Pushed on change as process.flow.
            flowing = managed.FlowingAt(verdict, ActivityClock.GetUtcNow().UtcDateTime) ? true : (bool?)null,
            // Is it stuck, and on what (ActivityWhy): the one line every surface shows, with the time it is measured from.
            why = why?.Wire(now),
            // The question that the session belongs to another account, with its choices, as process.activity says it.
            prompt = AccountPromptOf(managed, verdict),
            // What answering it costs: where its prompt cache stands and how much context it re-reads (PromptCacheStatus).
            promptCache = PromptCacheOf?.Invoke(m.Id)?.Wire(),
            // Whether its wait still asks for attention (WaitAttention): what the user cleared or ignored.
            attention = AttentionOf?.Invoke(m.Id)?.Wire(),
            lastActivityAt = whyFacts.LastActivityAt is { } act
                ? new DateTimeOffset(DateTime.SpecifyKind(act, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : (long?)null,
            tags = TagsOf(m.Id) is { Count: > 0 } tags ? tags : null,
            // A read-only terminal (process.createReadonly), and whether its feed has ended.
            @readonly = ReadonlyFlag(managed),
            ended = FeedEndedFlag(managed),
            // A terminal on another computer: how its link is, as process.activity says it.
            remote = managed.RemoteLink,
            badges = ProcessBadges.Wire(managed.Badges),
            // The program's own status records (OSC 7501; ProgramStatus.cs), root first; null when none.
            programStatus = ProgramStatusActivity.Wire(managed.ProgramStatus),
            // What process.activity also says, so a client that just connected lists every terminal as the push
            // would describe it: the agent CLI it runs, its title, and its unread ended turn. Without them a client
            // knew only working and waiting terminals until each next changed (an idle agent looked like a shell).
            agent = managed.DetectedAgent,
            title = surface.Title,
            // Messages other processes sent it that it has not read yet (process messaging).
            mail = MailWire(UnreadMailOf?.Invoke(managed)),
            // The rest of what the push carries about the program's own words (status line, progress, OSC 1337
            // user variables): a page that reloaded, or missed the one push, fills its row from this listing and
            // would otherwise show them only after the terminal next changed state.
            status = surface.Status,
            progress = surface.Progress,
            progressState = surface.ProgressState,
            userVars = surface.UserVars,
            // A model's guess from the screen (StateSummary), marked inferred; absent when the program's own word is newer.
            inferred = surface.Inferred?.Wire(),
            outcome = outcome is null ? null : new
            {
                at = new DateTimeOffset(DateTime.SpecifyKind(outcome.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                said = outcome.Said,
                kind = outcome.Kind,
            },
            // The project it was started in (listing only): a key, a display name and the branch its checkout is on —
            // never a path. A terminal in no project says its folder instead, as a short label (the last two segments,
            // or relative to home), so a card always leads with WHERE it works (docs/design/web-client/DESIGN.md).
            project = project is { } p ? new { key = p.Key, name = p.Name, branch = p.Branch } : null,
            folder = projects is not null && project is null ? TerminalPlaceFacts.FolderLabel(cwd, HomeDirectory) : null,
            // Where it is working now and which fact said it, as process.activity carries it (PlaceObserver).
            cwd = where?.Cwd,
            cwdSource = where?.Source,
            cwdHost = where?.Host,
            cwdObservedAgoMs = where?.AgoMs(DateTime.UtcNow),
            startedIn = where?.StartedIn,
            // Its tmux pane (%3) when it is one: what tells two panes of one agent in one project apart.
            pane = paneId,
            // Who holds it, as the caller sees it (ProcessHolding): what a window re-checks a "held in another
            // window" card against. Listing only; process.waitActivity has no viewer to say it to.
            held = viewer is null ? null : ProcessHolding.HeldFor(managed.LiveHolderId, viewer),
            holderClientId = viewer is null ? null : ProcessHolding.HolderIdFor(managed.LiveHolderId, viewer),
        };
    }

    private (string Key, string Name, string? Branch)? ProjectOfRow(string? cwd, Dictionary<string, (string Key, string Name, string? Branch)?> cache)
    {
        if (ProjectOfCwd is null || cwd is not { Length: > 0 }) return null;
        if (cache.TryGetValue(cwd, out var known)) return known;
        (string Key, string Name, string? Branch)? project;
        try
        {
            project = ProjectOfCwd(cwd) is { } p ? (p.Key, p.Name, BranchOfCwd?.Invoke(cwd)) : null;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"process.listActivity: project read failed ({ex.GetType().Name})");
            project = null;
        }
        cache[cwd] = project;
        return project;
    }

    /// <summary>The longest a single process.waitActivity waits; a caller wanting longer asks again.</summary>
    internal static readonly TimeSpan MaxActivityWait = TimeSpan.FromHours(1);

    /// <summary>How often a wait looks again. Internal so a test can shorten it.</summary>
    internal TimeSpan ActivityWaitPoll { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Test seam: a wait has looked and goes on waiting.</summary>
    internal Action? ActivityWaitLooked { get; set; }

    /// <summary>
    /// Waits until one terminal reaches an activity state (<see cref="ActivityWait"/> decides), up to
    /// <c>timeoutMs</c> (at most <see cref="MaxActivityWait"/>, which is also the default). Answers
    /// <c>{outcome: "reached" | "timed-out", process}</c> (<c>process</c> absent once it has exited), or
    /// an error with <c>reason</c> <c>not-found</c> (no live terminal by that id) or <c>exited</c> (it
    /// ended before reaching the state). The daemon heartbeats <c>$/progress</c> for the whole wait, so
    /// a client's silence deadline never fires on a long one, and the request is unordered: it must not
    /// hold the process's own input chain while it waits.
    /// </summary>
    private async Task HandleWaitActivity(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var processId = request.GetStringParam("processId");
        var until = ActivityWait.Canonical(request.GetStringParam("until"));
        if (string.IsNullOrEmpty(processId) || until is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Needs 'processId' and 'until': needs-input, working, idle or exited (blocked/done are accepted for needs-input/idle)", ct);
            return;
        }
        var timeout = request.GetParam("timeoutMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetInt64(out var ms) && ms >= 0
            ? TimeSpan.FromMilliseconds(Math.Min(ms, MaxActivityWait.TotalMilliseconds))
            : MaxActivityWait;
        var deadline = DateTime.UtcNow + timeout;
        // Woken by the bus when this process changes state or exits; the poll stays as the fallback for
        // what raises no event (a verdict that moved between activity ticks).
        using var wake = new SemaphoreSlim(0, 1);
        using var watch = Bus?.Watch(e => e.Subject.ProcessId == processId, () =>
        {
            try { wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
        });

        var wait = new ActivityWait(until, request.GetParam("afterChange") is { ValueKind: JsonValueKind.True },
            TryGetLiveProcess(processId, out var watched) ? watched.ActivityChangesNow() : null);

        while (true)
        {
            var now = DateTime.UtcNow;
            var live = TryGetLiveProcess(processId, out var managed);
            ManagedProcess.ActivityChanges changes = default;
            var verdict = live ? managed.CurrentActivity(now, out changes) : null;
            switch (wait.Observe(live, verdict?.State ?? ActivityClassifier.Unknown, changes))
            {
                case ActivityWait.Step.Reached:
                    await client.ReplyAsync(request, new { outcome = "reached", process = live ? ActivityRow(managed, verdict) : null }, ct);
                    return;
                case ActivityWait.Step.NotFound:
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                        $"No live terminal {processId} (unknown or already exited)", new { reason = "not-found" }, ct);
                    return;
                case ActivityWait.Step.ExitedWhileWaiting:
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                        $"Terminal {processId} exited while waiting for {until}", new { reason = "exited" }, ct);
                    return;
            }
            if (now >= deadline)
            {
                await client.ReplyAsync(request, new { outcome = "timed-out", process = ActivityRow(managed, verdict) }, ct);
                return;
            }
            ActivityWaitLooked?.Invoke();
            var left = deadline - now;
            await wake.WaitAsync(left < ActivityWaitPoll ? left : ActivityWaitPoll, ct);
        }
    }

    /// <summary>
    /// An agent saying what it is doing, for the cases where screen-reading would be a guess — a hook
    /// (Claude Code's Notification / Stop) calls this with the id the daemon put in
    /// <c>BEAGLE_PROCESS_ID</c>. It overrides the classifier until the question is answered (UserDraft.AnswerSeq) or the program
    /// produces fresh output. Not owner-checked: it is a label, not control, and the caller is a
    /// child of the process, not the GUI that holds it.
    /// </summary>
    /// <summary>The user read a process's ended turn: it leaves the Inbox of every window, now and after a reload.</summary>
    private async Task HandleSettleOutcome(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }
        // `at`: the outcome the reader was shown (its unix ms). Only that one is settled (ActivityPublisher.Settle).
        long? readAt = request.GetParam("at") is { ValueKind: JsonValueKind.Number } a && a.TryGetInt64(out var ms) ? ms : null;
        var settled = SettleOutcome?.Invoke(processId, readAt) ?? false;
        await client.ReplyAsync(request, new { processId, settled }, cancellationToken);
    }

    private async Task HandleReportActivity(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        var state = request.GetStringParam("state");
        var status = request.GetStringParam("status");
        var progressState = request.GetStringParam("progressState");
        var hasNotify = request.GetParam("notify") is { ValueKind: JsonValueKind.Object };
        var background = request.GetParam("background") is { ValueKind: JsonValueKind.Object } bg ? bg : (JsonElement?)null;
        // `event`: which of the agent's hooks fired (bctl activity hook), with the tool call or subagent it names —
        // what the daemon reads to know a tool or subagent is running (AgentWork, ActivityQuiet). An event this build
        // does not read is ignored, not refused: a newer agent may have hooks this daemon has never heard of.
        var hookEvent = request.GetStringParam("event") is { } ev && AgentHook.Events.Contains(ev) ? ev : null;
        // `at`: when the hook fired, by its own clock (unix ms) — what orders hooks that land out of order. Never later than
        // now: a clock that lies cannot place a report in the future, where nothing could overtake it.
        var fired = FiredAt(request, ActivityClock.GetUtcNow().UtcDateTime);
        var hasEvent = request.GetStringParam("event") is not null;
        var (badgeChange, badgeError) = ProcessBadges.Read(request.GetParam("badges"), request.GetParam("clearBadges"));
        string? error = null;
        if (string.IsNullOrEmpty(processId)) error = "Missing required 'processId' parameter";
        else if (badgeError is not null) error = badgeError;
        else if (state is null && status is null && progressState is null && !hasNotify && background is null && badgeChange is null && !hasEvent)
            error = "Nothing to report: pass 'state', 'status', 'progressState', 'notify', 'background', 'badges' or 'clearBadges'";
        else if (background is { } b && !(b.TryGetProperty("tasks", out var tl) && tl.ValueKind == JsonValueKind.Array))
            error = "'background' must carry a 'tasks' array";
        else if (state is not null && state is not (ActivityClassifier.NeedsInput or ActivityClassifier.Working or ActivityClassifier.Idle))
            error = "'state' must be needs-input, working or idle";
        else if (progressState is not null && progressState is not ("clear" or "normal" or "error" or "indeterminate" or "paused"))
            error = "'progressState' must be clear, normal, error, indeterminate or paused";

        if (error is not null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error, cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId!, out var managed) || managed.Model.State == ProcessModelState.Exited)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId!), cancellationToken);
            return;
        }

        // A Claude Code hook (`lifecycle: "hook:…"`, or `hook: "claude"` from bctl's activity hook) reporting for a
        // terminal whose agent is not Claude is a Claude that agent started: its turn and its background are not the
        // terminal's (ClaudeHookScope). Nothing of the report lands.
        var claudeHook = AgentLifecycle.SourceOf(request.GetStringParam("lifecycle")) is not null
            || request.GetStringParam("hook") == ClaudeHookScope.Agent;
        if (claudeHook && !ClaudeHookScope.SpeaksFor(managed, state is null ? "its background" : $"{state} ({request.GetStringParam("lifecycle")})"))
        {
            await client.ReplyAsync(request, new { processId, ignored = "nested-agent" }, cancellationToken);
            return;
        }
        // `session`: which Claude session the hook fired in. A Claude the terminal's own Claude runs (`claude -p` in a tool
        // call) carries the terminal's identity too, and only its session tells the two apart (SpeaksForSession). Asked of
        // a proven caller alone: anyone else's report is refused below, and must not name the terminal's session first.
        if (claudeHook && hookEvent is not null && AgentHook.Id(request.GetStringParam("session")) is { } session
            && CallerIdentity.Of(client, request).ProcessId == processId
            && !managed.SpeaksForSession(session, hookEvent, fired ?? ActivityClock.GetUtcNow().UtcDateTime,
                request.GetStringParam("sessionSource")))
        {
            await client.ReplyAsync(request, new { processId, ignored = "nested-session" }, cancellationToken);
            return;
        }
        // `cwd`: where the agent says it works (its hook's input). Stamped with the daemon's clock on arrival, never the
        // hook's; it outranks the polled foreground directory only when it came after that directory last changed.
        if (request.GetStringParam("cwd") is { } agentCwd) managed.NoteAgentCwd(agentCwd, DateTime.UtcNow);

        // `agentState`: the lifecycle a hook that fired with an agent_id would report (bctl cannot tell whose it is).
        // A subagent's tool calls are not the terminal's turn; a `claude --agent x` session puts an agent_id on every hook
        // of its own. The daemon knows which ids SubagentStart announced (ManagedProcess.IsSubagent): any other is the
        // terminal's agent, and its report is the terminal's (#8 of the review).
        var lifecycleParam = request.GetStringParam("lifecycle");
        if (state is null && request.GetStringParam("agentState") is ActivityClassifier.NeedsInput or ActivityClassifier.Working or ActivityClassifier.Idle
            && AgentHook.Id(request.GetStringParam("agentId")) is { } hookAgent && !managed.IsSubagent(hookAgent))
        {
            state = request.GetStringParam("agentState");
            lifecycleParam = request.GetStringParam("agentLifecycle");
        }

        if (hookEvent is not null)
        {
            // What runs behind the agent's silence decides whether it is shown as stuck, so only the terminal itself may
            // say it (AGENTS.md §6), as for its lifecycle.
            var caller = CallerIdentity.Of(client, request).ProcessId;
            if (caller != processId)
            {
                var refusal = caller is null ? CallerIdentity.NoIdentity : CallerIdentity.NotYou;
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message,
                    new { reason = refusal.Reason }, cancellationToken);
                return;
            }
            managed.ReportHook(new AgentHook(hookEvent, AgentHook.Id(request.GetStringParam("toolUseId")),
                AgentHook.Id(request.GetStringParam("toolName")), AgentHook.Id(request.GetStringParam("agentId")),
                AgentHook.Id(request.GetStringParam("agentType")), fired ?? ActivityClock.GetUtcNow().UtcDateTime));
            ActivityNudge?.Invoke();
        }

        // The agent's own task list as progress (bctl's TodoWrite count): counts only, from the terminal itself.
        if (request.GetParam("steps") is { ValueKind: JsonValueKind.Object } steps
            && steps.TryGetProperty("done", out var doneEl) && doneEl.TryGetInt32(out var stepsDone)
            && steps.TryGetProperty("total", out var totalEl) && totalEl.TryGetInt32(out var stepsTotal)
            && CallerIdentity.Of(client, request).ProcessId == processId)
        {
            managed.ReportSteps(stepsDone, stepsTotal);
            ActivityNudge?.Invoke();
        }

        if (badgeChange is not null)
        {
            // A badge is the terminal's own word in the window's chrome, and a click on it is delivered to
            // it: only the terminal itself, proven by its token, may set or clear its badges (AGENTS.md §6).
            // Checked before anything else in the request lands, so a refused report changes nothing.
            var caller = CallerIdentity.Of(client, request).ProcessId;
            if (caller != processId)
            {
                var refusal = caller is null ? CallerIdentity.NoIdentity : CallerIdentity.NotYou;
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message,
                    new { reason = refusal.Reason }, cancellationToken);
                return;
            }
            if (managed.ApplyBadges(badgeChange) is { } tooMany)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, tooMany,
                    new { reason = "too-many-badges", max = ProcessBadges.MaxBadges }, cancellationToken);
                return;
            }
            ActivityNudge?.Invoke();
        }

        List<ActivityClassifier.ReportedTask>? turnTasks = null;
        if (background is { } reported)
        {
            // What runs behind a turn decides whether it is finished, so only the terminal itself may say
            // it: a claim about another process, or with no token behind it, is refused (AGENTS.md §6).
            if (CallerIdentity.Of(client, request).ProcessId != processId)
            {
                var refusal = CallerIdentity.Of(client, request).ProcessId is null ? CallerIdentity.NoIdentity : CallerIdentity.NotYou;
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message,
                    new { reason = refusal.Reason }, cancellationToken);
                return;
            }
            var tasks = ReportedTasks(reported).ToList();
            // With the agent's own word on its turn beside it (a Stop), the two are one report: it lands below, whole.
            var withTurn = state is not null && AgentLifecycle.SourceOf(lifecycleParam) is not null;
            // A SubagentStop's list is what the subagent saw, never the agent's account of its turn (#7 of the review).
            if (hookEvent == "SubagentStop") managed.ReportSubagentBackground(tasks, claudeHook ? ClaudeHookScope.Agent : null, fired);
            else if (withTurn) turnTasks = tasks;
            else managed.ReportBackground(ActivityClassifier.FromReportedTasks(tasks), tasks, claudeHook ? ClaudeHookScope.Agent : null, fired);
            ActivityNudge?.Invoke();
        }

        if (state is not null)
        {
            var evidence = request.GetStringParam("evidence");
            if (evidence is { Length: > ManagedProcess.MaxReportedEvidenceChars })
                evidence = evidence[..ManagedProcess.MaxReportedEvidenceChars];
            // `lifecycle: "hook:<event>"`: the agent's own hook (bctl activity hook), which holds until its next
            // report (AgentLifecycle). Like background work it decides whether the agent is done, so only the terminal
            // itself, proven by its token, may say it.
            if (AgentLifecycle.SourceOf(lifecycleParam) is { } lifecycle)
            {
                var caller = CallerIdentity.Of(client, request).ProcessId;
                if (caller != processId)
                {
                    var refusal = caller is null ? CallerIdentity.NoIdentity : CallerIdentity.NotYou;
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message,
                        new { reason = refusal.Reason }, cancellationToken);
                    return;
                }
                var (wakeUps, asked, said) = background is { } account ? StopAccountOf(account) : (null, null, null);
                var at = ActivityClock.GetUtcNow().UtcDateTime;
                if (turnTasks is null) managed.ReportLifecycle(state, lifecycle, evidence, at, fired, wakeUps, asked, said);
                else managed.ReportTurnEnd(state, lifecycle, evidence, at, fired, turnTasks, claudeHook ? ClaudeHookScope.Agent : null, wakeUps, asked, said);
            }
            else
            {
                var at = ActivityClock.GetUtcNow().UtcDateTime;
                managed.ReportActivity(state, evidence, at);
                // Anybody may report a state; only the terminal's own word outlasts its turn.
                if (hookEvent is null && CallerIdentity.Of(client, request).ProcessId == processId) managed.ReportOwnWord(state, evidence, at);
            }
            ActivityNudge?.Invoke();
        }

        if (status is not null || progressState is not null)
        {
            int? percent = request.GetParam("progress") is { ValueKind: JsonValueKind.Number } pe && pe.TryGetInt32(out var pv) ? pv : null;
            managed.SetSurface(status, progressState, percent);
        }

        if (request.GetParam("notify") is { ValueKind: JsonValueKind.Object } notify)
        {
            var title = notify.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var body = notify.TryGetProperty("body", out var bd) && bd.ValueKind == JsonValueKind.String ? bd.GetString() : null;
            if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(body))
                managed.Notify(title ?? "", body ?? "");
        }

        await client.ReplyAsync(request, badgeChange is null
            ? new { processId, state }
            : (object)new { processId, state, badges = ProcessBadges.Wire(managed.Badges) }, cancellationToken);
    }

    /// <summary>
    /// A report's <c>at</c> (unix ms), no later than <paramref name="now"/>; null when absent. However old, it is kept as it
    /// is: raised to two minutes ago, as it was, the Stop of an earlier turn that landed late (the host slept) became
    /// newer than the prompt after it and ended the turn that was running.
    /// </summary>
    internal static DateTime? FiredAt(JsonRpcRequest request, DateTime now)
    {
        if (request.GetParam("at") is not { ValueKind: JsonValueKind.Number } a || !a.TryGetInt64(out var ms)) return null;
        DateTime at;
        try { at = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime; }
        catch (ArgumentOutOfRangeException) { return null; }
        return at > now ? now : at;
    }

    /// <summary>The tasks of a <c>process.reportActivity {background}</c>, bounded; what is past the bound is other work, by its status alone.</summary>
    private static IEnumerable<ActivityClassifier.ReportedTask> ReportedTasks(JsonElement background)
    {
        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var n = 0;
        foreach (var t in background.GetProperty("tasks").EnumerateArray())
        {
            if (++n > ActivityClassifier.MaxReportedTasks)
            {
                yield return new ActivityClassifier.ReportedTask("other", t.ValueKind == JsonValueKind.Object ? Str(t, "status") : null, null, null);
                continue;
            }
            if (t.ValueKind != JsonValueKind.Object) continue;
            yield return new ActivityClassifier.ReportedTask(Str(t, "type"), Str(t, "status"), Str(t, "description"), Str(t, "agentType"),
                Str(t, "id") is { } taskId && ProgramStatusProtocol.IsId(taskId) ? taskId : null);
        }
    }

    /// <summary>This daemon's host as the browser reuse key knows it (<see cref="BrowserPanelReuse.HostIdentity"/>); tests pin it.</summary>
    internal string BrowserHostIdentity { get; set; } = BrowserPanelReuse.HostIdentity();

    /// <summary>Longest address <c>process.openUrl</c> carries; an OAuth URL is long, a megabyte is not one.</summary>
    internal const int MaxOpenUrlChars = 8192;

    /// <summary>
    /// Why <paramref name="url"/> cannot be opened in a browser, or null when it can: an absolute
    /// http or https address of bounded length. Checked here AND in the window, which is the side
    /// that hands it to the operating system.
    /// </summary>
    internal static string? InvalidOpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Missing required 'url' parameter";
        if (url.Length > MaxOpenUrlChars) return $"'url' is longer than {MaxOpenUrlChars} characters";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return "Only http and https addresses can be opened";
        return null;
    }

    /// <summary>
    /// A program on this host asked to open a web page — <c>bctl open</c>, which the daemon puts
    /// in every terminal's <c>$BROWSER</c>, so <c>xdg-open</c>, a dev server's <c>--open</c> and a
    /// CLI's login flow all arrive here. The address is handed to the window that holds the terminal
    /// it came from (<c>process.urlRequested</c>), with the terminal's session manager so the window
    /// can forward a localhost port of THIS host before it opens the page. Without a terminal (run
    /// from outside one) it goes to every attached window. Nothing attached is an error the caller
    /// can act on — it prints the address instead — never a silent success.
    /// </summary>
    private async Task HandleOpenUrl(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var url = request.GetStringParam("url");
        if (InvalidOpenUrl(url) is { } invalid)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, invalid, cancellationToken);
            return;
        }
        // Carried, never decided: "panel" and "system" are a caller's explicit choice; anything else
        // ("default", absent, unknown) leaves it to the window, which owns the user's preference
        // (browser.openPagesIn). The daemon has no view of that setting and must not guess one.
        var target = request.GetStringParam("target") switch
        {
            "panel" => "panel",
            "system" => "system",
            _ => "default",
        };
        var processId = request.GetStringParam("processId");

        string? sessionManagerId = null;
        ServerClient[] targets;
        if (!string.IsNullOrEmpty(processId) && _processIndex.TryGetValue(processId, out var managed))
        {
            sessionManagerId = managed.Model.SessionManagerId;
            targets = TryGetOwnerClient(processId, out var owner) && owner.Id != client.Id ? [owner] : [];
        }
        else
        {
            targets = _clients.Values.Where(c => c.Id != client.Id).ToArray();
        }

        if (targets.Length == 0)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "No BeagleTerm window is attached to open the address", new { reason = "no-window" }, cancellationToken);
            return;
        }

        // If the window opens it in a panel, which panel and beside whom is the same decision a
        // `browser open` gets (BrowserPanelReuse), keyed on the terminal its token proves — never the
        // processId claimed above, which only routes the request to a window.
        var caller = CallerIdentity.Of(client, request).ProcessId;
        var reuse = BrowserPanelReuse.Decide(url, caller, caller is null ? null : ProjectKeyOf(caller), null, BrowserHostIdentity);
        var notification = JsonRpcProtocol.SerializeNotification("process.urlRequested", new
        {
            url,
            target,
            processId = string.IsNullOrEmpty(processId) ? null : processId,
            sessionManagerId,
            reusePanelId = reuse.PanelId,
            besideProcessId = caller,
        });
        var delivered = 0;
        foreach (var t in targets)
        {
            try
            {
                await t.WriteLineAsync(notification, cancellationToken);
                delivered++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServerLog.Log($"process.openUrl: could not reach client {t.Id}: {ex.GetType().Name}");
            }
        }

        if (delivered == 0)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "No BeagleTerm window is attached to open the address", new { reason = "no-window" }, cancellationToken);
            return;
        }
        await client.ReplyAsync(request, new { delivered, target }, cancellationToken);
    }

    /// <summary>
    /// The user followed a link of a terminal on a device that cannot reach the address (<c>localhost</c> on a phone): the window that
    /// holds the terminal opens it, and no other. Unlike <see cref="HandleOpenUrl"/>, a terminal that ended or that no window holds is
    /// refused: in another window the address would be another computer's. A method of its own, so that an older daemon refuses it
    /// instead of telling every window.
    /// </summary>
    private async Task HandleFollowUrl(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var url = request.GetStringParam("url");
        if (InvalidOpenUrl(url) is { } invalid)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, invalid, cancellationToken);
            return;
        }
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId) || !_processIndex.TryGetValue(processId, out var managed)
            || !TryGetOwnerClient(processId, out var holder) || holder.Id == client.Id || !holder.IsLocalWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "No BeagleTerm window has this terminal open", new { reason = "no-window" }, cancellationToken);
            return;
        }
        await holder.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.urlRequested", new
        {
            url,
            target = "default",
            processId,
            sessionManagerId = managed.Model.SessionManagerId,
            followed = true,
        }), cancellationToken);
        await client.ReplyAsync(request, new { delivered = 1 }, cancellationToken);
    }

    /// <summary>Most processes one preview call answers for; a rail of docked cards, not a bulk read.</summary>
    internal const int MaxPreviewProcesses = 32;

    /// <summary>
    /// The last few screen lines of each named process, for a docked card. Pulled by the GUI for only the
    /// processes it is showing: pushing it would send a screenful for every terminal on the daemon, docked
    /// or not. An id that is unknown, exited or screenless is omitted — absence is "nothing to show".
    /// </summary>
    private async Task HandlePreview(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var ids = new List<string>();
        if (request.GetParam("processIds") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } id && ids.Count < MaxPreviewProcesses)
                    ids.Add(id);

        var previews = new Dictionary<string, object?>();
        foreach (var id in ids)
        {
            if (!_processIndex.TryGetValue(id, out var managed) || managed.Model.State == ProcessModelState.Exited) continue;
            if (managed.Preview() is not { } text) continue;
            // `lines` (the tail) is kept for clients that predate `screen`; `screen` is the visible
            // panel at its own cols x rows, which the dock card scales down as a miniature.
            object? screen = managed.PreviewScreen() is { } s
                ? new { cols = s.Cols, rows = s.Rows, lines = s.Lines, runs = s.Runs, fg = s.Foreground, bg = s.Background }
                : null;
            previews[id] = new { lines = text.Split('\n'), screen, lastOutputAt = managed.LastOutputAt?.ToString("O") };
        }

        await client.WriteResponseAsync(request.Id, new { previews }, cancellationToken);
    }

    /// <summary>
    /// The one way a client ends a process: <c>process.kill</c>, and tmux's <c>kill-pane</c> and
    /// <c>respawn-pane -k</c>. Callers decide first whether the caller may (<see cref="OwnershipGuard"/>,
    /// and for a pane <see cref="PaneKillVerdict"/>); this only ends it.
    /// </summary>
    private static async Task<PtyTermination.Outcome> EndProcessAsync(ManagedProcess managed, CancellationToken ct)
    {
        // Ended for certain: a polite kill, then a hard one if it is ignored. The polite kill alone
        // (SIGHUP on Linux) let a program that ignores it answer "killed" and run on.
        var outcome = await managed.TerminateAsync();
        // The user ended it, so its persisted stream (a /claude chat's) goes with it. An exit
        // the CLI chose for itself keeps the file until retention: nothing asks for it, but
        // nothing said the user was done with it either.
        // Awaited so a delete that fails reaches the caller as an error rather than a log line.
        await managed.DeleteTranscriptAsync(ct);
        return outcome;
    }

    /// <summary><see cref="EndProcessAsync"/>, with what else a process its caller ends takes along.</summary>
    private async Task<PtyTermination.Outcome> EndForCallerAsync(ManagedProcess managed, CancellationToken ct)
    {
        // A check stopped on purpose ends as cancelled, not failed (Checks/CheckTracker).
        Checks?.OnCancelRequested(managed.Id);
        var outcome = await EndProcessAsync(managed, ct);
        // The user's end of a /claude chat: its prompt queue goes with it (a file left behind is logged, never a failed kill).
        if (_queuedChats.ContainsKey(managed.Id)) await ForgetChatQueueAsync(managed.Id, ct);
        return outcome;
    }

    /// <summary>How long a worktree's worker may take to be gone after it was ended (<see cref="EndWorkerAsync"/>).</summary>
    internal static readonly TimeSpan WorkerExitLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Whether <paramref name="client"/> may not end this worker, by the rule of <c>process.kill</c>; the refusal is then
    /// written. A worker that is not here any more is nobody's.
    /// </summary>
    internal async Task<bool> RefuseEndingWorkerAsync(ServerClient client, JsonRpcRequest request, string processId, CancellationToken ct) =>
        TryGetLiveProcess(processId, out var managed)
        && await OwnershipGuard.RefuseIfForeignAsync(client, request, managed, ct).ConfigureAwait(false);

    /// <summary>
    /// Ends the terminal that works in a worktree and waits until it is gone, which is when it lets go of the folder: the
    /// answer to a kill comes earlier. False when it still runs after <see cref="WorkerExitLimit"/>.
    /// </summary>
    internal async Task<bool> EndWorkerAsync(string processId, CancellationToken ct)
    {
        if (!_processIndex.TryGetValue(processId, out var managed)) return true;
        await EndForCallerAsync(managed, ct).ConfigureAwait(false);
        try
        {
            await managed.ExitSettled.WaitAsync(WorkerExitLimit, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    private async Task HandleProcessKill(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        // Owner-checked: kill ends the process for everyone, and on the shared default instance
        // one window could otherwise kill another's terminal or /claude chat by id. A DETACHED
        // process has no holder and stays killable by anyone — the reattach contract, not a hole.
        // See OwnershipGuard.
        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, managed, cancellationToken))
        {
            return;
        }

        var outcome = await EndForCallerAsync(managed, cancellationToken);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                killed = true,
                // Whether its exit was confirmed, and whether it took the hard kill. `exited:false`
                // is rare (a process stuck in the kernel) and still final from here: there is
                // nothing stronger to send.
                exited = outcome != PtyTermination.Outcome.Unconfirmed,
                forced = outcome == PtyTermination.Outcome.Forced
            }, cancellationToken);
        }
    }

    /// <summary>
    /// Hands back the persisted stream of a pipes process this daemon is NOT running — the way
    /// a /claude conversation survives the daemon that hosted it. A live process is refused:
    /// its stream is delivered by <c>process.attach</c>, and answering both ways would hand a
    /// client the same bytes twice. Nothing on this path attaches, claims, or resurrects.
    /// </summary>
    private async Task HandleProcessTranscript(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (_processIndex.ContainsKey(processId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' is live on this session server; attach to it instead",
                cancellationToken);
            return;
        }

        // `forget`: the user closed the recovered chat. For a live process that act is
        // process.kill, which also drops the stream; a dead one has only its file to drop.
        if (request.GetParam("forget") is { ValueKind: System.Text.Json.JsonValueKind.True })
        {
            // Awaited: `forgotten` must mean the file is gone. A failed delete is an error the
            // client keeps its tombstone for, not a success that leaves the transcript on disk.
            try
            {
                if (_transcripts is { } forgetStore)
                {
                    await ChatRecord.OfClaude(forgetStore, processId).DeleteAsync(cancellationToken);
                    // Closing the chat discards its resume record too.
                    ProgramResumeStore.Forget(forgetStore, processId);
                }
                ClosedByUser?.Invoke(processId);
                // ...and its prompt queue, unless a restart of it is about to take that over.
                if (!_claudeQueue.AdoptionPendingFor(processId)) await ForgetChatQueueAsync(processId, cancellationToken);
                // ...and a handover the user closed the chat in the middle of (D8): the conversation is nobody's to come back to.
                ForgetHandoverOnClose(processId);
                ForgetRest(processId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.transcript", ex,
                    cancellationToken);
                return;
            }
            await client.WriteResponseAsync(request.Id, new { processId, forgotten = true }, cancellationToken);
            return;
        }

        // Whoever reads a resting chat back has just opened it anew: it goes on from the whole stream, not in place.
        _rests.ReadAnew(processId, client.Id);
        // Read once the server that cut it off is gone: it may still have written to it.
        if (Ledger is { } ledger) await ledger.WhenGoneAsync([processId], cancellationToken);

        RecoveredTranscript? transcript = null;
        string? before = null;
        if (_transcripts is { } store)
        {
            // The live file by default: bounded by the store's cap, which is what a recovered chat
            // replays. `includeArchive: true` asks for the whole transcript (archive + live, in
            // order); it is unbounded by that cap, so it is opt-in — no reply frame is made larger
            // than a caller asked for.
            var includeArchive = request.GetParam("includeArchive") is { ValueKind: System.Text.Json.JsonValueKind.True };
            try
            {
                var record = ChatRecord.OfClaude(store, processId);
                transcript = await record.ReadAsync(cancellationToken, includeArchive);
                // A window that fetches older pages itself: the newest, and where the rest is.
                if (transcript is not null && request.GetParam("page") is { ValueKind: System.Text.Json.JsonValueKind.True }
                    && await record.ReadPageAsync(null, cancellationToken) is { } page)
                {
                    transcript = transcript with { Lines = page.Lines };
                    before = page.Before;
                }
            }
            catch (Exception ex)
            {
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.transcript", ex,
                    cancellationToken);
                return;
            }
        }

        // The chat's resume record (ProgramResumeStore): what its Resume runs, kept whether or not
        // the transcript was.
        var resume = await ProgramResumeStore.WireForAsync(_transcripts, processId, cancellationToken);

        if (transcript is null)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                found = false,
                daemonInstanceId = SessionServer.InstanceId,
                resume,
                // A recovered /claude chat's prompt queue, kept for its restart to adopt (absent when none).
                queue = QueueWireOf(processId, live: false),
                // A /claude chat continuing in a terminal (D8), and whether it may come back now.
                handover = HandoverWireOf(processId),
                // A finished thread the daemon stopped: its next message starts it again.
                rest = RestWireOf(processId),
            }, cancellationToken);
            return;
        }

        await client.WriteResponseAsync(request.Id, new
        {
            processId,
            found = true,
            command = transcript.Header.Command,
            cwd = transcript.Header.Cwd,
            created = transcript.Header.Created.ToString("O"),
            lastActivity = transcript.LastWriteUtc.ToString("O"),
            recoveredFromDaemonInstanceId = transcript.Header.DaemonInstanceId,
            daemonInstanceId = SessionServer.InstanceId,
            // The ring's own encoding: base64 per chunk, in order, so a client feeds them
            // through the same decoder a live process.output goes through.
            chunks = transcript.Lines,
            // Where what is older than these chunks ends (chat.history). Absent when they are all there is.
            before,
            // How many leading chunks came from the archive (0 unless includeArchive).
            archivedChunks = transcript.ArchivedLineCount,
            // The archive's oldest chunks were left out: it is larger than one read returns.
            archiveTruncated = transcript.ArchiveTruncated,
            resume,
            // A pipes chat (/claude) a replace cut off: whether it comes back by itself (ShutdownLedger) — its Resume then
            // names it (continueOf) and the reply to that spawn says what to send to continue.
            continuable = Shutdown.LostWorkAnswer.For(processId, Ledger, RestartRecord),
            // A recovered /claude chat's prompt queue, kept for its restart to adopt (absent when none).
            queue = QueueWireOf(processId, live: false),
            // A /claude chat continuing in a terminal (D8), and whether it may come back now.
            handover = HandoverWireOf(processId),
            // A finished thread the daemon stopped: its next message starts it again.
            rest = RestWireOf(processId),
        }, cancellationToken);
    }

    /// <summary>
    /// <c>chat.history {chat, id, before?}</c>: a page of a chat's record, archive included (<see cref="ChatRecord.ReadPageAsync"/>).
    /// <c>chat</c> is <c>claude</c> (lines are base64 chunks of its stream) or <c>acp</c> (notifications). <c>before</c>: the cursor
    /// an attach, a transcript or the page after it gave; without one the newest page. <c>totals: true</c> with a cursor: what the chat
    /// had done in front of it, for the counts in its header, in the place of the lines.
    /// A <c>/claude</c> chat that runs is read by who may attach to it, as its stream is; an <c>/acp</c> one by who may watch it.
    /// </summary>
    private async Task HandleChatHistory(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var id = request.GetStringParam("id");
        var kind = request.GetStringParam("chat") switch { "claude" => ChatRecord.ClaudeKind, "acp" => ChatRecord.AcpKind, _ => null };
        if (string.IsNullOrEmpty(id) || kind is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'id' and/or 'chat' parameter", cancellationToken);
            return;
        }
        if (kind == ChatRecord.ClaudeKind && _processIndex.TryGetValue(id, out var running))
        {
            if (!IsClaudeChat(running))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "The process is not a chat", cancellationToken);
                return;
            }
            client.TryDeclareWindow(request);
            if (!client.IsWindow && await OwnershipGuard.RefuseIfForeignAsync(client, request, running, cancellationToken))
                return;
        }
        ChatPage? page = null;
        var before = request.GetStringParam("before");
        try
        {
            if (before is not null && request.GetParam("totals") is { ValueKind: System.Text.Json.JsonValueKind.True })
            {
                var totals = _transcripts is { } kept ? await new ChatRecord(kept, kind, id).ReadTotalsAsync(before, cancellationToken) : null;
                await client.ReplyAsync(request, new { id, found = totals is not null, totals }, cancellationToken);
                return;
            }
            if (_transcripts is { } store) page = await new ChatRecord(store, kind, id).ReadPageAsync(before, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "chat.history", ex, cancellationToken);
            return;
        }
        await client.ReplyAsync(request, new { id, found = page is not null, lines = page?.Lines ?? [], before = page?.Before }, cancellationToken);
    }

    /// <summary>What a consent question about <paramref name="managed"/> shows the user.</summary>
    private OwnershipGuard.Subject SubjectOf(ManagedProcess managed) =>
        new(managed.Id, NameOf(managed.Id) ?? managed.Id);

    /// <summary>A live process's name, as every surface shows it (<see cref="TerminalNameOf"/>). Null when gone.</summary>
    internal string? NameOf(string processId) =>
        _processIndex.TryGetValue(processId, out var managed) ? TerminalNameOf(managed).Name : null;

    /// <summary>
    /// Whether <paramref name="callerPid"/> (proved by its token) and <paramref name="targetPid"/> work
    /// together: the same tmux session (<see cref="PaneRegistry.SameSession"/>) or a report-to link
    /// either way (<c>process.spawn {reportTo}</c>).
    /// </summary>
    internal bool IsRelated(string? callerPid, string targetPid)
    {
        if (callerPid is null) return false;
        if (callerPid == targetPid) return true;
        if (_panes.SameSession(callerPid, targetPid)) return true;
        if (_provenParent.TryGetValue(callerPid, out var up) && up == targetPid) return true;
        return _provenParent.TryGetValue(targetPid, out var down) && down == callerPid;
    }

    /// <summary>Whether <paramref name="ancestorPid"/> started <paramref name="processId"/>, by proven links only, however many steps up.</summary>
    internal bool IsStartedBy(string processId, string ancestorPid)
    {
        // Bounded: the links of terminals that call each other parent must not make a circle of this.
        for (var steps = 0; steps < 32 && _provenParent.TryGetValue(processId, out var parent); steps++, processId = parent)
            if (parent == ancestorPid) return true;
        return false;
    }

    /// <summary>
    /// How long input that would press Enter waits for the user's unfinished line in that terminal,
    /// since their last key (<see cref="UserDraft"/>; <c>BEAGLE_DRAFT_WAIT_SECONDS</c>, default 60,
    /// 0 off). The one setting for every agent path that types into a terminal: <c>process.input</c>
    /// from a non-window caller and <c>msg.send</c> typed.
    /// </summary>
    internal TimeSpan DraftWait { get; set; } =
        UserDraft.WaitFromSetting(Environment.GetEnvironmentVariable(UserDraft.EnvVar));

    /// <summary>
    /// Holds input from anyone but the user's window that would submit a line while the user has
    /// one unfinished in <paramref name="managed"/>. The user's own input is never held.
    /// </summary>
    private TerminalInputWriter? _input;

    /// <summary>The one way anything writes into a process's terminal (<see cref="TerminalInputWriter"/>).</summary>
    internal TerminalInputWriter Input => _input ??= new TerminalInputWriter(this);

    internal Task<DraftWaitResult> WaitForUserDraftAsync(ManagedProcess managed, CancellationToken ct) =>
        managed.HasScreen ? managed.Draft.WaitAsync(DraftWait, ct) : Task.FromResult(default(DraftWaitResult));

    /// <summary>The <c>server.capabilities</c> feature that says this daemon applies the device input rules.</summary>
    internal const string DeviceInputFeature = "input.device";

    /// <summary>
    /// The <c>server.capabilities</c> feature that says <c>process.input</c> takes <c>atPrompt: true</c>: typed only into a
    /// shell proven to be at its prompt (<see cref="ShellPromptProbe"/>).
    /// </summary>
    internal const string AtPromptInputFeature = "input.atPrompt";

    /// <summary>The public words for a paired device's input refusal (the reason travels in data).</summary>
    internal static string DeviceRefusalMessage(string? reason) => reason switch
    {
        InputOutcome.NotAnAgent => "Refused: this terminal is not running an agent (typing into a shell needs the Full terminal scope)",
        InputOutcome.SecretPrompt => "Refused: this terminal is asking for a password or secret; answer it at the computer",
        InputOutcome.DraftPresent => "Refused: someone has an unsent line in this terminal at the computer",
        InputOutcome.Question => "Refused: this terminal is asking something",
        InputOutcome.NotAtPrompt => "Refused: this terminal's shell is not at its prompt",
        _ => "Refused",
    };

    /// <summary>The text of a command sent as base64; empty when it is not that, which types nothing but Enter at the prompt.</summary>
    private static string DecodedText(string data)
    {
        try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(data)); }
        catch (FormatException) { return ""; }
    }

    private async Task HandleProcessInput(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        var data = request.GetStringParam("data");

        if (string.IsNullOrEmpty(processId) || data is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' and/or 'data' parameter", cancellationToken);
            return;
        }

        var typist = TypistOf(client, request);
        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            HoldRefusedTyping(processId, typist, data);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }
        // Before the program can answer it. A reply the window gives by itself to a program's question is not typing.
        if (typist is not null && AnswersOf(client, request) is null) client.TypedIn(processId);

        // Every guard is the input writer's (TerminalInputWriter), stated here as a policy:
        // - Owner-checked like process.kill: a second GUI must not type into a terminal another window
        //   holds; a process with no holder is fair game; a terminal typing into one it is related to —
        //   a pane of its own tmux session, its report-to parent or child — needs no consent (that is how
        //   agent teams talk: send-keys, link's report back), proved by the caller's token, not claimed.
        // - The user's window types freely, and what it types is their draft (UserKeys). Anyone else's
        //   Enter waits while the user has an unfinished line here, so it does not submit theirs
        //   half-typed (AgentKeys). A remote window (the user's phone) is between the two: an Enter waits
        //   for the desktop draft, and a held terminal takes its keys only with the holder named (RemoteUserKeys).
        // - B11: a prompt that starts a /claude turn (turnStart). Never refused for it — the write
        //   happens exactly as any other input — and on a PTY the flag means nothing.
        // - A paired device (a remote window, or a window relaying a phone with device:true): never beside the
        //   desktop draft, only into an agent unless the device has the Full terminal scope (fullTerminal), never
        //   into a secret prompt (RemoteUserKeys / RemoteFullTerminalKeys). The flags only ever narrow.
        var turnStart = request.GetParam("turnStart") is { ValueKind: JsonValueKind.True };
        var device = request.GetParam("device") is { ValueKind: JsonValueKind.True };
        var fullTerminal = request.GetParam("fullTerminal") is { ValueKind: JsonValueKind.True };
        var forced = OwnershipGuard.ParseForce(request) is { } f ? new HashSet<string>(StringComparer.Ordinal) { f } : new HashSet<string>();
        var caller = new InputCaller(client, request, CallerIdentity.Of(client, request).ProcessId, forced, SubjectOf(managed));
        // A numbered key (process.input {typed}) is written once, in its place, however often its window sends it.
        using var turn = await BeginTypedAsync(client, request, managed, typist, cancellationToken);
        if (turn.Answered) return;
        // A /claude chat's Stop and answers are its prompt queue's facts, heard before the CLI can act on them.
        ObserveChatInput(processId, data);
        // atPrompt: a line nobody is watching go in (the phone's "Run a command"), so only at the shell's own prompt.
        var policy = InputPolicy.KeysFrom(client, device, fullTerminal);
        if (request.GetParam("atPrompt") is { ValueKind: JsonValueKind.True }) policy = policy with { Shell = ShellPromptRule.Proven };
        // command: a whole line the user pressed a button for ("Run again"): typed only at a shell's empty prompt, else refused.
        var command = request.GetParam("command") is { ValueKind: JsonValueKind.True };
        InputOutcome outcome;
        try
        {
            outcome = await Input.WriteAsync(managed, command ? InputPayload.Line(DecodedText(data), submit: true)
                    : InputPayload.Raw(data, turnStart) with { Typist = typist, Answers = AnswersOf(client, request), Meant = turn.Meant },
                command ? InputPolicy.CommandAtPrompt(policy) : policy, caller, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            turn.Abandoned();
            return;
        }

        turn.Settle(outcome);
        if (outcome.IsOwnershipRefusal)
        {
            await OwnershipGuard.WriteRefusalAsync(client, request, outcome.Holder, outcome.Reason!, cancellationToken);
            return;
        }
        switch (outcome.Reason)
        {
            case null:
                break;
            case InputRefusalCodes.TypedElsewhere:
                await turn.RefuseAsync(client, request, managed, InputRefusalCodes.TypedElsewhere, cancellationToken);
                return;
            case InputOutcome.ReadOnly:
                // Keystrokes from the window are notifications and get no reply; a request is told why.
                if (!request.IsNotification)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                        "This terminal is read-only", new { processId, code = InputOutcome.ReadOnly, reason = InputOutcome.ReadOnly },
                        cancellationToken);
                return;
            case InputOutcome.Resting:
                // A finished thread being stopped: the window puts the message in the chat's queue, which starts it again.
                if (!request.IsNotification)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Claude is stopping. Send it again.",
                        new { processId, code = InputOutcome.Resting, reason = InputOutcome.Resting }, cancellationToken);
                return;
            case InputOutcome.BadInput:
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    outcome.Fault!.Message, cancellationToken);
                return;
            case InputOutcome.NotAnAgent or InputOutcome.SecretPrompt or InputOutcome.DraftPresent
                or InputOutcome.Question or InputOutcome.NotAtPrompt:
                // A paired device's refusals (RemoteUserKeys), and atPrompt's: fixed words, the reason in data, nothing typed.
                if (!request.IsNotification)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, DeviceRefusalMessage(outcome.Reason),
                        new { processId, code = outcome.Reason, reason = outcome.Reason, state = outcome.State }, cancellationToken);
                return;
            case InputOutcome.NoTerminal:
                if (!request.IsNotification)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Not sent: the shell is not at an empty prompt.",
                        new { processId, code = outcome.Reason, reason = outcome.Reason }, cancellationToken);
                return;
            case InputOutcome.ProgramStopped:
                if (request.IsNotification) return;
                // The user's window shows the stop itself, and an error there reads as a terminal that lost its keys.
                if (client.IsLocalWindow && !device)
                {
                    await client.WriteResponseAsync(request.Id,
                        new { processId, written = false, reason = InputOutcome.ProgramStopped, typed = turn.Said(managed) }, cancellationToken);
                    await turn.HeardAsync(managed);
                }
                else
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                        "Not sent. This program is stopped and gets no Ctrl+C, Ctrl+\\ or Ctrl+Z until it is resumed",
                        new { processId, code = InputOutcome.ProgramStopped, reason = InputOutcome.ProgramStopped }, cancellationToken);
                return;
            case InputOutcome.DeliveryUncertain:
                // Part of the input may have reached the program. Not retried; the chat says "may not
                // have been sent" and the turn is uncertain.
                RpcErrorScrub.LogFault("process.input", outcome.Fault!.InnerException ?? outcome.Fault);
                if (!request.IsNotification)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                        "The input may not have been delivered",
                        new { processId, code = InputRefusalCodes.DeliveryUncertain }, cancellationToken);
                return;
            case InputOutcome.Exited:
                // The one refusal a caller can word for the user: the program is no longer running.
                if (!request.IsNotification)
                {
                    RpcErrorScrub.LogFault("process.input", outcome.Fault!);
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                        "Process has exited", new { processId, code = InputRefusalCodes.ProcessExited },
                        cancellationToken);
                }
                return;
            case InputOutcome.Failed when outcome.Fault is InvalidOperationException:
                if (!request.IsNotification)
                    await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.input", outcome.Fault,
                        cancellationToken);
                return;
            default:
                // An I/O failure was never this handler's to answer: the dispatcher's catch-all does.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(outcome.Fault!);
                return;
        }
        var draft = outcome.Draft;

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
                {
                    processId,
                    written = true,
                    signalKeysDropped = outcome.SignalKeysDropped ? true : (bool?)null,
                    waitedForDraftMs = draft.Held ? (long?)draft.Waited.TotalMilliseconds : null,
                    draftExpired = draft.Expired ? true : (bool?)null,
                    typed = turn.Said(managed),
                    unsaved = outcome.Unsaved ? true : (bool?)null,
                },
                cancellationToken);
            await turn.HeardAsync(managed);
        }
    }

    /// <summary>
    /// <c>process.ackOutput {processId, bytes}</c> — the attached terminal consumed that much more
    /// output; <c>{processId, stop: true}</c> — it will ack no more. Flow control
    /// (see <see cref="PtyOutputPump"/>). Normally a notification; nothing here is an error worth
    /// a reply — an unknown process or a non-holder simply changes nothing.
    /// </summary>
    private async Task HandleProcessAckOutput(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        var stop = request.GetParam("stop") is { ValueKind: System.Text.Json.JsonValueKind.True };
        long bytes = 0;
        if (request.GetParam("bytes") is { ValueKind: System.Text.Json.JsonValueKind.Number } b)
            b.TryGetInt64(out bytes);
        var applied = !string.IsNullOrEmpty(processId) && _processIndex.TryGetValue(processId, out var managed)
            && (stop ? managed.StopOutputAcks(client) : managed.AckOutput(client, bytes));
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { processId, applied }, cancellationToken);
    }

    private async Task HandleProcessResize(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");
        if (!TerminalGeometry.IsValid(cols, rows))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                TerminalGeometry.InvalidMessage, cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, managed, cancellationToken))
        {
            return;
        }

        try
        {
            managed.Resize(cols.Value, rows.Value, CellPixelSize.FromRequest(request));
        }
        catch (InvalidOperationException ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.resize", ex,
                    cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                cols = cols.Value,
                rows = rows.Value
            }, cancellationToken);
        }
    }

    /// <summary>
    /// <c>process.resume</c>: continues a program that Ctrl+Z suspended (see <see cref="JobControlParent"/>).
    /// Answers <c>resumed: false</c>, not an error, for one that was not suspended: a second click on
    /// Resume, or a resume racing the program's own, is not a failure the user has to read.
    /// </summary>
    private async Task HandleProcessResume(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        // Any of the user's windows may resume: it types nothing and takes nothing from the holder, and a phone
        // that suspended a terminal the desktop shows must be able to bring it back.
        client.TryDeclareWindow(request);
        if (!client.IsWindow && await OwnershipGuard.RefuseIfForeignAsync(
                client, request, managed, cancellationToken))
        {
            return;
        }

        var resumed = managed.Resume();
        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                resumed,
                suspended = managed.IsSuspended
            }, cancellationToken);
        }
    }

    // processId -> (suspended, owner) last told. Per owner, like ActivityPublisher's record: a GUI that
    // reconnects has heard nothing, and a program suspended while it was away must still come back docked.
    private readonly Dictionary<string, (bool Suspended, string? Owner)> _suspensionSent = new();

    /// <summary>
    /// Tells a process's owner that it was suspended or resumed — when that changed, or when the owner
    /// changed while it is suspended. Called on every change and by the activity publisher's tick.
    /// </summary>
    internal void PublishSuspension(ManagedProcess process) => PublishSuspension(process, null);

    /// <param name="change">The change to tell of; null tells an owner that has not heard it what is so now.</param>
    internal void PublishSuspension(ManagedProcess process, bool? change)
    {
        if (!process.UnderJobParent) return;
        var id = process.Model.Id;
        TryGetOwnerClient(id, out var owner);
        var ownerId = owner?.Id;
        lock (_suspensionSent)
        {
            var suspended = change ?? process.IsSuspended;
            var had = _suspensionSent.TryGetValue(id, out var previous);
            if (had ? previous == (suspended, ownerId) : !suspended) return;
            _suspensionSent[id] = (suspended, ownerId);
            if (owner is null) return;
            // Started in here: the tick and a change must reach the owner in the order they were recorded.
            _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification(
                suspended ? "process.suspended" : "process.resumed", new
                {
                    processId = id,
                    sessionManagerId = process.Model.SessionManagerId,
                }), CancellationToken.None);
        }
    }

    private async Task HandleProcessBackground(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, managed, cancellationToken))
        {
            return;
        }

        if (!managed.Background())
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                $"Cannot background process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString()
            }, cancellationToken);
        }
    }

    private async Task HandleProcessForeground(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, managed, cancellationToken))
        {
            return;
        }

        if (!await managed.ForegroundAsync())
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                $"Cannot foreground process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString()
            }, cancellationToken);
        }
    }

    private async Task HandleProcessDetach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, managed, cancellationToken))
        {
            return;
        }

        if (!managed.Detach())
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                $"Cannot detach process in state '{managed.Model.State}'", cancellationToken);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = managed.Model.State.ToString()
            }, cancellationToken);
        }
    }

    /// <summary>The terminals a crashed server left that do not answer yet (<see cref="SessionServer.LeftRunning"/>), and another try at them.</summary>
    internal Func<LeftTerminals>? LeftRunning { get; set; }
    internal Func<CancellationToken, Task>? RetryLeft { get; set; }

    private async Task HandleProcessAttach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }

        // Before the lookup that decides: the terminal can end, or a resting one start again, while this waits.
        if (_processIndex.TryGetValue(processId, out var managed))
            await ServerClient.SettleIfClosedAsync(_clients, managed.LiveHolderId, client, request, cancellationToken);
        if (!_processIndex.TryGetValue(processId, out managed))
        {
            if (await RefuseRestingAttachAsync(client, request, processId, cancellationToken)) return;
            if (await AttachEndedAsync(client, request, processId, cancellationToken)) return;
            // One a crash left in its host that has not answered yet: this is the window's Retry. "Not found" is proof
            // that it is gone, so it is never said of one that runs.
            if (RetryLeft is { } retry) await retry(cancellationToken);
            // Read before the index (SessionServer.LeftRunning).
            var leftNow = LeftRunning?.Invoke();
            if (!_processIndex.TryGetValue(processId, out managed))
            {
                // Only its id is known here, not on which computer it ran.
                if (leftNow is { } left && (left.Unnamed || left.UnnamedRemote || left.StillRunning.Contains(processId)))
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                        left.StillRunning.Contains(processId) ? SessionServer.StillRunningMessage : "It may still be running; BeagleTerm is still reconnecting to terminals.", cancellationToken);
                else
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                        $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
                return;
            }
        }

        // A terminal's program says so with its token, also in the first request of its connection: it is not the window
        // a terminal is kept for (PtyOutputPump.TryClaim).
        CallerIdentity.Of(client, request);
        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");
        // Names the holder the caller expects to displace (see ManagedProcess.AttachAsync and
        // AttachTakeover). Absent, or the legacy `true`: a live foreign holder keeps the refusal.
        var takeover = AttachTakeover.Parse(request);
        // A takeover is the user's to give when the user's window holds it: by id it would be
        // a consent bypass (take it over, then kill it as its holder). Only a window takes over
        // from a window; anyone else is refused and is not told the window's id.
        if (OwnershipGuard.IsUserHeld(managed.GuardedBy, client)) takeover = null;

        // A window that fetches older pages itself (chat.history) gets the newest one, and where the rest is.
        var paged = _transcripts is not null && IsClaudeChat(managed) && request.GetParam("page") is { ValueKind: System.Text.Json.JsonValueKind.True };
        string? before = null;

        // Claim first, reply, THEN replay. ManagedProcess.ResumeAfterAttachAsync replays a pipes
        // process's entire retained transcript (a /claude chat), and the GUI binds its processId
        // on this reply and drops notifications for processes it has not heard of — so a replay
        // that overtook the reply was discarded silently and a restored panel came back empty.
        // Matches session.attach and acp.attach, which have always ordered it this way.
        // The attaching client is the owner from the claim on: after a reconnect the original owner is gone, and
        // process.exited must reach whoever holds the process. Recorded with the claim, not after it: a window that takes
        // it over in between is the later owner, and was overwritten by the one it displaced, which then got its exit.
        // Model: tests/Statewalk/models/checked/attach-owner.kdl.
        if (!managed.TryClaim(client, cols, rows, takeover, CellPixelSize.FromRequest(request),
                onClaimed: () => _processOwners[processId] = client.Id,
                onNewestPage: paged ? cursor => before = cursor : null))
        {
            // Refused because it has just ended: the last screen is there once the exit has been reported.
            if (managed.Model.State == ProcessModelState.Exited)
            {
                try { await managed.ExitSettled.WaitAsync(EndSettleLimit, cancellationToken); }
                catch (TimeoutException) { /* refused below, as a process that has ended */ }
                if (await RefuseRestingAttachAsync(client, request, processId, cancellationToken)) return;
                if (await AttachEndedAsync(client, request, processId, cancellationToken)) return;
            }
            if (!request.IsNotification)
            {
                var holder = managed.GuardedBy;
                if (holder is not null && managed.Model.State != ProcessModelState.Exited)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                        AttachTakeover.RefusedMessage, OwnershipGuard.HolderData(holder, client), cancellationToken);
                else
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                        $"Cannot attach process in state '{managed.Model.State}'", cancellationToken);
            }
            return;
        }

        // The claim holds live delivery until the resume, so the resume runs whatever happens to
        // the reply: a write that throws must not leave the process's output held forever.
        try
        {
            if (!request.IsNotification)
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    processId,
                    // Until its exit is reported it runs, as far as a window is concerned: the exit follows the output.
                    state = (managed.Model.State == ProcessModelState.Exited ? ProcessModelState.Running : managed.Model.State).ToString(),
                    cols = managed.Model.Cols,
                    rows = managed.Model.Rows,
                    daemonInstanceId = SessionServer.InstanceId,
                    // B11: a pipes process's turn state, BEFORE the replay (claim, reply, replay).
                    // Absent for a PTY.
                    turnState = managed.Turns?.Snapshot().ToWire(),
                    // Where what is older than the replay ends (chat.history). Absent when all of it is replayed.
                    before,
                    secretNames = managed.SecretNames.Count > 0 ? managed.SecretNames : null,
                    secretsWithheld = managed.SecretsWithheld.Count > 0 ? managed.SecretsWithheld : null,
                    // A /claude chat's prompt queue (§6.1), as it stands. Later changes arrive as process.queue.
                    queue = IsClaudeChat(managed) ? QueueWireOf(processId, live: true) : null,
                    // A /claude chat handing over to a terminal (D8) while its CLI still ends.
                    handover = HandoverWireOf(processId),
                    // A finished thread the daemon stopped: its next message starts it again.
                    rest = RestWireOf(processId),
                    // A pipes chat's place (§6.3), as it stands; a background read follows with git. Absent for a PTY.
                    place = ChatPlaceNow(managed),
                    // What a talk about a project ("Plan work") told the program, which a chat shows again after a reload.
                    projectBrief = Capabilities.ProjectWork.ProjectBrief.In(managed.Model.Args),
                }, cancellationToken);
            }
        }
        finally
        {
            await managed.ResumeAfterAttachAsync();
            // As for a spawn: this client's cleanup may have looked before the claim. It raises its flag first, so
            // whichever runs second sees the other. By value: another window may hold it by now.
            if (client.DisconnectCleanupStarted)
            {
                _processOwners.TryRemove(new KeyValuePair<string, string>(processId, client.Id));
                managed.DetachIf(client);
            }
        }
        RefreshChatPlaceInBackground(managed);
    }

    private readonly EndedScreens _endedScreens = new();

    /// <summary>
    /// How long an attach waits for an end that is being reported. Longer than one stalled write may take, because the
    /// holder's last output goes out first.
    /// </summary>
    internal static readonly TimeSpan EndSettleLimit = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Attaches to a terminal that has ended (<see cref="EndedScreens"/>): the reply, its last screen, its exit. False,
    /// with nothing sent, when nothing is known of it or the client that saw it end is still there.
    /// </summary>
    private async Task<bool> AttachEndedAsync(ServerClient client, JsonRpcRequest request, string processId,
        CancellationToken cancellationToken)
    {
        if (_endedScreens.Find(processId) is not { } ended) return false;
        // "Not found", which false leads to, is proof to the window that it is gone.
        await ServerClient.SettleIfClosedAsync(_clients, ended.HolderId, client, request, cancellationToken);
        if (ended.HolderId is { } holder && holder != client.Id && ServerClient.IsLiveHolderId(_clients, holder)) return false;
        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                processId,
                state = ProcessModelState.Exited.ToString(),
                cols = ended.Cols,
                rows = ended.Rows,
                daemonInstanceId = SessionServer.InstanceId,
            }, cancellationToken);
        }
        await client.WriteUtf8Async(ended.Frame, cancellationToken);
        await client.WriteLineAsync(ended.Exited, cancellationToken);
        return true;
    }

    /// <summary>
    /// What a process that has exited leaves behind, retired in ONE place for both ways out of the
    /// index: <see cref="OnProcessExited"/> and the backstop <see cref="PruneExitedProcesses"/> (a
    /// process disposed wholesale when its manager is swept or stopped never reaches the first).
    /// The backstop used to keep its own shorter copy, which forgot the tmux pane — so a swept
    /// terminal stayed in <c>list-panes</c> / <c>list-windows</c> and <c>%N</c> / <c>@N</c> kept
    /// resolving to it — and the report-to link, so the parent that asked to be told never was.
    /// </summary>
    private string? RetireExited(string processId, ManagedProcess? exiting, int? exitCode, bool readTail)
    {
        // A placeholder is handed on to nobody as a code. One of a program that never ran is not a placeholder: that is said beside it.
        var code = exiting is { ExitCodeKnown: false, NeverRan: false } ? null : exitCode;
        // A program's last words: an OSC 9/777 "build finished" written just before it exits is
        // queued for the activity tick, which only visits live processes — after this it is never
        // visited again. Deliver what is pending now, ahead of process.exited.
        if (exiting is not null)
        {
            var notes = DeliverNotifications(exiting, TryGetOwnerClient(processId, out var owner) ? owner : null);
            if (Bus is { } bus)
                foreach (var (title, body) in notes)
                    bus.Emit(Events.EventTypes.ProcessNotify, EventSubjectOf(exiting),
                        new { title = Events.EventTypes.Bound(title, 256), body = Events.EventTypes.Bound(body) });
        }

        var endedWithParent = TakeEndedWithParent(processId);
        var linked = _reportTo.TryRemove(processId, out var link);
        var checking = Checks?.LiveFor(processId) is not null;
        if (_operations is not null || linked || checking)
        {
            var tail = readTail && exiting is not null
                ? exiting.Pump.TryScreenTail(OperationStore.MaxTailLines, OperationStore.MaxTailChars)
                : null;
            _operations?.Complete(processId, code, tail, endedWithParent, neverRan: exiting is { NeverRan: true },
                stopped: exiting is { Stopped: true }, unknownExit: code is null ? exiting?.UnknownExitCause : null,
                lostWithHost: exiting?.Connection is PtyHost.HostPtyConnection { HostLost: true },
                underTman: JobEnd.IsTman(exiting?.Model.Command));
            if (checking)
            {
                var cancelled = _operations?.Get(OperationStore.IdForProcess(processId))?.State == OperationStore.States.Cancelled
                    || (exiting is { Stopped: true } && RunOutcome.FromStoppedExit(exitCode).Outcome == RunOutcome.Cancelled);
                // The backstop (readTail false) retires a process disposed without an exit of its own.
                if (readTail) Checks!.OnExited(processId, exitCode ?? -1, tail, cancelled);
                else Checks!.OnGone(processId);
            }

            if (linked)
            {
                var paneId = _panes.TryGet(processId, out var pane) ? PaneRegistry.PaneId(pane.Number) : null;
                try
                {
                    ExitReported?.Invoke(new ExitReport(processId, paneId, exiting?.Model.Name ?? link.Command,
                        link.Parent, link.Command, code, tail, NeverRan: exiting is { NeverRan: true }));
                }
                catch (Exception ex)
                {
                    // A report that cannot be delivered must not stop the exit's own bookkeeping below.
                    ServerLog.Log($"process.exited: report to {link.Parent} failed: {ex.GetType().Name}");
                }
            }
        }

        _panes.Forget(processId);
        ForgetTags(processId);
        lock (_suspensionSent) _suspensionSent.Remove(processId);
        return endedWithParent;
    }

    /// <summary>
    /// The outcome of a terminal's exit (<see cref="Jobs.JobEnd"/>). A placeholder code (a terminal adopted in a live
    /// upgrade) is not a code.
    /// </summary>
    internal static RunOutcome ExitOutcome(int exitCode, bool exitCodeKnown, bool lostWithHost, string? command, bool neverRan = false, bool stopped = false,
        string? unknownExit = null) =>
        new JobEnd(command)
        {
            ExitCode = exitCodeKnown ? exitCode : null, LostWithHost = lostWithHost, NeverRan = neverRan, Stopped = stopped,
            UnknownExit = unknownExit, UnderTman = JobEnd.IsTman(command),
        }.Outcome;

    internal void OnProcessExited(string sessionManagerId, string processId, int exitCode)
    {
        _processIndex.TryGetValue(processId, out var exiting);
        if (exiting?.Unread is { } typing) _heldTyping.Hold(processId, typing);
        // A placeholder code (-1 from a terminal adopted in a live upgrade) is said to be one, never
        // passed off as the program's: the window then says "ended", not "failed with -1".
        var exitCodeKnown = exiting?.ExitCodeKnown ?? true;
        var neverRan = exiting is { NeverRan: true };
        if (neverRan) exitCode = -1; // how it was ended, not a program's
        var lostWithHost = exiting?.Connection is PtyHost.HostPtyConnection { HostLost: true };
        if (lostWithHost) PtyHost.LostWithHost.Note(processId);
        // How it ended, in the shared vocabulary (RunOutcome): a program that ran and exited non-zero delivered its
        // result (a test run's failing tests are a finding, not a failed terminal); a terminal lost with its PTY host,
        // a missing program or a kill is the machinery's and alerts. Decided here; the window renders it.
        var outcome = ExitOutcome(exitCode, exitCodeKnown, lostWithHost, exiting?.Model.Command, neverRan,
            stopped: exiting is { Stopped: true }, unknownExit: exitCodeKnown ? null : exiting?.UnknownExitCause);
        int? code = exitCodeKnown || neverRan ? exitCode : null;
        TellIfUndeclaredFailed(exiting, lostWithHost ? null : code, outcome);
        ServerLog.Log($"process.exited: processId={processId} exitCode={exitCode}{(lostWithHost ? " (lost with the PTY host)" : neverRan ? " (never started)" : exitCodeKnown ? "" : " (unknown)")}");
        if (exiting?.EndedAsItStarted(exitCode, DateTime.UtcNow) is { } ended) ServerLog.Log($"process.exited: {ended}");
        TileStarts.Ended(processId, exitCodeKnown ? exitCode : null);
        OnChatExited(processId, lostWithHost);
        var resting = OnRestingChatExited(processId, exiting);
        // A /claude chat's terminal (D8) exited: Back to chat may run now.
        OnHandoverProcessExited(processId);
        try { ExitObserved?.Invoke(processId, code); }
        catch (Exception ex) { ServerLog.Log($"process.exited: {processId} exit observer failed: {ex.GetType().Name}"); }

        // Record the outcome BEFORE the index entry goes: the screen tail is read from the process,
        // and once it is unresolvable there is nothing left to read it from. A pipes process has no
        // screen, so its tail is null (its stream is the transcript, served by process.transcript).
        // Named before RetireExited forgets its pane.
        var subject = exiting is not null ? EventSubjectOf(exiting) : new Events.EventSubject(processId, null, sessionManagerId);
        var endedWithParent = RetireExited(processId, exiting, exitCode, readTail: true);
        // Watchers get the final frame and the exit while the screen can still be read.
        EndWatches(processId, code);
        Bus?.Emit(Events.EventTypes.ProcessExited, subject,
            // serverStopping: it may have been taken down with this server, whatever code it left with (EventLog.EndsOfAsync).
            new { exitCode = code, endedWithParent, serverStopping = ServerStopping() ? true : (bool?)null, outcome = outcome.Wire() });
        DeliverLastScreen(processId, exiting);
        // An agent terminal's chat learns how it ended while its screen can still be read (AcpTerminalHost).
        ReportAgentTerminalExit(processId, exitCodeKnown ? exitCode : null, exiting);

        var notification = JsonRpcProtocol.SerializeNotification("process.exited", new
        {
            processId,
            sessionManagerId,
            exitCode,
            exitCodeKnown,
            lostWith = lostWithHost ? PtyHost.LostWithHost.TerminalHost : null,
            // It may have been taken down with this server: what brings it back is the next server's to say.
            serverStopping = ServerStopping() ? true : (bool?)null,
            // A /claude chat's CLI, ended for a terminal: only the window that asked knows of the handover yet.
            handedOver = _terminalHandovers.Holds(processId) ? true : (bool?)null,
            // A terminal on another computer: whether it ended or was lost, and why.
            remote = exiting?.RemoteLink,
            // Not an end but a start that failed, in words for the user.
            failedStart = neverRan ? ProgramNeverRan.Message(exiting!.Model.Command) : null,
            // What to start again: a window that reloaded has the block, but not the request it was started with.
            launch = neverRan ? new { command = exiting!.Model.Command, args = exiting.Model.Args, cwd = exiting.LaunchCwd } : null,
            outcome = outcome.Wire()
        });

        // Nobody comes back for a terminal someone closed, alone or with its session (whose stop ends a running command
        // before it comes to its terminal).
        var closed = exiting is { Closed: true }
            || _sessionManagers.TryGetValue(sessionManagerId, out var manager) && manager.IsStopping;
        if (closed) ClosedByUser?.Invoke(processId);
        // Before the index entry goes: an attach finds the one or the other.
        if (!closed && exiting?.Pump.EndFrame() is { } lastScreen)
        {
            var holder = _processOwners.TryGetValue(processId, out var toldId) ? toldId : null;
            _endedScreens.Hold(processId, new(holder, lastScreen, notification, exiting!.Model.Cols, exiting.Model.Rows));
        }

        // Prune the index so the exited (soon-disposed) process is no longer resolvable.
        if (_processIndex.TryRemove(processId, out _)) RaiseProcessGone(processId);
        _commandTerminals.TryRemove(processId, out _);
        var hadOwner = _processOwners.TryRemove(processId, out var ownerId);

        // Its owner is told, and every window: a window draws an entry for a terminal it has not attached (nobody has after a
        // live upgrade, until it is on screen), and that entry said "running" for good. Never another connection.
        // A thread the daemon stopped has not ended for its window (process.rest says what happened).
        if (resting) return;
        var told = WindowClients();
        if (hadOwner && _clients.TryGetValue(ownerId!, out var owner)) told = told.Append(owner).Distinct();
        foreach (var client in told) _ = client.WriteLineAsync(notification, CancellationToken.None);
    }

    /// <summary>
    /// Drops the OWNERSHIP claims of a disconnecting client, so a later <c>process.exited</c> is
    /// not addressed to a dead connection.
    ///
    /// It deliberately leaves <see cref="_processIndex"/> intact. Processes belong to their
    /// session manager, which survives a disconnect under the tmux model — dropping the index
    /// entry here made every surviving process unresolvable after a reconnect, so
    /// <c>process.attach</c> / <c>input</c> / <c>kill</c> answered "Process not found" and the
    /// detach-reconnect-reattach contract could not complete. Index entries are keyed to process
    /// lifetime instead (exit, or <see cref="PruneExitedProcesses"/>).
    /// </summary>
    public void CleanupClient(string clientId)
    {
        CleanupWatches(clientId);
        // Read-only terminals it was feeding keep their screens; their feeds end (ProcessRpcHandler.Readonly).
        EndFeedsOf(clientId);
        foreach (var (processId, ownerId) in _processOwners)
        {
            if (ownerId != clientId) continue;
            _processOwners.TryRemove(new KeyValuePair<string, string>(processId, clientId));
        }
    }

    /// <summary>
    /// Detaches every process still attached to a disconnecting client, so the model stops
    /// claiming someone is receiving output when nobody is.
    ///
    /// <para>
    /// Dropping ownership alone was not enough. <see cref="ProcessModelState"/> stayed
    /// <c>Running</c> with a dead <c>_attachedClient</c>, and <c>Running -> Running</c> is not a
    /// legal transition — so the reconnecting GUI's <c>process.attach</c> was refused with
    /// "Cannot attach process in state 'Running'". Moving to Detached is both the truthful state
    /// and the one attach can come back from.
    /// </para>
    /// <para>
    /// Takes the <see cref="ServerClient"/> rather than an id because the detach is id-checked
    /// against the currently attached instance: this runs after the socket died, and a
    /// reconnecting GUI may already have attached.
    /// </para>
    /// </summary>
    public void DetachClientProcesses(ServerClient client)
    {
        var detached = 0;
        foreach (var (_, managed) in _processIndex)
        {
            try
            {
                if (managed.DetachIf(client)) detached++;
            }
            catch (Exception ex)
            {
                // One bad process must not stop the rest from being released.
                ServerLog.Log($"process detach on disconnect threw: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (detached > 0)
            ServerLog.Log($"Detached {detached} process(es) from a disconnecting client; they keep running");
    }

    /// <summary>
    /// Drops index entries for processes that have exited. Backstop for processes torn down
    /// without an exit event reaching <see cref="OnProcessExited"/> — notably those disposed
    /// wholesale when their session manager is swept — so the index cannot grow unbounded or keep
    /// disposed processes resolvable. Driven from the server's periodic sweep.
    ///
    /// Only an exit already REPORTED is pruned (<see cref="ManagedProcess.ExitReported"/>): one
    /// whose last output is still being delivered reads Exited before <see cref="OnProcessExited"/> runs, and
    /// removing its owner then meant that notification had no recipient.
    /// </summary>
    internal int PruneExitedProcesses()
    {
        _heldTyping.Expire();
        _endedScreens.Expire();
        var pruned = 0;
        foreach (var (processId, managed) in _processIndex)
        {
            if (managed.Model.State != ProcessModelState.Exited || !managed.ExitReported) continue;
            if (!_processIndex.TryRemove(new KeyValuePair<string, ManagedProcess>(processId, managed)))
                continue;
            Lifetimes?.Store.Forget(Thing.Terminal(processId));
            _processOwners.TryRemove(processId, out _);
            RaiseProcessGone(processId);
            // The backstop must also retire what OnProcessExited would have (operation record,
            // suspension entry, pane, report-to link). Each step is a no-op for a process the
            // normal path already retired. No tail: a disposed process's screen is gone.
            RetireExited(processId, managed, managed.NeverRan ? managed.Model.ExitCode ?? -1 : managed.Model.ExitCode, readTail: false);
            pruned++;
        }
        return pruned;
    }

    /// <summary>
    /// The executable <c>process.spawn</c> runs. A missing OR blank command means "this host's
    /// default shell": bare <c>/x</c> and bare <c>/tile</c> send an empty string rather than
    /// omitting the field, and only this host knows what its shell is (pwsh on Windows, the
    /// user's login shell on a WSL/SSH host).
    ///
    /// Blank-as-missing is a TERMINAL rule only. A pipes spawn (<c>usePty:false</c>, the
    /// <c>/claude</c> line protocol) with a blank command is a caller bug, not a request for a
    /// shell nobody will read: it is passed through unchanged and fails exactly as it always did.
    /// A missing command still means the default shell on either, as it did before.
    /// </summary>
    internal static string ResolveSpawnCommand(string? requested, bool usePty)
    {
        if (requested is null) return ShellResolver.GetDefaultShell();
        return usePty && string.IsNullOrWhiteSpace(requested) ? ShellResolver.GetDefaultShell() : requested;
    }

    // --- Existing process.run (standalone, non-PTY) ---

    /// <summary>
    /// Validates that a command name does not contain shell metacharacters or path traversal.
    /// Only bare executable names (e.g. "git", "dotnet") or absolute paths to executables
    /// are permitted.
    /// </summary>
    private static bool IsValidCommandName(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        foreach (var ch in command)
        {
            if (ch is '|' or '&' or ';' or '$' or '`' or '(' or ')' or '{' or '}'
                or '<' or '>' or '\'' or '"' or '\\' or '\n' or '\r' or '!' or '~')
                return false;
        }

        if (command.Contains(".."))
            return false;

        return true;
    }

    private async Task HandleProcessRun(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var command = request.GetStringParam("command");
        var arguments = request.GetStringParam("arguments") ?? "";
        var cwd = request.GetStringParam("cwd");

        if (string.IsNullOrEmpty(command))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'command' parameter", cancellationToken);
            return;
        }

        if (!IsValidCommandName(command))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Invalid command name: contains disallowed characters", cancellationToken);
            return;
        }

        var workingDirectory = !string.IsNullOrEmpty(cwd) ? cwd : null;

        try
        {
            var (stdout, stderr, exitCode) = await ProcessRunner.RunAsync(
                command, arguments, cancellationToken,
                workingDirectory: workingDirectory,
                timeout: ProcessRunTimeout,
                outputEncoding: Encoding.UTF8);

            await client.WriteResponseAsync(request.Id,
                new { exitCode, stdout, stderr }, cancellationToken);
        }
        catch (TimeoutException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                $"Process '{command}' timed out after {ProcessRunTimeout.TotalSeconds:F0}s",
                cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.run", ex,
                cancellationToken);
        }
    }

    /// <summary>
    /// The structured half of "Process 'x' not found": which process, and which daemon says so.
    /// The GUI reads THIS — never the message text — as proof the process is gone
    /// (<c>BridgeRefusals.IsProcessNotFound</c>), and only from the host the request named.
    /// </summary>
    private static object ProcessNotFoundData(string? processId)
        => new { processId, daemonInstanceId = SessionServer.InstanceId };
}

/// <summary>The <c>code</c>s a refused <c>process.input</c> carries in its error data (B11).</summary>
internal static class InputRefusalCodes
{
    /// <summary>The write or flush threw: some bytes may have reached the program.</summary>
    public const string DeliveryUncertain = "delivery-uncertain";

    /// <summary>The program is no longer running; nothing was written.</summary>
    public const string ProcessExited = "process-exited";

    /// <summary>The program is stopped (Ctrl+Z) and gets no Ctrl+C, Ctrl+\ or Ctrl+Z until it is resumed; nothing was written.</summary>
    public const string ProgramStopped = "program-stopped";

    /// <summary>A numbered key (<see cref="TypedKeys"/>) ahead of one that never arrived; nothing was written.</summary>
    public const string TypedGap = "typed-gap";

    /// <summary>A numbered key of a run its window has given up; nothing was written.</summary>
    public const string TypedClosed = "typed-closed";

    /// <summary>A key sent again, and no record says whether the first one was written. This one was not.</summary>
    public const string TypedUnknown = "typed-unknown";

    /// <summary>A key that waited, and the program it was meant for is no longer in front, or asks something now; nothing was written.</summary>
    public const string TypedElsewhere = "typed-elsewhere";
}
