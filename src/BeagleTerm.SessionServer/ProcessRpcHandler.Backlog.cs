using System.Text.Json;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.Sessions;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The backlog's start (docs/design/backlog/DESIGN.md §5): an admitted item becomes an ordinary agent terminal on this
/// host (<see cref="BacklogAgents.Argv"/>) in the item's folder, else its project's checkout —
/// started unheld in one of this daemon's live session managers, as "New terminal here" starts one, so no client's
/// disconnect ends it. It is titled <c>project: title</c> (the rail and the dock lead with the project), tagged
/// <c>backlog:&lt;id&gt;</c>, and, when the item names a desktop, the windows are asked to place it there; otherwise it
/// waits in the dock's Unplaced list and the Projects lens.
///
/// <para>
/// Nothing here is special to the backlog once the terminal runs: its questions reach the user through the same
/// notices, question cards and activity states as any agent's, because it is one.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    internal const string BacklogTagPrefix = "backlog:";

    /// <summary>A terminal of this daemon exited, with its code (null: not known): the backlog finishes the item that started it.</summary>
    internal Action<string, int?>? ExitObserved { get; set; }

    /// <summary>Where it is put down whose each worktree of a thread or a resumed conversation is; null: nowhere.</summary>
    internal BeagleTerm.SessionServer.Lifetimes.LifetimeKeeper? Lifetimes { get; set; }

    /// <summary>Whether a terminal or chat runs here; null when this server does not have it.</summary>
    internal bool? Runs(string processId) =>
        _processIndex.TryGetValue(processId, out var managed) ? managed.Model.State != ProcessModelState.Exited : null;

    /// <summary>This server has begun to end: a program that ends now may have been taken down with it.</summary>
    internal Func<bool> ServerStopping { get; set; } = () => false;

    /// <summary>Test seam: the spawn itself.</summary>
    internal Func<string, string[], string, IReadOnlyDictionary<string, string>?, CancellationToken, Task<ManagedProcess>>? SpawnBacklogOverride { get; set; }

    /// <summary>A live terminal's activity to show, in the shared vocabulary; null when gone or unknown.</summary>
    internal string? ActivityStateOf(string processId)
    {
        if (!TryGetLiveProcess(processId, out var p)) return null;
        try { return ActivityWord(Shown(processId, p.CurrentActivity(ActivityClock.GetUtcNow().UtcDateTime)?.State, null).State); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Why a live terminal is where it is, in <see cref="ActivityWhy"/>'s words: the same answer its tile, the dock and
    /// the project view get. Null when it is gone or there is nothing to say.
    /// </summary>
    internal ActivityWhy.Why? BacklogWhyOf(string processId)
    {
        if (!TryGetLiveProcess(processId, out var p)) return null;
        try
        {
            var now = ActivityClock.GetUtcNow().UtcDateTime;
            var verdict = p.CurrentActivity(now);
            return Shown(processId, verdict?.State, WhyOf(p, verdict, p.QuietOf(verdict, now), now)).Why;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Where each agent running in a terminal or a <c>/claude</c> chat works now: its folder, else the one it was started
    /// in. A read-only terminal runs nothing, and an agent whose folder the host cannot say is left out.
    /// </summary>
    internal IEnumerable<string> AgentFolders()
    {
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        foreach (var managed in LiveProcesses())
        {
            if (managed.IsReadOnly) continue;
            _ = managed.CurrentActivity(now); // what looks for an agent under a shell
            if (managed.DetectedAgent is not null && (CurrentCwdOf(managed) ?? managed.LaunchCwd) is { Length: > 0 } folder)
                yield return folder;
        }
    }

    private static string? ActivityWord(string? state) => state switch
    {
        ActivityClassifier.NeedsInput => "needs-input",
        ActivityClassifier.Working => "working",
        ActivityClassifier.Idle => "ready",
        _ => null,
    };

    /// <summary>
    /// What is known about an agent's rest, for the backlog's slot rule: its state and whose word that is, its own Stop
    /// account, and what still runs under it. Its open questions are the notice and surface stores', added by the caller.
    /// Null when the terminal is gone.
    /// </summary>
    internal Backlog.BacklogAgentFacts? BacklogFactsOf(string processId)
    {
        if (!TryGetLiveProcess(processId, out var p))
        {
            _hostUse.Forget(processId);
            OnlyWaits.Forget(processId);
            return null;
        }
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        var verdict = p.CurrentActivity(now);
        var (stop, subtasks, subagents) = p.RestAccount;
        // An agent that said its turn is over and is read off its screen again (agy redraws it) has not begun another: it says so.
        if (stop is not null && verdict is { InBackground: false, State: not ActivityClassifier.NeedsInput }
            && !ActivityClassifier.IsOwnWord(verdict) && !ActivityClassifier.HasPromptRules(p.DetectedAgent))
            verdict = new ActivityClassifier.Verdict(ActivityClassifier.Idle, Source: ActivityClassifier.OwnWordOsc, ReportedAt: stop.At);
        var behind = verdict?.Background;
        var children = LiveUnder(processId);
        var helpers = HasHelpers(verdict, subagents) || children.Any(c => IsAgentAtWork(c, now));
        var runs = behind is { Any: true } || children.Count > 0;
        // A terminal whose program has no process here (another machine's) cannot be looked at.
        var pids = children.Prepend(p).Select(t => t.Model.Pid ?? t.Connection.Pid).ToList();
        var here = pids.All(pid => pid > 0);
        string? onlyWaits = null;
        if (FreeWaitsAtOnce() && here)
        {
            var mayWait = !helpers && behind is not { Apart: > 0 }
                && (Rests(verdict) ? subtasks == 0 && verdict!.State != ActivityClassifier.NeedsInput
                    : verdict is { State: ActivityClassifier.Working } && p.RunsOnlyCommands);
            onlyWaits = OnlyWaits.WaitsFor([.. children.Prepend(p).Select((t, i) => (t.Model.Id, pids[i]))], p.ProcessTable(), mayWait,
                timer: Rests(verdict) && stop is { WakeUps: > 0 } ? "the time it set itself" : null, now);
        }
        else OnlyWaits.Forget(processId);
        DateTime? quiet = null;
        if (Rests(verdict) && (runs || verdict!.State == ActivityClassifier.NeedsInput) && !helpers)
        {
            if (here) quiet = _hostUse.QuietSince(processId, pids, now);
        }
        else _hostUse.Forget(processId);
        return new Backlog.BacklogAgentFacts(ActivityWord(verdict?.State),
            InBackground: verdict is { InBackground: true },
            OwnWord: verdict is not null && ActivityClassifier.IsOwnWord(verdict),
            TurnEnded: stop is not null,
            WakeUps: stop?.WakeUps,
            Asked: stop?.Asked,
            Subtasks: subtasks,
            Children: children.Count,
            AutoContinue: AutoContinue?.IsArmed(processId) ?? false,
            IdleSince: stop?.At,
            Behind: runs,
            Helpers: helpers,
            QuietSince: quiet,
            WaitsFor: behind?.Waits,
            Unmeasured: !_hostUse.CanTell,
            NeverSaysAsked: stop is { NeverSaysAsked: true },
            OnlyWaitsFor: onlyWaits,
            UserPromptAt: p.UserPromptAt,
            StepRefusedAt: p.StepRefusedAt);
    }

    /// <summary>What was measured of an agent at rest, for the daemon that takes its terminal over; null when nothing was.</summary>
    internal LiveUpgrade.HandedRest? DescribeRest(string processId)
    {
        var rest = new LiveUpgrade.HandedRest(_hostUse.Hand(processId), OnlyWaits.Hand(processId),
            _queuedChats.ContainsKey(processId) ? ThreadSlots?.KeepsRest(processId) : null);
        return rest is { Host: null, Waits: null, SlotKept: null } ? null : rest;
    }

    private void RestoreRest(string processId, LiveUpgrade.HandedRest? rest)
    {
        _hostUse.TakeOver(processId, rest?.Host);
        OnlyWaits.TakeOver(processId, rest?.Waits);
        if (rest?.SlotKept != true) ForgetThreadRest(processId); // what is kept of it is from before the donor had it
    }

    /// <summary>Which agents only wait for something that is not their work here.</summary>
    internal Backlog.BacklogWaitWatch OnlyWaits { get; } = new();

    /// <summary>The host's setting (<see cref="Backlog.BacklogSettings.FreeWaitsAtOnce"/>).</summary>
    internal Func<bool> FreeWaitsAtOnce { get; set; } = () => true;

    private readonly Backlog.HostUse _hostUse = new();

    /// <summary>Test seam: what the processes behind a resting agent have used of this host so far.</summary>
    internal Func<IReadOnlyList<int>, TimeSpan?>? HostCpuOverride { set => _hostUse.CpuOverride = value; }

    /// <summary>The CPU a terminal's program and all it started have used so far; null when this host can't tell. Windows forgets what ended, and so all builds.</summary>
    internal TimeSpan? CpuUsedBy(string processId) => OperatingSystem.IsLinux() && TryGetLiveProcess(processId, out var p) && (p.Model.Pid ?? p.Connection.Pid) is > 0 and var pid
        ? Capabilities.ProjectView.ProcessTreeProbe.CpuOf([pid], Capabilities.ProjectView.ProcessTreeProbe.CpuSnapshot()) : null;

    private static bool Rests(ActivityClassifier.Verdict? v) =>
        v is { State: ActivityClassifier.Idle or ActivityClassifier.NeedsInput } or { InBackground: true };

    /// <summary>Whether agents of its own work for it. A cloud session works elsewhere, and what an MCP task uses here is measured.</summary>
    private static bool HasHelpers(ActivityClassifier.Verdict? v, int subagents) =>
        subagents > 0 || v?.Background is { } b && (b.Agents > 0 || b.Subagents.Count > 0 || b.Other > b.Apart);

    /// <summary>
    /// Whether a terminal holds an agent that is not at rest, or whose own helpers are not: one works mostly on its provider's
    /// machines. One that only waits for a job is judged by what the job uses, like the agent that started it.
    /// </summary>
    private static bool IsAgentAtWork(ManagedProcess p, DateTime now)
    {
        var verdict = p.CurrentActivity(now); // what looks for an agent under a shell
        return p.DetectedAgent is not null && (!Rests(verdict) || HasHelpers(verdict, p.RestAccount.Subagents));
    }

    /// <summary>
    /// The rest of a Stop's account: how many wake-ups the agent scheduled for itself, and whether its closing message
    /// ends on a question (<see cref="Posts.TextQuestion"/>, the one rule). The end of the message goes with it, without
    /// any token of a terminal: a finished item keeps it (<see cref="BacklogItem.LastMessage"/>).
    /// </summary>
    private static (int? WakeUps, bool? Asked, string? Said) StopAccountOf(JsonElement background)
    {
        if (background.ValueKind != JsonValueKind.Object) return (null, null, null);
        int? wakeUps = background.TryGetProperty("wakeups", out var w) && w.ValueKind == JsonValueKind.Number
            && w.TryGetInt32(out var n) && n >= 0 ? n : null;
        var said = background.TryGetProperty("said", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        return (wakeUps, said is null ? null : Posts.TextQuestion.Find(said) is not null, EndOf(said));
    }

    /// <summary>The most of a closing message that is kept.</summary>
    internal const int MaxLastMessageChars = 4000;

    private static string? EndOf(string? said)
    {
        if (string.IsNullOrWhiteSpace(said)) return null;
        var text = ProcessTokens.Redact(said).Trim();
        if (text.Length <= MaxLastMessageChars) return text;
        var from = text.Length - MaxLastMessageChars + 1;
        if (char.IsLowSurrogate(text[from])) from++;
        return "…" + text[from..];
    }

    /// <summary>What a terminal shows of itself that could keep a finished agent's session open; null when it is gone.</summary>
    internal BacklogTerminalFacts? CloseFactsOf(string processId) =>
        !TryGetLiveProcess(processId, out var p) ? null
            : new(UnreadMailOf?.Invoke(p) ?? 0, p.Draft.Length > 0, p.LiveHolderId is not null, MarkOf(p), p.RestAccount.Stop?.Said,
                p.NeedsAtPrompt is { } need ? new(need.Words is { } words ? ProcessTokens.Redact(words) : null) : null);

    /// <summary>Whether the last thing a terminal's screen says is that its account's usage limit is used up.</summary>
    internal bool StandsAtLimit(string processId) => TryGetLiveProcess(processId, out var p)
        && BacklogStartScreen.Read(p.ScreenLinesUnwrapped(BacklogStartScreen.Lines)).Page == BacklogStartPage.Limit;

    private static string MarkOf(ManagedProcess p) => $"{p.Draft.UserInputSeq}.{p.Draft.OtherInputSeq}.{p.RestAccount.Stop?.At.Ticks}";

    /// <summary>
    /// Ends a finished agent's terminal as if somebody had closed it, if nobody has turned to it since <paramref name="mark"/>. Its transcript stays,
    /// and the backlog hears of the end like of any other. False: it was not ended.
    /// </summary>
    internal async Task<bool> CloseFinishedAsync(string processId, string mark)
    {
        if (!TryGetLiveProcess(processId, out var p) || CloseFactsOf(processId) is not { Unread: 0, Typing: false, Window: false, Needs: null } now || now.Mark != mark
            || HasOpenQuestion(processId)) return false;
        await p.TerminateAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>The accounts claude's agents start on: a backlog item's and a chat thread's. Null: nothing here can tell.</summary>
    internal Capabilities.AiUsage.ClaudeAgentAccounts? AgentAccounts { get; set; }

    /// <summary>The settings file of the Claude the user works with, which their agents' accounts are prepared from; a test names another.</summary>
    internal string NormalClaudeConfigFile { get; set; } = ClaudeWorktreeTrust.ConfigFile("");

    /// <summary>Whether the agent an item starts now will say when it begins: agy does by itself, claude by the hooks it is given.</summary>
    internal bool TellsBeginning(BacklogItem item) => item.Agent == BacklogAgents.Agy || AnyLocalManager is { GivesAgentPlugin: true };

    /// <summary>What is known of the beginning of an item's agent; null when its terminal is gone.</summary>
    internal BacklogBeginFacts? BacklogBeginOf(BacklogItem item)
    {
        if (item.ProcessId is not { } id || !TryGetLiveProcess(id, out var p)) return null;
        var agy = item.Agent == BacklogAgents.Agy;
        var begun = p.HasBegun(agy);
        if (begun == true) return new(true, BacklogStartScreen.Read(null));
        var screen = BacklogStartScreen.Read(p.ScreenLinesUnwrapped(BacklogStartScreen.Lines));
        if (agy) return new(begun, screen);
        var now = ActivityClock.GetUtcNow().UtcDateTime;
        var verdict = p.CurrentActivity(now);
        var atWork = verdict is { State: ActivityClassifier.Working, Busy: true };
        if (!p.HasHookReport)
        {
            // Its hooks may be off (the plugin disabled, a policy, an old version). Then its busy marker or its prompt says no more than
            // that this can't be judged; a page that is neither is one it stands at.
            var hooksOverdue = item.Begin is { } start && now - start.StartedAt >= HooksHeardBy;
            return new(atWork || verdict is { State: ActivityClassifier.Idle, Marked: true } ? null : begun, screen, Reports: !(atWork && hooksOverdue));
        }
        // Its prompt was submitted and no hook said how that ended. A used-up limit on a screen where nothing goes on is an end; a turn
        // that has gone on this long is one that began: a sign-in that is missing ends it at once.
        if (begun is null && screen.Page == BacklogStartPage.Limit) begun = atWork ? null : false;
        else if (begun is null && atWork && verdict!.ReportedAt is { } since && now - since >= TurnIsReal) begun = true;
        return new(begun, screen);
    }

    /// <summary>Claude's first hook comes with its first prompt; by now it is late.</summary>
    private static readonly TimeSpan HooksHeardBy = TimeSpan.FromSeconds(20);
    /// <summary>How long a submitted prompt is worked on before that alone is a beginning.</summary>
    private static readonly TimeSpan TurnIsReal = TimeSpan.FromMinutes(1);

    /// <summary>The project's main checkout, which its worktrees are named after; null when it is not known.</summary>
    internal Func<string, string?> CheckoutOf { get; set; } = _ => null;

    /// <summary>Whether the item works in a worktree made here: its own, or that of the branch it settles, which another agent had.</summary>
    private bool IsMadeHere(BacklogItem item, string cwd) =>
        (item is { Worktree: { } own, WorktreeState: "active" } && own.Path == cwd)
        || (item.Settles is not null && CheckoutOf(item.Project) is { } root && GitBacklogWorktrees.WorktreeHolding(Path.TrimEndingDirectorySeparator(root), cwd) == cwd);

    /// <summary>Whether a claude started on <paramref name="account"/> (null: on this server's own) is the one the user works with.</summary>
    private bool IsNormalClaude(string? account) => ClaudeWorktreeTrust.ConfigFile(account) == NormalClaudeConfigFile;

    /// <summary>
    /// Gets the account folder a claude is about to start on ready, so that it begins at its prompt. In the default folder, which the user
    /// works with, only a worktree made here is trusted. Null: go; else why not.
    /// </summary>
    private async Task<ClaudeAccountSetup.Problem?> PrepareClaudeAsync(string? account, string folder, bool own, CancellationToken ct)
    {
        var config = ClaudeWorktreeTrust.ConfigFile(account);
        if (!IsNormalClaude(account)) return await ClaudeAccountSetup.PrepareAsync(config, NormalClaudeConfigFile, folder, own, ct).ConfigureAwait(false);
        if (own) await ClaudeWorktreeTrust.TrustAsync(config, folder, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>The user's own settings of agy; a test names another.</summary>
    internal string AgySettingsFile { get; set; } = AgyAutoRules.UserSettingsFile;

    /// <summary>Whether a backlog item could be started now: a live session manager to start it in.</summary>
    internal bool CanStartBacklogItem => AnyLocalManager is not null || SpawnBacklogOverride is not null;

    /// <summary>How long until an item is tried again whose account's conversations were not there.</summary>
    private static readonly TimeSpan AccountRetry = TimeSpan.FromMinutes(5);

    /// <summary>Starts <paramref name="item"/>'s terminal in <paramref name="cwd"/>, which the backlog decided (its checkout or worktree).</summary>
    internal async Task<BacklogStartResult> StartBacklogItemAsync(BacklogItem item, string title, string cwd, CancellationToken ct)
    {
        if (!Directory.Exists(cwd))
            return BacklogStartResult.Failed("no-folder: the project has no folder on this host", final: true);
        var sm = AnyLocalManager;
        if (sm is null && SpawnBacklogOverride is null)
            return BacklogStartResult.Waiting(BacklogWaits.NoSession, BacklogService.NoSessionText);

        var resume = item.Reopened ? BacklogAgents.ResumeArgv(item) : null;
        if (item.Reopened && resume is null) return BacklogStartResult.Failed("not-resumable: its agent can't go on with its conversation", final: true);
        IDisposable? taken = null;
        if (resume is { } conversation && TakeConversation(conversation.SessionId, out taken) is { } refused) return BacklogStartResult.Failed($"in-use: {refused}", final: true);
        using var reserved = taken;
        string? account = null;
        if (resume is { } goesOn)
        {
            // Asked once it is reserved: whoever started it before is among the live ones by now.
            if (LiveOn(goesOn.SessionId) is not null) return BacklogStartResult.Failed("in-use: its conversation is open in another terminal", final: true);
            // It keeps the account it had, which the spawn looks up as well.
            if (sm?.Transcripts is { } kept) account = await ClaudeConversationAccount.OfAsync(kept, [goesOn.Command, .. goesOn.Args], ct).ConfigureAwait(false);
        }
        if (resume is null && item.Agent == BacklogAgents.Claude && AgentAccounts is { } accounts)
        {
            (account, var none) = await accounts.PickAsync(ct).ConfigureAwait(false);
            if (none is not null) return BacklogStartResult.Waiting(BacklogWaits.RunningCap, none);
        }
        var env = ClaudeConversationAccount.EnvironmentFor(account);
        var ownFolder = item is { Worktree: { } own, WorktreeState: "active" } && own.Path == cwd ? cwd : null;
        if (item.Agent == BacklogAgents.Claude && await PrepareClaudeAsync(account, cwd, IsMadeHere(item, cwd), ct).ConfigureAwait(false) is { } unready)
            return BacklogStartResult.Failed($"account-not-ready: {unready.Reason}", unready.Final);
        var (command, args) = resume is { } again ? (again.Command, again.Args) : BacklogAgents.Argv(item.Agent!, item.Prompt, item.Model, item.Effort, ownFolder,
            autoRules: item.PermissionsSkipped == true, agySettings: AgySettingsFile);
        ManagedProcess managed;
        int? pane = null;
        try
        {
            if (SpawnBacklogOverride is { } fake) managed = await fake(command, args, cwd, env, ct).ConfigureAwait(false);
            else
            {
                var number = _panes.Allocate();
                managed = await sm!.SpawnProcessAsync(command, args, 120, 32, OnProcessExited, ct, usePty: true, cwdOverride: cwd, extraEnv: env,
                    tmuxPane: PaneRegistry.PaneId(number), processId: item.ProcessId, owner: LifetimeOwner.Item(item.Id)).ConfigureAwait(false);
                pane = number;
            }
        }
        catch (AgentStandInMissingException ex)
        {
            return BacklogStartResult.Failed($"{ex.Reason}: {ex.Message}", final: true);
        }
        catch (ProgramBlockedException ex)
        {
            return BacklogStartResult.Failed($"agent-blocked: {ex.Message}", final: true);
        }
        catch (WorkingFolderMissingException ex)
        {
            return BacklogStartResult.Failed($"{ex.Reason}: {ex.Message}", final: true);
        }
        catch (ClaudeAccountNotMountedException ex)
        {
            // Nothing is wrong with the item, and others may have another account: no try is spent, and it goes once the folder is back.
            return new BacklogStartResult(null, $"{ex.Reason}: {ex.Message}", RetryIn: AccountRetry);
        }
        catch (ExecutableNotFoundException)
        {
            return BacklogStartResult.Failed($"agent-not-found: {item.Agent} is not installed on this host", final: true);
        }
        catch (AggregateException ex)
        {
            // SpawnProcessAsync could neither publish the terminal nor end its program: another start could be a second agent.
            ServerLog.Log($"backlog: spawn of {item.Id} failed, and its program could not be ended ({ex.GetType().Name}: {ex.Message})");
            return BacklogStartResult.Unsure("start-unsure: the agent may have been started, but its terminal can't be reached");
        }
        catch (PtyHost.PtyHostSpawnUnsureException ex)
        {
            ServerLog.Log($"backlog: spawn of {item.Id}: the PTY host was asked and did not answer ({ex.InnerException?.GetType().Name})");
            return BacklogStartResult.Unsure("start-unsure: the agent may have been started, but its terminal can't be reached");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog: spawn of {item.Id} failed ({ex.GetType().Name})");
            return BacklogStartResult.Failed($"spawn-failed: {ex.GetType().Name}");
        }
        // The agent is at work from here on, so the start is one whatever fails below, and its terminal is found before anything can.
        managed.LaunchCwd = cwd;
        _processIndex.TryAdd(managed.Id, managed);
        Step("pane", () => { if (pane is { } number) _panes.Bind(managed.Id, number, window: number, title: title, cwd: cwd); });
        Step("tags", () => SetInitialTags(managed, [BacklogTagPrefix + item.Id]));
        Step("events", () => WireIndexed(managed));
        Step("operation", () => _operations?.Begin("process", managed.Id, managed.Model.SessionManagerId, command, cwd));
        Step("repository", () => ReadRepo(cwd));
        ServerLog.Log($"backlog: process.spawn id={managed.Id} sm={managed.Model.SessionManagerId} agent={item.Agent} cwd={cwd}");
        Step("output", () => managed.AttachAndStartReading(null));
        Step("activity", NudgeActivity);

        if (item.Desktop is { } desktop)
        {
            Step("place request", () => NotifyWindows?.Invoke("desktop.placeRequested", new
            {
                process = managed.Id,
                desktop,
                sessionManagerId = managed.Model.SessionManagerId,
                command,
                // The prompt is the user's text, not a secret, but it is long: the window shows the title.
                args = Array.Empty<string>(),
                title,
            }));
        }
        return BacklogStartResult.Started(managed.Id);

        void Step(string what, Action act)
        {
            try { act(); }
            catch (Exception ex) { ServerLog.Log($"backlog: {what} of {managed.Id} failed ({ex.GetType().Name}: {ex.Message})"); }
        }
    }
}
