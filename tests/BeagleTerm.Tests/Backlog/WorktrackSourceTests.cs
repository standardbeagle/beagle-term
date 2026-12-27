using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The worktrack adapter against a fake of <c>worktrack mcp</c> (v2) that answers in the shapes and by the rules of the real
/// one: a success is JSON in the text, a refusal <c>{"problem":{"code","path","message"}}</c>; the lease belongs to the MCP
/// session that claimed it, and ends with one that closes in order, while one that is killed leaves it to run out; a claim by id
/// takes that task or says why not; a patch does not touch the lease, and one from a session without it is taken as anyone's; a
/// task is done only when it has a workflow whose steps have ended, and is closed by hand otherwise.
/// </summary>
public sealed class WorktrackSourceTests
{
    private sealed class FakeTask
    {
        public required string Id;
        public string Title = "";
        public string Body = "";
        public string Status = "todo";
        public string Priority = "none";
        public string[] Tags = [];
        public long Version = 1;
        public string? Holder;
        public DateTimeOffset LeaseEnds;
        /// <summary>Null: no workflow was attached.</summary>
        public bool? WorkflowEnded;
        public string? NotReady;
        public List<string> Comments = [];
    }

    private sealed class FakeWorktrack(TimeProvider time) : IMcpToolCaller
    {
        public readonly Dictionary<string, FakeTask> Tasks = [];
        public readonly List<(string Tool, JsonElement Args)> Calls = [];

        /// <summary>The MCP session; a new one is a reconnect, and holds nothing.</summary>
        public string Session = "s1";
        public string HeartbeatInterval = "00:00:30";
        public string LeaseTtl = "2m";
        public bool Down;
        public string? Next;

        /// <summary>A worktrack that ignores the id and hands out this task instead.</summary>
        public string? HandsOut;

        /// <summary>A worktrack that refuses the argument it does not know.</summary>
        public bool RefusesId;

        /// <summary>Someone else's write, just before the next update is judged.</summary>
        public Action? BeforeUpdate;

        /// <summary>A verb that is carried out while its answer is lost; one that is not carried out at all; one refused with a code.</summary>
        public string? AnswerLost;
        public string? Unanswered;
        /// <summary>What happens once a claim is granted, before its answer is read.</summary>
        public Action? Granted;
        /// <summary>A verb that is carried out while its answer is this.</summary>
        public (string Verb, McpToolResult Answer)? AnswersWith;
        public (string Verb, string Code)? Refuses;

        /// <summary>A status no task can be moved to for now.</summary>
        public string? RefusesStatus;

        /// <summary>The session ends as worktrack ends it: its leases are released and the statuses stay.</summary>
        public void Reconnect(string session)
        {
            foreach (var t in Tasks.Values.Where(t => t.Holder == Session)) t.Holder = null;
            Session = session;
        }

        /// <summary>The session is killed: worktrack is not told, and its leases stand until they run out.</summary>
        public void Crash(string session) => Session = session;

        private bool Leased(FakeTask t) => t.Holder is not null && t.LeaseEnds > time.GetUtcNow();
        private bool Ours(FakeTask? t) => t is not null && t.Holder == Session && Leased(t);

        internal static McpToolResult Ok(object body) => new(false, null, JsonSerializer.Serialize(body));

        internal static McpToolResult Err(string code, string message = "no") =>
            new(true, null, JsonSerializer.Serialize(new { problem = new { code, path = "id", message } }));

        private static object Row(FakeTask t) => new
        {
            id = t.Id, title = t.Title, body = t.Body, workspace = "ws", status = t.Status, version = t.Version,
            priority = t.Priority, tags = t.Tags,
        };

