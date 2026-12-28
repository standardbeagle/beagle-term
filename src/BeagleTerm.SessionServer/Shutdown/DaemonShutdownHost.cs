using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// <see cref="IShutdownHost"/> over the daemon's own parts: the process index (activity), the message
/// handler (the daemon's notes), the event bus, the attached clients, and the final stop
/// <c>server.shutdown</c> has always run.
/// </summary>
internal sealed class DaemonShutdownHost(
    ProcessRpcHandler processes,
    MessageRpcHandler messages,
    EventBus bus,
    Func<IReadOnlyCollection<ServerClient>> clients,
    Func<string, Task> finalStop,
    Func<IReadOnlyList<LedgerTerminal>>? otherWork = null,
    Func<LiveUpgradeReadiness>? liveUpgrade = null,
    Action<ShutdownNotice>? planNotice = null,
    Func<IReadOnlySet<string>?, Task<IReadOnlySet<string>>>? saveScreens = null,
    Func<bool>? savesScreens = null,
    Func<ManagedProcess, bool>? savesTextOf = null,
    Func<Task>? leaveServices = null,
    Action? stayServices = null,
    Func<string, bool>? comesBack = null) : IShutdownHost
{
    public Task LeaveServicesAsync() => leaveServices?.Invoke() ?? Task.CompletedTask;

    public void StayServices() => stayServices?.Invoke();

    public bool SavesScreens => savesScreens?.Invoke() ?? false;

    public Task<IReadOnlySet<string>> SaveScreensAsync(IReadOnlySet<string>? moved) =>
        saveScreens?.Invoke(moved) ?? Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    public void PlanNotice(ShutdownNotice notice) => planNotice?.Invoke(notice);

    public IReadOnlyList<LedgerTerminal> OtherWork() => otherWork?.Invoke() ?? [];

    public (string Key, string Name)? ProjectOf(string folder) => processes.ProjectOfCwd?.Invoke(folder);

    public LiveUpgradeReadiness LiveUpgrade()
        => liveUpgrade?.Invoke() ?? LiveUpgradeReadiness.Unavailable("this session server cannot upgrade live");

    // The plan's notices in the order the planner raised them (pending before proceeding): see OrderedNotifier.
    private readonly OrderedNotifier _notices = new();

    public IReadOnlyList<ShutdownTerminal> Terminals()
    {
        var now = DateTime.UtcNow;
        var rows = new List<ShutdownTerminal>();
        foreach (var managed in processes.LiveProcesses())
        {
            if (managed.IsReadOnly) continue;
            string state;
            try { state = managed.CurrentActivity(now)?.State ?? ActivityClassifier.Unknown; }
            catch (Exception) { state = ActivityClassifier.Unknown; }
            var id = managed.Model.Id;
            var known = processes.Panes.TryGet(id, out var p);
            var pane = known ? PaneRegistry.PaneId(p!.Number) : null;
            // Where its work is (the one rule, ProcessRpcHandler.WorkCwdOf): shown on the plan, and recorded for its restart.
            string? cwd;
            try { cwd = processes.WorkCwdOf(managed); }
            catch (Exception) { cwd = LiveCwd(managed.Model.Pid) ?? managed.LaunchCwd ?? (known ? p!.Cwd : null); }
            string? agent;
            try { agent = managed.DetectedAgent; }
            catch (Exception) { agent = null; }
            var line = managed.Model.Args.Count > 0 ? managed.Model.Command + " " + string.Join(' ', managed.Model.Args) : managed.Model.Command;
            // A /claude chat is a pipes process running claude: no screen, a conversation. It resumes when the CLI has
            // told us its session id (its resume record, ManagedProcess.BindClaudeResume).
            var chat = agent == "claude" && !managed.HasScreen;
            rows.Add(new ShutdownTerminal(id, pane, processes.NameOf(id) ?? managed.Model.Name, state, Tilde(cwd),
                agent, line, managed.RunOnce)
            {
                Record = LedgerRecord(managed, state, agent, line, now) with { Cwd = cwd },
                Chat = chat,
                Service = managed.IsService && comesBack?.Invoke(id) == true,
                SavesText = savesTextOf?.Invoke(managed) == true,
                Resumable = chat && managed.CurrentResume is not null,
            });
        }
        return rows;
    }

    /// <summary>
    /// The ledger's record of a terminal: what it runs, an operation's spawn (for the daemon's own re-run) and which run it
    /// was, and for a shell with a Claude inside, the command that resumes that Claude's conversation.
    /// </summary>
    private LedgerTerminal LedgerRecord(ManagedProcess managed, string state, string? agent, string line, DateTime now)
    {
        if (agent is not null && managed.HasScreen && managed.CurrentResume is null) RecordConversation(managed, agent, now);
        var record = new LedgerTerminal(managed.Model.Id, state, agent, line, managed.RunOnce)
        {
            Rerun = managed.Rerun,
            PlainShell = PlainShell.Is(managed.Model.Command, managed.Model.Args),
            KnownConversation = managed.CurrentResume is not null,
            Relaunch = managed.RelaunchSpec,
            EndsWithParent = managed.EndsWithParent,
            ReportTo = processes.ReportsTo(managed.Id),
            StartedAs = TileStarts.DigestOf(managed.Model.Command, managed.Model.Args),
            Attempt = managed.RelaunchAttempt,
            PriorOperationIds = managed.PriorOperationIds,
        };
        // Cut off again before the agent it had was typed back in: the line it still holds is what brings that agent back.
        if (agent is null && managed.HeldResume is { IsOver: false } held)
            return record with
            {
                Agent = held.Agent, ShellResume = held.Argv, Held = held, Then = held.Decision.Then,
                State = held.Decision.Continue ? ActivityClassifier.Working : ActivityClassifier.Idle,
            };
        // Another agent was started by hand meanwhile: that one is what comes back, and the line waits behind it.
        if (agent is not null && managed.HeldResume is { IsOver: false } waiting) record = record with { Then = Behind(managed, waiting) };
        if (agent is not ("claude" or "agy") || !managed.HasScreen) return record;
        // A terminal spawned AS the agent is resumed from its record; only a shell the user typed the agent into needs the
        // agent typed back in.
        if (SpawnedAs(managed, agent)) return record;
        try
        {
            var (argv, why) = agent == "agy"
                ? ShellAgentResume.FindAgy(managed.Model.Pid ?? 0, managed.ProcessTable())
                : ShellAgentResume.Find(managed.Model.Pid ?? 0, managed.ProcessTable(), processes.ClaudeProjectsRoot(),
                    pid => LiveCwd(pid), now, managed.ReportedResume);
            return record with { ShellResume = argv, ShellResumeWhy = why };
        }
        catch (Exception ex)
        {
            return record with { ShellResumeWhy = "lookup-failed: " + ex.GetType().Name };
        }
    }

    private static bool SpawnedAs(ManagedProcess managed, string agent) =>
        ActivityClassifier.ProgramName(managed.Model.Command)?.ToLowerInvariant() == agent || ClaudeResumeArgv.IsClaude(managed.Model.Command);

    /// <summary>
    /// A terminal spawned as an agent that has not said which conversation it is in: that is found now, while it runs, and
    /// kept as its resume record. Without one it could only be started over from its first prompt, so it stays ended.
    /// </summary>
    private void RecordConversation(ManagedProcess managed, string agent, DateTime now)
    {
        if (!SpawnedAs(managed, agent)) return;
        try
        {
            var pid = managed.Model.Pid ?? 0;
            var (argv, why) = agent switch
            {
                "claude" when managed.Model.Args.Any(a => a is "-p" or "--print") => (null, "one-shot"),
                "claude" => ShellAgentResume.Find(pid, managed.ProcessTable(), processes.ClaudeProjectsRoot(), p => LiveCwd(p), now, rootToo: true),
                "agy" => ShellAgentResume.FindAgy(pid, managed.ProcessTable(), rootToo: true),
                _ => (null, "no-rule"),
            };
            if (argv is null) ServerLog.Log($"shutdown: {managed.Model.Id}: the conversation of its {agent} is not known ({why}); it does not come back by itself");
            else managed.RecordResume(new ResumeCommand(argv, LiveCwd(pid) ?? managed.LaunchCwd));
        }
        catch (Exception ex)
        {
            ServerLog.Log($"shutdown: {managed.Model.Id}: the conversation of its {agent} could not be looked up ({ex.GetType().Name})");
        }
    }

    /// <summary>What still waits once the agent running now has gone: nothing of it twice, when that agent is the one the line resumes.</summary>
    private static HandedShellResume? Behind(ManagedProcess managed, HeldShellResume held)
    {
        try
        {
            if (ShellAgentResume.Runs(managed.Model.Pid ?? 0, managed.ProcessTable(), held.Argv)) return held.Decision.Then?.Waiting();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"shutdown: {managed.Model.Id}: what runs in its shell could not be read ({ex.GetType().Name}); its waiting line is kept");
        }
        return held.Handed().Waiting();
    }

    /// <summary>Where the terminal's own process is now (a shell that cd'd is where it went), where /proc says.</summary>
    private static string? LiveCwd(int? pid) => ManagedProcess.ProcCwd(pid);

    /// <summary>The host's home as <c>~</c>: what a person reads a path as.</summary>
    internal static string? Tilde(string? path, string? home = null)
    {
        if (string.IsNullOrEmpty(path)) return null;
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return path;
        home = home.TrimEnd('/', '\\');
        if (path == home) return "~";
        return path.StartsWith(home + "/", StringComparison.Ordinal) || path.StartsWith(home + "\\", StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }

    public async Task<bool> MailAsync(string processId, string text, CancellationToken ct)
        => (await messages.SendFromDaemonAsync(processId, ShutdownPlanner.SenderName, text, typed: false, ct).ConfigureAwait(false)).Delivered;

    public void Emit(string type, object data) => bus.Emit(type, EventSubject.None, data, freeText: ["reason"]);

    public void NotifyClients(string method, object payload)
    {
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        // Bounded and unawaited: one wedged client must neither delay the others nor the plan. Ordered: a notice is
        // written only after the one before it, or "proceeding" can reach a window ahead of "pending".
        _ = _notices.Enqueue(() => SessionServer.NotifyAllBoundedAsync(clients(), line, SessionServer.ShutdownNotifyBound));
    }

    public Task FinalStopAsync(string reason, CancellationToken ct) => finalStop(reason);

    public void ContinueParked(LedgerDecision decision)
    {
        if (!processes.TryGetLiveProcess(decision.ProcessId, out var managed)) return;
        if (managed.HeldResume is { IsOver: false } && managed.DetectedAgent is null) return; // no agent there yet: the hold continues it
        processes.ArmFromLedger(managed, decision);
    }
}
