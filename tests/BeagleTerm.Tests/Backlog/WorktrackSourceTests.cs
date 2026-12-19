using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The worktrack adapter against a fake of worktrack's MCP server that behaves as the real one was measured to
/// (2026-12-09, worktrack-mcp 1.0.0 on an isolated daemon): a claim records the holder qualified by the MCP session
/// (<c>holder#s:token</c>) and moves the task to doing; another holder's claim answers <c>lease_held: {…}</c>; a
/// heartbeat from a new session answers <c>lease_lost</c> and a claim then takes the lease back; closing a task whose
/// workflow is unfinished answers <c>invalid_request: workflow_incomplete: …</c>; releasing leaves the status as patched.
/// </summary>
public sealed class WorktrackSourceTests
{
    private sealed class FakeTask
    {
        public required string Id;
        public string Title = "";
        public string Content = "";
        public string Status = "todo";
        public string Priority = "none";
        public long Version = 1;
        public string? Holder;
        public bool WorkflowOpen;
        public List<string> Comments = [];
    }

    /// <summary>worktrack-mcp, in memory. <see cref="Session"/> is the MCP session's token; a new one is a reconnect.</summary>
    private sealed class FakeWorktrack : IMcpToolCaller
    {
        public readonly Dictionary<string, FakeTask> Tasks = [];
        public readonly List<(string Tool, JsonElement Args)> Calls = [];
        public string Session = "aaaa000011112222";
        public int HeartbeatSeconds = 1200;
        public int LeaseTtlSeconds = 3600;
        public bool Down;
        public string? NextCursor;

        private string Qualify(string holder) => holder.Contains("#s:") ? holder : holder + "#s:" + Session;

        private static McpToolResult Ok(object body) =>
            new(false, JsonSerializer.SerializeToElement(body), "ok");

        private static McpToolResult Err(string text) => new(true, null, text);

        private object Row(FakeTask t) => new
        {
            id = t.Id, title = t.Title, content = t.Content, workspace = "ws", status = t.Status, version = t.Version,
            priority = t.Priority, leaseHolder = t.Holder, leaseExpiresAt = t.Holder is null ? null : "2026-12-09T14:00:00+00:00",
        };

        public Task<McpToolResult> CallToolAsync(string name, object arguments, CancellationToken ct)
        {
            var a = JsonSerializer.SerializeToElement(arguments);
            lock (Calls) Calls.Add((name, a));
            if (Down) throw new SourceUnreachableException("worktrack could not be started");
            string S(string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            FakeTask? T() => Tasks.GetValueOrDefault(S("id"));
            McpToolResult result = name switch
            {
                "task_search" => Ok(new
                {
                    items = Tasks.Values.Where(t => t.Status == "todo" && t.Holder is null).Select(Row).ToArray(),
                    nextCursor = NextCursor,
                }),
                "workspace_get" => Ok(new { name = S("name"), leaseTtlSeconds = LeaseTtlSeconds, heartbeatSeconds = HeartbeatSeconds }),
                "task_claim" => Claim(T(), S("leaseHolder")),
                "lease_heartbeat" => T() is { } h && h.Holder == Qualify(S("leaseHolder"))
                    ? Ok(new { leaseHolder = h.Holder, leaseExpiresAt = "2026-12-09T15:00:00+00:00" })
                    : Err("lease_lost"),
                "task_get" => T() is { } g ? Ok(Row(g)) : Err("not_found: no task"),
                "task_update" => Update(T(), a),
                "task_comment_add" => Comment(T(), S("body")),
                _ => Err("invalid_request: unknown tool"),
            };
            return Task.FromResult(result);
        }

        private McpToolResult Claim(FakeTask? t, string holder)
        {
            if (t is null) return Err("not_found: no such task");
            var q = Qualify(holder);
            // A dead session's lease is adopted by its holder (worktrack's SessionLeaseTakeover).
            if (t.Holder is { } h && h != q && !h.StartsWith(holder + "#s:", StringComparison.Ordinal))
                return Err("lease_held: " + JsonSerializer.Serialize(Row(t)));
            t.Holder = q;
            if (t.Status == "todo") t.Status = "doing";
            t.Version++;
            return Ok(new { task = Row(t) });
        }

        private McpToolResult Update(FakeTask? t, JsonElement a)
        {
            if (t is null) return Err("not_found");
            if (a.GetProperty("version").GetInt64() != t.Version) return Err("version_conflict: stale");
            var holder = a.TryGetProperty("leaseHolder", out var lh) ? Qualify(lh.GetString()!) : null;
            if (t.Holder is not null && t.Holder != holder) return Err("lease_held: not yours");
            var patch = a.GetProperty("patch");
            if (patch.TryGetProperty("status", out var st))
            {
                if (st.GetString() == "done" && t.WorkflowOpen) return Err("invalid_request: workflow_incomplete: blocking steps -> impl (pending)");
                t.Status = st.GetString()!;
            }
            if (a.TryGetProperty("releaseLease", out var rl) && rl.GetBoolean()) t.Holder = null;
            t.Version++;
            return Ok(new { id = t.Id, version = t.Version, status = t.Status });
        }

        private McpToolResult Comment(FakeTask? t, string body)
        {
            if (t is null) return Err("not_found");
            t.Comments.Add(body);
            return Ok(new { id = "c1" });
        }

        public void Add(string id, string title, string status = "todo", string priority = "none", string content = "body") =>
            Tasks[id] = new FakeTask { Id = id, Title = title, Status = status, Priority = priority, Content = content };

        public JsonElement LastArgs(string tool)
        {
            lock (Calls) return Calls.Last(c => c.Tool == tool).Args;
        }
    }