        public Task<McpToolResult> CallToolAsync(string name, object arguments, CancellationToken ct)
        {
            var a = JsonSerializer.SerializeToElement(arguments);
            ct.ThrowIfCancellationRequested();
            lock (Calls) Calls.Add((name, a));
            if (Down) throw new SourceUnreachableException("worktrack could not be started");
            if (Unanswered == name) throw new SourceUnreachableException("worktrack did not answer");
            if (Refuses is { } refusal && refusal.Verb == name) return Task.FromResult(Err(refusal.Code));
            string S(string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var t = Tasks.GetValueOrDefault(S("id"));
            var result = name switch
            {
                "task_search" => Ok(new
                {
                    tasks = Tasks.Values.Where(x => x.Status == "todo" && (S("tag") == "" || x.Tags.Contains(S("tag")))).Select(Row).ToArray(),
                    next = Next,
                }),
                "workspace_list" => Ok(new[]
                {
                    new { name = "other", leaseTtl = "1h", heartbeatInterval = "00:20:00" },
                    new { name = "ws", leaseTtl = LeaseTtl, heartbeatInterval = HeartbeatInterval },
                }),
                "task_claim" => Claim(t),
                "task_heartbeat" => Ours(t) ? Ok(Lease(t!)) : Err("not_held", "this session holds no lease on it"),
                "task_release" => Release(t),
                "task_get" => t is null ? Err("not_found") : Ok(new { task = Row(t), comments = Array.Empty<object>(), links = Array.Empty<object>() }),
                "task_update" => Update(t, a),
                "task_close" => Close(t, a),
                "workflow_get" => t?.WorkflowEnded is null ? Err("not_found", "nothing found for id") : Ok(new { taskId = t.Id, steps = Array.Empty<object>() }),
                "task_comment" => Comment(t, S("body")),
                _ => Err("unknown_verb"),
            };
            if (AnswerLost == name)
            {
                AnswerLost = null;
                throw new SourceUnreachableException("worktrack did not answer");
            }
            if (AnswersWith is { } odd && odd.Verb == name)
            {
                AnswersWith = null;
                result = odd.Answer;
            }
            return Task.FromResult(result);
        }

        /// <summary>Grants or renews the lease for its time.</summary>
        private object Lease(FakeTask t)
        {
            t.LeaseEnds = time.GetUtcNow() + WorktrackSource.Span(LeaseTtl)!.Value;
            return new { taskId = t.Id, holder = t.Holder, epoch = 1, expiresAt = t.LeaseEnds.ToString("O") };
        }

        /// <summary>Another worker has it.</summary>
        public void GiveTo(string id, string holder) => (Tasks[id].Holder, Tasks[id].LeaseEnds) = (holder, time.GetUtcNow().AddHours(1));

        private McpToolResult Claim(FakeTask? t)
        {
            if (RefusesId) return Err("unknown_argument", "task_claim takes no id");
            if (HandsOut is not null) t = Tasks[HandsOut];
            if (t is null) return Err("not_in_workspace");
            if (t.Status is "done" or "cancelled") return Err("task_closed");
            if (Leased(t)) return Err("leased");
            if (t.NotReady is { } why) return Err(why);
            t.Holder = Session;
            t.Status = "doing";
            t.Version++;
            Granted?.Invoke();
            return Ok(new { task = Row(t), lease = Lease(t) });
        }

        private McpToolResult Release(FakeTask? t)
        {
            if (!Ours(t)) return Err("not_held");
            t!.Holder = null;
            return Ok(new { released = true });
        }

        private McpToolResult Update(FakeTask? t, JsonElement a)
        {
            BeforeUpdate?.Invoke();
            BeforeUpdate = null;
            if (t is null) return Err("not_found");
            if (a.GetProperty("expectedVersion").GetInt64() != t.Version) return Err("version_conflict", "it changed since");
            var status = a.GetProperty("patch").GetProperty("status").GetString()!;
            if (status == RefusesStatus) return Err("internal");
            if (status == "done" && t.WorkflowEnded != true)
                return Err("workflow_not_ended", t.WorkflowEnded is null ? "it has run no workflow" : "the step impl is not finished");
            t.Status = status;
            t.Version++;
            return Ok(Row(t));
        }

        private McpToolResult Close(FakeTask? t, JsonElement a)
        {
            BeforeUpdate?.Invoke();
            BeforeUpdate = null;
            if (t is null) return Err("not_found");
            if (a.GetProperty("expectedVersion").GetInt64() != t.Version) return Err("version_conflict", "it changed since");
            if (string.IsNullOrWhiteSpace(a.GetProperty("reason").GetString())) return Err("reason_required");
            if (t.Status is "done" or "cancelled") return Err("transition");
            t.Status = "done";
            t.Version++;
            t.Comments.Add("closed done by hand: " + a.GetProperty("reason").GetString());
            return Ok(Row(t));
        }

        private McpToolResult Comment(FakeTask? t, string body)
        {
            if (t is null) return Err("not_found");
            t.Comments.Add(body);
            return Ok(new { id = "c1" });
        }

        public void Add(string id, string title, string status = "todo", string priority = "none", string body = "body", params string[] tags) =>
            Tasks[id] = new FakeTask { Id = id, Title = title, Status = status, Priority = priority, Body = body, Tags = tags };

        public JsonElement LastArgs(string tool)
        {
            lock (Calls) return Calls.Last(c => c.Tool == tool).Args;
        }
    }

    private const string Holder = "beagleterm@box/bl_0123456789";
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeWorktrack _wt;
    private readonly WorktrackSource _source;

    /// <summary>The lease as the backlog keeps it, from the last claim or renewal.</summary>
    private BacklogLease _lease = new(Holder, null, null, 30, new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc), null, BacklogLease.Held);

    public WorktrackSourceTests()
    {
        _wt = new FakeWorktrack(_time);
        _source = new WorktrackSource(_wt, () => "https://track.example/", _time);
    }

    private static BacklogSourceConfig Config(string? tag = null, string? web = null)
    {
        var settings = new Dictionary<string, string> { ["workspace"] = "ws" };
        if (tag is not null) settings["tag"] = tag;
        if (web is not null) settings["web"] = web;
        return new BacklogSourceConfig { Id = "src_1", Kind = "worktrack", Project = "p", ProjectName = "P", Settings = settings };
    }

