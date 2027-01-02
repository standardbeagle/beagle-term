using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Checks;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectView;

/// <summary>A live terminal as the summary needs it; the daemon maps its <see cref="ManagedProcess"/> onto this.</summary>
/// <param name="Cwd">Where the daemon says the terminal is (<see cref="ProcessRpcHandler.CurrentCwdOf"/>), for a host
/// whose process tree cannot be asked: on Windows no process tells another its directory.</param>
internal sealed record LiveTerminal(string ProcessId, string Name, string? Agent, string State, DateTime StartedAt, int? Pid, string? Cwd,
    ActivityWhy.Why? Why = null, PromptView? Prompt = null)
{
    /// <summary>Where it stands is what its slow folder said earlier: it may have changed branch since.</summary>
    public bool PlacedEarlier { get; init; }
}

/// <summary>
/// <c>project.summary {key?}</c> and <c>turn.report</c> — the project view's data, decided on the host that runs
/// the work (capability plane). The handler GATHERS: this host's live terminals and where each one's deepest
/// process stands, their process trees (<see cref="ProcessTreeProbe"/>), the activity ledger, the check store, the
/// operations, the notice store's unread count, the turn ledger and, for a detail answer, each working tree's last
/// commit. <see cref="ProjectSummaryAggregator"/> DECIDES. The window and the mobile client only draw the answer.
///
/// <list type="bullet">
/// <item><c>project.summary {}</c> → every active project on this host (<see cref="ProjectSummaryResponse"/>), with
/// timing, counts, resources, terminals, checks and features; no turns.</item>
/// <item><c>project.summary {key}</c> → that one project in detail: its turns too, and each feature's last commit.
/// Prompt text only for the user's window (<c>window: true</c>); anyone else gets the turns without it.</item>
/// <item><c>turn.report {event, prompt?, files?, callerToken}</c> → <c>{recorded}</c>: the terminal its token proves
/// reports its agent's turn — <c>prompt</c> (UserPromptSubmit), <c>tool</c> (files a tool wrote), <c>stop</c>. A stop
/// may carry <c>said</c> (the agent's last message, read once and never kept) and <c>canContinue</c> (its hook can hand
/// it one more instruction): the answer then has <c>nudge</c> when that message asks the user something and the terminal
/// has no open question card (<see cref="Posts.TextQuestion"/>).</item>
/// </list>
/// </summary>
internal sealed class ProjectSummaryRpcHandler : CapabilityHandler
{
    internal const int MaxReportFiles = 50;
    internal const int MaxReportPromptChars = 64 * 1024;
    internal const int MaxKeyChars = 4200;
    internal const int MaxCommitReads = 8;
    internal static readonly TimeSpan CommitTtl = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan CommitBudget = TimeSpan.FromSeconds(3);
    /// <summary>How long an answer waits to learn where the terminals stand.</summary>
    internal static readonly TimeSpan PlaceBudget = TimeSpan.FromSeconds(2);
    /// <summary>How long what a folder said after that still places its terminals: until a view that asks once a minute asks again.</summary>
    internal static readonly TimeSpan LateFor = TimeSpan.FromMinutes(2);

    public override string CapabilityId => CapabilityIds.ProjectSummary;

    /// <summary>Fed by the activity tick (<see cref="ActivityPublisher.Ledger"/>).</summary>
    internal ActivityLedger Activity { get; } = new();

    internal TurnLedger Turns { get; } = new();

