using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.Proof;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// <c>backlog.*</c> — this host's queue of agent sessions (docs/design/backlog/DESIGN.md §6). Every client passes facts —
/// a project reference, a prompt, which agent CLI, a priority — and the daemon decides: which project that is, where
/// the terminal starts, the argv, the order and when it is admitted.
///
/// <list type="bullet">
/// <item><c>backlog.add {project?, cwd?, agent?, model?, effort?, prompt?, title?, priority?, estimate?, desktop?, source?, baseBranch?, held?, unassignedHost?, projectName?, files?: [{uploadId}], planNow?, notifyOnPlan?, proof?}</c> (<c>held</c>: entered, and held back; no <c>agent</c>: the backlog picks one at the start;
/// <c>baseBranch</c>: the branch its work starts from and ends on, else its project's, else the repository's default;
/// <c>unassignedHost</c>: it waits here, unplanned, until a host takes it, and its project may be one of another host, by its key and <c>projectName</c>;
/// <c>planNow</c>: planned next, as with <c>backlog.planNow</c>, once it is neither held back nor without a host; <c>notifyOnPlan</c>: the user gets a notice when that ended;
/// <c>proof</c>: what proof this one is to bring, as <c>video=never,report=always</c>, else what its project wants;
/// <c>files</c>: uploads begun for <see cref="BacklogFiles.UploadKey"/>, which <c>backlog.files {id}</c> then tells of) → <c>{item}</c>.</item>
/// <item><c>backlog.list {project?, subscribe?, window?}</c> → <c>{items, paused, maxRunning, limitSet, running, capacity, …}</c>;
/// a subscriber then hears <c>backlog.changed {item}</c>, <c>backlog.removed {id}</c> and <c>backlog.state</c>.</item>
/// <item><c>backlog.graph {project?}</c> → every task with its state, kind, place, and what it waits for (<see cref="BacklogTaskGraph"/>);</item>
/// <item><c>backlog.plan {project?, move?: {id, beforeId? | position?, priority?}}</c> → when each item is likely to start and
/// end, and with a move what it would make earlier and later; changes nothing (DESIGN.md §9.1).</item>
/// <item><c>backlog.fit {project, agent?}</c> → how well this host could take one more agent for it (<see cref="BacklogFit"/>); no <c>agent</c>: any that is installed.</item>
/// <item><c>backlog.unassigned {}</c> → <c>{items: [{id, project, agent}]}</c>: those no host was chosen for, first the one to give away first. <c>backlog.takeHere {id}</c>: this host takes one → <c>{item}</c>.</item>
/// <item><c>backlog.remove {id, ifHeld?, move?}</c> (<c>ifHeld</c>: only one that is still held back; <c>move</c>: only while it is held for that move), <c>backlog.reorder {id, beforeId? | position?, priority? | priority, rank, from, order?}</c> → <c>{item, undo}</c>,
/// <c>backlog.update {id, priority?, title?, prompt?, agent?, model?, effort?}</c> (<c>agent: null</c>: the backlog picks one; another agent drops the model and the effort), <c>backlog.retry {id}</c>,
/// <c>backlog.clear {project?}</c> (forgets ended items: "Clear finished").</item>
/// <item><c>backlog.choseHost {host}</c>: the host the user last added to from a window here (<see cref="BacklogChoices"/>);
/// <c>choices</c> in <c>backlog.list</c> and <c>backlog.state</c> says it, and each project's last agent and priority.</item>
/// <item><c>backlog.pause {project?}</c> / <c>backlog.resume {project?}</c>: global without a project.</item>
/// <item><c>backlog.limit {most}</c> → <c>{maxRunning}</c>: the most agents at once, kept in <c>backlog.kdl</c>; fewer ends none that runs.</item>
/// <item><c>backlog.setPlan {id, revision, plan}</c>, <c>backlog.releaseFiles {id, paths}</c> (a started item lets go of files of its plan that it will not change; its own agent or a window says so, and a file with open changes is refused), <c>backlog.planNow {id}</c>,
/// <c>backlog.start {id, revision}</c> (a ready item goes first; from a window also over the running limit), <c>backlog.hold {id, held, move?}</c> (back to Entered until it may go on; with <c>move</c>, the name a window gave to a move to another host, held for it and put back as it was), <c>backlog.finish {id, landed}</c> (its work is on main; or it was not solved, which may be said while it runs too), <c>backlog.stayOpen {id, minutes}</c> (its terminal does not close by itself for so long, or until its next turn; 0 takes that back), <c>backlog.reopen {id}</c> (a finished one goes on in the conversation and the folder it had; <c>canReopen</c> on the item says whether it can) → <c>{item}</c>;
/// <c>backlog.planSettings {onItsOwn?, project?, shared?: [{path, merge}], baseBranch?}</c> (an empty <c>baseBranch</c>: the repository's default again) → <c>{plans, baseBranch}</c>, which only reads without changes, and then also names documents to share, as <c>plans.proposedShared</c> (docs/design/backlog/READY.md).</item>
/// <item><c>backlog.sources {}</c> → <c>{sources, kinds}</c>; <c>backlog.addSource {project, kind, settings, agent?}</c> →
/// <c>{source}</c>, with <c>model?, effort?, rules?: [{tag, agent, model?, effort?}], skipPermissions?</c> (true unless said; once false, true only from
/// the user's window, and so is removing the source); <c>backlog.updateSource {id, …}</c> changes those of them it names, null for the default, for what is imported from then
/// on → <c>{source}</c>; <c>backlog.removeSource {id}</c> → <c>{id, removed, dropped}</c> (DESIGN.md §8). A subscriber hears
/// <c>backlog.sources {sources}</c> when they or their status change.</item>
/// </list>
///
/// Anyone the daemon accepts may use every method: an agent queueing work for later and pausing a project are both
/// the point, and none of them stops or reads a running terminal.
/// </summary>
internal sealed partial class BacklogRpcHandler : RpcHandlerBase
{
    internal const int MaxPromptChars = 16000;
    internal const int MaxKeyChars = 4200;
    internal const int MaxProjectNameChars = 256;
    private const string AgentText = "The agent must be claude or agy";
    internal const int MaxPathChars = 4096;
    internal const int MaxIdChars = 64;
    internal const int MaxSourceKindChars = 32;
    internal const int MaxSourceRefChars = 256;
    internal const int MaxUrlChars = 2048;
    internal const int MaxDesktopChars = 256;

    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();
    private readonly ProjectRegistry _projects;

    internal BacklogService Service { get; }

    /// <summary>What the user last chose when adding from a window; in memory unless the daemon gives it a file.</summary>
    internal BacklogChoices Choices { get; init; } = new(null);

    /// <summary>Asks the user what a plan asks; null: nobody is asked here (tests).</summary>
    internal BacklogPlanQuestions? Questions { get; init; }

    /// <summary>Tells the user that planning ended; null: nobody is told here (tests).</summary>
    internal BacklogPlanNotices? PlanNotices { get; init; }

    /// <summary>Tells the user of an agent that has not begun; null: nobody is told here (tests).</summary>
    internal BacklogBeginNotices? BeginNotices { get; init; }

    /// <summary>What finished items show for themselves; null: nobody is asked for proof here (tests).</summary>
    internal Proof.ProofService? Proof { get; init; }