    /// <param name="last">The lease the item kept from an earlier claim.</param>
    private async Task<SourceClaim> Claim(string id = "T1", BacklogLease? last = null)
    {
        var claim = await _source.ClaimAsync(Config(), id, Holder, last, CancellationToken.None);
        if (claim is SourceClaim.Claimed c) _lease = _lease with { ExpiresAt = c.Lease.ExpiresAt };
        return claim;
    }

    private async Task<SourceRenewal> Renew()
    {
        var renewal = await _source.RenewAsync(Config(), "T1", _lease, CancellationToken.None);
        if (renewal is SourceRenewal.Renewed r) _lease = _lease with { ExpiresAt = r.Lease.ExpiresAt };
        return renewal;
    }

    private Task<string> Complete() => _source.CompleteAsync(Config(), "T1", _lease, CancellationToken.None);
    private Task<string> Release() => _source.ReleaseAsync(Config(), "T1", _lease, "the agent exited with 1", CancellationToken.None);

    /// <summary>Past the lease of a killed session, also one granted at the end of its call, and past the doubt about the other machine's clock.</summary>
    private void LetTheLeaseRunOut() => _time.Advance(TimeSpan.FromMinutes(2) + BacklogSources.CallTimeout + WorktrackSource.ExpiryGrace + TimeSpan.FromSeconds(1));