    private const string Holder = "beagleterm@box/bl_0123456789";
    private readonly FakeWorktrack _wt = new();
    private readonly WorktrackSource _source;

    public WorktrackSourceTests() => _source = new WorktrackSource(_wt, () => "https://track.example/");

    private static BacklogSourceConfig Config(string? tag = null, string? web = null)
    {
        var settings = new Dictionary<string, string> { ["workspace"] = "ws" };
        if (tag is not null) settings["tag"] = tag;
        if (web is not null) settings["web"] = web;
        return new BacklogSourceConfig { Id = "src_1", Kind = "worktrack", Project = "p", ProjectName = "P", Settings = settings };
    }

    [Fact]
    public async Task Pull_ListsClaimableTasks_MappedToBacklogItems()
    {
        _wt.Add("T1", "Fix login", priority: "critical", content: "The login page loops.");
        _wt.Add("T2", "Docs", priority: "low");
        _wt.Add("T3", "Taken", status: "doing");

        var pull = await _source.PullAsync(Config(tag: "agent, beagleterm"), CancellationToken.None);

        Assert.True(pull.Complete);
        Assert.Equal(new[] { "T1", "T2" }, pull.Items.Select(i => i.Ref));
        var t1 = pull.Items[0];
        Assert.Equal("Fix login", t1.Title);
        Assert.Equal(BacklogPriority.Urgent, t1.Priority);
        Assert.Equal(BacklogPriority.Low, pull.Items[1].Priority);
        Assert.Equal("https://track.example/ui/tasks/T1", t1.Url);
        Assert.StartsWith("Fix login\n\nThe login page loops.", t1.Prompt);
        Assert.Contains("Worktrack task T1 in workspace ws", t1.Prompt);
        var args = _wt.LastArgs("task_search");
        Assert.True(args.GetProperty("claimableOnly").GetBoolean());
        Assert.Equal("ws", args.GetProperty("workspace").GetString());
        Assert.Equal(new[] { "agent", "beagleterm" }, args.GetProperty("tags").EnumerateArray().Select(e => e.GetString()));

        _wt.NextCursor = "more";
        Assert.False((await _source.PullAsync(Config(web: "https://mine.example"), CancellationToken.None)).Complete);
        Assert.Equal("https://mine.example/ui/tasks/T1",
            (await _source.PullAsync(Config(web: "https://mine.example"), CancellationToken.None)).Items[0].Url);
    }

    [Fact]
    public async Task Pull_WhenWorktrackIsDown_Throws()
    {
        _wt.Down = true;
        await Assert.ThrowsAsync<SourceUnreachableException>(() => _source.PullAsync(Config(), CancellationToken.None));
    }

    [Fact]
    public async Task Claim_TakesTheSessionLease_RenewingAtTheWorkspaceHeartbeat()
    {
        _wt.Add("T1", "Fix login");
        _wt.HeartbeatSeconds = 300;

        var claim = Assert.IsType<SourceClaim.Claimed>(await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None));