    /// <summary>The configured sources and their adapters; null on a daemon wired without them (tests).</summary>
    internal BacklogSources? Sources { get; }

    /// <summary>The repository a directory is in (the daemon's shared cache when wired). Never throws.</summary>
    internal Func<string?, RepoIdentity> ResolveRepo { get; set; } = cwd =>
    {
        try { return RepoIdentityResolver.Resolve(cwd); }
        catch (Exception) { return RepoIdentity.Failed; }
    };

    /// <summary>Records that something was opened in a directory (so a project first named by a path is known).</summary>
    internal Action<string?, RepoIdentity>? Opened { get; set; }

    public BacklogRpcHandler(BacklogService service, ProjectRegistry projects, BacklogSources? sources = null)
    {
        Service = service;
        Sources = sources;
        _projects = projects;
        if (sources is not null) sources.Changed = () => Announcements.Say(BroadcastSources);
        // As it stands when it is said: another thread may have changed or removed it since.
        Service.Changed = i =>
        {
            Questions?.Sync(i.Id);
            PlanNotices?.Sync(i.Id);
            Announcements.Say(() =>
            {
                if (Service.Store.Get(i.Id) is { } now) Broadcast("backlog.changed", new { item = Wire(now) });
            });
        };
        Service.Removed = id =>
        {
            Questions?.Sync(id);
            Announcements.Say(() =>
            {
                if (Service.Store.Get(id) is null) Broadcast("backlog.removed", new { id });
            });
        };
        Service.Looked = () =>
        {
            Questions?.SyncAll();
            PlanNotices?.SyncAll();
            BeginNotices?.SyncAll();
            Proof?.Look(Service.List());
        };
        Service.StateChanged = () => Announcements.Say(() => Broadcast("backlog.state", StateWire()));
        On("backlog.add", HandleAdd);
        On("backlog.list", HandleList);
        On("backlog.plan", HandlePlan);
        On("backlog.graph", HandleGraph);
        On("backlog.fit", HandleFit);
        On("backlog.files", HandleFiles);
        On("backlog.unassigned", HandleUnassigned);
        On("backlog.takeHere", HandleTakeHere);
        On("backlog.remove", HandleRemove);
        On("backlog.reorder", HandleReorder);
        On("backlog.update", HandleUpdate);
        On("backlog.pause", (c, r, ct) => HandlePause(c, r, true, ct));
        On("backlog.resume", (c, r, ct) => HandlePause(c, r, false, ct));
        On("backlog.limit", HandleLimit);
        On("backlog.retry", HandleRetry);
        On("backlog.clear", HandleClear);
        On("backlog.setPlan", HandleSetPlan);
        On("backlog.releaseFiles", HandleReleaseFiles);
        On("backlog.planNow", HandlePlanNow);
        On("backlog.start", HandleStart);
        On("backlog.hold", HandleHold);
        On("backlog.finish", HandleFinish);
        On("backlog.stayOpen", HandleStayOpen);
        On("backlog.reopen", HandleReopen);
        On("backlog.planSettings", HandlePlanSettings);
        On("backlog.choseHost", HandleChoseHost);
        On("backlog.branches", HandleBranches);
        On("backlog.mergeBranch", HandleMergeBranch);
        On("backlog.settleBranches", HandleSettleBranches);
        On("backlog.dropBranch", HandleDropBranch);
        On("backlog.sources", HandleSources);
        On("backlog.addSource", HandleAddSource);
        On("backlog.updateSource", HandleUpdateSource);
        On("backlog.removeSource", HandleRemoveSource);

        // A daemon taking another's terminals answers once it has them: until then it knows the queue only as it was.
        void On(string method, Func<ServerClient, JsonRpcRequest, CancellationToken, Task> handle) =>
            Register(method, RpcWork.Plumbing, async (c, r, ct) =>
            {
                await Service.ServingAsync(ct).ConfigureAwait(false);
                await handle(c, r, ct).ConfigureAwait(false);
            });
    }

    private string? _lastSourcesLine;

