using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Connects the daemon's features to each other: one <c>Wire…</c> method each, called by both constructors, with what only
/// that wiring asks and the start of what Program alone may start.
/// </summary>
public sealed partial class SessionServer
{
    /// <summary>A chat's place (§6.3): one reader for both chat surfaces, over the daemon's repository cache.</summary>
    private void WireChatPlaces()
    {
        var places = new ChatPlaces((cwd, refresh) => _smHandler.Repos.Get(cwd, refresh), _processHandler.PlaceOfCwd);
        _acpHandler.Places = places;
        _processHandler.ChatPlaces = places;
    }

    /// <summary>
    /// A failed backup or after-backup command is an Inbox notice (one per kind, replaced while it keeps
    /// failing, resolved by the next success) as well as a warning in Settings › Secrets.
    /// </summary>
    private void WireBackupAlerts(Secrets.SecretBackupService backup)
    {
        const string category = "secrets-backup";
        backup.Alert = (key, title, body) => RaiseAlert(category, key, title, body);
        backup.ClearAlert = key => ClearAlert(category, key);
    }

    /// <summary>
    /// A chat taken over after a crash is not read until this daemon can replace the secrets it was given: said while it
    /// lasts, or the chat would stand still for no reason anybody can see.
    /// </summary>
    private void SayWhenChatsWaitForSecrets()
    {
        const string category = "chat-waits-for-secrets";
        // A server that went down while it said so left it standing, and a chat that ended since is not asked about again.
        ClearAlert(category);
        _processHandler.ChatWaitsForSecrets = (chat, names) =>
        {
            if (names is null) ClearAlert(category, chat.Id);
            else RaiseAlert(category, chat.Id, "A chat is waiting for its secrets",
                $"BeagleTerm's background service was restarted while {chat.GivenName ?? chat.Model.Name} was running. What the chat "
                + $"writes is not read until the service has {string.Join(", ", names)} again, so that no value ends up in the saved conversation. "
                + "If a window asks whether to share them with this computer, allow it, or open Settings > Secrets and make them available. "
                + "Without them the chat stays as it is; of what it writes meanwhile, the oldest may be lost.");
        };
    }

    /// <summary>A standing problem of this daemon's own, one per key, shown in the Inbox until <see cref="ClearAlert"/> (with no key, all of its category).</summary>
    private void RaiseAlert(string category, string key, string title, string body) =>
        _noticeHandler.Store.Add(new Posts.Post("", Posts.AnswerDelivery.UnfiledKey, Posts.AnswerDelivery.UnfiledName,
            "action", "warning", category, key, title, body, null, [], new Posts.PostFrom(null, "BeagleTerm", null),
            default, default, null, null));

    private void ClearAlert(string category, string? key = null)
    {
        var store = _noticeHandler.Store;
        var open = store.List(Posts.AnswerDelivery.UnfiledKey)
            .Where(p => p.Category == category && (key is null || p.Key == key) && p.From.ProcessId is null && p.Resolved is null)
            .Select(p => p.Id).ToList();
        if (open.Count > 0) store.Resolve(open, "fixed");
    }