    private readonly ResourceSampler _sampler;
    private readonly SharedRead<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>> _everyTerminal;
    private readonly TimeProvider _time;
    private readonly Lock _commitGate = new();
    private readonly Lock _placeGate = new();
    /// <summary>The directories being looked at now.</summary>
    private readonly Dictionary<string, (Task<(ProjectRef Project, RepoIdentity Repo)?> Look, long Began)> _placing = new(StringComparer.Ordinal);
    /// <summary>What the slow ones said, and when.</summary>
    private readonly Dictionary<string, (Task<(ProjectRef Project, RepoIdentity Repo)?> Said, long At)> _late = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ProjectCommit? Commit, DateTimeOffset At)> _commits = new(StringComparer.Ordinal);

    // ---- sources, wired by the daemon (SessionServer.WireProjectSummary); empty by default --------------------

    internal Func<IEnumerable<LiveTerminal>> Live { get; set; } = () => [];
    /// <summary>The project a directory is in, or null when it is in none worth listing (the home directory, say). True: as it is now, not as it was read a while ago.</summary>
    internal Func<string?, bool, (ProjectRef Project, RepoIdentity Repo)?> ResolveProject { get; set; } = (_, _) => null;
    /// <summary>Told where an agent stands when it takes a prompt and when its turn ends, with the branch read then; nulls where that is in no project or could not be read.</summary>
    internal Action<LiveTerminal, ProjectRef?, RepoIdentity?> Stood { get; set; } = (_, _, _) => { };
    internal Func<IReadOnlyList<CheckRun>> CheckRuns { get; set; } = () => [];
    internal Func<IReadOnlyList<OperationStore.Operation>> Operations { get; set; } = () => [];
    internal Func<string, int> UnreadNotices { get; set; } = _ => 0;
    /// <summary>Whether a terminal has a question card the user has not answered.</summary>
    internal Func<string, bool> HasOpenQuestion { get; set; } = _ => false;
    internal Func<ProcessTreeProbe.HostSnapshot?> Snapshot { get; set; } = ProcessTreeProbe.Snapshot;
    /// <summary>The deepest process's working directory under a pid, given the snapshot.</summary>
    internal Func<int, ProcessTreeProbe.HostSnapshot?, string?> DeepestCwd { get; set; } = ProcessTreeProbe.DeepestCwd;
    internal Func<string, CancellationToken, Task<ProjectCommit?>> ReadCommit { get; set; } = GitLastCommit.ReadAsync;
    /// <summary>How long between the two readings a first CPU rate needs.</summary>
    internal TimeSpan BaselineDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    public ProjectSummaryRpcHandler(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _sampler = new ResourceSampler(_time);
        // Never fresh: who asks while one is made shares it, and the next one asks anew.
        _everyTerminal = new(_ => ReadEveryTerminalAsync(), _ => false);
        Register(ProjectSummaryCapabilityMethods.Summary, RpcWork.Plumbing, HandleSummary);
        Register(ProjectSummaryCapabilityMethods.ReportTurn, RpcWork.Plumbing, HandleReportTurn);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private async Task HandleSummary(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        var key = request.GetStringParam("key");
        if (key is { Length: 0 or > MaxKeyChars } || key?.Contains('\0') == true)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "A project key is invalid", new { reason = "bad-request" }, ct);
            return;
        }
        try
        {
            var reply = await BuildAsync(key, client.IsWindow, ct).ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, reply, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProjectSummaryCapabilityMethods.Summary, ex, ct);
        }
    }

    /// <summary>One summary: gathered here, decided by the aggregator.</summary>
    internal async Task<ProjectSummaryResponse> BuildAsync(string? key, bool window, CancellationToken ct)
    {
        var live = Live().ToList();
        var liveIds = live.Select(t => t.ProcessId).ToHashSet(StringComparer.Ordinal);
        _sampler.Retain(liveIds);
        Turns.Retain(liveIds.Contains, Now);

        var snapshot = await Task.Run(Snapshot, ct).ConfigureAwait(false);
        var readings = Read(live, snapshot);
        // A first look has no rate to give: take the baseline now and look again shortly, as `bctl top --once` does.
        if (snapshot is not null && _sampler.NeedsBaseline(live.Where(t => t.Pid is > 0).Select(t => t.ProcessId)))
        {
            foreach (var (id, r) in readings) if (r is not null) _sampler.Rate(id, r.CpuTime);
            await Task.Delay(BaselineDelay, _time, ct).ConfigureAwait(false);
            snapshot = await Task.Run(Snapshot, ct).ConfigureAwait(false);
            readings = Read(live, snapshot);
        }

        var Resolve = Resolver();
        var terminals = new List<TerminalFact>();
        foreach (var t in live)
        {
            var reading = readings.GetValueOrDefault(t.ProcessId);
            if (Resolve(StandsIn(t, snapshot)) is not { } where) continue;
            var rate = reading is null ? null : _sampler.Rate(t.ProcessId, reading.CpuTime);
            terminals.Add(new TerminalFact(t.ProcessId, t.Name, t.Agent, t.State, t.StartedAt, where.Project,
                where.Repo.Root, where.Repo.Branch, where.Repo.IsLinkedWorktree, reading is not null, rate,
                reading?.RssBytes, reading?.Procs ?? 0, reading?.Ports ?? [], Activity.Get(t.ProcessId), t.Why, t.Prompt));
        }

        var operations = new List<OperationFact>();
        foreach (var op in Operations())
            if (op.Launched && Resolve(op.Cwd) is { } where)
                operations.Add(new OperationFact(op.Id, where.Project, op.State, op.ExitCode, op.StartedAt, op.FinishedAt, op.Command, op.NeverRan, op.Stopped, op.UnknownExit, op.LostWithHost, op.UnderTman));

        var checks = new List<CheckFact>();
        foreach (var run in CheckRuns())
            if (Resolve(run.RepoRoot ?? run.Cwd) is { } where) checks.Add(new CheckFact(where.Project, run));

        Dictionary<string, ProjectCommit?>? commits = null;
        if (key is not null)
        {
            var roots = terminals.Where(t => t.Project.Key == key && t.Root is not null).Select(t => t.Root!).Distinct().Take(MaxCommitReads);
            commits = new Dictionary<string, ProjectCommit?>(StringComparer.Ordinal);
            foreach (var root in roots) commits[root] = await CommitAsync(root, ct).ConfigureAwait(false);
        }

        var facts = new SummaryFacts(Now, terminals, operations, checks, UnreadNotices, key,
            key is null ? null : k => Turns.ForProject(k, ProjectSummaryAggregator.MaxTurns),
            commits is null ? null : root => commits.GetValueOrDefault(root),
            ShowPrompts: window);
        return new ProjectSummaryResponse(ProjectSummaryAggregator.Ms(Now), SessionServer.InstanceId,
            ProjectSummaryAggregator.Build(facts), window, key is not null);
    }

    /// <summary>
    /// Every live terminal of this host with the project (null outside any) and the working tree it stands in, placed as the
    /// summary places them but with the branch read for this answer: joining by a branch that was left a minute ago would put a
    /// terminal on somebody else's work. Only a folder that is slow has an earlier answer stand in for it, and its terminals say so.
    /// <para>It takes at most <see cref="PlaceBudget"/>. A terminal in a folder that has not answered by then (a network drive that hangs)
    /// is in no project, with a repository in error, and nobody waits for it again until it has. What it says late is kept for
    /// <see cref="LateFor"/>: the next answer has that at once (<see cref="LiveTerminal.PlacedEarlier"/>), and has the folder looked at
    /// again behind it.</para>
    /// <para>Who asks while an answer is being made gets that one.</para>
    /// </summary>
    internal async Task<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>> EveryTerminalAsync(CancellationToken ct)
    {
        var everywhere = await _everyTerminal.GetAsync(refresh: false, ct).ConfigureAwait(false);
        // WaitAsync does not look at the token when what it waits for has ended already.
        ct.ThrowIfCancellationRequested();
        return everywhere;
    }

    private async Task<IReadOnlyList<(LiveTerminal Terminal, ProjectRef? Project, RepoIdentity Repo)>> ReadEveryTerminalAsync()
    {
        var live = Live().ToList();
        if (live.Count == 0) return [];
        using var stop = new CancellationTokenSource(PlaceBudget, _time);
        var stands = Task.Run(() =>
        {
            var snapshot = Snapshot();
            return live.Select(t => StandsIn(t, snapshot)).ToList();
        }, CancellationToken.None);
        Dictionary<string, Task<(ProjectRef Project, RepoIdentity Repo)?>> places = [];
        List<Task> waitedFor = [];
        HashSet<string> earlier = new(StringComparer.Ordinal);
        try
        {
            foreach (var dir in await stands.WaitAsync(stop.Token).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(dir) || places.ContainsKey(dir)) continue;
                (places[dir], var hangs, var isEarlier) = PlaceAsync(dir);
                if (!hangs) waitedFor.Add(places[dir]);
                if (hangs || isEarlier) earlier.Add(dir);
            }
            await Task.WhenAll(waitedFor).WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ServerLog.Log($"projects: {waitedFor.Count(p => !p.IsCompleted)} folder(s) of terminals did not answer within {PlaceBudget.TotalSeconds:0} s");
        }
        var known = stands.IsCompletedSuccessfully ? stands.Result : null;
        return live.Select((t, i) =>
            known is null ? (t, null, RepoIdentity.Failed)
            : string.IsNullOrEmpty(known[i]) ? (t, null, RepoIdentity.NoRepo)
            : places.GetValueOrDefault(known[i]!) is not { IsCompletedSuccessfully: true } place ? (t, null, RepoIdentity.Failed)
            : place.Result is { } where ? (t with { PlacedEarlier = earlier.Contains(known[i]!) }, (ProjectRef?)where.Project, where.Repo) : (t, null, RepoIdentity.NoRepo)).ToList();
    }

    /// <summary>
    /// The project and repository of a directory as they are now. While one read of a directory runs, everybody who asks gets that
    /// one: a folder that never answers holds one thread, however often it is asked about, and one answer
    /// (<c>Hangs</c>: that read has had its time, and is not worth waiting for). What a slow one said last is given meanwhile
    /// (<c>Earlier</c>).
    /// </summary>
    private (Task<(ProjectRef Project, RepoIdentity Repo)?> Look, bool Hangs, bool Earlier) PlaceAsync(string dir)
    {
        lock (_placeGate)
        {
            var late = _late.TryGetValue(dir, out var last) && _time.GetElapsedTime(last.At) < LateFor ? last.Said : null;
            if (_placing.TryGetValue(dir, out var running))
                return (late ?? running.Look, late is null && _time.GetElapsedTime(running.Began) >= PlaceBudget, late is not null);
            var began = _time.GetTimestamp();
            var look = Task.Run(() =>
            {
                Task<(ProjectRef, RepoIdentity)?>? said = null;
                try { return (said = Task.FromResult<(ProjectRef, RepoIdentity)?>(ResolveProject(dir, true))).Result; }
                catch (Exception) { return null; }
                finally
                {
                    lock (_placeGate)
                    {
                        _placing.Remove(dir);
                        _late.Remove(dir);
                        foreach (var old in _late.Where(l => _time.GetElapsedTime(l.Value.At) >= LateFor).Select(l => l.Key).ToList()) _late.Remove(old);
                        if (said is not null && _time.GetElapsedTime(began) >= PlaceBudget) _late[dir] = (said, _time.GetTimestamp());
                    }
                }
            });
            _placing[dir] = (look, began);
            return (late ?? look, false, late is not null);
        }
    }

    /// <summary><see cref="ResolveProject"/> for one answer: each directory is looked up once, and one that fails is in no project.</summary>
    private Func<string?, (ProjectRef Project, RepoIdentity Repo)?> Resolver(bool fresh = false)
    {
        var resolved = new Dictionary<string, (ProjectRef Project, RepoIdentity Repo)?>(StringComparer.Ordinal);
        return dir =>
        {
            if (string.IsNullOrEmpty(dir)) return null;
            if (resolved.TryGetValue(dir, out var hit)) return hit;
            (ProjectRef, RepoIdentity)? r;
            try { r = ResolveProject(dir, fresh); }
            catch (Exception) { r = null; }
            return resolved[dir] = r;
        };
    }

    /// <summary>Where a terminal's deepest process is, else where the daemon says it is.</summary>
    private string? StandsIn(LiveTerminal t, ProcessTreeProbe.HostSnapshot? snapshot) =>
        (t.Pid is > 0 ? SafeCwd(t.Pid.Value, snapshot) : null) ?? t.Cwd;

    private static Dictionary<string, ProcessTreeProbe.Reading?> Read(List<LiveTerminal> live, ProcessTreeProbe.HostSnapshot? snapshot)
    {
        var map = new Dictionary<string, ProcessTreeProbe.Reading?>(StringComparer.Ordinal);
        foreach (var t in live)
        {
            try { map[t.ProcessId] = t.Pid is > 0 ? ProcessTreeProbe.Read(t.Pid.Value, snapshot) : null; }
            catch (Exception) { map[t.ProcessId] = null; }
        }
        return map;
    }

    private string? SafeCwd(int pid, ProcessTreeProbe.HostSnapshot? snapshot)
    {
        try { return DeepestCwd(pid, snapshot); }
        catch (Exception) { return null; }
    }

    private async Task<ProjectCommit?> CommitAsync(string root, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        lock (_commitGate)
            if (_commits.TryGetValue(root, out var hit) && now - hit.At < CommitTtl) return hit.Commit;
        ProjectCommit? commit;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(CommitBudget);
            try { commit = await ReadCommit(root, cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { commit = null; }
        }
        lock (_commitGate)
        {
            if (_commits.Count >= 128) _commits.Clear();
            _commits[root] = (commit, now);
        }
        return commit;
    }

    /// <summary>The project a terminal stands in now, or null; <see cref="Stood"/> hears where.</summary>
    private Task<ProjectRef?> StandAsync(LiveTerminal terminal, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            var where = Resolver(fresh: true)(StandsIn(terminal, terminal.Pid is > 0 ? Snapshot() : null));
            Stood(terminal, where?.Project, where?.Repo);
            return where?.Project;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"turn.report: where {terminal.ProcessId} stands was not read ({ex.GetType().Name})");
            return (ProjectRef?)null;
        }
    }, ct);

    // ---- turn.report ------------------------------------------------------------------------------------------

    private async Task HandleReportTurn(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var caller = CallerIdentity.Of(client, request);
        var terminal = caller.ProcessId is { } pid ? Live().FirstOrDefault(t => t.ProcessId == pid) : null;
        if (terminal is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, CallerIdentity.NoIdentity.Message,
                new { reason = CallerIdentity.NoIdentity.Reason }, ct);
            return;
        }
        var ev = request.GetStringParam("event");
        bool recorded;
        string? nudge = null;
        switch (ev)
        {
            case "prompt":
                var prompt = request.GetStringParam("prompt");
                if (prompt is { Length: > MaxReportPromptChars }) prompt = prompt[..MaxReportPromptChars];
                var project = await StandAsync(terminal, ct).ConfigureAwait(false);
                recorded = project is not null;
                if (project is not null) Turns.Prompt(terminal.ProcessId, project.Key, terminal.Agent, prompt, Now);
                break;
            case "tool":
                if (request.GetParam("files") is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() > MaxReportFiles)
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"Between 0 and {MaxReportFiles} files are allowed",
                        new { reason = "bad-request" }, ct);
                    return;
                }
                recorded = Turns.Files(terminal.ProcessId,
                    arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                break;
            case "stop":
                recorded = Turns.Stop(terminal.ProcessId, Now);
                // A turn often makes the branch it works on, so the end of one knows more than its start.
                await StandAsync(terminal, ct).ConfigureAwait(false);
                if (request.GetParam("canContinue") is { ValueKind: JsonValueKind.True }
                    && Posts.TextQuestion.Find(request.GetStringParam("said")) is { } asked
                    && !HasOpenQuestion(terminal.ProcessId))
                    nudge = Posts.TextQuestion.Nudge(asked);
                break;
            default:
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "The event must be prompt, tool or stop",
                    new { reason = "bad-request" }, ct);
                return;
        }
        await client.WriteResponseAsync(request.Id, new { recorded, nudge }, ct);
    }
}

/// <summary>A working tree's last commit, read with <c>git log -1</c> on this host.</summary>
internal static class GitLastCommit
{
    public static async Task<ProjectCommit?> ReadAsync(string root, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return null;
        var result = await new BeagleTerm.PowerShell.Git.GitService()
            .RunGitAsync(["log", "-1", "--format=%H%x1f%s%x1f%ct"], root, ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? Parse(result.Stdout) : null;
    }

    /// <summary>Parses <c>%H%x1f%s%x1f%ct</c>. Pure.</summary>
    internal static ProjectCommit? Parse(string stdout)
    {
        var parts = stdout.Trim().Split('\u001f');
        if (parts.Length < 3 || parts[0].Length < 7 || !long.TryParse(parts[2], out var secs)) return null;
        var subject = parts[1].Length <= 200 ? parts[1] : parts[1][..199] + "…";
        return new ProjectCommit(parts[0], subject, secs * 1000);
    }
}