    /// <summary>Tells subscribers the sources changed, once per actual change (a pull that changed nothing says nothing).</summary>
    private void BroadcastSources()
    {
        if (_subscribers.IsEmpty)
        {
            _lastSourcesLine = null; // nobody heard this change: whoever comes next has not heard the last line said
            return;
        }
        var line = JsonRpcProtocol.SerializeNotification("backlog.sources", new { sources = SourcesWire() });
        if (Interlocked.Exchange(ref _lastSourcesLine, line) == line) return;
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    internal void CleanupClient(string clientId) => _subscribers.TryRemove(clientId, out _);

    internal int SubscriberCountForTest => _subscribers.Count;

    internal Announcements Announcements { get; } = new("backlog");

    private void Broadcast(string method, object payload)
    {
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    // ---- the wire --------------------------------------------------------------------------------------------

    internal object Wire(BacklogItem i)
    {
        var (wait, text) = Service.WaitOf(i);
        var slot = Service.SlotOf(i);
        return new
        {
            id = i.Id,
            planning = ReadyWire(i),
            project = i.Project,
            projectName = i.ProjectName,
            // Null: none was chosen, and the backlog picks one at the start.
            agent = i.Agent,
            unassignedHost = i.UnassignedHost,
            // For a move to another host. `planning.asked` can't say it: a host that plans nothing has no `planning`.
            planNow = i.PlanAskedAt is not null ? true : (bool?)null,
            notifyOnPlan = i.NotifyOnPlan ? true : (bool?)null,
            proof = i.Proof,
            model = i.Model,
            effort = i.Effort,
            // Only for an item that is to ask before risky commands only: whether its last start did, in words to show. One that
            // started without a word on it asks, whatever would be so now.
            permissions = i.PermissionsSkipped is not null || i.IsWaiting && Service.MaySkipPermissions(i) ? new { skipped = i.PermissionsSkipped, text = PermissionsText(i.PermissionsSkipped) } : null,
            // Told to ask, for a move to another host. `permissions` can't say it: a host from before 2026-12-29 has none where nobody chose.
            asksPermissions = i.AsksPermissions ? true : (bool?)null,
            prompt = i.Prompt,
            title = i.Title,
            files = i.Files?.Select(FileWire).ToArray(),
            // What the user answered to earlier agents of it, which had ended: its next agent is told.
            answers = i.UserAnswers?.Select(a => new { postId = a.PostId, text = a.Text, at = a.At }).ToArray(),
            cwd = i.Cwd,
            // Said of the item itself. Where it says none, its project's holds (backlog.planSettings).
            baseBranch = NotEmpty(i.BaseBranch),
            priority = i.Priority,
            rank = i.Rank,
            estimate = i.Estimate is { } e ? new { cores = e.Cores, memMb = e.MemMb } : null,
            desktop = i.Desktop,
            source = i.Source is { } s ? new { kind = s.Kind, @ref = s.Ref, url = s.Url, sourceId = s.SourceId } : null,
            // It settles all that is left over in its project, and is not held by it.
            settlesBranches = i.SettlesBranches,
            // The lease in its source; the grant is the agent's, never the wire's.
            lease = i.Lease is { } l ? new { state = l.State, holder = l.Holder, expiresAt = l.ExpiresAt, renewedAt = l.RenewedAt, note = l.Note } : null,
            state = i.State,
            reason = i.Reason,
            waitingFor = wait,
            waitingText = text,
            processId = i.State == BacklogStates.Starting ? null : i.ProcessId, // there may be no terminal yet
            activity = i.State == BacklogStates.Running && i.ProcessId is { } pid ? Service.ActivityOf(pid) : null,
            // What its terminal is asking, and since when, in the words every other surface shows (ActivityWhy).
            why = i.State == BacklogStates.Running && i.ProcessId is { } asked ? Service.WhyOf(asked)?.Wire(DateTime.UtcNow) : null,
            // A running item whose agent is not working: whether it still counts towards the running cap, whether it
            // is done, since when it is idle, and the words to show (DESIGN.md §5.2). Null while it works.
            slot = slot is null ? null : new { held = !slot.Free, finished = slot.Finished, idleSince = slot.Since, text = slot.Text },
            // Its agent runs and has done nothing yet: what its screen waits for, and since when it does. Null for every other.
            notBegun = i.NotBegun is { } begin ? new { since = begin.StartedAt, text = begin.Screen!.Text } : null,
            // What becomes of the session of one that is finished, in words to show: what keeps it open, or that it closed itself (§5.4).
            close = i.Close is { } c ? new { step = Camel(c.Step.ToString()), reason = c.Keeps is { } k ? Camel(k.By.ToString()) : null, text = c.Text, at = c.At } : null,
            // Its agent ended and gave no closing word: words to show. Its task is not done, and not given back either. Null: nothing is missing.
            unclosed = Service.UnclosedText(i),
            stayOpenUntil = i.StayOpen?.Until,
            canReopen = BacklogService.CanReopen(i) ? true : (bool?)null,
            lastMessage = i.LastMessage,
            attempts = i.Attempts,
            createdAt = i.CreatedAt,
            startedAt = i.StartedAt,
            endedAt = i.EndedAt,
            exitCode = i.ExitCode,
            // Said by its agent or the user: its task is not done, whatever the exit code.
            unsolved = i.Unsolved,
            ranIn = i.RanIn,
            worktree = i.Worktree is { } w ? new { path = w.Path, branch = w.Branch, state = i.WorktreeState, baseBranch = w.BaseBranch } : null,
            // Of its earlier starts, kept because they may hold work.
            keptWorktrees = i.KeptWorktrees?.Select(k => new { path = k.Worktree.Path, branch = k.Worktree.Branch, state = k.State }).ToArray(),
            host = Service.Host,
        };
    }

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static string PermissionsText(bool? skipped) => skipped switch
    {
        true when OperatingSystem.IsWindows() => "Antigravity works in its own Auto mode, which decides what it asks, in a worktree of its own",
        true => "Antigravity asks only before risky commands, in a worktree of its own",
        false => "Antigravity asks for permission each time: it has no worktree of its own, or its rules could not be set there",
        null => "Antigravity will ask only before risky commands if it can have a worktree of its own",
    };

    /// <summary>What each agent can be started with, so that no client keeps a list of its own.</summary>
    private static readonly object[] AgentsWire = [.. BacklogAgents.All.Select(a => (object)new
    {
        agent = a, models = BacklogAgents.ModelsOf(a), efforts = BacklogAgents.EffortsOf(a), effortInModel = a == BacklogAgents.Agy,
    })];

    internal object PausedWire()
    {
        var p = Service.Pause;
        return new { global = p.Global, projects = p.Projects.OrderBy(x => x, StringComparer.Ordinal).ToArray() };
    }

    internal object StateWire()
    {
        var (provider, state, text) = Service.CapacityNow();
        return new
        {
            paused = PausedWire(),
            maxRunning = Service.MaxRunning,
            limitSet = Service.IsLimitSet,
            settingsProblem = Service.SettingsFile?.Problem ?? "", // "" too: a client takes what is left out as unchanged
            running = Service.RunningCount,
            threads = Service.ThreadCount,
            finishedWaiting = Service.FinishedWaitingCount,
            capacity = new { provider, state, text },
            plans = PlansWire(null),
            branches = BranchCountsWire(),
            fetchTroubles = FetchTroublesWire(),
            choices = ChoicesWire(),
        };
    }

    private object[] FetchTroublesWire() => [.. Service.FetchTroubles.Select(t => (object)new
    {
        project = t.Project, branch = t.Trouble.Branch, since = t.Trouble.Since.ToUnixTimeMilliseconds(), failures = t.Trouble.Failures, nextAt = t.Trouble.NextAt.ToUnixTimeMilliseconds(),
    })];

    private object ChoicesWire()
    {
        var host = Choices.Host;
        return new
        {
            projects = Choices.Projects.Select(c => new { project = c.Project, agent = c.Agent, priority = c.Priority, at = c.At }).ToArray(),
            host = host is null ? null : new { host = host.Host, at = host.At },
        };
    }

    /// <summary>What the Add form opens with next time: the user added to that host's backlog from a window of this computer.</summary>
    private async Task HandleChoseHost(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (!client.IsWindow)
        {
            await RefuseAsync(client, request, "Only the user's window can do that", "window-only", ct);
            return;
        }
        if (Clean(request.GetStringParam("host"), BacklogChoices.MaxHostChars) is not { } host || host.Any(char.IsControl))
        {
            await RefuseAsync(client, request, "A host is required", "bad-request", ct);
            return;
        }
        await Choices.ChoseHostAsync(host);
        Broadcast("backlog.state", StateWire());
        await client.ReplyAsync(request, new { host }, ct);
    }

    // ---- handlers --------------------------------------------------------------------------------------------

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct,
        object? extra = null) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, extra ?? new { reason }, ct);

    private static string? Clean(string? s, int max) => s is { Length: > 0 } && s.Length <= max && !s.Contains('\0') ? s : null;

