using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The worktrack adapter against a fake of <c>worktrack mcp</c> (v2) that answers in the shapes and by the rules of the real
/// one: a success is JSON in the text, a refusal <c>{"problem":{"code","path","message"}}</c>; the lease belongs to the MCP
/// session that claimed it, and ends with it; a claim by id takes that task or says why not; a patch does not touch the
/// lease; a task whose workflow is unfinished cannot be done.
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
        public bool WorkflowOpen;
        public string? NotReady;
        public List<string> Comments = [];
    }

    private sealed class FakeWorktrack : IMcpToolCaller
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

        /// <summary>The session ends as worktrack ends it: its leases are released and the statuses stay.</summary>
        public void Reconnect(string session)
        {
            foreach (var t in Tasks.Values.Where(t => t.Holder == Session)) t.Holder = null;
            Session = session;
        }

        private static McpToolResult Ok(object body) => new(false, null, JsonSerializer.Serialize(body));

        private static McpToolResult Err(string code, string message = "no") =>
            new(true, null, JsonSerializer.Serialize(new { problem = new { code, path = "id", message } }));

        private static object Row(FakeTask t) => new
        {
            id = t.Id, title = t.Title, body = t.Body, workspace = "ws", status = t.Status, version = t.Version,
            priority = t.Priority, tags = t.Tags,
        };

        public Task<McpToolResult> CallToolAsync(string name, object arguments, CancellationToken ct)
        {
            var a = JsonSerializer.SerializeToElement(arguments);
            lock (Calls) Calls.Add((name, a));
            if (Down) throw new SourceUnreachableException("worktrack could not be started");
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
                "task_heartbeat" => t?.Holder == Session ? Ok(LeaseOf(t)) : Err("not_held", "this session holds no lease on it"),
                "task_release" => Release(t),
                "task_get" => t is null ? Err("not_found") : Ok(new { task = Row(t), comments = Array.Empty<object>(), links = Array.Empty<object>() }),
                "task_update" => Update(t, a),
                "task_comment" => Comment(t, S("body")),
                _ => Err("unknown_verb"),
            };
            return Task.FromResult(result);
        }

        private object LeaseOf(FakeTask t) => new { taskId = t.Id, holder = t.Holder, epoch = 1, expiresAt = "2026-12-09T14:00:00+00:00" };

        private McpToolResult Claim(FakeTask? t)
        {
            if (RefusesId) return Err("unknown_argument", "task_claim takes no id");
            if (HandsOut is not null) t = Tasks[HandsOut];
            if (t is null) return Err("not_in_workspace");
            if (t.Status is "done" or "cancelled") return Err("task_closed");
            if (t.Holder is not null) return Err("leased");
            if (t.NotReady is { } why) return Err(why);
            t.Holder = Session;
            t.Status = "doing";
            t.Version++;
            return Ok(new { task = Row(t), lease = LeaseOf(t) });
        }

        private McpToolResult Release(FakeTask? t)
        {
            if (t?.Holder != Session) return Err("not_held");
            t.Holder = null;
            return Ok(new { released = true });
        }

        private McpToolResult Update(FakeTask? t, JsonElement a)
        {
            BeforeUpdate?.Invoke();
            BeforeUpdate = null;
            if (t is null) return Err("not_found");
            if (a.GetProperty("expectedVersion").GetInt64() != t.Version) return Err("version_conflict", "it changed since");
            var status = a.GetProperty("patch").GetProperty("status").GetString()!;
            if (status == "done" && t.WorkflowOpen) return Err("workflow_open", "the step impl is not finished");
            t.Status = status;
            t.Version++;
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
    private readonly FakeWorktrack _wt = new();
    private readonly WorktrackSource _source;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));

    public WorktrackSourceTests() => _source = new WorktrackSource(_wt, () => "https://track.example/", _time);

    private static BacklogSourceConfig Config(string? tag = null, string? web = null)
    {
        var settings = new Dictionary<string, string> { ["workspace"] = "ws" };
        if (tag is not null) settings["tag"] = tag;
        if (web is not null) settings["web"] = web;
        return new BacklogSourceConfig { Id = "src_1", Kind = "worktrack", Project = "p", ProjectName = "P", Settings = settings };
    }

    private Task<SourceClaim> Claim(string id = "T1") => _source.ClaimAsync(Config(), id, Holder, CancellationToken.None);
    private Task<SourceRenewal> Renew() => _source.RenewAsync(Config(), "T1", Holder, CancellationToken.None);
    private Task<string> Complete() => _source.CompleteAsync(Config(), "T1", Holder, CancellationToken.None);
    private Task<string> Release() => _source.ReleaseAsync(Config(), "T1", Holder, "the agent exited with 1", CancellationToken.None);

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
        Assert.StartsWith("Fix login\n\nThe login page loops.", first.Prompt);
        Assert.Contains("Worktrack task T2 in workspace ws", first.Prompt);
        var args = _wt.LastArgs("task_search");
        Assert.Equal("ws", args.GetProperty("workspace").GetString());
        Assert.Equal("agent", args.GetProperty("tag").GetString());
        Assert.Equal(new[] { "todo" }, args.GetProperty("status").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("https://mine.example/ui/t/T1",
            (await _source.PullAsync(Config(web: "https://mine.example"), CancellationToken.None)).Items.Single(i => i.Ref == "T1").Url);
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
        Assert.Equal(new DateTime(2026, 12, 9, 14, 0, 0, DateTimeKind.Utc), claim.Lease.ExpiresAt);
        Assert.Equal("doing", _wt.Tasks["T1"].Status);
        Assert.Equal("todo", _wt.Tasks["T0"].Status);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("BeagleTerm started this"));
    }

    [Fact]
    public async Task Claim_HeldClosedOrGone_IsTaken()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].Holder = "someone";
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
        Assert.Null(_wt.Tasks["T0"].Holder);
        Assert.Null(_wt.Tasks["T1"].Holder);

        (_wt.HandsOut, _wt.RefusesId) = (null, true);
        Assert.Contains("update it", Assert.IsType<SourceClaim.Unreachable>(await Claim()).Why);
    }

    [Fact]
    public async Task Claim_WhenWorktrackIsDown_IsUnreachable()
    {
        _wt.Down = true;
        Assert.IsType<SourceClaim.Unreachable>(await Claim());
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
        _wt.Tasks["T1"].Holder = "someone";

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
        _wt.Tasks["T1"].WorkflowOpen = true;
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
        _wt.Tasks["T1"].Holder = "someone";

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
        Assert.Equal("https://track.example", WorktrackSource.WebBaseIn(["// server \"https://old\"", "", "  server \"https://track.example\"", "server-name \"x\""]));
        Assert.Null(WorktrackSource.WebBaseIn(["request-timeout \"30s\""]));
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