    [Fact]
    public async Task Pull_ListsReadyTasks_MostUrgentFirst_WithEveryTag()
    {
        _wt.Add("T1", "Docs", priority: "low", tags: ["agent", "beagleterm"]);
        _wt.Add("T2", "Fix login", priority: "critical", body: "The login page loops.", tags: ["agent", "beagleterm"]);
        _wt.Add("T3", "Taken", status: "doing", tags: ["agent", "beagleterm"]);
        _wt.Add("T4", "One tag only", tags: ["agent"]);

        var pull = await _source.PullAsync(Config(tag: "agent, beagleterm"), CancellationToken.None);

        Assert.True(pull.Complete);
        Assert.Equal(new[] { "T2", "T1" }, pull.Items.Select(i => i.Ref));
        var first = pull.Items[0];
        Assert.Equal("Fix login", first.Title);
        Assert.Equal(BacklogPriority.Urgent, first.Priority);
        Assert.Equal(BacklogPriority.Low, pull.Items[1].Priority);
        Assert.Equal("https://track.example/ui/t/T2", first.Url);
        Assert.Equal(["agent", "beagleterm"], first.Tags);
        Assert.StartsWith("Fix login\n\nThe login page loops.", first.Prompt);
        Assert.Contains("Worktrack task T2 in workspace ws", first.Prompt);
        var args = _wt.LastArgs("task_search");
        Assert.Equal("ws", args.GetProperty("workspace").GetString());
        Assert.Equal("agent", args.GetProperty("tag").GetString());
        Assert.Equal(new[] { "todo" }, args.GetProperty("status").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("https://mine.example/ui/t/T1",
            (await _source.PullAsync(Config(web: "https://mine.example"), CancellationToken.None)).Items.Single(i => i.Ref == "T1").Url);
    }

    /// <summary>What was taken out is ready there, and as urgent as ever: it must not take the places of work that can be imported.</summary>
    [Fact]
    public async Task Pull_LeavesOutWhatWasTakenOut_BeforeItCountsToItsLimit()
    {
        var takenOut = Enumerable.Range(0, WorktrackSource.PullLimit).Select(n => $"OLD{n}").ToList();
        foreach (var id in takenOut) _wt.Add(id, "Taken out", priority: "critical");
        _wt.Add("T1", "Docs", priority: "low");

        var pull = await _source.PullAsync(Config() with { Dismissed = takenOut }, CancellationToken.None);

        Assert.Equal("T1", Assert.Single(pull.Items).Ref);
        Assert.True(pull.Complete);
    }

    /// <summary>What is imported already follows its task, also when it is not among the most urgent any more.</summary>
    [Fact]
    public async Task Pull_NamesEveryReadyTask_MostUrgentFirst()
    {
        _wt.Add("T0", "Lowered", priority: "low");
        for (var n = 0; n < WorktrackSource.PullLimit; n++) _wt.Add($"U{n}", "Urgent", priority: "critical");

        var pull = await _source.PullAsync(Config(), CancellationToken.None);

        Assert.Equal(WorktrackSource.PullLimit + 1, pull.Items.Count);
        Assert.Equal("T0", pull.Items[^1].Ref);
    }

    /// <summary>The address is part of the prompt, and another prompt drops the item's plan.</summary>
    [Fact]
    public async Task Pull_WhileTheWebAddressCannotBeRead_WordsTheTaskAsBefore()
    {
        _wt.Add("T1", "Fix login");
        string? address = "https://track.example/";
        var source = new WorktrackSource(_wt, () => address, _time);
        var before = Assert.Single((await source.PullAsync(Config(), CancellationToken.None)).Items);
        address = null;
        Assert.Equal(before.Prompt, Assert.Single((await source.PullAsync(Config(), CancellationToken.None)).Items).Prompt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Pull_OfATextThatIsTooLong_NeverCutsACharacterInHalf(int shift)
    {
        _wt.Add("T1", "Fix login", body: new string('x', shift) + string.Concat(Enumerable.Repeat("\U0001F600", BacklogRpcHandler.MaxPromptChars)));
        var prompt = Assert.Single((await _source.PullAsync(Config(), CancellationToken.None)).Items).Prompt;
        Assert.Contains("…", prompt);
        Assert.Equal(prompt, JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(prompt)));
    }

    [Fact]
    public async Task Pull_OfAWorkspaceTooLargeToReadWhole_SaysSo()
    {
        _wt.Add("T1", "Fix login");
        _wt.Next = "more"; // every page names another

        Assert.False((await _source.PullAsync(Config(), CancellationToken.None)).Complete);
        Assert.Equal(WorktrackSource.MaxPages, _wt.Calls.Count(c => c.Tool == "task_search"));
        Assert.Equal("more", _wt.LastArgs("task_search").GetProperty("after").GetString());
    }

    [Fact]
    public async Task Pull_WhenWorktrackIsDown_Throws()
    {
        _wt.Down = true;
        await Assert.ThrowsAsync<SourceUnreachableException>(() => _source.PullAsync(Config(), CancellationToken.None));
    }

    [Theory]
    [InlineData("2m", "00:00:30", 30)]
    [InlineData("1h", "00:20:00", 1200)]
    [InlineData("90s", "00:01:00", 30)] // never past a third of the lease
    public async Task Claim_TakesTheChosenTask_RenewingAtTheWorkspaceHeartbeat(string ttl, string beat, int seconds)
    {
        _wt.Add("T0", "Older");
        _wt.Add("T1", "Fix login");
        (_wt.LeaseTtl, _wt.HeartbeatInterval) = (ttl, beat);

        var claim = Assert.IsType<SourceClaim.Claimed>(await Claim());

        Assert.Equal(TimeSpan.FromSeconds(seconds), claim.Lease.RenewEvery);
        Assert.Equal(_time.GetUtcNow().UtcDateTime + WorktrackSource.Span(ttl), claim.Lease.ExpiresAt);
        Assert.Equal("doing", _wt.Tasks["T1"].Status);
        Assert.Equal("todo", _wt.Tasks["T0"].Status);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("BeagleTerm started this"));
    }

    [Fact]
    public async Task Claim_HeldClosedOrGone_IsTaken()
    {
        _wt.Add("T1", "Fix login");
        _wt.GiveTo("T1", "someone");
        _wt.Add("T2", "Closed", status: "done");

        Assert.Equal("someone else holds it", Assert.IsType<SourceClaim.Taken>(await Claim()).Why);
        Assert.Equal("it is closed", Assert.IsType<SourceClaim.Taken>(await Claim("T2")).Why);
        Assert.IsType<SourceClaim.Taken>(await Claim("GONE"));
        Assert.Equal("done", _wt.Tasks["T2"].Status);
    }

    [Fact]
    public async Task Claim_OfABlockedTask_IsTaken_AndLeftOutOfThePullsForAWhile()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].NotReady = "blocked";

        Assert.Equal("another task blocks it", Assert.IsType<SourceClaim.Taken>(await Claim()).Why);
        Assert.Empty((await _source.PullAsync(Config(), CancellationToken.None)).Items);