    private async Task HandleAdd(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        // The prompt is optional: without one the agent opens at its own prompt, waiting for the user (a phone's
        // "Start agent" with no task). Its title is then the default one (BacklogService.TitleFrom).
        var prompt = request.GetStringParam("prompt") ?? "";
        if (prompt.Length > MaxPromptChars || prompt.Contains('\0'))
        {
            await RefuseAsync(client, request, $"A prompt is at most {MaxPromptChars} characters", "bad-request", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(prompt)) prompt = "";
        if (AnswerFiles.Parse(request.GetParam("files")) is not { } uploads)
        {
            await RefuseAsync(client, request, "files is a list of {uploadId}", "bad-request", ct);
            return;
        }
        var agent = NotEmpty(request.GetStringParam("agent"));
        if (agent is not null && !BacklogAgents.IsValid(agent))
        {
            await RefuseAsync(client, request, AgentText, "bad-agent", ct);
            return;
        }
        var (model, effort) = (NotEmpty(request.GetStringParam("model")), NotEmpty(request.GetStringParam("effort")));
        if (BacklogAgents.Problem(agent, model, effort) is { } wrong)
        {
            await RefuseAsync(client, request, wrong, "bad-model", ct);
            return;
        }
        if (BacklogPriority.Named(request.GetStringParam("priority") ?? BacklogPriority.Normal) is not { } priority)
        {
            await RefuseAsync(client, request, PriorityText, "bad-request", ct);
            return;
        }
        var title = request.GetStringParam("title");
        if (title is not null && (title.Length > BacklogNames.MaxTitleChars || title.Any(char.IsControl)))
        {
            await RefuseAsync(client, request, $"A title is at most {BacklogNames.MaxTitleChars} characters on one line", "bad-request", ct);
            return;
        }
        var cwd = request.GetStringParam("cwd");
        if (cwd is not null && (Clean(cwd, MaxPathChars) is null || !Path.IsPathRooted(cwd) || !Directory.Exists(cwd)))
        {
            await RefuseAsync(client, request, "The folder does not exist on this host", "bad-cwd", ct);
            return;
        }
        var (readable, baseBranch) = await BaseBranchAsync(client, request, ct);
        if (!readable) return;
        var proof = NotEmpty(request.GetStringParam("proof"));
        try { proof = proof is null ? null : NotEmpty(ProofSettings.WishText(ProofSettings.ParseWishes(proof))); }
        catch (FormatException ex)
        {
            // The words of ParseWishes, written for who asked.
            await RefuseAsync(client, request, ex.Message, "bad-request", ct);
            return;
        }
        var desktop = request.GetStringParam("desktop");
        if (desktop is not null && (desktop.Length > MaxDesktopChars || desktop.Any(char.IsControl)))
        {
            await RefuseAsync(client, request, "A desktop reference is at most 256 characters", "bad-request", ct);
            return;
        }
        if (!TryReadEstimate(request, out var estimate) || !TryReadSource(request, out var source))
        {
            await RefuseAsync(client, request, "The estimate or the source is malformed", "bad-request", ct);
            return;
        }

        var reference = request.GetStringParam("project");
        if (reference is { Length: > MaxKeyChars } || (reference is null && cwd is null))
        {
            await RefuseAsync(client, request, "Name the project, or give the folder to work in", "bad-request", ct);
            return;
        }
        var unassignedHost = request.GetParam("unassignedHost") is { ValueKind: JsonValueKind.True };
        if (unassignedHost && (cwd is not null || reference is null || request.GetParam("settlesBranches") is { ValueKind: JsonValueKind.True }))
        {
            await RefuseAsync(client, request, "Work that names a folder or settles branches belongs to one host. Choose that host", "bad-request", ct);
            return;
        }
        var (entry, ambiguous) = ResolveProject(reference ?? cwd!);
        var (key, name) = (entry?.Key, entry?.Name);
        // One that only another host has: it goes by its key, and nothing here is looked up by the name.
        if (entry is null && ambiguous.Count == 0 && unassignedHost && !reference!.Any(char.IsControl)
            && Clean(request.GetStringParam("projectName"), MaxProjectNameChars) is { } told && !told.Any(char.IsControl)) (key, name) = (reference, told);
        if (key is null || name is null)
        {
            if (ambiguous.Count > 0)
                await RefuseAsync(client, request, "More than one project has that name; give its key or a path", "ambiguous-project", ct,
                    new { reason = "ambiguous-project", candidates = ambiguous.Select(a => new { key = a.Key, name = a.Name }).ToArray() });
            else
                await RefuseAsync(client, request, "No such project on this host", "unknown-project", ct);
            return;
        }

        var held = request.GetParam("held") is { ValueKind: JsonValueKind.True };
        // From another host: nobody chose its agent and priority for the next item here, and an agent's hold stays an agent's.
        var moved = request.GetParam("moved") is { ValueKind: JsonValueKind.True };
        if (held && !moved && !Service.PlansFirst)
        {
            await RefuseAsync(client, request, "This host starts items without a plan, so it can't hold one back. Pause the project first instead", "unsupported", ct);
            return;
        }
        var planNow = request.GetParam("planNow") is { ValueKind: JsonValueKind.True };
        // Held back or without a host, it may still go to one that plans.
        if (planNow && !held && !unassignedHost && (!Service.PlansFirst || Service.PlanWriter is null))
        {
            await RefuseAsync(client, request, NoPlannerText, "no-planner", ct);
            return;
        }
        client.TryDeclareWindow(request);
        // A move takes along that the item was told to ask.
        var asks = request.GetParam("skipPermissions") is { ValueKind: JsonValueKind.False };
        var agentsHold = moved && request.GetParam("heldByUser") is { ValueKind: JsonValueKind.False };
        // What the user answered where the item was before. Nobody else speaks for them.
        IReadOnlyList<PlanReply>? answers = null;
        if (request.GetParam("answers") is { ValueKind: not JsonValueKind.Null } given)
        {
            if (!client.IsWindow || Pairs(given, "question", "answer", BacklogService.MaxAnswers, BacklogService.MaxAnswerText) is not { } pairs)
            {
                await RefuseAsync(client, request, "Only the window passes on what the user answered, each with its question", "bad-request", ct);
                return;
            }
            answers = [.. pairs.Select(p => new PlanReply(p.First, p.Second))];
        }
        var settles = request.GetParam("settlesBranches") is { ValueKind: JsonValueKind.True };
        if (settles)
        {
            if (!await HasLeftoversAsync(client, request, key, ct)) return;
            if (prompt.Length == 0) (prompt, title) = (BacklogService.SettleAllPrompt, title ?? BacklogService.SettleAllTitle);
        }
        var (attached, refusal) = Attach(uploads);
        if (attached is null)
        {
            await RefuseAsync(client, request, refusal!, AnswerFiles.GoneReason, ct);
            return;
        }
        // Not added, for whatever reason: the files are the draft's again.
        using var _ = attached;
        var (outcome, item) = Service.Add(new BacklogService.AddRequest(key, name, agent, prompt, title, cwd, priority, estimate, desktop,
            source ?? new BacklogSource("client", null, null), held, client.IsWindow && !agentsHold, answers,
            moved ? Clean(request.GetStringParam("move"), MaxIdChars) : null, model, effort, asks,
            client.IsWindow ? BacklogItem.ByWindow : CallerIdentity.Of(client, request).ProcessId ?? BacklogItem.ByProgram, settles, UnassignedHost: unassignedHost,
            Id: attached.ItemId, Files: attached.Files, PlanNow: planNow, NotifyOnPlan: request.GetParam("notifyOnPlan") is { ValueKind: JsonValueKind.True },
            BaseBranch: NotEmpty(baseBranch), Proof: proof));
        if (outcome == BacklogService.Outcome.Done) attached.Keep();
        if (outcome == BacklogService.Outcome.Duplicate)
        {
            await RefuseSecondSettlerAsync(client, request, item!, ct);
            return;
        }
        if (outcome == BacklogService.Outcome.NotSaved)
        {
            await RefuseOutcomeAsync(client, request, outcome, ct);
            return;
        }
        if (item is null)
        {
            await RefuseAsync(client, request, $"The backlog holds at most {BacklogService.MaxQueued} waiting items. Remove some, or let some run first", "too-many", ct);
            return;
        }
        ServerLog.Log($"backlog: queued {item.Id} ({item.Agent ?? "any agent"}{(item.UnassignedHost ? ", any host" : "")}, {item.Priority}) in {item.ProjectName} from {item.Source?.Kind}");
        // What an agent queues is not the user's choice, whatever it says the item came from.
        if (client.IsWindow && !moved)
        {
            await Choices.ChoseAsync(item.Project, item.Agent, item.Priority);
            Broadcast("backlog.state", StateWire());
        }
        await client.ReplyAsync(request, new { item = Wire(item) }, ct);
    }

    /// <summary>A key, a name, or a path in a checkout; a path this host has not recorded yet is recorded (it is being opened).</summary>
    private (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous) ResolveProject(string reference)
    {
        var (entry, ambiguous) = _projects.FindNow(reference, ResolveRepo, Open);
        if (entry is not null) entry = _projects.Use(entry.Key);
        if (entry is not null || ambiguous.Count > 0 || !Path.IsPathRooted(reference) || !Directory.Exists(reference))
            return (entry, ambiguous);
        var identity = ResolveRepo(reference);
        if (ProjectRegistry.KeyOf(identity, reference) is not { } key) return (null, []);
        if (_projects.Get(key) is null) Open(reference, identity);
        return (_projects.Use(key), []);

        void Open(string folder, RepoIdentity repo)
        {
            if (Opened is { } opened) opened(folder, repo);
            else _projects.Record(folder, repo, opened: true);
        }
    }

    private static bool TryReadEstimate(JsonRpcRequest request, out BacklogEstimate? estimate)
    {
        estimate = null;
        if (request.GetParam("estimate") is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        if (el.ValueKind != JsonValueKind.Object) return false;
        double? cores = null;
        long? mem = null;
        if (el.TryGetProperty("cores", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (!c.TryGetDouble(out var v) || v <= 0 || v > 1024) return false;
            cores = v;
        }
        if (el.TryGetProperty("memMb", out var m) && m.ValueKind != JsonValueKind.Null)
        {
            if (!m.TryGetInt64(out var v) || v <= 0 || v > 16L * 1024 * 1024) return false;
            mem = v;
        }
        estimate = cores is null && mem is null ? null : new BacklogEstimate(cores, mem);
        return true;
    }

    private static bool TryReadSource(JsonRpcRequest request, out BacklogSource? source)
    {
        source = null;
        if (request.GetParam("source") is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        if (el.ValueKind != JsonValueKind.Object) return false;
        string? Str(string name, int max)
        {
            if (!el.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : "\0";
        }
        var kind = Str("kind", MaxSourceKindChars);
        var reference = Str("ref", MaxSourceRefChars);
        var url = Str("url", MaxUrlChars);
        if (kind is null || kind.Length > MaxSourceKindChars || !kind.All(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')) return false;
        if (reference is not null && (reference.Length > MaxSourceRefChars || reference.Any(char.IsControl))) return false;
        if (url is not null && (url.Length > MaxUrlChars || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")))
            return false;
        source = new BacklogSource(kind, reference, url);
        return true;
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            _subscribers[client.Id] = client;
            _lastSourcesLine = null; // it has not heard the last line said, and may be about to read a list that differs from it
            if (LateRegistration.UndoIfClientGone(client, () => _subscribers.TryRemove(client.Id, out _))) return;
        }
        if (request.IsNotification) return;
        var project = request.GetStringParam("project");
        IEnumerable<BacklogItem> items = Service.List();
        if (project is not null)
        {
            var key = _projects.FindNow(project, ResolveRepo).Entry?.Key ?? project;
            items = items.Where(i => i.Project == key);
        }
        var list = BacklogOrder.WithinProject(items).ToList();
        var (provider, state, text) = Service.CapacityNow();
        var (running, finishedWaiting) = Service.CountsForReply();
        await client.ReplyAsync(request, new
        {
            items = list.Select(Wire).ToArray(),
            paused = PausedWire(),
            maxRunning = Service.MaxRunning,
            limitSet = Service.IsLimitSet,
            settingsProblem = Service.SettingsFile?.Problem ?? "", // "" too: a client takes what is left out as unchanged
            running,
            threads = Service.ThreadCount,
            finishedWaiting,
            capacity = new { provider, state, text },
            choices = ChoicesWire(),
            agents = AgentsWire,
            // It keeps items no agent and no host was chosen for. An older one would start those on Claude, here.
            takesUnassigned = true,
            takesFiles = TakesFiles,
            // `backlog.add` takes `proof`; a host from before it would leave that out without a word.
            takesProof = true,
            host = Service.Host,
            persistent = Service.Store.IsPersistent,
            daemonInstanceId = SessionServer.InstanceId,
            plans = PlansWire(null),
            branches = BranchCountsWire(),
            fetchTroubles = FetchTroublesWire(),
        }, ct);
    }

    // ---- sources (DESIGN.md §8) -------------------------------------------------------------------------------------

    internal object[] SourcesWire()
    {
        if (Sources is null) return [];
        var items = Service.List();
        return Sources.List().Select(src => SourceWire(src, items)).ToArray();
    }

    private object SourceWire(BacklogSourceConfig src, IReadOnlyList<BacklogItem> items)
    {
        var st = Sources?.StatusOf(src.Id) ?? new BacklogSourceStatus();
        var mine = items.Where(i => i.SourceId == src.Id).ToList();
        return new
        {
            id = src.Id,
            kind = src.Kind,
            project = src.Project,
            projectName = src.ProjectName,
            settings = src.Settings,
            agent = src.Agent ?? BacklogAgents.Claude,
            model = src.Model,
            effort = src.Effort,
            rules = src.Rules.Select(r => new { tag = r.Tag, agent = r.Agent, model = r.Model, effort = r.Effort }).ToArray(),
            skipPermissions = !src.AsksPermissions,
            createdAt = src.CreatedAt,
            dismissed = src.Dismissed.Count,
            status = new
            {
                lastPullAt = st.LastPullAt,
                lastError = st.LastError,
                ready = st.Ready,
                imported = st.Imported,
                skipped = st.Skipped,
                lastSkip = st.LastSkip,
                lastSkipAt = st.LastSkipAt,
                queued = mine.Count(i => i.IsWaiting),
                running = mine.Count(i => i.IsActive),
            },
        };
    }

    private object[] KindsWire() =>
        Sources?.Adapters.OrderBy(a => a.Kind, StringComparer.Ordinal).Select(a => (object)new
        {
            kind = a.Kind,
            settings = a.Settings.Select(x => new { name = x.Name, required = x.Required, help = x.Help }).ToArray(),
        }).ToArray() ?? [];

    private async Task HandleSources(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        await client.ReplyAsync(request, new { sources = SourcesWire(), kinds = KindsWire(), agents = AgentsWire, host = Service.Host }, ct);
    }

    private async Task HandleAddSource(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (Sources is not { } sources)
        {
            await RefuseAsync(client, request, "This host keeps no backlog sources", "unsupported", ct);
            return;
        }
        var kind = request.GetStringParam("kind");
        var reference = request.GetStringParam("project");
        if (Clean(kind, MaxSourceKindChars) is null || Clean(reference, MaxKeyChars) is null)
        {
            await RefuseAsync(client, request, "Name the project and the source kind", "bad-request", ct);
            return;
        }
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.GetParam("settings") is { } el && el.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                await RefuseAsync(client, request, "settings must be an object of strings", "bad-request", ct);
                return;
            }
            foreach (var p in el.EnumerateObject())
            {
                if (settings.Count >= 16 || p.Name.Length > 32 || p.Value.ValueKind != JsonValueKind.String)
                {
                    await RefuseAsync(client, request, "settings must be at most 16 names, each with a string", "bad-request", ct);
                    return;
                }
                settings[p.Name] = p.Value.GetString() ?? "";
            }
        }
        if (await ReadStartAsync(client, request, ct) is not { } start) return;
        var (entry, ambiguous) = ResolveProject(reference!);
        if (entry is null)
        {
            if (ambiguous.Count > 0)
                await RefuseAsync(client, request, "More than one project has that name; give its key or a path", "ambiguous-project", ct,
                    new { reason = "ambiguous-project", candidates = ambiguous.Select(a => new { key = a.Key, name = a.Name }).ToArray() });
            else
                await RefuseAsync(client, request, "No such project on this host", "unknown-project", ct);
            return;
        }
        var outcome = sources.Add(kind!, entry.Key, entry.Name, settings, start(new SourceStart()), client.IsWindow);
        if (outcome.Source is not { } added)
        {
            await RefuseAsync(client, request, outcome.Message ?? "The source was refused", outcome.Reason ?? "bad-request", ct);
            return;
        }
        await client.ReplyAsync(request, new { source = SourceWire(added, Service.List()) }, ct);
    }

    private static string? NotEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>
    /// What the request says a source's items are to start, as a change of what they start now: what it does not name stays, null
    /// or empty is the default. Another agent without a word about its model does not keep the old one's. Null: refused already.
    /// </summary>
    private async Task<Func<SourceStart, SourceStart>?> ReadStartAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var (setsAgent, setsModel, setsEffort) = (request.GetParam("agent"), request.GetParam("model"), request.GetParam("effort"));
        var rules = request.GetParam("rules");
        List<BacklogTagRule>? read = null;
        var wellFormed = Text(setsAgent) && Text(setsModel) && Text(setsEffort);
        if (rules is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() <= SourceStart.MaxRules)
        {
            read = [];
            foreach (var e in list.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || Of(e, "tag") is not { } tag || Of(e, "agent") is not { } by) wellFormed = false;
                else read.Add(new BacklogTagRule(tag, by, Of(e, "model"), Of(e, "effort")));
            }
        }
        else if (rules is { ValueKind: not JsonValueKind.Null }) wellFormed = false;
        if (!wellFormed)
        {
            await RefuseAsync(client, request, $"The agent, model and effort are names, and rules at most {SourceStart.MaxRules} of {{tag, agent, model?, effort?}}", "bad-request", ct);
            return null;
        }
        var skip = request.GetParam("skipPermissions");
        client.TryDeclareWindow(request);
        return now =>
        {
            var agent = setsAgent is { } a ? NotEmpty(a.GetString()) : now.Agent;
            var kept = (agent ?? BacklogAgents.Claude) == (now.Agent ?? BacklogAgents.Claude);
            return new SourceStart(agent,
                setsModel is { } m ? NotEmpty(m.GetString()) : kept ? now.Model : null,
                setsEffort is { } e ? NotEmpty(e.GetString()) : kept ? now.Effort : null,
                rules is null ? now.Rules : read,
                skip is { ValueKind: JsonValueKind.True or JsonValueKind.False } s ? !s.GetBoolean() : now.AsksPermissions);
        };

        static bool Text(JsonElement? e) => e is null || e.Value.ValueKind == JsonValueKind.Null || e.Value.ValueKind == JsonValueKind.String && e.Value.GetString()!.Length <= 64;
        static string? Of(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 and <= 64 } s ? s : null;
    }

    private async Task HandleUpdateSource(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        if (Sources is not { } sources)
        {
            await RefuseAsync(client, request, "This host keeps no backlog sources", "unsupported", ct);
            return;
        }
        if (await ReadStartAsync(client, request, ct) is not { } change) return;
        var outcome = sources.Update(id, change, client.IsWindow);
        if (outcome.Source is { } changed) await client.ReplyAsync(request, new { source = SourceWire(changed, Service.List()) }, ct);
        else await RefuseAsync(client, request, outcome.Message ?? "The change was refused", outcome.Reason ?? "bad-request", ct);
    }

    private async Task HandleRemoveSource(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        if (Sources is not { } sources)
        {
            await RefuseAsync(client, request, "This host keeps no backlog sources", "unsupported", ct);
            return;
        }
        client.TryDeclareWindow(request);
        var outcome = sources.Remove(id, client.IsWindow);
        if (outcome.Removed) await client.ReplyAsync(request, new { id, removed = true, dropped = outcome.Dropped }, ct);
        else if (outcome.Reason == "source-busy")
            await RefuseAsync(client, request, "An item of that source is running; remove the source once it ends (pause the project meanwhile)",
                "source-busy", ct);
        else if (outcome.Reason == "window-only") await RefuseAsync(client, request, BacklogSources.OnlyUserEndsAsking, "window-only", ct);
        else if (outcome.Reason == "not-saved") await RefuseOutcomeAsync(client, request, BacklogService.Outcome.NotSaved, ct);
        else await RefuseAsync(client, request, "No such source", "not-found", ct);
    }

    /// <summary>The <c>baseBranch</c> of a request: null when it has none, empty to take one back. Not <c>Ok</c>: it is no branch name, and that was answered.</summary>
    private async Task<(bool Ok, string? Name)> BaseBranchAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetParam("baseBranch") is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } told) return (true, null);
        if (told.ValueKind == JsonValueKind.String && told.GetString() is { } name && (name.Length == 0 || BacklogBranchName.IsBase(name))) return (true, name);
        await RefuseAsync(client, request, BacklogBranchName.BaseText, "bad-branch", ct);
        return (false, null);
    }

    private async Task<string?> RequireIdAsync(ServerClient client, JsonRpcRequest request, string name, CancellationToken ct)
    {
        if (Clean(request.GetStringParam(name), MaxIdChars) is { } id) return id;
        await RefuseAsync(client, request, "An item id is required", "bad-request", ct);
        return null;
    }

    private Task RefuseOutcomeAsync(ServerClient client, JsonRpcRequest request, BacklogService.Outcome outcome, CancellationToken ct, BacklogItem? item = null) =>
        outcome switch
        {
            BacklogService.Outcome.NotFound => RefuseAsync(client, request, "No such backlog item", "not-found", ct),
            BacklogService.Outcome.Changed => RefuseAsync(client, request, "The queue has changed since; look at it again before you move this item",
                "changed", ct),
            BacklogService.Outcome.Busy => RefuseAsync(client, request, "That item is starting; try again in a moment", "starting", ct),
            BacklogService.Outcome.NotReady => RefuseAsync(client, request, NotReadyText(item), "not-ready", ct),
            BacklogService.Outcome.AsksUser => RefuseAsync(client, request, "Its plan has a question for the user, who answers it in the window", "question", ct),
            BacklogService.Outcome.UsersHold => RefuseAsync(client, request, "The user put it back, and lets it go on in the window", "held", ct),
            BacklogService.Outcome.AtWork => RefuseAsync(client, request, "Its agent is at work, and the backlog must know which files it changes. End its terminal first", "at-work", ct),
            BacklogService.Outcome.Edited => RefuseAsync(client, request, "It was changed while it was being moved", "edited", ct),
            BacklogService.Outcome.Late => RefuseAsync(client, request, "The move took too long", "late", ct),
            BacklogService.Outcome.Moving => RefuseAsync(client, request, "It is just coming from another host. Try again in a minute", "moving", ct),
            BacklogService.Outcome.Linked => RefuseAsync(client, request, "It waits for another item of this host, or another one waits for it, so it can't go alone", "linked", ct),
            BacklogService.Outcome.NoHost => RefuseAsync(client, request, "No host was chosen for it, and it is planned where it will run. Choose a host first", "no-host", ct),
            BacklogService.Outcome.HasAnswers => RefuseAsync(client, request, "It carries an answer of yours that its next agent is told here, so it can't go to another host", "has-answers", ct),
            BacklogService.Outcome.HasFiles => RefuseAsync(client, request, "It has attached files, and this window is too old to bring them along. Update it", "has-files", ct),
            BacklogService.Outcome.HasBranch => RefuseAsync(client, request, "It names the branch its work starts from, and this window is too old to bring that along. Update it", "has-branch", ct),
            BacklogService.Outcome.NotMoving => RefuseAsync(client, request, "Somebody changed it while it was being moved", "not-moving", ct),
            BacklogService.Outcome.NotSaved => RefuseAsync(client, request, $"{Service.NotSavedText}. Nothing was changed", "not-saved", ct),
            _ => RefuseAsync(client, request, "That item has already started, so it can't be changed or moved. End its terminal to stop it, or add another item", "not-queued", ct),
        };

    private async Task HandleRemove(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        // A move takes the task elsewhere and leaves nothing of it unsaid; removing it here forgets where its work is.
        if (request.GetParam("move") is null && Service.Store.Get(id) is { } item && await Service.WorkLeftAsync(item, ct).ConfigureAwait(false) is { } left)
        {
            await RefuseAsync(client, request, left, "unmerged", ct);
            return;
        }
        var outcome = Service.Remove(id, request.GetParam("ifHeld") is { ValueKind: JsonValueKind.True }, Clean(request.GetStringParam("move"), MaxIdChars));
        if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new { id, removed = true }, ct);
    }