    /// <summary>
    /// <see cref="InboxFollow"/> over this daemon's notices, fed by the user's typing, surface answers and the
    /// windows' looks. A typed key reaches it only when the terminal has something open, and on the thread
    /// pool: a notice's write to <c>notices.db</c> must never sit on the input path.
    /// </summary>
    private InboxFollow WireInboxFollow()
    {
        var follow = new InboxFollow(_noticeHandler.Store)
        {
            SettleOutcome = (pid, at) => _processHandler.SettleOutcome?.Invoke(pid, at) ?? false,
            OutcomeOf = pid => _activityPublisher?.OutcomeOf(pid),
        };
        void Heard(string pid, Action<string> act)
        {
            if (!follow.HasOpenItems(pid)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { act(pid); }
                catch (Exception ex) { ServerLog.Log($"inbox follow: act on {pid} failed ({ex.GetType().Name})"); }
            });
        }
        _processHandler.UserActed = pid => Heard(pid, follow.Acted);
        _surfaceHandler.Answered = pid => Heard(pid, follow.Answered);
        _processHandler.Looked = follow.Look;
        return follow;
    }

    /// <summary>
    /// A post answered in place reaches its poster the way every answer to an agent does: through the one
    /// <see cref="Posts.AnswerDelivery"/> (a surface event, what <c>surface.waitEvent</c> returns, as for
    /// <c>surface_ask</c>), a reply to a post without a question goes to the poster's mailbox, and a wait on the answer
    /// is a wait on the user.
    /// </summary>
    private void WireNoticeAnswers()
    {
        // One answer path: the surface handler and the post handler share one delivery over one post store.
        _noticeHandler.UseDelivery(_surfaceHandler.UsePosts(_noticeHandler.Store));
        _noticeHandler.Pages = _surfaceHandler.Pages;
        // A terminal, or an /acp chat while it runs (AgentChatCallers): a question either posted is still waiting on it.
        _noticeHandler.Delivery.IsLive = pid => _processHandler.TryGetLiveProcess(pid, out _) || AgentChatCallers.IsLive(pid);
        _noticeHandler.SurfacePostsRemoved = _surfaceHandler.ArchiveRemoved;
        // A post can be about another terminal than its poster's, on any host a window told this daemon about.
        _noticeHandler.LocateTerminal = _surfaceHandler.LocateTerminal = who => _desktopHandler.LocateTerminal(who, TerminalAt,
            name => _processHandler.LiveProcesses().Where(p => string.Equals(_processHandler.NameOf(p.Id), name, StringComparison.OrdinalIgnoreCase))
                .Select(p => TerminalAt(p.Id)).OfType<Posts.PostTerminal>());
        Posts.PostTerminal? TerminalAt(string id) =>
            _messageHandler.Resolve(id) is { } peer ? new(peer.Id, _processHandler.NameOf(peer.Id) ?? peer.Name, peer.PaneId) : null;
        _noticeHandler.MailReply = async (pid, sender, text, id, ct) =>
            (await _messageHandler.SendFromDaemonAsync(pid, sender, text, typed: false, ct, id).ConfigureAwait(false)).Delivered;
        _messageHandler.WireAnswers(_noticeHandler.Delivery, _noticeHandler.Delivery.IsLive);
        _surfaceHandler.WaitOnChat = _acpHandler.BeginUserWait;
        _noticeHandler.WaitOnUser = (pid, thread, question, callerGone) =>
        {
            if (!_processHandler.TryGetLiveProcess(pid, out var p))
                return _acpHandler.BeginUserWait(pid, thread, question, callerGone) is { } end ? _ => end() : null;
            var wait = p.BeginUserWait(thread, $"Waiting for your answer: {question}");
            return answered => p.EndUserWait(wait, answered, DateTime.UtcNow);
        };
        var settleTerminal = _noticeHandler.Delivery.QuestionSettled;
        _noticeHandler.Delivery.QuestionSettled = (owner, thread) =>
        {
            settleTerminal?.Invoke(owner, thread);
            _acpHandler.SettleUserWait(owner, thread);
        };
        _pqService = new ProgramQuestion.ProgramQuestionService(_noticeHandler, settled: () => _follow?.Settled() == true)
        {
            AgentAsking = (processId, asker) => _processHandler.TryGetLiveProcess(processId, out var p)
                ? AgentProcessDetector.AgentAsking(p.Model.Pid ?? 0, asker, AgentProcessDetector.Snapshot()) : null,
        };
    }

    /// <summary>What waits for an agent that is closed and resumed follows it to its new process (docs/features/process-messaging.md).</summary>
    private readonly ConversationFollow _follow;

    /// <summary>False in a daemon that was started to take another's terminals, until it has them: "not here" is not "ended" before.</summary>
    private volatile bool _hasHandedTerminals;

    /// <summary>How what the user has to do elsewhere stands (a release to approve on GitHub).</summary>
    private Posts.ErrandWatch _errands = null!;

    private ConversationFollow WireConversationFollow()
    {
        _errands = new Posts.ErrandWatch(_noticeHandler.Store, new Capabilities.ProjectWork.GitHubCli());
        _noticeHandler.ErrandPosted = _errands.Soon;
        var follow = ConversationFollow.Over(_processHandler, _messageHandler, _surfaceHandler, _noticeHandler);
        follow.Settled = () => (!AdoptsFromDonor || _hasHandedTerminals) && (!TakesCrashLeftovers || _crashRecoveryOver)
            // Holders of remote terminals too: what one that is silent holds has no name yet, and mail for it is not dropped.
            && !_holderScanDue && NothingLeft && _heldElsewhere.IsEmpty;
        _messageHandler.Settled = _noticeHandler.Store.Settled = follow.Settled;
        _messageHandler.StillRunning = () => LeftRunning.StillRunning;
        _messageHandler.Hold = _noticeHandler.Hold = new TakeOverHold { Leaving = () => Volatile.Read(ref _upgrading) == 1 || Volatile.Read(ref _disposed) == 1 };
        follow.OnSettled = () =>
        {
            _messageHandler.StartDeliveries();
            _messageHandler.MailUnheardAnswers(_noticeHandler.Delivery);
            _noticeHandler.Store.PutAwayReadQuestions();
            _noticeHandler.Store.SettlePages();
            // A terminal that ended while no daemon ran, or before this rule: what it asked is told so now.
            foreach (var pid in _noticeHandler.Store.GonePosters()) PosterGone(pid);
            // What the user put off until a time that passed while no daemon ran.
            _noticeHandler.Store.WakeDue();
            _errands.Start();
            _ = Task.Run(ForgetPastConversations);
        };
        void PosterGone(string pid)
        {
            _noticeHandler.Delivery.OwnerGone(pid);
            _inboxFollow?.ProcessGone(pid);
        }
        follow.LetGo = pid =>
        {
            _noticeHandler.Delivery.LetGo(pid);
            _inboxFollow?.ProcessGone(pid);
        };
        if (_transcripts is { } records) records.ResumeRecorded = follow.Seen;
        return follow;
    }

    /// <summary>
    /// Opens the Program Question endpoint beside this daemon's socket and names it to its terminals. A production
    /// daemon only — like <see cref="PtyEnvironment.DaemonSocketPath"/>, the endpoint is process-wide. A failure
    /// leaves the daemon running without the protocol (programs fall back), never stops it.
    /// </summary>
    private async Task StartProgramQuestionAsync(CancellationToken ct)
    {
        if (_isolatedStateRoot is not null || _pqService is null) return;
        try
        {
            var listener = new ProgramQuestion.ProgramQuestionListener(_pqService,
                ProgramQuestion.ProgramQuestionListener.EndpointFor(_socketPath));
            await listener.StartAsync(ct);
            _pqListener = listener;
            PtyEnvironment.ProgramQuestionEndpoint = listener.Endpoint;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"program question: endpoint not opened ({ex.GetType().Name}: {ex.Message}); programs fall back");
        }
    }

    /// <summary>
    /// Connects the event bus to its producers and its log. One place for both constructors: a producer
    /// wired in one and missed in the other is an event a remote daemon (or a local one) never raises.
    /// </summary>
    private void WireEvents()
    {
        // Files the user attached to an answer: here, because the constructors make the capabilities after the answers are wired.
        _noticeHandler.FileSource = _surfaceHandler.FileSource = _capabilities.Paste;
        _fileHandler.StagedUploads = _capabilities.Paste.StagedUploadOf;
        _fileHandler.MakeRoomForUploads = _capabilities.Paste.MakeRoom;
        _capabilities.Paste.PostBehind = question => Posts.AnswerFiles.PageKeyOf(question, _noticeHandler.Store.OpenIn);
        _capabilities.Paste.OldestProgram = OldestProgram;
        SayWhenChatsWaitForSecrets();
        _eventLog = _isolatedStateRoot is null
            ? Events.EventLog.Open(BeagleTermPaths.DataDirectory)
            : new Events.EventLog(Path.Combine(_isolatedStateRoot, "events"));
        if (_eventLog is not null) (_events.Sink, _smHandler.EndsOf) = (_eventLog.Append, _eventLog.EndsOfAsync);
        _processHandler.ServerStopping = () => IsEnding;
        _events.DesktopOf = pid => _desktopHandler.DesktopsByDaemonProcess().TryGetValue(pid, out var d) ? d.Id : null;
        _eventHandler = new Events.EventRpcHandler(_events, pid => _processHandler.TryGetLiveProcess(pid, out _))
        {
            Log = _eventLog,
        };
        // What a stop or replace cuts off, kept for the daemon that comes next (and read from the one before).
        var ledger = Shutdown.ShutdownLedger.In(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory);
        _processHandler.Ledger = ledger;
        ledger.MayStillRun = MayStillRun;
        ledger.WhenGone = DonorGoneAsync;
        ledger.FileIsAnothers = () => _displaced;
        _smHandler.Ledger = ledger;
        _processHandler.LeftRunning = _smHandler.LeftRunning = () => LeftRunning;
        _processHandler.RetryLeft = _smHandler.RetryLeft = RetryLeftAsync;
        _acpHandler.Ledger = ledger;
        WireRestartRecord(ledger);
        // The host's own notices are posts the daemon writes; the window renders them from the post feed.
        _hostNotices = new Posts.HostNotices(_noticeHandler.Store) { ShutdownChoice = ChooseShutdownAsync };
        _processHandler.UndeclaredFailed = (name, command, code) => _hostNotices.Addon(name, code is null ? $"{name} ended, and nobody saw how" : $"{name} ended with exit code {code}",
            $"It ran in the background and is not a declared service, so nothing starts it again:\n\n{UserConsent.CommandBlock(Addons.AddonRules.ShownArgs(command))}",
            about: "ended.", prefix: Posts.HostNotices.ServiceKeyPrefix);
        _unsavedChoices.FilesAreAnothers = () => _displaced;
        _unsavedChoices.Tell = _hostNotices.ChoicesNotSaved;
        // A console prompt nobody answered at once is said where a phone sees it, with where to answer it.
        _smHandler.Prompts.Waiting = (id, question) => _hostNotices.PromptWaiting(id, question);
        _smHandler.Prompts.Closed = (id, outcome, on) => _hostNotices.PromptClosed(id, outcome, on);
        _messageHandler.GaveUp = _hostNotices.MailGivenUp;
        // What the user gives for a host that is away, and what they gave elsewhere for this one (MessageRpcHandler.Given).
        _messageHandler.GivenEnded = end => _hostNotices.GivenEnded(end.Id, end.Title, end.Body);
        _noticeHandler.Given = _messageHandler.Deliveries;
        _messageHandler.GiveAnswer = _noticeHandler.AnswerAsync;
        _messageHandler.ApplySetting = (kind, key, seen, value) => kind switch
        {
            DeliveryKinds.DesktopName => _desktopHandler.RenameIf(key, seen, value),
            DeliveryKinds.ProjectPin => _projectHandler.PinIf(key, seen, value),
            _ => new(MessageRpcHandler.SettingState.NotFound),
        };
        _messageHandler.SameIdElsewhere = _hostNotices.SameId;
        _hostNotices.NewId = _messageHandler.TakeNewHostId;
        // One window acts on it: the page must open once. NotifyOneWindow finds the local one, never a phone's.
        _hostNotices.ClaudeSwitch = () => _desktopHandler.Feed.NotifyOneWindow(BeagleTerm.Capabilities.ClaudeAccountMethods.SwitchRequested, new { }) is not null;
        _noticeHandler.Pressed = _hostNotices.OnPressed;
        _noticeHandler.RefusesPress = Posts.HostNotices.OnlyOnThisComputer;
        _shutdown = new Shutdown.ShutdownPlanner(new Shutdown.DaemonShutdownHost(_processHandler, _messageHandler, _events,
            () => _clients.Values.ToArray(), FinalStopAsync,
            // Not terminals, cut off all the same: PowerShell commands still running, and agent chats.
            () => [.. _smHandler.RunningWork(), .. _acpHandler.LiveChats()],
            // What a live upgrade would hand over: the plan waits for nothing that keeps running (LiveUpgradeReadiness).
            ReadinessForLiveUpgrade, _hostNotices.Shutdown, moved => SaveBeforeUpdateAsync(moved),
            () => _restartScreens.IsWanted, SavesTextOf,
            // An upgrade under way hands them over: none is told to leave then, whatever another plan says.
            leaveServices: () => Volatile.Read(ref _upgrading) == 1 ? Task.CompletedTask : _services?.LeaveAsync() ?? Task.CompletedTask,
            stayServices: () => _services?.Stay(), comesBack: id => _services?.ComesBack(id) == true), ledger: ledger);
        // A plan lives only in its daemon's memory: a shutdown notice an earlier daemon left behind is about one that is over.
        _hostNotices.ClearStale();
        _shutdownHandler = new Shutdown.ShutdownRpcHandler(_shutdown);
        // A pending upgrade (or any shutdown plan) holds every chat's prompt queue at turn end, so a busy queue
        // never starves it; the queue drains when the plan is cancelled. Read through the field: tests swap it.
        _acpHandler.UpgradeHolds = () => _shutdown?.HoldsQueues == true;
        _processHandler.QueueUpgradeHolds = () => _shutdown?.HoldsQueues == true;
        _processHandler.Bus = _events;
        _operationHandler.Bus = _events;
        _messageHandler.Bus = _events;
        _desktopHandler.Feed.Bus = _events;
        WireChecks();
        WireProjectSummary();
        // The smart cd offers this host's projects by name (SmartCdResolver), and every other host's through the
        // window (SmartCdRpcHandler); a test daemon's registry is its own and it has no engine.
        if (_isolatedStateRoot is null && SmartCd.SmartCdEngine.Current is { } smartCd)
        {
            smartCd.Projects = () => _projectHandler.Registry.List();
            smartCd.OtherHosts = _smartCdHandler.ForwardLookupAsync;
        }
        WireAgentCommands();
        WireServe();
        WireStart();
        WireClaudeAccounts();
        _serverSettings = Settings.ServerSettings.Use(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
        WirePromptCache();
        _commandPolicySettings = CommandPolicy.CommandPolicySettings.In(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
        _commandPolicyHandler = new CommandPolicy.CommandPolicyRpcHandler(_commandPolicySettings);
        WireLifetimes(); // before every maker and every clean-up: each is given the records
        WireJobs();
        WireBacklog();
        WireUiActions();
        WireFleet();
        WireLeftovers();
        WireContainers();
        WireCleanup();
        WireConversations();
        WireAddons();
        WireServices();
        WireHistoryTests();
        _capabilities.Git.Terminals = _processHandler;
        // Auto-continue (AutoContinue): the coordinator, its pinned note's action, and the spawn param.
        _autoContinueRegistration = _processHandler.WireAutoContinue(new AutoContinue(), _surfaceHandler);
        // Tags outlast a restart on the desktop row (docs/features/events.md): a change is mirrored
        // onto the rows bound to the process, and a row bound to a new process gives its tags back.
        _processHandler.MirrorTagsOnto(_desktopHandler.Layout);
    }

    /// <summary>
    /// Check recognition (docs/features/checks.md): the tracker follows recognised terminals from spawn to exit,
    /// the store keeps the runs and mirrors the finished ones to <c>BeagleTermPaths.ChecksPath</c> (a test
    /// daemon's private root), and <c>check.*</c> serves them. Called from <see cref="WireEvents"/>, so both
    /// constructors wire it.
    /// </summary>
    private void WireLeftovers()
    {
        // The watch exists wherever /proc does, so leftover.list answers; it SWEEPS only once Program starts it on the
        // real daemon (StartLeftoverWatch). An in-process test daemon shares the developer's host and must never judge it.
        _leftovers = Leftovers.LinuxLeftoverHost.Create() is { } host && _isolatedStateRoot is null
            ? new Leftovers.LeftoverWatch(host,
                () => _processHandler.LiveProcesses().Select(p => p.Id).ToHashSet(StringComparer.Ordinal),
                () => _processHandler.LiveProcesses().Select(p => p.Model.Pid).OfType<int>().ToHashSet(),
                settingsPath: BeagleTermPaths.LeftoverSettingsPath, envMode: Environment.GetEnvironmentVariable(Leftovers.LeftoverWatch.EnvVar),
                settled: KnowsItsTerminals)
            { Notices = _hostNotices, FateOf = FateOfTerminal, RunOver = Leftovers.TmanRunStore.IsOver, RecordsNow = _lifetimes.WhyKeptNow, Unproven = found => _processHandler.Allocations?.NoteUnproven(found.Pid, found.Command, found.Reason),
                Tell = async (terminal, text, ct) =>
                    (await _messageHandler.SendFromDaemonAsync(_processHandler.AgentOver(terminal), "BeagleTerm", text, typed: false, ct).ConfigureAwait(false)).Delivered }
            : null;
        _leftoverHandler = new Leftovers.LeftoverRpcHandler(_leftovers);
        var earlier = _processHandler.ExitObserved;
        _processHandler.ExitObserved = (id, code) =>
        {
            _lifetimes.Store.Forget(BeagleTerm.Lifetimes.Thing.Terminal(id));
            earlier?.Invoke(id, code);
        };
        if (_leftovers is not { } watch) return;
        // A terminal that ended: what it left is provably its leftovers, swept at once (after the backlog's observer).
        var before = _processHandler.ExitObserved;
        _processHandler.ExitObserved = (id, code) =>
        {
            before?.Invoke(id, code);
            watch.OnTerminalEnded(id);
        };
    }

    /// <summary>
    /// Whose what this server makes is, and what ends it (docs/features/lifetimes.md): every maker gets the one place it is put down, and
    /// every clean-up what it says.
    /// </summary>
    private void WireLifetimes()
    {
        var store = new BeagleTerm.Lifetimes.LifetimeStore(
            Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, BeagleTermPaths.LifetimesFolderName), log: m => ServerLog.Log(m));
        _wiredLifetimes = new Lifetimes.LifetimeKeeper(store)
        {
            TerminalRuns = RecordedTerminalRuns,
            TerminalFound = id => _leftovers?.NoteFound(id),
        };
        _managerRegistry.Lifetimes = _sessionHandler.Lifetimes = store;
        _processHandler.Lifetimes = _capabilities.Git.Lifetimes = _lifetimes;
        _lifetimeHandler = new Lifetimes.LifetimeRpcHandler(_lifetimes, _processHandler.RunsAgent);
    }

    /// <summary>Goes through the records of what is gone. Called by Program for the real daemon only: a test daemon shares the developer's temporary folder.</summary>
    internal void StartLifetimeSweep() => _ = Task.Run(() => _lifetimes.RunAsync(KnowsItsTerminals, CancellationToken.None));

    /// <summary>
    /// Every terminal of this computer that is to be this server's is, and none is on its way to another: only then does "not one of
    /// mine" say anything about a process. A holder of remote terminals that is silent does not matter here; <see cref="FateOfTerminal"/> asks for it.
    /// </summary>
    internal bool KnowsItsTerminals() => Volatile.Read(ref _upgrading) == 0 && !HandedOver && !_displaced && Volatile.Read(ref _disposed) == 0
        && (!AdoptsFromDonor || _hasHandedTerminals) && (!TakesCrashLeftovers || _crashRecoveryOver) && NothingLeftHere;

    /// <summary>What became of a terminal this server neither runs nor saw end: asked of the holders that still run some, then of what was saved.</summary>
    internal Leftovers.TerminalFate FateOfTerminal(string id)
    {
        var left = LeftRunning;
        if (left.StillRunning.Contains(id) || left.Remote.Contains(id)) return Leftovers.TerminalFate.Open;
        // One that cannot be named yet may be this one.
        if (left.Unnamed || left.UnnamedRemote || !_heldElsewhere.IsEmpty) return Leftovers.TerminalFate.Unknown;
        // A chat has a transcript, cut-off work a ledger record, and the watch saves the id of every terminal it sees.
        return _leftovers?.HasSeen(id) == true || (_transcripts is { } kept && ChatRecord.OfClaude(kept, id).Exists) || _processHandler.Ledger?.Peek(id) is not null || WasOnRecord(id)
            ? Leftovers.TerminalFate.Ended : Leftovers.TerminalFate.Unknown;
    }

    private bool? RecordedTerminalRuns(BeagleTerm.Lifetimes.LifetimeRecord record)
    {
        var id = record.Thing.Name;
        if ((_processHandler.Runs(id) ?? _sessionHandler.Runs(id)) is { } runs) return runs;
        if (!KnowsItsTerminals() || IsInOtherHands(record)) return null;
        return FateOfTerminal(id) switch { Leftovers.TerminalFate.Open => true, Leftovers.TerminalFate.Ended => false, _ => null };
    }

    /// <summary>
    /// Not listed here, and no sign of an end: this server is starting it or never learned whether it started, or the one that made it runs still, as one does that was
    /// displaced and keeps its terminals.
    /// </summary>
    private bool IsInOtherHands(BeagleTerm.Lifetimes.LifetimeRecord record) =>
        record.By == BeagleTerm.Lifetimes.ProcessIdentity.This ? _lifetimes.IsBeingMade(record) || _lifetimes.Store.IsUnsure(record.Thing) : record.By.Runs;

    private bool WasOnRecord(string id)
    {
        try { return _lifetimes.Store.Get(BeagleTerm.Lifetimes.Thing.Terminal(id)) is { } record && !IsInOtherHands(record); }
        catch (IOException) { return false; }
    }

    /// <summary>Starts the leftover-process sweep (<see cref="Leftovers.LeftoverWatch"/>). Called by Program for the real daemon only.</summary>
    internal void StartLeftoverWatch() => _leftovers?.Start();

    /// <summary>
    /// Stopping containers nobody uses (docs/features/container-idle-stop.md). As with the leftovers, <c>container.list</c> answers
    /// wherever a container's use can be seen, passes are made only once Program starts them, and a test daemon has none: the
    /// containers are the developer's.
    /// </summary>
    private void WireContainers()
    {
        if (_isolatedStateRoot is null && Containers.LinuxContainerHost.Create() is { } host)
        {
            var settings = _containerSettings = Containers.ContainerSettings.In(BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
            _containerStop = new Containers.ContainerIdleStop(host, () => settings.Now, BeagleTermPaths.ContainerStopSettingsPath,
                BeagleTermPaths.ContainerStopsPath, envMode: Environment.GetEnvironmentVariable(Containers.ContainerIdleStop.EnvVar),
                settled: () => !HandedOver)
            { SettingsProblem = () => settings.Problem };
            _containerStop.LiveRuns = Fleet.TmanLiveRuns.ReadAsync;
        }
        _containerHandler = new Containers.ContainerRpcHandler(_containerStop);
    }

    /// <summary>Starts the passes that stop idle containers (<see cref="Containers.ContainerIdleStop"/>). Called by Program for the real daemon only.</summary>
    internal void StartContainerIdleStop() => _containerStop?.Start();

    /// <summary>
    /// Trimming old transcripts and removing old temporary folders (docs/features/disk-cleanup.md). Only the default instance's server
    /// does it: the folders are the host's, and two would take the same things. A test daemon has none.
    /// </summary>
    private void WireCleanup()
    {
        if (_isolatedStateRoot is null && BeagleTermPaths.IsDefaultInstance && Cleanup.LinuxCleanupHost.Create() is { } host)
        {
            var settings = _cleanupSettings = Cleanup.CleanupSettings.In(BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
            _diskCleanup = new Cleanup.DiskCleanup(host, () => settings.Now, Cleanup.OpenThreads.OfThisHost(),
                new Cleanup.CleanupPlaces(BeagleTermPaths.DiskCleanupSettingsPath, BeagleTermPaths.DiskCleanupRecordsPath, BeagleTermPaths.DiskCleanupOriginalsDirectory),
                _lifetimes, envMode: Environment.GetEnvironmentVariable(Cleanup.DiskCleanup.EnvVar), settled: () => !HandedOver)
            {
                SettingsProblem = () => settings.Problem,
                Unproven = (path, why) => _processHandler.Allocations?.NoteUnprovenLeftover(path, why),
            };
        }
        _cleanupHandler = new Cleanup.CleanupRpcHandler(_diskCleanup);
    }

    /// <summary>The conversations open panels have (docs/features/conversations.md). A test daemon reads its own folder only.</summary>
    private void WireConversations()
    {
        var own = _isolatedStateRoot ?? BeagleTermPaths.DataDirectory;
        _conversations = new(() => _isolatedStateRoot is { } root ? [new(root, Path.Combine(root, "transcripts"))] : Conversations.PanelRecords.PlacesOfThisHost(),
            own, LivePanels, WriteConversations, () => KnowsWhatRuns);
        _conversationHandler = new(_conversations);
    }

    /// <summary>What the list reads from disk is there: the conversations, and the records that are queued to be written or deleted.</summary>
    private bool WriteConversations()
    {
        try { if (_transcripts?.WrittenAsync().Wait(TranscriptsWritten) == false) return false; }
        catch (AggregateException) { return false; }
        return _follow.Save();
    }

    /// <summary>How long the list waits for the transcripts' writer, which a full disk can hold up.</summary>
    private static readonly TimeSpan TranscriptsWritten = TimeSpan.FromSeconds(10);

    private IReadOnlyList<Conversations.LivePanel> LivePanels() =>
    [
        .. _processHandler.LiveProcesses().Where(p => !IsOnAnotherComputer(p)).Select(p =>
        {
            var (agent, conversation) = p.CurrentResume is { } resume ? Conversations.PanelRecords.AgentOf(resume) : default;
            return new Conversations.LivePanel(p.Id, p.DetectedAgent ?? agent ?? Conversations.PanelRecords.ProgramOf(p.Model.Command),
                conversation ?? ConversationIn(p).Conversation, _processHandler.WorkCwdOf(p));
        }),
        .. _processHandler.LiveProcesses().Where(IsOnAnotherComputer).Select(p => new Conversations.LivePanel(p.Id, null, null, null,
            _managerRegistry.TryGet(p.Model.SessionManagerId, out var m) && m.HostLabelElsewhere is { } host ? host : "another computer")),
        .. _acpHandler.LiveChats().Select(c => new Conversations.LivePanel(c.ProcessId, AgentCatalog.AcpChat.Program, c.ConversationKey, c.Folder)),
    ];

    /// <summary>How long a past conversation is kept at least: what leads to it may be on its way from another server.</summary>
    private static readonly TimeSpan PastConversationsKept = TimeSpan.FromDays(30);

    /// <summary>Once per server: past conversations that no panel leads to any more go. None when that can't be told.</summary>
    internal void ForgetPastConversations()
    {
        try
        {
            if (_conversations.Look() is { Complete: true, Forgotten.Count: > 0 } look) _follow.ForgetPast(look.Forgotten, DateTime.UtcNow - PastConversationsKept);
        }
        catch (Exception ex) { ServerLog.Log($"past conversations: not looked through ({ex.GetType().Name})"); }
    }

    /// <summary>Starts the passes that clean up the disk (<see cref="Cleanup.DiskCleanup"/>). Called by Program for the real daemon only.</summary>
    internal void StartDiskCleanup() => _diskCleanup?.Start();

    /// <summary>
    /// Add-ons (docs/features/addons.md): the programs this host's <c>addons.kdl</c> says start with the server. A test
    /// daemon's file and state live in its private root, so no test reads the user's file or starts the user's add-ons;
    /// nothing starts until <see cref="StartAddons"/>, which only Program calls, after a live upgrade's terminals are taken.
    /// </summary>
    private void WireAddons()
    {
        var settings = BeagleTerm.Utilities.PathSettings.Current;
        var configPath = _isolatedStateRoot is { } root
            ? Path.Combine(root, BeagleTermPaths.AddonsFileName)
            : BeagleTermPaths.AddonsConfigPathFor(BeagleTermPaths.InstanceName, settings);
        var statePath = _isolatedStateRoot is { } root2
            ? Path.Combine(root2, BeagleTermPaths.AddonsStateFileName)
            : BeagleTermPaths.AddonsStatePathFor(BeagleTermPaths.InstanceName, settings);
        var host = AddonHostFor(Addons.SupervisedKind.Addon);
        _addons = new Addons.AddonSupervisor(host, configPath, new Addons.AddonStateFile(statePath));
        _addons.SwitchesChanged = off =>
        {
            _statusHandler.Runner.SetOff(off.Where(id => id.StartsWith(Addons.HookedItems.StatusPrefix, StringComparison.Ordinal))
                .Select(id => id[Addons.HookedItems.StatusPrefix.Length..]).ToHashSet(StringComparer.Ordinal));
            _uiActionHandler.Store.SetOff(off.Where(id => id.StartsWith(Addons.HookedItems.ActionPrefix, StringComparison.Ordinal))
                .Select(id => id[Addons.HookedItems.ActionPrefix.Length..]).ToHashSet(StringComparer.Ordinal));
            // The environment of every terminal this process starts is built in one static place; a test daemon leaves it be.
            if (_isolatedStateRoot is null)
            {
                AgentPluginEnvironment.OffHere = off.Where(id => id.StartsWith(Addons.HookedItems.AgentPrefix, StringComparison.Ordinal))
                    .Select(id => id[Addons.HookedItems.AgentPrefix.Length..]).ToHashSet(StringComparer.Ordinal);
                PromptTable.OffHere = off.Contains(Addons.HookedItems.PromptTableId);
            }
        };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var offers = _isolatedStateRoot is { } root3
            ? Path.Combine(root3, Addons.AddonCatalog.OffersDirectoryName)
            : Path.Combine(BeagleTermPaths.PluginsDirectory(settings), Addons.AddonCatalog.OffersDirectoryName);
        var agents = _isolatedStateRoot is null ? new Addons.AgentIntegrations(AcpMcpOffer.BctlPath(ServerImage.ToolDirectory)) : null;
        if (agents is not null)
        {
            _agentSetupOffer = new Addons.AgentSetupOffer(agents, _hostNotices, Path.Combine(BeagleTermPaths.DataDirectory, "agent-setup.json"),
                () => AcpMcpOffer.SwitchedOff(Environment.GetEnvironmentVariable) ? null : _addons.Off, unsaved: _unsavedChoices);
            _hostNotices.AgentSetupChoice = _agentSetupOffer.Pressed;
        }
        _addonHandler = new Addons.AddonRpcHandler(_addons, new Addons.HookedSources
        {
            StatusItems = _statusHandler.Store.List,
            StatusCommands = () => _statusHandler.Runner.Specs,
            Actions = _uiActionHandler.Store.All,
            ShowAction = _uiActionHandler.Store.Show,
            RunStatusCommand = _statusHandler.Runner.RunNow,
            NameOf = _processHandler.NameOf,
            OperationOf = _processHandler.OperationCommandOf,
            EndTerminal = host.StopAsync,
            OutputOf = pid => _processHandler.TryGetLiveProcess(pid, out var m)
                ? (m.Preview(), m.LastOutputAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null) : (null, null),
            HostName = ShownHostName(),
            HasPromptTable = () => _isolatedStateRoot is null && PromptTable.Shipped(ServerImage.ToolDirectory),
            Agents = agents,
            AgentAnswered = (agent, on) => _agentSetupOffer?.Switched(agent, on),
            AgentPluginSwitchedOff = () => AcpMcpOffer.SwitchedOff(Environment.GetEnvironmentVariable),
            Offers = () => Addons.AddonCatalog.List(offers, [Path.Combine(home, ".local", "bin"), Path.Combine(home, "bin")], host.Resolve),
            AskUser = (clientId, pid, title, md, ct) =>
                _surfaceHandler.Consent.AskOnceAsync(clientId, pid, "change your add-ons", title, md, ct),
        });
    }

    /// <summary>What a supervisor of <paramref name="kind"/> asks of this daemon.</summary>
    private Addons.DaemonAddonHost AddonHostFor(Addons.SupervisedKind kind) => new(_processHandler, _operations, SpawnAsSelfAsync,
        stopping: () => Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver,
        draining: () => _shutdown?.Draining()?.PlanId,
        _hostNotices, _processHandler.Ledger, _statusHandler.Store, kind);

    /// <summary>A Windows machine name has no case of its own; the window shows it in small letters.</summary>
    private static string ShownHostName() =>
        OperatingSystem.IsWindows() ? Posts.PostRpcHandler.HostName().ToLowerInvariant() : Posts.PostRpcHandler.HostName();

    private HistoryTests.DaemonHistoryTestHost? _historyTestHost;

    /// <summary>The tests of a rebase draft's commits run in this daemon's terminals.</summary>
    private void WireHistoryTests()
    {
        _historyTestHost = new HistoryTests.DaemonHistoryTestHost(SpawnAsSelfAsync, AddonHostFor(HistoryTests.DaemonHistoryTestHost.Kind));
        _capabilities.Git.Tests = new HistoryTests.HistoryTestRuns(
            Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "history-tests"), _historyTestHost);
    }

    /// <summary>
    /// Services (docs/features/services.md): the add-ons' supervisor again, over <c>services.kdl</c>. Started, isolated in a
    /// test daemon and stopped with the add-ons (<see cref="WireAddons"/>).
    /// </summary>
    private void WireServices()
    {
        var settings = BeagleTerm.Utilities.PathSettings.Current;
        var configPath = _isolatedStateRoot is { } root
            ? Path.Combine(root, BeagleTermPaths.ServicesFileName)
            : BeagleTermPaths.ServicesConfigPathFor(BeagleTermPaths.InstanceName, settings);
        var statePath = _isolatedStateRoot is { } root2
            ? Path.Combine(root2, BeagleTermPaths.ServicesStateFileName)
            : BeagleTermPaths.ServicesStatePathFor(BeagleTermPaths.InstanceName, settings);
        _services = new Addons.AddonSupervisor(AddonHostFor(Addons.SupervisedKind.Service), configPath,
            new Addons.AddonStateFile(statePath), kind: Addons.SupervisedKind.Service);
        _serviceHandler = new Addons.ServiceRpcHandler(_services, new Addons.HookedSources
        {
            NameOf = _processHandler.NameOf,
            HostName = ShownHostName(),
            IsStartedBy = _processHandler.IsStartedBy,
            MarkOutside = _processHandler.TagOutsideService,
            Undeclared = _processHandler.UndeclaredServices,
            LocateTerminal = who => _surfaceHandler.LocateTerminal(who),
            AskUser = (clientId, pid, title, md, ct) =>
                _surfaceHandler.Consent.AskOnceAsync(clientId, pid, "change your services", title, md, ct),
        });
    }

    /// <summary>One daemon client for <paramref name="work"/>'s requests to the daemon's own handlers, let go of afterwards.</summary>
    private async Task<string> SpawnAsSelfAsync(Func<Func<string, object, Task<System.Text.Json.JsonElement>>, Task<string>> work)
    {
        var self = new Shutdown.DaemonSelfClient(_callers);
        try
        {
            return await work(async (method, p) =>
            {
                var (request, reply) = self.Make(method, p);
                await DispatchAsync(self.Client, request, _acceptCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                return reply();
            }).ConfigureAwait(false);
        }
        finally { await CleanupDisconnectedClientAsync(self.Client).ConfigureAwait(false); }
    }

    /// <summary>Starts the add-ons and the services (<see cref="Addons.AddonSupervisor"/>). Called by Program for the real daemon only.</summary>
    internal void StartAddons()
    {
        // Looked up now, so that none of this daemon's own is among them.
        var leftTests = _historyTestHost!.Running();
        _ = Task.Run(async () =>
        {
            try
            {
                // A folder in use stays until the next start.
                foreach (var process in leftTests) if (!await _historyTestHost.StopAsync(process).ConfigureAwait(false)) return;
                _capabilities.Git.Tests!.ClearLeftovers();
            }
            catch (Exception ex) { ServerLog.Log($"history tests: what an earlier server left could not be removed ({ex.GetType().Name}: {ex.Message})"); }
        });
        _addons?.Start();
        _services?.Start();
    }

    /// <summary>The git requests as this daemon answers them, with its terminals behind the tests of a draft.</summary>
    internal Capabilities.GitRpcHandler GitForTests => _capabilities.Git;

    /// <summary>The attached files of this daemon.</summary>
    internal Capabilities.PasteRpcHandler PasteForTests => _capabilities.Paste;

    /// <summary>The add-on supervisor, for tests that drive it on an isolated daemon.</summary>
    internal Addons.AddonSupervisor? AddonsForTests => _addons;

    /// <summary>The same for the services' supervisor.</summary>
    internal Addons.AddonSupervisor? ServicesForTests => _services;

    private void WireChecks()
    {
        var file = new Checks.CheckRecordFile(_isolatedStateRoot is null
            ? BeagleTermPaths.ChecksPath
            : Path.Combine(_isolatedStateRoot, "checks.json"));
        string? RepoRootOf(string? cwd) => string.IsNullOrEmpty(cwd) ? null : _smHandler.Repos.Get(cwd).Root;
        // Config recognizers first (a trusted project's, then the user's), then the built-in table.
        var tracker = new Checks.CheckTracker(new Checks.CheckStore(file), RepoRootOf, _projectHandler.Config is { } config ? config.RecognizersFor : null);
        _processHandler.Checks = tracker;
        _checkStore = tracker.Store;
        _checkStore.Beginning = folder => _projectHandler?.Registry.UseAt(folder);
        _checkHandler = new Checks.CheckRpcHandler(tracker, RepoRootOf) { Bus = _events };
    }

    /// <summary>
    /// The project view's data (<c>project.summary</c>, <c>turn.report</c>; docs/features/project-view.md): this host's
    /// projects aggregated from its own terminals, activity tick, check store, operations, notices and turn ledger.
    /// Called from <see cref="WireEvents"/> after <see cref="WireChecks"/>, so both constructors wire it.
    /// </summary>
    private void WireProjectSummary()
    {
        var registry = _projectHandler.Registry;
        var repos = _smHandler.Repos;
        var checks = _checkStore;
        var posts = _noticeHandler.Store;
        _projectSummaryHandler = new Capabilities.ProjectView.ProjectSummaryRpcHandler
        {
            Live = () => _processHandler.LiveProcesses().Where(p => !p.IsReadOnly).Select(_processHandler.ProjectTerminalOf),
            ResolveProject = (dir, fresh) =>
            {
                var id = fresh ? repos.GetCurrent(dir) : repos.Get(dir);
                if (Projects.ProjectRegistry.KeyOf(id, dir) is not { } key) return null;
                var entry = registry.Get(key);
                // A folder counts only where the registry keeps it: a shell in the home directory is in no project.
                if (id.State != BeagleTerm.Capabilities.RepoIdentityStates.Repo && entry is null) return null;
                var name = entry?.Name ?? Projects.ProjectRegistry.NameOf(id, Projects.ProjectRegistry.NormalizeFolder(dir));
                var kind = entry?.Kind ?? (id.State == BeagleTerm.Capabilities.RepoIdentityStates.Repo
                    ? Projects.ProjectRegistry.KindGit : Projects.ProjectRegistry.KindFolder);
                return (new Capabilities.ProjectView.ProjectRef(key, name, kind,
                    registry.Offer?.ListedByRuns(entry, id, dir!) ?? true), id);
            },
            CheckRuns = () => checks?.List(history: true) ?? [],
            Operations = () => _operations.List(),
            HasOpenQuestion = id => posts.OpenFrom(id).Any(InboxRule.IsQuestion),
            UnreadNotices = key => posts.List(key, unreadOnly: true).Count,
            Stood = (terminal, project, repo) => _projectWorkHandler.Host.Stood(terminal, project, repo),
        };
        _capabilities.Catalog.Register(_projectSummaryHandler);
        WireProjectWork();
    }

    /// <summary>
    /// <c>project.work</c>, <c>project.attention</c>, <c>project.overview</c> and the goals, over one read of each repository. A folder this host has not seen yet is identified and
    /// recorded, as opening it would.
    /// </summary>
    private void WireProjectWork()
    {
        var registry = _projectHandler.Registry;
        var repos = _smHandler.Repos;
        var host = new Capabilities.ProjectWork.HostWork
        {
            Live = () => _processHandler.LiveProcesses().ToDictionary(p => p.Model.Id, p => p.DetectedAgent, StringComparer.Ordinal),
            Sightings = new Capabilities.ProjectWork.WorkSightings(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "work.db")),
            Goals = new Capabilities.ProjectWork.GoalStore(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "goals.db")),
            Items = () => _backlogHandler.Service.List(), // wired after this one
            Projects = registry.ListOffered,
            Review = registry.ReviewIfDue,
            Everywhere = _projectSummaryHandler.EveryTerminalAsync,
            Asking = WhatAsks,
            Waited = id => _projectSummaryHandler.Activity.Get(id) is { } time ? (time.Start, time.NeedsInputMs) : null,
            Resting = _processHandler.RestingThreads,
            Zone = () => ViewerFormatsBook.Here.ZoneOrUtc(),
        };
        registry.Offer?.Reasons.Add(new("thread choices", Move: m => _threadJudgeModes?.MoveProject(m.From, m.To)));
        registry.Offer?.Reasons.Add(new("goals", Keys: host.Goals.LinkedProjects, Move: m => host.Goals.MoveProject(m.From, m.To)));
        registry.Offer?.Reasons.Add(new("work sightings", Move: m => host.Sightings.MoveProject(m.From, m.To)));
        _projectWorkHandler = new Capabilities.ProjectWork.ProjectWorkRpcHandler(host)
        {
            // Asked for by name, so a temp folder counts too, as opening it would.
            Find = reference => registry.FindNow(reference, folder => repos.Get(folder), (folder, repo) => registry.Record(folder, repo, opened: true)),
        };
        _capabilities.Catalog.Register(_projectWorkHandler);
        _projectOverviewHandler = new Capabilities.ProjectWork.ProjectOverviewRpcHandler(host);
        _capabilities.Catalog.Register(_projectOverviewHandler);
        _projectGoalHandler = new Capabilities.ProjectWork.ProjectGoalRpcHandler(host) { Find = _projectWorkHandler.Find };
        _capabilities.Catalog.Register(_projectGoalHandler);
        _capabilities.Catalog.Register(_projectTalkHandler = new Capabilities.ProjectWork.ProjectTalkRpcHandler(host)
        {
            Find = _projectWorkHandler.Find,
            SettingsOf = agent => _acpHandler.LastAgents?.SettingsOf(agent) ?? AcpAgentSettings.Unknown,
            // Wired after this one.
            WhyWaits = item => _backlogHandler.WhyWaits(item),
            IsPaused = project => _backlogHandler.Service.Pause.Blocks(project),
        });
        _machineOutlookHandler.Measure = ct => _capabilities.ProcessInfo.Meter.MeasureAsync(withContainers: false, ct);
        _capabilities.Catalog.Register(_machineOutlookHandler);
        _capabilities.Catalog.Register(_accountOutlookHandler);
    }

    /// <summary>
    /// <c>agentcmd.list</c>: a terminal's agent is the one this daemon detected in it, and its directory the one its
    /// shell is in now (<c>/proc</c>), else the one it was started in. Called from <see cref="WireEvents"/>.
    /// </summary>
    private void WireAgentCommands()
    {
        _agentCommandsHandler = new Capabilities.AgentCommands.AgentCommandsRpcHandler
        {
            Resolve = id =>
            {
                var p = _processHandler.LiveProcesses().FirstOrDefault(p => p.Model.Id == id);
                if (p is null) return null;
                var cwd = p.Model.Pid is int pid and > 0 ? ProcResumeInspector.Instance.Cwd(pid) : null;
                return (p.DetectedAgent, cwd ?? p.LaunchCwd);
            },
        };
        _capabilities.Catalog.Register(_agentCommandsHandler);
    }

    /// <summary>
    /// <c>serve.detect</c> / <c>serve.waitListening</c> (docs/features/serve.md): an entry is running when one of this
    /// daemon's live terminals runs its command in its folder. Called from <see cref="WireEvents"/>.
    /// </summary>
    private void WireServe()
    {
        _serveHandler = new Capabilities.Serve.ServeRpcHandler
        {
            Live = () => _processHandler.LiveProcesses()
                .Where(p => !p.IsReadOnly && p.IsRunning)
                .Select(p => new Capabilities.Serve.ServeLiveTerminal(p.Model.Id, _processHandler.NameOf(p.Model.Id) ?? p.Model.Name,
                    p.LaunchCwd, p.Model.Command, p.Model.Args, p.Model.Pid)),
        };
        _capabilities.Catalog.Register(_serveHandler);
    }

    /// <summary>The start page: what is found here, and what waits for the first task (docs/features/start-page.md). Called from <see cref="WireEvents"/>.</summary>
    private void WireStart()
    {
        _capabilities.Catalog.Register(_startHandler);
        _firstTaskHandler = new FirstTask.FirstTaskRpcHandler(
            // The question is this computer's: a daemon on another host only tells the window that started the task.
            new FirstTask.FirstTaskRecord(_localMode ? Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "first-task") : null),
            (window, method, payload) => _desktopHandler.Feed.NotifyWindow(window, method, payload),
            (method, payload) => _desktopHandler.Feed.NotifyWindows(method, payload));
        _smHandler.PersonsTask = _processHandler.PersonsTask = _firstTaskHandler.WatchFor;
    }

    /// <summary><c>claudeacct.*</c> (docs/features/claude-accounts.md). Called from <see cref="WireEvents"/>.</summary>
    private void WireClaudeAccounts()
    {
        _claudeAccountsHandler = new Capabilities.ClaudeAccounts.ClaudeAccountsRpcHandler
        {
            Terminals = () => _processHandler.LiveProcesses()
                .Where(p => !p.IsReadOnly && p.IsRunning && p.Model.Pid is > 0)
                .Select(p => new Capabilities.ClaudeAccounts.ClaudeTerminal(p.Model.Id, _processHandler.NameOf(p.Model.Id) ?? p.Model.Name,
                    p.Model.Pid ?? 0, () => p.CurrentActivity(DateTime.UtcNow) is not { State: ActivityClassifier.Working, Busy: true }
                        && Capabilities.ClaudeAccounts.ClaudeAccountRules.SaysLimit(p.ScreenTextForSummary(LimitLines))))
                .ToList(),
            Type = async (id, text, ct) =>
            {
                if (!_processHandler.TryGetLiveProcess(id, out var live)) return "gone";
                var typed = await _processHandler.Input.WriteAsync(live, InputPayload.Line(text, submit: true, 100), InputPolicy.UserResume, caller: null, ct);
                return typed.Written ? typed.Submitted == false ? InputOutcome.NotSubmitted : null : typed.Reason ?? "failed";
            },
            Notice = n => _hostNotices.ClaudeAccountLow(n),
            ChatFolder = id => _processHandler.ClaudeChatFolder(id),
            SignedIn = dir => _processHandler.ClaudeSignedIn(dir),
        };
        _capabilities.Catalog.Register(_claudeAccountsHandler);
        _capabilities.Catalog.Register(_processHandler.Conversations);
    }

    /// <summary>How much of a Claude session's screen end is read for its limit message: the message, the input box and its hints.</summary>
    private const int LimitLines = 14;

    /// <summary>
    /// UI actions (docs/features/ui-actions.md): the user's installed ones under the plugins directory (a test daemon's in its
    /// temp root), the bundled ones, the runs started as unheld terminals and their results placed in the window. A run ends
    /// when its terminal exits, observed after the observers before it. Called from <see cref="WireEvents"/>.
    /// </summary>
    private void WireUiActions()
    {
        var dir = _isolatedStateRoot is { } root ? Path.Combine(root, "actions") : BeagleTermPaths.ActionsDirectory(PathSettings.Current);
        var files = new Capabilities.UiActions.UiActionFiles(dir,
            space: new DiskSpaceGuard(dir, DiskSpaceGuard.HostFloor, "installed action writes"));
        // The bundled actions run bctl by its full path, never a bare name: the run's cwd is the folder clicked, and a
        // bare name there could be a program that folder carries. No bctl beside the daemon: no bundled actions.
        var bctl = AcpMcpOffer.BctlPath(ServerImage.ToolDirectory);
        if (bctl is null) ServerLog.Log("actions: no bctl beside the daemon; the bundled actions are not offered");
        var store = new Capabilities.UiActions.UiActionStore(files,
            bctl is null ? [] : Capabilities.UiActions.UiActionBundled.For(bctl));
        var runner = new Capabilities.UiActions.UiActionRunner
        {
            SpawnHeadless = _processHandler.SpawnActionAsync,
            SpawnPlaced = _processHandler.SpawnPlacedForActionAsync,
            TailOf = _processHandler.ScreenTailOf,
        };
        _uiActionHandler = new Capabilities.UiActions.UiActionRpcHandler(store, runner)
        {
            NameOf = _processHandler.NameOf,
            ClientById = id => _clients.TryGetValue(id, out var c) ? c : null,
            WindowHolding = pid => _processHandler.TryGetOwnerClient(pid, out var c) && c.IsWindow ? c : null,
            LocalWindows = () => _clients.Values.Where(c => c.IsLocalWindow),
            IsLive = pid => _processHandler.TryGetLiveProcess(pid, out _) || AgentChatCallers.IsLive(pid),
            CanStart = () => _processHandler.CanStartActions,
            AskUser = (clientId, pid, title, md, ct) =>
                _surfaceHandler.Consent.AskOnceAsync(clientId, pid, "change your actions", title, md, ct),
        };
        _processHandler.IsActionRunProcess = runner.IsRunProcess;
        var before = _processHandler.ExitObserved;
        _processHandler.ExitObserved = (id, code) =>
        {
            before?.Invoke(id, code);
            runner.OnExited(id, code);
        };
        _capabilities.Catalog.Register(_uiActionHandler);
    }

    /// <summary>
    /// The fleet's leases (docs/features/fleet-leases.md). The inventory's hub owns the table when it
    /// names one, else the LOCAL daemon — the one beside the window (<c>FleetHome</c> decides); its
    /// resources and leases live beside <c>BeagleTermPaths.FleetResourcesPath</c> (an isolated test daemon
    /// keeps them in its private root, and reads no inventory); every other daemon forwards through the
    /// window. Called from <see cref="WireEvents"/>, so both constructors wire it.
    /// </summary>
    private void WireFleet()
    {
        var home = _isolatedStateRoot is null ? Fleet.FleetHome.FromInventory(_localMode, BeagleTermPaths.FleetMachinesPath) : Fleet.FleetHome.Fixed(_localMode || _hubForTests);
        Fleet.FleetLeaseTable? table = null;
        Fleet.FleetResourceFile? file = null;
        if (home.MayOwn)
        {
            file = new Fleet.FleetResourceFile(_isolatedStateRoot is null
                ? BeagleTermPaths.FleetResourcesPath
                : Path.Combine(_isolatedStateRoot, "fleet-resources.json"), _unsavedChoices);
            table = new Fleet.FleetLeaseTable(resources: file.Load());
        }
        // Fleet allocation (docs/features/fleet-allocation.md): every production daemon gates agent
        // terminals on its host's tman; the table's owner also aggregates the fleet. A test daemon
        // runs none of it — it would spawn tman — and BEAGLE_FLEET=off switches it off.
        Fleet.FleetAllocations? allocations = null;
        if (_isolatedStateRoot is null && !string.Equals(Environment.GetEnvironmentVariable("BEAGLE_FLEET"), "off", StringComparison.OrdinalIgnoreCase))
        {
            allocations = new Fleet.FleetAllocations(aggregates: _localMode, BeagleTermPaths.FleetMachinesPath)
            {
                Agents = _processHandler.FleetAgentFacts,
            };
        }
        _fleetHandler = new Fleet.FleetRpcHandler(table, file, _desktopHandler.Feed,
            pid => _processHandler.TryGetLiveProcess(pid, out _), _processHandler.NameOf, allocations: allocations, home: home)
        {
            Bus = _events,
            HolderOf = _processHandler.HolderClientIdOf,
            StartersOf = _processHandler.StartersOf,
            ProjectOf = pid => _processHandler.TryGetLiveProcess(pid, out var p) ? _processHandler.ProjectOf(p)?.Name : null,
            ProgramOf = pid => _processHandler.TryGetLiveProcess(pid, out var p) ? CommandLog.Program(p.Model.Command) : null,
        };
        _processHandler.Allocations = allocations;
        if (allocations is not null) _backlogHandler.Service.Capacity = new Fleet.FleetBacklogCapacity(allocations);
        if (allocations is not null) _machineOutlookHandler.Source = new Fleet.FleetMachineOutlook(allocations);
        allocations?.StartOveruseCheck(_processHandler, _messageHandler, _surfaceHandler, _events);
        allocations?.StartProvenance(_provenanceHandler);
        allocations?.StartRestCheck(RestFactsOf, pid => _processHandler.TryGetLiveProcess(pid, out _), _processHandler.OnlyWaits);
    }

    /// <summary>
    /// The backlog (docs/design/backlog/DESIGN.md): <c>backlog.db</c> beside this daemon's other data (a test daemon's in
    /// its temp root), starting items as terminals through the process handler and finishing them when they exit. A
    /// capacity provider, when one is installed, registers itself on <see cref="Backlog.BacklogService.Capacity"/>.
    /// </summary>
    private void WireBacklog()
    {
        // A chat started in a project (acp.create {project}) starts where the project's terminals do.
        _acpHandler.ProjectRoot = key => Projects.ProjectRegistry.RootOf(_projectHandler.Registry.Get(key));
        var dir = _isolatedStateRoot ?? BeagleTermPaths.DataDirectory;
        // This host's own choice (backlog.kdl); without one no plans, two agents at once.
        var settings = _backlogSettings = Backlog.BacklogSettings.In(dir, Environment.GetEnvironmentVariable, m => ServerLog.Log(m, "backlog"));
        // A test's server does not ask the ai-usage of the computer it runs on.
        var accounts = _processHandler.AgentAccounts = _isolatedStateRoot is null ? new(new()) : null;
        var main = new Backlog.BacklogMain(merged: new(Path.Combine(dir, "branches", "merged.json")));
        Backlog.BacklogService? backlog = null;
        // A test's server acts on the repositories it is given, and its settings stay with it.
        var merged = _mergedCleanup = new Branches.MergedCleanup(_isolatedStateRoot is null ? BeagleTermPaths.MergedCleanupSettingsPath : Path.Combine(dir, "merged-cleanup.json"),
            envMode: _isolatedStateRoot is null ? Environment.GetEnvironmentVariable(Branches.MergedCleanup.EnvVar) : null, settled: () => !HandedOver)
        {
            HeldOpen = Branches.MergedCleanup.OpenOnThisHost(),
            Unproven = (path, why) => _processHandler.Allocations?.NoteUnprovenLeftover(path, why),
        };
        var ledger = new Branches.BranchLedger(main, new Branches.BranchDrops(Path.Combine(dir, "branches", "dropped")))
        {
            FoldersOf = key => _projectHandler.Registry.Get(key) is { } p
                ? [.. p.Checkouts.Select(c => c.Root).Prepend(p.MainRoot).OfType<string>().Distinct(StringComparer.Ordinal)] : [],
            RequestsOf = async (key, ct) =>
            {
                var origin = _projectHandler.Registry.Get(key)?.OriginUrl;
                await _projectWorkHandler.Host.GitHub.BackgroundAsync(origin, refresh: false).WaitAsync(ct);
                return _projectWorkHandler.Host.GitHub.Peek(origin);
            },
            // Asked only once the backlog is there: it is the backlog that looks at branches.
            BasesOf = key => backlog?.BaseBranchesIn(key) ?? Branches.BaseBranches.None,
            WorkersOf = WorkersOn,
            Quiet = settings.Now.LeftoverAfter,
            Lifetimes = _lifetimes,
            Merged = merged,
        };
        _mergedCleanupHandler = new Branches.MergedCleanupRpcHandler(ledger);
        var told = new Branches.BranchesTold(Path.Combine(dir, "branches", "told.json"));
        _processHandler.CheckoutOf = key => Projects.ProjectRegistry.MainCheckoutOf(_projectHandler.Registry.Get(key));
        var service = new Backlog.BacklogService(new Backlog.BacklogStore(Path.Combine(dir, "backlog.db")), maxRunning: settings.Now.MaxRunning, plansFirst: settings.Now.PlansFirst,
            owner: Backlog.BacklogOwner.ThisProcess())
        {
            SettingsFile = settings,
            Files = new Backlog.BacklogFiles(Path.Combine(dir, "backlog-files")),
            // A test's server does not wait for the other tests on its computer.
            ReadCpu = _isolatedStateRoot is null ? new Capabilities.HostCpu().Read : null,
            CpuUsedBy = _processHandler.CpuUsedBy,
            CpuLimits = settings.Now.CpuLimits,
            AgentUse = new Backlog.BacklogAgentUse(Path.Combine(dir, "backlog-agent-use.json")),
            Main = main,
            BranchesOf = item => item.ProcessId is { } pid
                ? [.. _projectWorkHandler.Host.Sightings.Of(item.Project).Where(s => s.ProcessId == pid).Select(s => s.Branch).Distinct(StringComparer.Ordinal)] : [],
            Terminals = () => [.. _processHandler.LiveProcesses().Where(p => !p.IsReadOnly)
                .Select(p => (p.Id, Folder: _processHandler.CurrentCwdOf(p) ?? p.LaunchCwd, At: p.LastOutputAt ?? p.Model.StartedAt)).Where(t => t.Folder is not null).Select(t => (t.Id, t.Folder!, t.At))],
            PlanFolders = new Backlog.GitBacklogWorktrees(Backlog.GitBacklogWorktrees.PlanPrefix) { Lifetimes = _lifetimes },
            AskAccountShort = ct => _accountOutlookHandler.ShortageAsync(Backlog.BacklogAgents.Claude, ct),
            AskShortage = _accountOutlookHandler.ShortageAsync,
            Accounts = accounts,
            AskSpareShort = ct => _accountOutlookHandler.ShortageAsync(Backlog.BacklogAgents.Agy, ct),
            Start = _processHandler.StartBacklogItemAsync,
            IsLive = _processHandler.RunsOrEndIsUntold,
            ActivityOf = _processHandler.ActivityStateOf,
            WhyOf = _processHandler.BacklogWhyOf,
            FactsOf = RestFactsOf,
            BeginOf = _processHandler.BacklogBeginOf,
            TellsBeginning = _processHandler.TellsBeginning,
            CloseFactsOf = _processHandler.CloseFactsOf,
            CloseTerminal = _processHandler.CloseFinishedAsync,
            AtLimit = _processHandler.StandsAtLimit,
            ProjectRoot = _processHandler.CheckoutOf,
            Worktrees = new Backlog.GitBacklogWorktrees { Main = main, Lifetimes = _lifetimes, Merged = merged },
            CanKeepAgyRules = folder => Backlog.AgyAutoRules.CanBeKept(folder, _processHandler.AgySettingsFile, OperatingSystem.IsWindows()),
            AgentFolders = () => _processHandler.AgentFolders().Concat(_acpHandler.AgentFolders()),
            HasSession = () => _processHandler.CanStartBacklogItem,
            ServerEnds = () => IsEnding,
            Branches = ledger,
            Told = told,
            FollowedProjects = () => [.. FollowedProjects().Select(p => (p.Key, p.Name))],
            AskAgent = async (pid, text, ct) => (await _messageHandler.SendFromDaemonAsync(pid, "BeagleTerm backlog", text, typed: true, ct)).Taken,
            TellAgent = async (pid, text, ct) => (await _messageHandler.SendFromDaemonAsync(pid, "BeagleTerm backlog", text, typed: true, ct, whenReady: true)).Taken,
        };
        backlog = service;
        service.BranchesSeen = (seen, name) => _hostNotices.BranchesLeft(seen.Project, name, [.. seen.Leftovers.Select(b => b.Facts.Name)], Branches.BranchFacts.Lacking(seen.Leftovers.Select(b => b.Facts)), told.News(seen));
        _processHandler.ThreadWorkLeft = async thread =>
        {
            if (thread.Root is not { } root) return null;
            var (left, problem) = await ledger.LeftAsync(_projectHandler.Registry.FindNow(root, path => _projectHandler.ResolveRepo(path)).Entry?.Key, root, name => name == thread.Branch, CancellationToken.None);
            return problem is not null ? "Whether its work is on main can't be told: " + problem : left is [var work, ..] ? Backlog.BacklogService.LeftText(work) : null;
        };
        // What finished work shows for itself: asked of each agent as it starts, before how it says that it is done.
        var proof = new Proof.ProofService(new Proof.ProofStore(Path.Combine(dir, "proof")), _proofSettings = Proof.ProofSettings.In(dir, m => ServerLog.Log(m, "proof")));
        _proofHandler = new Proof.ProofRpcHandler(proof, service.Store.Get, _processHandler.WindowClients) { TellAgent = service.TellSentBackAsync };
        var drafts = _proofHandler.Drafts = new Proof.ProofDrafts(Path.Combine(dir, "proof", "texts"), proof.Store, _proofSettings, Proof.ProofModelName.Of);
        service.AgentIsFinished = id => _ = Task.Run(() => { if (service.Store.Get(id) is { } item && Proof.ProofService.IsFinished(item)) proof.Finished(id); });
        FindPlanWriters();
        // Read by every count of agents: the backlog's, the chat threads' and the one behind the capacity provider.
        _processHandler.FreeWaitsAtOnce = () => settings.Now.FreeWaitsAtOnce;
        settings.Changed = () =>
        {
            FindPlanWriters();
            service.Configure(settings.Now);
        };
        // Looked for when plans are first wanted: a host without them needs neither program.
        void FindPlanWriters()
        {
            if (!settings.Now.PlansFirst || service.PlanWriter is not null) return;
            service.PlanWriter = Backlog.ClaudePlanWriter.Detect(accounts);
            if (service.PlanWriter is not null) service.SparePlanWriter = Backlog.AgyPlanWriter.Detect();
        }
        _projectHandler.Registry.Offer?.Reasons.AddRange(
        [
            new("backlog", Keys: () => service.Store.IsPersistent
                ? service.List().Select(i => i.Project).Concat(_backlogHandler.Sources!.List().Select(s => s.Project)) : null,
                Move: m => service.MoveProject(m.From, m.To, m.ToName)),
            new("dropped branches", Move: m => ledger.Drops.MoveProject(m.From, m.To)),
            new("branches told", Move: m => told.MoveProject(m.From, m.To)),
            new("proof", Move: m =>
            {
                if (Proof.ProofSettings.MoveProject(_proofSettings, m.From, m.To) is { } problem) ServerLog.Log($"proof: what a moved project wants could not be kept: {problem}");
                proof.MoveProject(m.From, m.To, m.ToName);
                drafts.MoveProject(m.From, m.To, m.ToName);
            }),
            new("running terminals", Folders: () => _processHandler.LiveProcesses().Where(p => !p.IsReadOnly)
                .Select(p => _processHandler.CurrentCwdOf(p) ?? p.LaunchCwd).OfType<string>()),
            new("running chats", Folders: _acpHandler.AgentFolders),
            new("running operations", Folders: () => _operations.List(runningOnly: true).Select(o => o.Cwd).OfType<string>()),
            new("running checks", Folders: () => (_checkStore?.List() ?? []).Where(r => r.State == Checks.CheckStates.Running)
                .Select(r => r.Cwd ?? r.RepoRoot).OfType<string>()),
        ]);
        _processHandler.HasOpenQuestion = HasOpenQuestion;
        // Its sources (DESIGN.md §8): other systems' work, imported and leased just before each item starts. The adapter
        // starts nothing until a source of its kind is configured.
        var sources = new Backlog.BacklogSources(service, [new Backlog.WorktrackSource()]);
        var (closingNote, questions) = (service.StartNote, new Backlog.BacklogPlanQuestions(service, _noticeHandler.Store));
        service.StartNote = item => proof.Begin(item) + closingNote(item);
        _proofHandler.Notices = new Proof.ProofNotices(proof.Store, _noticeHandler.Store);
        // Apart: a look at the backlog does not wait for the texts' files.
        proof.Looked = now => { _proofHandler.Notices.CatchUp(now); _ = Task.Run(drafts.CatchUp); };
        _noticeHandler.AnswerItemRound = questions.Answer;
        _backlogHandler = new Backlog.BacklogRpcHandler(service, _projectHandler.Registry, sources)
        {
            MachinesNow = () => _machineOutlookHandler.Source?.Read()?.Machines ?? [],
            ResolveRepo = cwd => _smHandler.Repos.Get(cwd),
            Opened = (cwd, identity) => _projectHandler.Observe(cwd, identity, opened: true),
            NameOfTerminal = _processHandler.NameOf,
            Questions = questions,
            Proof = proof,
            PlanNotices = new Backlog.BacklogPlanNotices(service, _noticeHandler.Store),
            BeginNotices = new Backlog.BacklogBeginNotices(service, _noticeHandler.Store),
            Uploads = _capabilities.Paste,
            Choices = new Backlog.BacklogChoices(Path.Combine(dir, "backlog-choices.json")),
            Measure = ct => _capabilities.ProcessInfo.Meter.MeasureAsync(withContainers: false, ct),
        };
        _serverSettings!.Changed = () => sources.PullInterval = _serverSettings.Now.BacklogSourcePoll;
        _processHandler.ExitObserved = (pid, code) => service.OnExited(pid, code);
        _noticeHandler.Store.WorkOf = service.WorkOf;
        service.ConversationOf = _follow.ConversationRunBy;
        _follow.RunsConversation = service.Runs;
        // An answer whose asker is gone goes on to its item.
        _noticeHandler.HandOn(_follow, _messageHandler, service.CarriersOf, given => service.Carry(given,
            project => _backlogHandler.Choices.Projects.FirstOrDefault(c => c.Project == project)?.Agent));
        // The threads a /claude chat starts share the backlog's count of agents.
        _processHandler.ThreadSlots = service;
        service.RecountThreads = _processHandler.LookAtThreads;
        // Off the caller's thread: a slot is also freed under a chat's gate.
        service.RoomChanged = () => _ = Task.Run(_processHandler.RetryWaitingThreads);
    }

    /// <summary>What the owners of notices, surfaces and terminals say waits now, for <see cref="Capabilities.ProjectWork.NeedsYou"/>.</summary>
    private Capabilities.ProjectWork.NeedsYou.Facts WhatAsks(
        IReadOnlyList<(Capabilities.ProjectView.LiveTerminal Terminal, Capabilities.ProjectView.ProjectRef? Project, BeagleTerm.Capabilities.RepoIdentity Repo)> everywhere)
    {
        var processes = _processHandler.LiveProcesses().ToDictionary(p => p.Model.Id, StringComparer.Ordinal);
        return new(_noticeHandler.Store.List(), _surfaceHandler.Store.List(), [.. everywhere.Select(t =>
        {
            var id = t.Terminal.ProcessId;
            return new Capabilities.ProjectWork.NeedsYou.Terminal(t.Terminal, t.Project, _activityPublisher?.OutcomeOf(id),
                processes.GetValueOrDefault(id)?.CurrentSurface().Inferred,
                _processHandler.AttentionOf?.Invoke(id) is { } a && (a.Cleared || a.Ignored));
        })]);
    }

    /// <summary>
    /// The projects whose branches are followed without anybody asking: those with work in the backlog, and those the user pinned. A
    /// repository a terminal only once looked into is not one to bring notices about.
    /// </summary>
    private IEnumerable<Projects.ProjectEntry> FollowedProjects()
    {
        var used = _backlogHandler.Service.List().Select(i => i.Project).Concat(_backlogHandler.Sources!.List().Select(s => s.Project)).ToHashSet(StringComparer.Ordinal);
        return _projectHandler.Registry.List().Where(p => p.Pinned || used.Contains(p.Key));
    }

    /// <summary>Who has a branch's folder open and works there now, and who was on the branch last.</summary>
    private Branches.BranchWorkers WorkersOn(string project, Branches.BranchFacts branch)
    {
        var last = _projectWorkHandler.Host.Sightings.Of(project).Where(s => s.Branch == branch.Name).MaxBy(s => s.LastSeen);
        var agent = last is null ? null : string.IsNullOrEmpty(last.Name) ? last.Agent : last.Name;
        var backlog = _backlogHandler.Service;
        DateTime?[] times = [backlog.LastWorkOn(branch.Name), last is null || backlog.IsSettler(last.ProcessId) ? null : last.LastSeen];
        var lastAt = times.Max();
        if (branch.Worktree is not { } folder) return new([], false, agent, lastAt);
        bool Inside(string? cwd) => cwd is not null && Projects.ProjectRegistry.Within(cwd, folder);
        var there = _processHandler.LiveProcesses().Where(p => !p.IsReadOnly && Inside(_processHandler.CurrentCwdOf(p) ?? p.LaunchCwd)).Select(p => p.Id).ToList();
        var inChat = _acpHandler.AgentFolders().Any(Inside);
        // One that is open has worked until it went idle by its own word, else until now, and a chat's agent does not say. One that is gone was there
        // for as long after its last sighting as it takes to note another.
        var now = DateTime.UtcNow;
        var worked = there.Select(id => RestFactsOf(id) is { } f ? f.IdleSince ?? now : (DateTime?)null)
            .Concat(_projectWorkHandler.Host.Sightings.Of(project).Where(s => s.Branch == branch.Name && !there.Contains(s.ProcessId)).Select(s => (DateTime?)(s.LastSeen + Capabilities.ProjectWork.WorkSightings.TouchInterval)))
            .Append(backlog.LastWorkOn(branch.Name)).Append(inChat ? now : null);
        return new([.. there.Where(id => RestFactsOf(id) is { } f && (f.Activity == "working" || f.InBackground || f.Helpers))],
            there.Count > 0 || inChat || _processHandler.ThreadFolders().Any(Inside), agent, lastAt) { WorkedUntil = worked.Max() };
    }

    /// <summary>What is known about an agent's rest, its open questions included: one account for every count of agents.</summary>
    private Backlog.BacklogAgentFacts? RestFactsOf(string processId) =>
        _processHandler.BacklogFactsOf(processId) is { } facts ? facts with { OpenQuestion = HasOpenQuestion(processId) } : null;

    /// <summary>Whether a question or a review a terminal posted still waits for the user.</summary>
    private bool HasOpenQuestion(string processId) =>
        _noticeHandler.Store.OpenFrom(processId).Any(InboxRule.IsQuestion)
        || _surfaceHandler.Store.List().Any(s => s.OwnerProcessId == processId && !s.Finished && s.Review?.State == Surfaces.SurfaceReview.Pending);

    /// <summary>What answering a paused agent costs, of this host's terminals and chats alike.</summary>
    private void WirePromptCache()
    {
        var board = new PromptCache.PromptCacheBoard(() => _processHandler.PromptCacheAgents().Concat(_acpHandler.PromptCacheAgents()),
            _processHandler.ClaudeProjectsRootOf, () => Settings.ServerSettings.Current.PromptCacheWarnTokens, TimeProvider.System);
        _processHandler.PromptCacheOf = board.Of;
        _promptCacheHandler = new PromptCache.PromptCacheRpcHandler(board, _processHandler.WindowClients)
        {
            WriteThreshold = value => _serverSettings!.Write(Settings.ServerSettings.PromptCacheWarnTokensName, value),
        };
    }
}