        _time.Advance(WorktrackSource.NotReadyFor + TimeSpan.FromSeconds(1));
        Assert.Single((await _source.PullAsync(Config(), CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Claim_FromAWorktrackThatHandsOutAnotherTask_GivesItBack_AndSaysToUpdate()
    {
        _wt.Add("T0", "Urgent");
        _wt.Add("T1", "Fix login");
        _wt.HandsOut = "T0";

        Assert.Contains("update it", Assert.IsType<SourceClaim.Unreachable>(await Claim()).Why);
        Assert.Equal((null, "todo"), (_wt.Tasks["T0"].Holder, _wt.Tasks["T0"].Status));
        Assert.Equal((null, "todo"), (_wt.Tasks["T1"].Holder, _wt.Tasks["T1"].Status));

        // Not asked again at every try: each one would take somebody's task for a moment.
        var claims = _wt.Calls.Count(c => c.Tool == "task_claim");
        Assert.IsType<SourceClaim.Unreachable>(await Claim());
        Assert.Equal(claims, _wt.Calls.Count(c => c.Tool == "task_claim"));

        _wt.HandsOut = null; // updated since
        _time.Advance(WorktrackSource.TooOldFor + TimeSpan.FromSeconds(1));
        Assert.IsType<SourceClaim.Claimed>(await Claim());
    }

    [Fact]
    public async Task Claim_FromAWorktrackThatRefusesTheId_SaysToUpdate()
    {
        _wt.Add("T1", "Fix login");
        _wt.RefusesId = true;
        Assert.Contains("update it", Assert.IsType<SourceClaim.Unreachable>(await Claim()).Why);
    }

    [Fact]
    public async Task Claim_WhenWorktrackIsDown_IsUnreachable()
    {
        _wt.Down = true;
        Assert.Null(Assert.IsType<SourceClaim.Unreachable>(await Claim()).MayHoldUntil);
    }

    [Fact]
    public async Task Renew_HeartbeatsTheLease_AndTakesItBackAfterASessionRestart()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        Assert.IsType<SourceRenewal.Renewed>(await Renew());
        Assert.Single(_wt.Calls, c => c.Tool == "task_claim");

        _wt.Reconnect("s2"); // the daemon restarted
        Assert.IsType<SourceRenewal.Renewed>(await Renew());
        Assert.Equal("s2", _wt.Tasks["T1"].Holder);
    }

    [Fact]
    public async Task Renew_AfterSomeoneElseTookIt_IsLost()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        LetTheLeaseRunOut();
        _wt.GiveTo("T1", "someone");

        Assert.Equal("someone else holds it", Assert.IsType<SourceRenewal.Lost>(await Renew()).Why);
        Assert.Equal("someone", _wt.Tasks["T1"].Holder);
    }

    [Theory]
    [InlineData("todo")]
    [InlineData("blocked")]
    [InlineData("done")]
    public async Task Renew_AfterARestart_DoesNotTakeBackATaskTheAgentMovedOn(string status)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Reconnect("s2");
        _wt.Tasks["T1"].Status = status;

        Assert.Equal($"it is {status}", Assert.IsType<SourceRenewal.Lost>(await Renew()).Why);
        Assert.Equal(status, _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_ClosesTheTask_AndLetsTheLeaseGo(bool afterARestart)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        if (afterARestart) _wt.Reconnect("s2");

        Assert.Equal("done", await Complete());
        Assert.Equal("done", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
    }

    /// <summary>A task with no workflow is closed by hand, with a reason; one whose workflow ended is moved to done.</summary>
    [Theory]
    [InlineData(null, "task_close")]
    [InlineData(true, "task_update")]
    public async Task Complete_ClosesTheWayWorktrackAllows(bool? workflowEnded, string verb)
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].WorkflowEnded = workflowEnded;
        await Claim();

        Assert.Equal("done", await Complete());
        Assert.Equal("done", _wt.Tasks["T1"].Status);
        Assert.Single(_wt.Calls, c => c.Tool is "task_close" or "task_update" && c.Tool == verb);
        Assert.DoesNotContain(_wt.Calls, c => c.Tool is "task_close" or "task_update" && c.Tool != verb);
    }

    /// <summary>Only an unfinished workflow means "would not close": anything else is asked again later.</summary>
    [Theory]
    [InlineData("task_close")]
    [InlineData("workflow_get")]
    public async Task Complete_RefusedForAnotherReason_ThrowsAndLeavesTheTask(string verb)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Refuses = (verb, "internal");

        await Assert.ThrowsAsync<SourceUnreachableException>(Complete);
        Assert.Equal("doing", _wt.Tasks["T1"].Status);