    private async Task HandleReorder(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        var (move, wrong) = ReadMove(id, name => request.GetParam(name));
        if (move is null)
        {
            await RefuseAsync(client, request, wrong!, "bad-request", ct);
            return;
        }
        var (outcome, item, undo) = Service.Reorder(move with { Order = Clean(request.GetStringParam("order"), MaxIdChars) });
        if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new
        {
            item = Wire(item!),
            undo = new { id = undo!.Id, priority = undo.Priority, rank = undo.Rank, from = new { priority = undo.From!.Priority, rank = undo.From.Rank } },
        }, ct);
    }

    private static (BacklogService.MoveRequest? Move, string? Wrong) ReadMove(string id, Func<string, JsonElement?> get)
    {
        var before = Clean(Text("beforeId"), MaxIdChars);
        var position = Text("position");
        var priority = Text("priority");
        if (priority is not null && (priority = BacklogPriority.Named(priority)) is null) return (null, PriorityText);
        if (get("rank") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } told)
        {
            if (told.ValueKind != JsonValueKind.Number || !told.TryGetDouble(out var rank) || !double.IsFinite(rank)) return (null, "The rank is invalid");
            if (before is not null || position is not null || priority is null || ReadPlace(get("from")) is not { } from)
                return (null, "A rank goes with a priority and from: they are the places a move's undo names");
            return (new(id, null, null, priority, rank, from), null);
        }
        if (before is null && position is not ("top" or "bottom")) return (null, "Give beforeId, or position top or bottom");
        if (priority is null) return (new(id, before, position), null);
        if (before is not null) return (null, "An item put before another takes that one's priority; give a priority only with a position");
        return (new(id, null, position, priority), null);
        string? Text(string name) => get(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    }

    private const string PriorityText = "The priority must be urgent, high, normal (or medium) or low";

    private static BacklogService.MovePlace? ReadPlace(JsonElement? place) =>
        place is { ValueKind: JsonValueKind.Object } p
        && p.TryGetProperty("priority", out var name) && name.ValueKind == JsonValueKind.String && BacklogPriority.Named(name.GetString()) is { } priority
        && p.TryGetProperty("rank", out var told) && told.ValueKind == JsonValueKind.Number && told.TryGetDouble(out var rank) && double.IsFinite(rank)
            ? new(priority, rank) : null;

    // ---- the plan (DESIGN.md §9.1) ----------------------------------------------------------------------------------

    private async Task HandlePlan(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        BacklogService.MoveRequest? move = null;
        if (request.GetParam("move") is { } el && el.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            string? wrong = "move must be an object that names an item id";
            if (el.ValueKind == JsonValueKind.Object && Get("id") is { ValueKind: JsonValueKind.String } named
                && Clean(named.GetString(), MaxIdChars) is { } id) (move, wrong) = ReadMove(id, Get);
            if (move is null)
            {
                await RefuseAsync(client, request, wrong!, "bad-request", ct);
                return;
            }
            JsonElement? Get(string name) => el.TryGetProperty(name, out var v) ? v : null;
        }
        var (ok, key) = await OptionalProjectAsync(client, request, ct);
        if (!ok) return;
        var (outcome, input, now, moved) = await Task.Run(() => Service.Plan(move), ct);
        if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, PlanWire(input!, now!, moved, key), ct);
    }

    private object PlanWire(BacklogPlanInput input, IReadOnlyList<BacklogPlanned> now, IReadOnlyList<BacklogPlanned>? moved, string? project)
    {
        var before = moved is null ? null : now.ToDictionary(p => p.Item.Id, StringComparer.Ordinal);
        var rows = (moved ?? now).Select(p => (Plan: p, Was: before?[p.Item.Id])).Select(r => (r.Plan, r.Was, Effect: EffectOf(r.Plan, r.Was))).ToList();
        var shown = rows.Where(r => project is null || r.Plan.Item.Project == project).ToList();
        return new
        {
            at = Ms(input.Now),
            order = BacklogOrder.Token(input.Items),
            items = shown.Select(r => new
            {
                id = r.Plan.Item.Id,
                project = r.Plan.Item.Project,
                projectName = r.Plan.Item.ProjectName,
                title = r.Plan.Item.Title,
                agent = r.Plan.Item.Agent,
                priority = r.Plan.Item.Priority,
                state = r.Plan.Item.State,
                startedAt = r.Plan.Place is null && r.Plan.Item.StartedAt is { } started ? Ms(started) : (long?)null,
                place = r.Plan.Place,
                starts = RangeWire(r.Plan.Starts),
                ends = RangeWire(r.Plan.Ends),
                unknown = r.Plan.Unknown,
                effect = r.Effect,
                was = r.Was is { } was && r.Effect is not null
                    ? new { place = was.Place, starts = RangeWire(was.Starts), ends = RangeWire(was.Ends) } : null,
            }).ToArray(),
            // A place given to one project is taken from another: a view of one says so.
            affectedElsewhere = rows.Count(r => r.Effect is not null) - shown.Count(r => r.Effect is not null),
            usual = shown.Select(r => (r.Plan.Item.Project, Agent: input.AgentOf(r.Plan.Item))).Distinct()
                .Select(p => (p.Project, p.Agent, Usual: BacklogPlan.UsualOf(input.Runs, p.Project, p.Agent))).Where(u => u.Usual is not null)
                .Select(u => new
                {
                    project = u.Project,
                    agent = u.Agent,
                    scope = u.Usual!.Scope,
                    runs = u.Usual.Runs,
                    halfSeconds = (long)u.Usual.HalfSeconds,
                    mostSeconds = (long)u.Usual.MostSeconds,
                    waitedHalfSeconds = (long?)u.Usual.WaitedHalfSeconds,
                }).ToArray(),
            runs = input.Runs.Count,
            maxRunning = input.MaxRunning,
            paused = new { global = input.Pause.Global, projects = input.Pause.Projects.Order(StringComparer.Ordinal).ToArray() },
            assumptions = Assumptions(input, rows.Any(r => r.Plan.Unknown == BacklogUnknowns.NoBasis)).ToArray(),
            host = Service.Host,
        };
    }

    private IEnumerable<string> Assumptions(BacklogPlanInput input, bool noBasis)
    {
        yield return $"{input.MaxRunning} at once on this host, as set now, and nothing is added to the queue";
        if (input.Runs.Count >= BacklogPlan.MinRuns)
            yield return "Each item takes as long as an earlier run of its agent measured here, the time it waited for an answer included; runs that failed or were stopped are left out";
        if (noBasis) yield return $"An item has no end time until {BacklogPlan.MinRuns} runs of its agent are measured on this host";
        if (Service.NoRoom is { } full) yield return $"There is no room now ({full}): starts come later than shown";
        else if (Service.Capacity is not null) yield return "The machine has room when an item's turn comes: that is only checked then";
        if (Service.HasSession is { } has && !has()) yield return "Nothing starts until this host has an open session";
    }

    /// <summary>
    /// What a move does to an item: to its likely start where that is known before and after (nothing, when it starts at the
    /// same time from another place in the line), else to its place in the line.
    /// </summary>
    private static string? EffectOf(BacklogPlanned now, BacklogPlanned? was)
    {
        if (was is null) return null;
        var by = now.Starts.HalfBy is { } a && was.Starts.HalfBy is { } b
            ? (a, now.Starts.MostBy ?? DateTime.MaxValue).CompareTo((b, was.Starts.MostBy ?? DateTime.MaxValue))
            : Nullable.Compare(now.Place, was.Place);
        return by == 0 ? null : by > 0 ? "later" : "earlier";
    }

    private static object? RangeWire(BacklogRange r) =>
        r is { HalfBy: null, MostBy: null } ? null : new { halfBy = r.HalfBy is { } h ? Ms(h) : (long?)null, mostBy = r.MostBy is { } m ? Ms(m) : (long?)null };

    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private async Task HandleUpdate(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        var askedPriority = request.GetStringParam("priority");
        var priority = BacklogPriority.Named(askedPriority);
        var title = request.GetStringParam("title");
        var prompt = request.GetStringParam("prompt");
        var wrong = askedPriority is not null && priority is null ? PriorityText
            : title is not null && (title.Length > BacklogNames.MaxTitleChars || title.Any(char.IsControl)) ? $"A title is at most {BacklogNames.MaxTitleChars} characters on one line"
            : prompt is not null && (prompt.Length > MaxPromptChars || prompt.Contains('\0')) ? $"A prompt is at most {MaxPromptChars} characters"
            : null;
        if (wrong is not null)
        {
            await RefuseAsync(client, request, wrong, "bad-request", ct);
            return;
        }
        var (asksAgent, asksModel, asksEffort) = (request.GetParam("agent") is not null, request.GetParam("model") is not null, request.GetParam("effort") is not null);
        var (agent, model, effort) = (NotEmpty(request.GetStringParam("agent")), NotEmpty(request.GetStringParam("model")), NotEmpty(request.GetStringParam("effort")));
        if (agent is not null && !BacklogAgents.IsValid(agent))
        {
            await RefuseAsync(client, request, AgentText, "bad-agent", ct);
            return;
        }
        // Another agent takes neither the model nor the effort of the one before.
        BacklogService.AgentChoice StartsOn(BacklogItem i)
        {
            var its = asksAgent ? agent : i.Agent;
            var same = its == i.Agent;
            return new(its, asksModel ? model : same ? i.Model : null, asksEffort ? effort : same ? i.Effort : null);
        }
        var changesStart = asksAgent || asksModel || asksEffort;
        if (changesStart && Service.Store.Get(id) is { } now && StartsOn(now) is var to && BacklogAgents.Problem(to.Agent, to.Model, to.Effort) is { } cant)
        {
            await RefuseAsync(client, request, cant, "bad-model", ct);
            return;
        }
        client.TryDeclareWindow(request);
        var (outcome, item) = Service.Update(id, priority, title, prompt, client.IsWindow, changesStart ? StartsOn : null);
        if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new { item = Wire(item!) }, ct);
    }

    private async Task HandleRetry(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        var (outcome, item) = Service.Retry(id);
        if (outcome == BacklogService.Outcome.Duplicate)
        {
            await RefuseSecondSettlerAsync(client, request, item!, ct);
            return;
        }
        if (outcome == BacklogService.Outcome.NotQueued)
            await RefuseAsync(client, request, item is { IsWaiting: true } ? "It has not run yet, so there is nothing to try again: it starts by itself, and first with Start now" : "Its agent is at work. End its terminal first, then it can be tried again", "not-ended", ct);
        else if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new { item = Wire(item!) }, ct);
    }

    private async Task HandlePause(ServerClient client, JsonRpcRequest request, bool paused, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var (ok, key) = await OptionalProjectAsync(client, request, ct);
        if (!ok) return;
        var outcome = Service.SetPaused(key, paused);
        if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new { paused = PausedWire() }, ct);
    }

    private async Task HandleLimit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (request.GetParam("most") is not { ValueKind: JsonValueKind.Number } told || !told.TryGetInt32(out var most) || most is < 1 or > BacklogSettings.MostRunning)
        {
            await RefuseAsync(client, request, $"The limit is a number from 1 to {BacklogSettings.MostRunning}", "bad-request", ct);
            return;
        }
        if (Service.SetMaxRunning(most) is { } problem) await RefuseAsync(client, request, problem, "not-saved", ct);
        else await client.ReplyAsync(request, new { maxRunning = Service.MaxRunning }, ct);
    }

    private async Task HandleClear(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var (ok, key) = await OptionalProjectAsync(client, request, ct);
        if (!ok) return;
        var left = await Service.WorkLeftAsync(Service.List().Where(i => !i.IsWaiting && !i.IsActive && (key is null || i.Project == key)), ct).ConfigureAwait(false);
        var (outcome, removed) = Service.ClearEnded(key, left.Keys.ToHashSet(StringComparer.Ordinal));
        if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        else await client.ReplyAsync(request, new { removed, kept = left.Values.Distinct().ToArray() }, ct);
    }

    /// <summary>
    /// The optional <c>project</c> of pause, resume and clear: absent means every project. Refused (and false) when it
    /// names none or several.
    /// </summary>
    private async Task<(bool Ok, string? Key)> OptionalProjectAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var reference = request.GetStringParam("project");
        if (reference is null) return (true, null);
        if (reference.Length > MaxKeyChars)
        {
            await RefuseAsync(client, request, "A project reference is too long", "bad-request", ct);
            return (false, null);
        }
        var (entry, ambiguous) = _projects.FindNow(reference, ResolveRepo);
        // A key the registry no longer lists may still own items (or be forgotten later): accept a key that items carry.
        var key = entry?.Key ?? (Service.List().Any(i => i.Project == reference) ? reference : null);
        if (key is null)
        {
            await RefuseAsync(client, request, ambiguous.Count > 0 ? "More than one project has that name" : "No such project on this host",
                ambiguous.Count > 0 ? "ambiguous-project" : "unknown-project", ct);
            return (false, null);
        }
        return (true, key);
    }
}