        Assert.Equal(Holder + "#s:" + _wt.Session, claim.Lease.Grant);
        Assert.Equal(TimeSpan.FromSeconds(300), claim.Lease.RenewEvery);
        Assert.Equal("doing", _wt.Tasks["T1"].Status);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("BeagleTerm started this"));
    }

    [Fact]
    public async Task Claim_HeldBySomeoneElse_IsTaken()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].Holder = "drain@buildhost3#s:ffff";

        var taken = Assert.IsType<SourceClaim.Taken>(await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None));
        Assert.Equal("someone else holds it", taken.Why);
        Assert.IsType<SourceClaim.Taken>(await _source.ClaimAsync(Config(), "GONE", Holder, CancellationToken.None));
    }

    [Fact]
    public async Task Claim_OnATaskClosedMeanwhile_IsTaken_AndTheLeaseGivenBack()
    {
        _wt.Add("T1", "Fix login", status: "done");

        var taken = Assert.IsType<SourceClaim.Taken>(await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None));

        Assert.Equal("it is done", taken.Why);
        Assert.Null(_wt.Tasks["T1"].Holder);
        Assert.Equal("done", _wt.Tasks["T1"].Status);
    }

    [Fact]
    public async Task Claim_WhenWorktrackIsDownOrRefusesOddly_IsUnreachable()
    {
        _wt.Down = true;
        Assert.IsType<SourceClaim.Unreachable>(await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None));
    }

    [Fact]
    public async Task Renew_HeartbeatsTheLease_AndTakesItBackAfterASessionRestart()
    {
        _wt.Add("T1", "Fix login");
        await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None);

        Assert.IsType<SourceRenewal.Renewed>(await _source.RenewAsync(Config(), "T1", Holder, CancellationToken.None));

        _wt.Session = "bbbb000011112222"; // the daemon restarted: a new MCP session
        var renewed = Assert.IsType<SourceRenewal.Renewed>(await _source.RenewAsync(Config(), "T1", Holder, CancellationToken.None));
        Assert.Equal(Holder + "#s:bbbb000011112222", renewed.Lease.Grant);
    }

    [Fact]
    public async Task Renew_AfterSomeoneElseTookIt_IsLost()
    {
        _wt.Add("T1", "Fix login");
        await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None);
        _wt.Tasks["T1"].Holder = "human@laptop#s:9999";

        var lost = Assert.IsType<SourceRenewal.Lost>(await _source.RenewAsync(Config(), "T1", Holder, CancellationToken.None));
        Assert.Equal("someone else holds it", lost.Why);
    }

    [Fact]
    public async Task Complete_ClosesTheTask_AndLetsTheLeaseGo()
    {
        _wt.Add("T1", "Fix login");
        await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None);

        Assert.Equal("done", await _source.CompleteAsync(Config(), "T1", Holder, CancellationToken.None));
        Assert.Equal("done", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
    }

    [Fact]
    public async Task Complete_WorktrackWontClose_MovesItToReviewWithAComment()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].WorkflowOpen = true;
        await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None);

        var outcome = await _source.CompleteAsync(Config(), "T1", Holder, CancellationToken.None);

        Assert.StartsWith("review: worktrack would not close it", outcome);
        Assert.Contains("workflow_incomplete", outcome);
        Assert.Equal("review", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("Moved to review"));
    }

    [Fact]
    public async Task Complete_AfterTheAgentMovedTheTask_LeavesItAsTheAgentSet()
    {
        _wt.Add("T1", "Fix login");
        await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None);
        _wt.Tasks["T1"].Status = "blocked";

        Assert.Equal("left blocked, as the agent set it", await _source.CompleteAsync(Config(), "T1", Holder, CancellationToken.None));
        Assert.Equal("blocked", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
    }

    [Fact]
    public async Task Release_PutsTheTaskBackToTodo_WithWhy()
    {
        _wt.Add("T1", "Fix login");
        await _source.ClaimAsync(Config(), "T1", Holder, CancellationToken.None);

        Assert.Equal("released, back to todo", await _source.ReleaseAsync(Config(), "T1", Holder, "the agent exited with 1", CancellationToken.None));
        Assert.Equal("todo", _wt.Tasks["T1"].Status);
        Assert.Null(_wt.Tasks["T1"].Holder);
        Assert.Contains(_wt.Tasks["T1"].Comments, c => c.Contains("the agent exited with 1"));
    }

    [Fact]
    public async Task Release_OfALeaseNoLongerOurs_TouchesNothing()
    {
        _wt.Add("T1", "Fix login");
        _wt.Tasks["T1"].Holder = "other@host#s:1";
        _wt.Tasks["T1"].Status = "doing";

        Assert.Equal("not held (doing)", await _source.ReleaseAsync(Config(), "T1", Holder, "x", CancellationToken.None));
        Assert.Equal("other@host#s:1", _wt.Tasks["T1"].Holder);
    }

    [Fact]
    public void StartNote_NamesTheTaskAndTheGrant()
    {
        var lease = new BacklogLease(Holder, Holder + "#s:abc", null, 300, DateTime.UtcNow, null, BacklogLease.Held);
        var note = _source.StartNote(Config(), "T1", lease)!;
        Assert.Contains("worktrack task T1 (workspace ws)", note);
        Assert.Contains($"leaseHolder \"{Holder}#s:abc\"", note);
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
    [InlineData("Something went wrong", "")]
    public void ToolResultCode(string text, string code) => Assert.Equal(code, new McpToolResult(true, null, text).Code);

    [Theory]
    [InlineData("critical", BacklogPriority.Urgent)]
    [InlineData("high", BacklogPriority.High)]
    [InlineData("medium", BacklogPriority.Normal)]
    [InlineData("none", BacklogPriority.Normal)]
    [InlineData(null, BacklogPriority.Normal)]
    [InlineData("low", BacklogPriority.Low)]
    public void Priorities(string? worktrack, string backlog) => Assert.Equal(backlog, WorktrackSource.PriorityOf(worktrack));
}