        _wt.Refuses = null;
        Assert.Equal("done", await Complete());
    }

    [Fact]
    public async Task Complete_WhoseAnswerWasLost_IsDoneWhenAskedAgain()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.AnswerLost = "task_close";

        await Assert.ThrowsAsync<SourceUnreachableException>(Complete);
        Assert.Equal("already done", await Complete());
        Assert.Null(_wt.Tasks["T1"].Holder);
    }

    [Fact]
    public async Task Complete_WhoseReasonCouldNotBeRecorded_DoesNotBlockTheTask()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].WorkflowEnded = false;
        await Claim();
        _wt.Refuses = ("task_comment", "internal");

        await Assert.ThrowsAsync<SourceUnreachableException>(Complete);
        Assert.Equal("doing", _wt.Tasks["T1"].Status);
    }

    /// <summary>The session goes between the read and the write, and another worker takes the task: their work is not closed.</summary>
    [Fact]
    public async Task Complete_WhenTheTaskIsTakenJustBeforeTheWrite_LeavesItToThem()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.BeforeUpdate = () =>
        {
            _wt.Reconnect("s2");
            LetTheLeaseRunOut();
            _wt.GiveTo("T1", "someone");
            _wt.Tasks["T1"].Version++;
        };

        Assert.Equal("left as it is: someone else holds it", await Complete());
        Assert.Equal(("someone", "doing"), (_wt.Tasks["T1"].Holder, _wt.Tasks["T1"].Status));
    }

    /// <summary>A killed session's lease stands until it runs out: that is not someone else, so it is asked for again.</summary>
    [Fact]
    public async Task Renew_AfterTheSessionWasKilled_WaitsForItsOwnLeaseToRunOut_ThenTakesTheTaskBack()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Crash("s2");

        Assert.IsType<SourceRenewal.Unreachable>(await Renew());
        LetTheLeaseRunOut();
        Assert.IsType<SourceRenewal.Renewed>(await Renew());
        Assert.Equal("s2", _wt.Tasks["T1"].Holder);
    }

    [Fact]
    public async Task Renew_AfterTheSessionWasKilled_IsLostOnceItsLeaseRanOutAndAnotherHasIt()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Crash("s2");
        LetTheLeaseRunOut();
        _wt.GiveTo("T1", "someone");

        Assert.Equal("someone else holds it", Assert.IsType<SourceRenewal.Lost>(await Renew()).Why);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndAfterTheSessionWasKilled_IsAskedAgain_ThenDone(bool succeeded)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Crash("s2");
        Func<Task<string>> end = succeeded ? Complete : Release;

        await Assert.ThrowsAsync<SourceUnreachableException>(end);
        LetTheLeaseRunOut();
        Assert.Equal(succeeded ? "done" : "released, back to todo", await end());
        Assert.Equal(succeeded ? "done" : "todo", _wt.Tasks["T1"].Status);
    }

    /// <summary>The item keeps the lease the claim may have made, so that this daemon, or the next one, knows it for its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_WhoseAnswerWasLost_IsStillOurs(bool sessionKilled)
    {
        _wt.Add("T1", "Fix login");
        _wt.AnswerLost = "task_claim";
        var until = Assert.IsType<SourceClaim.Unreachable>(await Claim()).MayHoldUntil;
        Assert.Equal(_time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2), until);
        var kept = _lease with { ExpiresAt = until };
        if (sessionKilled)
        {
            _wt.Crash("s2");
            Assert.IsType<SourceClaim.Unreachable>(await Claim(last: kept));
            LetTheLeaseRunOut();
        }

        Assert.IsType<SourceClaim.Claimed>(await Claim(last: kept));
        Assert.Equal(sessionKilled ? "s2" : "s1", _wt.Tasks["T1"].Holder);
    }

    /// <summary>The time for the claim is up as the wrong task arrives: it is somebody's, and goes back all the same.</summary>
    [Fact]
    public async Task AnotherTaskHandedOutAsTheClaimRunsOutOfTime_IsStillGivenBack()
    {
        _wt.Add("T0", "Urgent");
        _wt.Add("T1", "Fix login");
        _wt.HandsOut = "T0";
        using var time = new CancellationTokenSource();
        _wt.Granted = time.Cancel;

        Assert.IsType<SourceClaim.Unreachable>(await _source.ClaimAsync(Config(), "T1", Holder, null, time.Token));

        Assert.Equal((null, "todo"), (_wt.Tasks["T0"].Holder, _wt.Tasks["T0"].Status));
    }

    /// <summary>The start goes by this text: it must be the task's own by then, and worded as a pull words it.</summary>
    [Fact]
    public async Task Claim_BringsTheTaskAsItIsNow()
    {
        _wt.Add("T1", "Fix login", tags: "agent");
        await _source.PullAsync(Config(), CancellationToken.None);
        (_wt.Tasks["T1"].Title, _wt.Tasks["T1"].Body, _wt.Tasks["T1"].Priority) = ("Fix logout", "It loops.", "high");
        var pulled = Assert.Single((await _source.PullAsync(Config(), CancellationToken.None)).Items);

        var item = Assert.IsType<SourceClaim.Claimed>(await Claim()).Item;

        Assert.NotNull(item);
        Assert.StartsWith("Fix logout\n\nIt loops.", item.Prompt);
        Assert.Equal(pulled with { Tags = null }, item with { Tags = null });
        Assert.Equal(pulled.Tags, item.Tags);
    }

    /// <summary>Without its text the agent would perhaps begin with an old one: the item waits, and keeps the lease that was granted.</summary>
    [Fact]
    public async Task Claim_WhoseTaskCannotBeReadAfterIt_WaitsWithItsLease()
    {
        _wt.Add("T1", "Fix login");
        _wt.Refuses = ("task_get", "internal");

        var until = Assert.IsType<SourceClaim.Unreachable>(await Claim()).MayHoldUntil;
        Assert.Equal(_time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2), until);
        Assert.Equal("s1", _wt.Tasks["T1"].Holder);

        _wt.Refuses = null;
        Assert.NotNull(Assert.IsType<SourceClaim.Claimed>(await Claim(last: _lease with { ExpiresAt = until })).Item);
    }

    /// <summary>Neither says that nothing was granted: a failure this build does not know, or an answer that names no lease.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_WithAnAnswerThatSettlesNothing_MayStillBeOurs(bool failed)
    {
        _wt.Add("T1", "Fix login");
        _wt.AnswersWith = ("task_claim", failed ? FakeWorktrack.Err("internal") : FakeWorktrack.Ok(new { task = "T1", lease = (object?)null }));

        var until = Assert.IsType<SourceClaim.Unreachable>(await Claim()).MayHoldUntil;
        Assert.Equal(_time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2), until);
        Assert.IsType<SourceClaim.Claimed>(await Claim(last: _lease with { ExpiresAt = until }));
    }

    /// <summary>Killed while an item was starting: the task shows as leased, by the session that is gone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_OfATaskTheLastSessionStillHolds_WaitsForItToRunOut(bool expiryKnown)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Crash("s2");
        var kept = expiryKnown ? _lease : _lease with { ExpiresAt = null };

        Assert.IsType<SourceClaim.Unreachable>(await Claim(last: kept));
        Assert.IsType<SourceClaim.Taken>(await Claim(last: kept with { State = BacklogLease.Released }));
        LetTheLeaseRunOut();
        Assert.IsType<SourceClaim.Claimed>(await Claim(last: kept));
    }

    /// <summary>The agent split its task, say: worktrack hands it out to nobody now, which is not someone else having it.</summary>
    [Theory]
    [InlineData("open_children")]
    [InlineData("blocked")]
    [InlineData("waiting")]
    [InlineData("task_in_backlog")]
    [InlineData("tags_mismatch")]
    public async Task ATaskNotHandedOutAgain_StaysThisRuns_AndIsEndedWithoutALease(string code)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Reconnect("s2");
        _wt.Tasks["T1"].NotReady = code;

        Assert.IsType<SourceRenewal.Unreachable>(await Renew());
        Assert.Equal("done", await Complete());
        Assert.Equal("done", _wt.Tasks["T1"].Status);
    }

    [Fact]
    public async Task Release_OfATaskNotHandedOutAgain_PutsItBackToTodo()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Reconnect("s2");
        _wt.Tasks["T1"].NotReady = "open_children";

        Assert.Equal("released, back to todo", await Release());
        Assert.Equal("todo", _wt.Tasks["T1"].Status);
    }

    /// <summary>Without a lease only the version read guards the write: one who came in between keeps the task.</summary>
    [Fact]
    public async Task Complete_OfATaskNotHandedOut_ThatSomeoneTakesJustBeforeTheWrite_LeavesItToThem()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Reconnect("s2");
        _wt.Tasks["T1"].NotReady = "open_children";
        _wt.BeforeUpdate = () =>
        {
            _wt.GiveTo("T1", "someone");
            _wt.Tasks["T1"].Version++;
        };

        // While this host's own old lease could still stand, "leased" does not say whose it is.
        await Assert.ThrowsAsync<SourceUnreachableException>(Complete);
        LetTheLeaseRunOut();
        Assert.StartsWith("left as it is", await Complete());
        Assert.Equal(("someone", "doing"), (_wt.Tasks["T1"].Holder, _wt.Tasks["T1"].Status));
    }

    [Fact]
    public async Task Complete_ThatCannotMarkItBlocked_SaysWhyOnlyOnce()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].WorkflowEnded = false;
        await Claim();
        // The note is written, the move to blocked is not carried out.
        _wt.RefusesStatus = "blocked";
        await Assert.ThrowsAsync<SourceUnreachableException>(Complete);
        await Assert.ThrowsAsync<SourceUnreachableException>(Complete);

        _wt.RefusesStatus = null;
        Assert.StartsWith("blocked", await Complete());
        Assert.Single(_wt.Tasks["T1"].Comments, c => c.Contains("would not close the task"));
    }

    [Theory]
    [InlineData("task_comment")]
    [InlineData("workspace_list")]
    public async Task Claim_StandsWithoutItsNoteOrTheWorkspacesCadence(string unanswered)
    {
        _wt.Add("T1", "Fix login");
        _wt.Unanswered = unanswered;
        Assert.IsType<SourceClaim.Claimed>(await Claim());
    }

    [Fact]
    public async Task Complete_WhenSomeoneEditsTheTaskMeanwhile_TriesAgainAtTheNewVersion()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.BeforeUpdate = () => _wt.Tasks["T1"].Version++;

        Assert.Equal("done", await Complete());
    }

    [Fact]
    public async Task Complete_WorktrackWontClose_BlocksItWithAComment_SoThatNoRunTakesItAgain()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].WorkflowEnded = false;
        await Claim();

        Assert.Equal("blocked: worktrack would not close it (the step impl is not finished)", await Complete());
        Assert.Equal("blocked", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("the step impl is not finished"));
    }

    [Fact]
    public async Task Complete_AfterTheAgentMovedTheTask_LeavesItAsTheAgentSet()
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        _wt.Tasks["T1"].Status = "blocked";

        Assert.Equal("left blocked, as the agent set it", await Complete());
        Assert.Equal("blocked", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_PutsTheTaskBackToTodo_WithWhy(bool afterARestart)
    {
        _wt.Add("T1", "Fix login");
        await Claim();
        if (afterARestart) _wt.Reconnect("s2");

        Assert.Equal("released, back to todo", await Release());
        Assert.Equal("todo", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("the agent exited with 1"));
    }

    [Fact]
    public async Task TheEndOfATaskSomeoneElseHolds_TouchesNothing()
    {
        _wt.Add("T1", "Fix login", status: "doing");
        _wt.GiveTo("T1", "someone");
        LetTheLeaseRunOut();

        Assert.Equal("not held: someone else holds it", await Release());
        Assert.Equal("left as it is: someone else holds it", await Complete());
        Assert.Equal(("someone", "doing", 1L), (_wt.Tasks["T1"].Holder, _wt.Tasks["T1"].Status, _wt.Tasks["T1"].Version));
        Assert.Empty(_wt.Tasks["T1"].Comments);
    }

    [Fact]
    public void StartNote_NamesTheTask_AndWhoKeepsTheLease()
    {
        var note = _source.StartNote(Config(), "T1", new BacklogLease(Holder, null, null, 30, DateTime.UtcNow, null, BacklogLease.Held))!;
        Assert.Contains("worktrack task T1 (workspace ws)", note);
        Assert.Contains("keeps its lease", note);
    }

    [Theory]
    [InlineData("2m", 120)]
    [InlineData("90s", 90)]
    [InlineData("1h", 3600)]
    [InlineData("1d", 86400)]
    [InlineData("00:00:30", 30)]
    [InlineData("0s", null)]
    [InlineData("soon", null)]
    [InlineData(null, null)]
    public void Durations(string? text, int? seconds) => Assert.Equal(seconds, (int?)WorktrackSource.Span(text)?.TotalSeconds);

    [Fact]
    public void TheWebAddress_IsTheServerInWorktracksOwnConfig()
    {
        Assert.Equal("https://track.example", WorktrackCli.ServerIn(["// server \"https://old\"", "", "  server \"https://track.example\"", "server-name \"x\""]));
        Assert.Null(WorktrackCli.ServerIn(["request-timeout \"30s\""]));
    }

    [Theory]
    [InlineData("ws", null, null, true)]
    [InlineData("", null, null, false)]
    [InlineData("a/b", null, null, false)]
    [InlineData("ws", "agent,beagleterm", null, true)]
    [InlineData("ws", "bad tag", null, false)]
    [InlineData("ws", null, "https://track.example", true)]
    [InlineData("ws", null, "file:///etc", false)]
    public void CheckSettings(string workspace, string? tag, string? web, bool ok)
    {
        var settings = new Dictionary<string, string> { ["workspace"] = workspace };
        if (tag is not null) settings["tag"] = tag;
        if (web is not null) settings["web"] = web;
        Assert.Equal(ok, _source.CheckSettings(settings) is null);
    }

    [Theory]
    [InlineData("lease_held: {\"id\":\"x\"}", "lease_held")]
    [InlineData("lease_lost", "lease_lost")]
    [InlineData("invalid_request: workflow_incomplete: steps", "invalid_request")]
    [InlineData("{\"error\":\"invalid_request\",\"message\":\"m\"}", "invalid_request")]
    [InlineData("{\"problem\":{\"code\":\"leased\",\"path\":\"id\",\"message\":\"m\"}}", "leased")]
    [InlineData("Something went wrong", "")]
    public void ToolResultCode(string text, string code) => Assert.Equal(code, new McpToolResult(true, null, text).Code);

    [Fact]
    public void ToolResultBody_IsTheStructuredAnswer_OrJsonInTheText()
    {
        Assert.Equal(2, new McpToolResult(false, null, "[1,2]").Body!.Value.GetArrayLength());
        Assert.Equal(1, new McpToolResult(false, JsonSerializer.SerializeToElement(new[] { 1 }), "[1,2]").Body!.Value.GetArrayLength());
        Assert.Null(new McpToolResult(false, null, "{ not json").Body);
        Assert.Null(new McpToolResult(false, null, "ok").Body);
        Assert.Equal("held by x", new McpToolResult(true, null, """{"problem":{"code":"leased","path":"id","message":"held by x"}}""").Reason);
        Assert.Equal("plain words", new McpToolResult(true, null, "plain words").Reason);
    }

    [Theory]
    [InlineData("critical", BacklogPriority.Urgent)]
    [InlineData("high", BacklogPriority.High)]
    [InlineData("medium", BacklogPriority.Normal)]
    [InlineData("none", BacklogPriority.Normal)]
    [InlineData(null, BacklogPriority.Normal)]
    [InlineData("low", BacklogPriority.Low)]
    public void Priorities(string? worktrack, string backlog) => Assert.Equal(backlog, WorktrackSource.PriorityOf(worktrack));
}
