using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// tman 0.24's queue controls end to end inside the daemon, against a fake tman: the queue report's new fields reach the
/// snapshot (priority, the false-bottleneck mark, start-now, predictions, the trust mode), and <c>fleet.startNow</c> /
/// <c>fleet.prio</c> send exactly the tman (and fleet-run) commands they should — to whom, and only for whom they may.
/// Nothing here runs a real tman.
/// </summary>
public sealed class FleetQueueControlTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly HashSet<string> _live = [];
    private readonly List<string> _issued = [];

    public void Dispose()
    {
        foreach (var pid in _issued) ProcessTokens.Revoke(pid);
    }

    /// <summary>Within its usual length, on any day the test is run.</summary>
    private static readonly string AnHourAgo = DateTimeOffset.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>One queue with a running job and two waiters: one a false bottleneck (measuredSince), one a real shortage.</summary>
    internal static string Queue(string mineLabel = "p-nobody") => $$$"""
        {"schema":1,"host":{"cores":8,"memMb":16384},
         "queues":[{"name":"default","budget":{"cores":4,"memMb":8192},"booked":{"cores":4,"memMb":4096},"free":{"cores":0,"memMb":4096},
           "probe":{"cores":1,"memMb":1024,"admitsNow":false,"bookedAdmitsNow":false,"measuredAdmitsNow":true},
           "measured":{"mode":"observe","freeCores":2.5,"freeMemMb":9000,"inUseMb":5000,"busyCores":1.5,"toComeMb":800,"toComeCores":0,"marginMb":1600,"margin":0.1,"closed":null},
           "admitted":[{"id":"r-run","state":"running","command":"dotnet test --secret=NO","cores":4,"memMb":4096,"queuedAt":"2026-12-19T10:00:00Z","admittedAt":"{{{AnHourAgo}}}",
                        "predictedEndAt":"2099-01-01T00:00:00Z","predicted":{"memMb":1200,"cores":4,"wallSeconds":604800,"runs":12},"toComeMb":800,"restPeakMb":1200,"labels":{"kind":"test","repo":"proj-a"}}],
           "waiting":[{"id":"w-false","state":"queued","command":"cargo build","cores":2,"memMb":2048,"position":1,"queuedAt":"2026-12-19T10:05:00Z",
                       "waitedSeconds":600,"priority":0,"measuredSince":"2026-12-19T10:06:00Z","startNowAt":null,"startNowBy":null,"waitingOn":null,
                       "predicted":{"memMb":1500,"cores":1.5,"wallSeconds":420,"runs":12},"predictedStartAt":"2099-01-01T00:10:00Z","predictedWallSeconds":420,
                       "labels":{"kind":"build","repo":"proj-a","btproc":"{{{mineLabel}}}"}},
                      {"id":"w-short","state":"queued","command":"make","cores":2,"memMb":8192,"position":2,"queuedAt":"2026-12-19T10:07:00Z",
                       "waitedSeconds":480,"priority":-2,"measuredSince":null,"startNowAt":"2026-12-19T10:09:00Z","startNowBy":"user","waitingOn":"memory pressure",
                       "labels":{"kind":"build","repo":"proj-b"}}]}]}
        """;

    // ---- the report reaches the snapshot -------------------------------------------------------------

    [Fact]
    public void TheQueueReport_ReadsTman024sFields()
    {
        var report = TmanJson.ParseQueue(Queue())!;
        var q = report.Queues[0];
        Assert.Equal("observe", q.Measured!.Mode);
        Assert.Equal(9000, q.Measured.FreeMemMb);
        Assert.Null(q.Measured.Closed);
        Assert.True(q.Measured.MeasuredAdmitsNow);
        Assert.False(q.Measured.AdmitsNow);

        var f = q.Entries.Single(e => e.Id == "w-false").Queueing!;
        Assert.Equal(0, f.Priority);
        Assert.NotNull(f.MeasuredSince);
        Assert.Equal(1500, f.PredictedMemMb);
        Assert.Equal(1.5, f.PredictedCores);
        var s = q.Entries.Single(e => e.Id == "w-short").Queueing!;
        Assert.Equal(-2, s.Priority);
        Assert.Equal("memory pressure", s.WaitingOn);
        Assert.Equal("user", s.StartNowBy);
        var r = q.Entries.Single(e => e.Id == "r-run").Queueing!;
        Assert.Equal(800, r.ToComeMb);
        Assert.Equal(1200, r.RestPeakMb);
    }

    [Fact]
    public void AnOlderTman_HasNoQueueing_AndOffersNoQueueControls()
    {
        const string old = """
            {"schema":1,"queues":[{"name":"default","budget":{"cores":4,"memMb":8192},"booked":{"cores":0,"memMb":0},"free":{"cores":4,"memMb":8192},
              "waiting":[{"id":"w1","state":"queued","command":"make","cores":1,"memMb":1024,"position":1}]}]}
            """;
        var report = TmanJson.ParseQueue(old)!;
        var e = report.Queues[0].Entries.Single();
        Assert.Null(e.Queueing);
        Assert.Null(report.Queues[0].Measured);
        Assert.Equal(new[] { "cancel" }, FleetAggregator.ActionsOf(e));
    }

    [Fact]
    public async Task TheSnapshot_MarksAFalseBottleneck_ARealShortage_ThePriority_AndTheTrustMode()
    {
        var (h, alloc) = await NewHandler(Queue());
        using var _h = h;
        using var _a = alloc;
        var snap = alloc.Snapshot();
        var machine = snap.Machines.Single();
        Assert.Equal("observe", machine.TrustMode);
        Assert.Equal("observe", machine.Queues.Single().Measured!.Mode);

        var f = snap.Allocations.Single(a => a.Id == "w-false");
        Assert.Equal("false", f.Bottleneck);
        Assert.Equal(0, f.Priority);
        Assert.NotNull(f.MeasuredSince);
        Assert.Equal(new[] { "cancel", "start-now", "prio" }, f.Actions);
        Assert.Equal(DateTimeOffset.Parse("2099-01-01T00:10:00Z").ToUnixTimeMilliseconds(), f.EstimatedStartAt);
        Assert.Equal(420, f.PredictedWallSeconds);
        Assert.Equal("proj-a", f.Repo);

        var s = snap.Allocations.Single(a => a.Id == "w-short");
        Assert.Equal("shortage", s.Bottleneck);
        Assert.Equal("memory pressure", s.WaitingOn);
        Assert.NotNull(s.StartNowAt);

        var r = snap.Allocations.Single(a => a.Id == "r-run");
        Assert.Null(r.Bottleneck);
        Assert.Equal(new[] { "cancel" }, r.Actions);
        Assert.Equal(DateTimeOffset.Parse("2099-01-01T00:00:00Z").ToUnixTimeMilliseconds(), r.EstimatedEndAt);
        Assert.Equal(800, r.ToComeMb);

        // Wire: what the panel reads, camelCased; the run's arguments never.
        var json = JsonSerializer.Serialize(snap, JsonRpcProtocol.SerializerOptions);
        Assert.Contains("\"bottleneck\":\"false\"", json);
        Assert.Contains("\"trustMode\":\"observe\"", json);
        Assert.DoesNotContain("--secret", json);
    }

    // ---- who may ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("fleet.release", "release it")]
    [InlineData("fleet.renew", "renew it")]
    [InlineData("fleet.unreserve", "end it")]
    [InlineData("fleet.cancel", "cancel it")]
    [InlineData("fleet.retry", "retry it")]
    [InlineData("fleet.startNow", "start it now")]
    [InlineData("fleet.prio", "change its priority")]
    public void NotYours_SaysWhatWasRefused(string method, string says)
    {
        var text = FleetRpcHandler.RefusalText(method, "not-yours");
        Assert.StartsWith("Refused: ", text);
        Assert.EndsWith(says, text);
        Assert.Equal(method is "fleet.release" or "fleet.renew", text.Contains("lease"));
        Assert.Equal(FleetRpcHandler.Reasons["busy"], FleetRpcHandler.RefusalText(method, "busy"));
    }

    [Theory]
    // byWindow, force, mine → refusal
    [InlineData(true, false, true, null)]
    [InlineData(true, false, false, "force-required")]
    [InlineData(true, true, false, null)]
    [InlineData(false, false, true, null)]
    [InlineData(false, true, false, "not-yours")]
    public void TheRule_TheUserMayDoAnything_AnAgentItsOwnRun(bool byWindow, bool force, bool mine, string? refusal) =>
        Assert.Equal(refusal, FleetQueueControl.Refusal(byWindow, force, mine));

    [Theory]
    [InlineData(true, false, true, null)]
    [InlineData(true, false, false, "force-required")]
    [InlineData(true, true, false, null)]
    [InlineData(false, true, true, "start-is-the-users")]
    [InlineData(false, true, false, "not-yours")]
    public void TheRule_OnlyTheUserStartsARunNow(bool byWindow, bool force, bool mine, string? refusal) =>
        Assert.Equal(refusal, FleetQueueControl.StartRefusal(byWindow, force, mine));

    [Theory]
    // byWindow, force, own, asked, the project now (null: unread), its waiters now ("?": unreported) → refusal
    [InlineData(true, false, false, -2, null, "", "force-required")]
    [InlineData(true, true, false, 5, null, "", null)]              // the user: anything, whatever it is now
    [InlineData(false, true, false, -9, 0, "", "not-your-project")]
    [InlineData(false, false, true, -3, 0, "0,0", null)]
    [InlineData(false, false, true, 0, 0, "", null)]
    [InlineData(false, false, true, 1, 0, "", "not-lower")]
    [InlineData(false, false, true, 0, -5, "", "not-lower")]        // -5 -> 0 is a raise
    [InlineData(false, false, true, 0, 5, "5,5", null)]             // the user's +5 -> 0 is lower
    [InlineData(false, false, true, 0, 5, "5,-2", "not-lower")]     // but not for a run already at -2
    [InlineData(false, false, true, -9, null, "", "priority-unknown")]
    [InlineData(false, false, true, -9, 0, "0,?", "priority-unknown")]
    public void AProject_AnAgentMayOnlyLowerItsOwn(bool byWindow, bool force, bool own, int asked, int? project, string waiting, string? refusal)
    {
        var now = project is { } p
            ? new ProjectPriorities(p, waiting.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(w => w == "?" ? (int?)null : int.Parse(w)).ToList())
            : null;
        Assert.Equal(refusal, FleetQueueControl.ProjectRefusal(byWindow, force, own, asked, now));
    }

    [Theory]
    [InlineData("priorities-begin\npriorities-end\n", 0)]
    [InlineData("motd\npriorities-begin\nproj-a -5\nproj-ab 9\n\npriorities-end\n", -5)]
    [InlineData("priorities-begin\nproj-a 3\nproj-a 12\nproj-a 4\npriorities-end\n", 4)]
    [InlineData("priorities-begin\nproj-a -5\n", null)]   // cut off, or cat failed
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheHubsPriorities_ReadAsFleetRunReadsThem_AndAPartialAnswerIsUnread(string? output, int? priority) =>
        Assert.Equal(priority, FleetQueueControl.ProjectPriorityIn(output, "proj-a"));

    [Fact]
    public void TheCommandLines_AreExact_AndAReasonMustBeSafeOnEveryShell()
    {
        Assert.Equal(new[] { "start-now", "w1", "--reason", "go", "--json" }, FleetQueueControl.StartNowArgs("w1", "go"));
        Assert.Equal(new[] { "prio", "w1", "-3", "--json" }, FleetQueueControl.PrioArgs("w1", -3));
        Assert.Equal(new[] { "prio", "--label", "repo=proj-a", "4", "--json" }, FleetQueueControl.ProjectPrioArgs("proj-a", 4));
        Assert.Equal(new[] { "prio", "--project", "proj-a", "4", "--json" }, FleetQueueControl.FleetRunProjectPrioArgs("proj-a", 4));
        Assert.Equal("started now from BeagleTerm by the user", FleetQueueControl.CleanReason(null));
        Assert.Null(FleetQueueControl.CleanReason("$(rm -rf ~)"));
        Assert.False(FleetQueueControl.ValidRepo("a=b"));
        Assert.False(FleetQueueControl.ValidRepo("a b"));
        Assert.True(FleetQueueControl.ValidRepo("beagle-term"));
    }

    [Fact]
    public void TheAnswer_NamesWhatChanged_AndExit3IsNothingMatched()
    {
        var changed = FleetQueueControl.ParseChanged(
            """{"changed":[{"id":"w1","name":"build","queue":"default","priority":3,"startNowAt":"2026-12-19T10:00:00Z"}]}""", "build-a");
        var c = Assert.Single(changed);
        Assert.Equal(("w1", 3, "build-a"), (c.Id, c.Priority, c.Machine));
        Assert.NotNull(c.StartNowAt);
        Assert.Empty(FleetQueueControl.ParseChanged("not json", "build-a"));
        Assert.Equal("not-found", FleetQueueControl.FailureOf(new TmanResult(3, "", "", false, false), viaSsh: false));
        Assert.Equal("unreachable", FleetQueueControl.FailureOf(new TmanResult(255, "", "", false, false), viaSsh: true));
        Assert.Null(FleetQueueControl.FailureOf(new TmanResult(0, "{}", "", false, false), viaSsh: false));
    }

    // ---- the RPCs -----------------------------------------------------------------------------------

    [Fact]
    public async Task StartNow_FromTheWindow_SendsTmanStartNow_AfterTheUsersConfirm()
    {
        var calls = new List<IReadOnlyList<string>>();
        var (h, alloc) = await NewHandler(Queue(), calls);
        using var _h = h;
        using var _a = alloc;
        var window = NewWindow();

        Assert.Equal("force-required", Reason(await Call(h, window, "fleet.startNow", new { machine = "testbox", allocationId = "w-false" })));
        Assert.DoesNotContain(calls, c => c[0] == "start-now");

        var reply = await Call(h, window, "fleet.startNow", new { machine = "testbox", allocationId = "w-false", force = "user" });
        var started = Assert.Single(calls, c => c[0] == "start-now");
        Assert.Equal(new[] { "start-now", "w-false", "--reason", "started now from BeagleTerm by the user", "--json" }, started);
        Assert.Equal("w-false", reply.GetProperty("result").GetProperty("changed")[0].GetProperty("id").GetString());

        // What the guard still holds it on comes back with the answer.
        var held = await Call(h, window, "fleet.startNow", new { machine = "testbox", allocationId = "w-short", force = "user" });
        Assert.Equal("memory pressure", held.GetProperty("result").GetProperty("waitingOn").GetString());

        Assert.Equal("not-waiting", Reason(await Call(h, window, "fleet.startNow", new { machine = "testbox", allocationId = "r-run", force = "user" })));
        Assert.Equal("not-found", Reason(await Call(h, window, "fleet.startNow", new { machine = "testbox", allocationId = "w-gone", force = "user" })));
        Assert.Equal("bad-request", Reason(await Call(h, window, "fleet.startNow", new { allocationId = "w;rm", force = "user" })));
    }

    [Fact]
    public async Task AnAgent_LowersItsOwnRun_NeverAnothers_AndRaisesOrStartsNone()
    {
        var mine = Terminal(out var minePid);
        var theirs = Terminal(out _);
        var calls = new List<IReadOnlyList<string>>();
        var (h, alloc) = await NewHandler(Queue(mineLabel: minePid), calls);
        using var _h = h;
        using var _a = alloc;

        Assert.Equal("not-yours", Reason(await Call(h, NewPeer(), "fleet.startNow", new { allocationId = "w-false", callerToken = theirs, force = "user" })));
        Assert.Equal("not-yours", Reason(await Call(h, NewPeer(), "fleet.prio", new { allocationId = "w-short", priority = -5, callerToken = mine })));
        Assert.Equal("no-identity", Reason(await Call(h, NewPeer(), "fleet.prio", new { allocationId = "w-false", priority = 1 })));
        Assert.Empty(calls.Where(c => c[0] is "start-now" or "prio"));

        // Its own run or not, with whatever reason, and force is a window's word.
        Assert.Equal("start-is-the-users", Reason(await Call(h, NewPeer(), "fleet.startNow",
            new { allocationId = "w-false", callerToken = mine, reason = "tests are blocking the PR", force = "user" })));
        Assert.DoesNotContain(calls, c => c[0] == "start-now");
        await Call(h, NewWindow(), "fleet.startNow", new { allocationId = "w-false", reason = "the user said so", force = "user" });
        Assert.Equal(new[] { "start-now", "w-false", "--reason", "the user said so", "--json" }, calls.Single(c => c[0] == "start-now"));
        await Call(h, NewPeer(), "fleet.prio", new { allocationId = "w-false", priority = -4, callerToken = mine });
        Assert.Equal(new[] { "prio", "w-false", "-4", "--json" }, calls.Single(c => c[0] == "prio"));
        Assert.Equal("bad-request", Reason(await Call(h, NewPeer(), "fleet.prio", new { allocationId = "w-false", priority = 12, callerToken = mine })));
        // Raising is the user's, its own run or not, and force is a window's word.
        Assert.Equal("not-lower", Reason(await Call(h, NewPeer(), "fleet.prio", new { allocationId = "w-false", priority = 1, callerToken = mine, force = "user" })));
        Assert.Single(calls, c => c[0] == "prio");
        await Call(h, NewWindow(), "fleet.prio", new { allocationId = "w-false", priority = 4, force = "user" });
        Assert.Equal(new[] { "prio", "w-false", "4", "--json" }, calls.Last(c => c[0] == "prio"));
    }

    [Theory]
    // byWindow, force, mine, asked, the run's now (null: unread) → refusal
    [InlineData(true, true, false, 9, null, null)]
    [InlineData(true, false, false, -1, 0, "force-required")]
    [InlineData(false, false, true, 1, 0, "not-lower")]
    [InlineData(false, false, true, 0, -5, "not-lower")]     // the user lowered it: 0 is a raise
    [InlineData(false, false, true, 3, 5, null)]
    [InlineData(false, false, true, 0, 0, null)]
    [InlineData(false, false, true, -9, null, "priority-unknown")]
    [InlineData(false, true, false, -9, 0, "not-yours")]
    public void OnlyTheUserRaisesARun(bool byWindow, bool force, bool mine, int asked, int? now, string? refusal) =>
        Assert.Equal(refusal, FleetQueueControl.PrioRefusal(byWindow, force, mine, asked, now));

    [Fact]
    public async Task ProjectPrio_MovesEveryWaiter_OnEveryMachine_AndTheHubKeepsItForFutureRuns()
    {
        using var dir = TestTempDir.Create("queue-inv");
        var inv = Path.Combine(dir.Path, "fleet.kdl");
        await File.WriteAllTextAsync(inv, "machine \"build-a\" { ssh \"build-a\"; role \"hub\"; host \"build-a\"; os \"linux\"; surface \"native\" }\n");
        var calls = new List<(string Machine, IReadOnlyList<string> Args)>();
        using var alloc = new FleetAllocations(aggregates: true, inventoryPath: inv, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "testbox", isMe: _ => false);
        foreach (var p in alloc.Pollers)
        {
            var machine = p.Machine;
            p.Run = (_, args, _, _) =>
            {
                lock (calls) calls.Add((machine, args));
                return Task.FromResult(args[0] switch
                {
                    "queue" => new TmanResult(0, Queue(), "", false, false),
                    "ls" => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
                    "prio" when machine == "build-a" => new TmanResult(3, "", "", false, false),   // nothing of it waiting there
                    "prio" => new TmanResult(0, """{"changed":[{"id":"w-false","queue":"default","priority":-4}]}""", "", false, false),
                    _ => new TmanResult(0, "", "", false, false),
                });
            };
            await p.PollOnceAsync(CancellationToken.None);
        }
        using var h = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _live.Contains, pid => "name of " + pid, allocations: alloc);
        var programs = new List<(string Machine, string Program, IReadOnlyList<string> Args)>();
        h.RunProgram = (t, program, args, _, _) =>
        {
            lock (programs) programs.Add((t.Machine, program, args));
            return Task.FromResult(new TmanResult(0, """{"changed":[]}""", "", false, false));
        };
        var window = NewWindow();

        Assert.Equal("force-required", Reason(await Call(h, window, "fleet.prio", new { repo = "proj-a", priority = -4 })));
        Assert.Equal("bad-request", Reason(await Call(h, window, "fleet.prio", new { repo = "a=b", priority = -4, force = "user" })));
        var reply = (await Call(h, window, "fleet.prio", new { repo = "proj-a", priority = -4, force = "user" })).GetProperty("result");

        var prios = calls.Where(c => c.Args[0] == "prio").ToList();
        Assert.Equal(2, prios.Count);
        Assert.All(prios, c => Assert.Equal(new[] { "prio", "--label", "repo=proj-a", "-4", "--json" }, c.Args));
        var hub = Assert.Single(programs);
        Assert.Equal(("build-a", "fleet-run"), (hub.Machine, hub.Program));
        Assert.Equal(new[] { "prio", "--project", "proj-a", "-4", "--json" }, hub.Args);
        Assert.True(reply.GetProperty("future").GetBoolean());
        Assert.Equal("testbox", reply.GetProperty("changed")[0].GetProperty("machine").GetString());

    }

    /// <summary>The project's only waiter (w-false) with its priority, and btproc.</summary>
    private static string QueueAt(int waiting, string btproc = "p-nobody") =>
        Queue(btproc).Replace("\"waitedSeconds\":600,\"priority\":0", "\"waitedSeconds\":600,\"priority\":" + waiting);

    [Fact]
    public async Task AnAgent_LowersOnlyItsOwnProject_AsTheDaemonFilesItsTerminal()
    {
        var calls = new List<IReadOnlyList<string>>();
        using var rig = await HubRig.New(_live, () => QueueAt(0), () => "", calls);
        var token = Terminal(out var pid);
        rig.Handler.ProjectOf = p => p == pid ? "proj-a" : null;

        // Another project, whatever the request says about the caller; nothing is sent.
        Assert.Equal("not-your-project", Reason(await Call(rig.Handler, NewPeer(), "fleet.prio",
            new { repo = "proj-b", priority = -3, callerToken = token, callerProject = "proj-b", force = "user" })));
        var stranger = Terminal(out _);
        Assert.Equal("not-your-project", Reason(await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -3, callerToken = stranger })));
        Assert.Equal("not-lower", Reason(await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = 2, callerToken = token })));
        Assert.Empty(rig.Sent(calls));

        Assert.True((await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -3, callerToken = token }))
            .GetProperty("result").GetProperty("future").GetBoolean());
        Assert.Equal(new[] { "prio --label repo=proj-a -3 --json", "fleet-run prio --project proj-a -3 --json" }, rig.Sent(calls));
    }

    [Fact]
    public async Task AnAgentsOwnRun_WithTheRepoLabel_ProvesItsProject()
    {
        var calls = new List<IReadOnlyList<string>>();
        var token = Terminal(out var pid);
        using var rig = await HubRig.New(_live, () => QueueAt(0, pid), () => "", calls);
        Assert.Equal("not-your-project", Reason(await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-b", priority = -9, callerToken = token })));
        await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -1, callerToken = token });
        Assert.Equal(2, rig.Sent(calls).Count);
    }

    /// <summary>The same waiter without a project label, started in a folder that has the project's name.</summary>
    private static string InAFolderOfThatName(int waiting, string btproc = "p-nobody") => QueueAt(waiting, btproc)
        .Replace("\"labels\":{\"kind\":\"build\",\"repo\":\"proj-a\",", "\"projectRoot\":\"/srv/proj-a\",\"labels\":{\"kind\":\"build\",");

    [Fact]
    public async Task ARunInAFolderNamedLikeAProject_IsNoRunOfThatProject()
    {
        var calls = new List<IReadOnlyList<string>>();
        var token = Terminal(out var pid);
        using var rig = await HubRig.New(_live, () => InAFolderOfThatName(-5, pid), () => "", calls);
        var run = rig.Allocations.Snapshot().Allocations.Single(a => a.Id == "w-false");
        Assert.Equal(("proj-a", (bool?)true), (run.Repo, run.RepoIsFolder));
        Assert.Null(rig.Allocations.Snapshot().Allocations.Single(a => a.Id == "r-run").RepoIsFolder);
        Assert.Contains("\"repoIsFolder\":true", JsonSerializer.Serialize(run, JsonRpcProtocol.SerializerOptions));

        // Its starter has no say over the project ...
        Assert.Equal("not-your-project", Reason(await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -9, callerToken = token })));
        Assert.Empty(rig.Sent(calls));
        // ... and its -5, which a change of the project never reaches, does not make 0 a raise for the project.
        rig.Handler.ProjectOf = p => p == pid ? "proj-a" : null;
        await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -1, callerToken = token });
        Assert.Equal(2, rig.Sent(calls).Count);
    }

    [Theory]
    [InlineData("proj-a -5", 0, 0, "not-lower")]         // the user set -5: 0 would raise its future runs
    [InlineData("", -5, 0, "not-lower")]                 // a waiting run at -5: 0 would raise that run
    [InlineData("proj-a 5", 5, 0, null)]                 // the user set +5: 0 is lower
    [InlineData(null, 0, -9, "priority-unknown")]        // the hub's answer could not be read
    public async Task AnAgentsProjectPriority_IsComparedWithWhatItIsNow(string? hubLine, int waiting, int asked, string? refusal)
    {
        var calls = new List<IReadOnlyList<string>>();
        var polled = 0;
        // What the snapshot was polled with (0) is not what decides: the machine is asked again.
        using var rig = await HubRig.New(_live, () => QueueAt(polled), () => hubLine, calls);
        polled = waiting;
        var token = Terminal(out var pid);
        rig.Handler.ProjectOf = p => p == pid ? "proj-a" : null;
        var reply = await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = asked, callerToken = token });
        if (refusal is null) Assert.Equal(2, rig.Sent(calls).Count);
        else
        {
            Assert.Equal(refusal, Reason(reply));
            Assert.Empty(rig.Sent(calls));
        }
    }

    [Fact]
    public async Task AnUnreadableQueue_OrNoHub_RefusesAnAgentRatherThanGuess()
    {
        var calls = new List<IReadOnlyList<string>>();
        var answer = QueueAt(0);
        using var rig = await HubRig.New(_live, () => answer, () => "", calls);
        answer = "{\"schema\":1,\"queu";
        var token = Terminal(out var pid);
        rig.Handler.ProjectOf = p => p == pid ? "proj-a" : null;
        var reply = await Call(rig.Handler, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -3, callerToken = token });
        Assert.Equal("priority-unknown", Reason(reply));
        Assert.StartsWith("Cannot check the current priority", reply.GetProperty("error").GetProperty("message").GetString());
        Assert.Empty(rig.Sent(calls));

        var (h, alloc) = await NewHandler(Queue(), calls);
        using var _h = h;
        using var _a = alloc;
        h.ProjectOf = _ => "proj-a";
        Assert.Equal("priority-unknown", Reason(await Call(h, NewPeer(), "fleet.prio", new { repo = "proj-a", priority = -3, callerToken = token })));
    }

    [Fact]
    public async Task ARemoteAgentsProject_IsWhatItsOwnDaemonSays_ThroughTheWindow()
    {
        // Its daemon writes the field from its own filing, over anything the caller sent.
        using (var remote = new FleetAllocations(aggregates: false, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "devbox"))
        {
            var feed = new DesktopChangeFeed();
            using var h = new FleetRpcHandler(null, null, feed, _live.Contains, pid => "name of " + pid, allocations: remote);
            h.ProjectOf = _ => "proj-a";
            var window = NewWindow();
            Assert.True(feed.Subscribe(window.Client.Id, window: true, line => window.Client.WriteLineAsync(line, CancellationToken.None)));
            var token = Terminal(out _);
            var asking = Call(h, NewPeer(), "fleet.prio", new { repo = "proj-b", priority = -3, callerToken = token, callerProject = "proj-b" });
            JsonElement sent = default;
            var deadline = DateTime.UtcNow + Bound;
            while (sent.ValueKind == JsonValueKind.Undefined)
            {
                sent = window.Frames().FirstOrDefault(f => f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested");
                if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("nothing was forwarded");
                await Task.Delay(10);
            }
            var p = sent.GetProperty("params");
            Assert.Equal("proj-a", p.GetProperty("params").GetProperty("callerProject").GetString());
            await Call(h, window, "fleet.forwardResult", new { forwardId = p.GetProperty("forwardId").GetString(), ok = false, reason = "not-your-project" });
            Assert.Equal("not-your-project", Reason(await asking.WaitAsync(Bound)));
        }

        // The aggregator believes it from the window's onBehalfOf.
        var calls = new List<IReadOnlyList<string>>();
        using var rig = await HubRig.New(_live, () => QueueAt(0), () => "", calls);
        var behalf = new { host = "devbox", processId = "p-remote" };
        Assert.Equal("not-your-project", Reason(await Call(rig.Handler, NewWindow(), "fleet.prio", new { repo = "proj-a", priority = -3, onBehalfOf = behalf })));
        Assert.Equal("not-your-project", Reason(await Call(rig.Handler, NewWindow(), "fleet.prio",
            new { repo = "proj-a", priority = -3, onBehalfOf = behalf, callerProject = "proj-b" })));
        Assert.Empty(rig.Sent(calls));
        await Call(rig.Handler, NewWindow(), "fleet.prio", new { repo = "proj-a", priority = -3, onBehalfOf = behalf, callerProject = "proj-a" });
        Assert.Equal(2, rig.Sent(calls).Count);
    }

    /// <summary>One machine, the hub, with a fake tman and fleet-run; <c>priorities</c> is its file's text (null: unreadable).</summary>
    private sealed class HubRig : IDisposable
    {
        private readonly TestTempDir _dir = TestTempDir.Create("queue-hub");
        private FleetAllocations _alloc = null!;
        internal FleetAllocations Allocations => _alloc;
        internal FleetRpcHandler Handler { get; private set; } = null!;

        internal static async Task<HubRig> New(HashSet<string> live, Func<string> queue, Func<string?> priorities, List<IReadOnlyList<string>> calls)
        {
            var rig = new HubRig();
            var inv = rig._dir.File("fleet.kdl");
            await File.WriteAllTextAsync(inv, "machine \"testbox\" { ssh \"testbox\"; role \"hub\"; host \"testbox\"; os \"linux\"; surface \"native\" }\n");
            rig._alloc = new FleetAllocations(aggregates: true, inventoryPath: inv, new FleetAllocationRpcTests.FakeLauncher(),
                transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "testbox", isMe: s => s == "testbox");
            foreach (var p in rig._alloc.Pollers)
            {
                p.Run = (_, args, _, _) =>
                {
                    lock (calls) calls.Add(args);
                    return Task.FromResult(new TmanResult(0, args[0] switch
                    {
                        "queue" => queue(),
                        "ls" => "{\"runs\":[],\"holds\":[]}",
                        _ => "{\"changed\":[]}",
                    }, "", false, false));
                };
                await p.PollOnceAsync(CancellationToken.None);
            }
            rig.Handler = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), live.Contains, pid => "name of " + pid, allocations: rig._alloc)
            {
                RunProgram = (_, program, args, _, _) =>
                {
                    lock (calls) calls.Add([program, .. args]);
                    return Task.FromResult(new TmanResult(0, "{\"changed\":[]}", "", false, false));
                },
                ReadPriorities = (_, _) => Task.FromResult(priorities() is { } text ? $"priorities-begin\n{text}\npriorities-end\n" : null),
            };
            return rig;
        }

        /// <summary>The commands that changed something.</summary>
        internal List<string> Sent(List<IReadOnlyList<string>> calls)
        {
            lock (calls) return calls.Where(c => c[0] is "prio" or "fleet-run").Select(c => string.Join(' ', c)).ToList();
        }

        public void Dispose()
        {
            Handler.Dispose();
            _alloc.Dispose();
            _dir.Dispose();
        }
    }

    [Fact]
    public async Task WithoutAHub_AProjectsWaitersMove_ButNotItsFutureRuns()
    {
        var calls = new List<IReadOnlyList<string>>();
        var (h, alloc) = await NewHandler(Queue(), calls, prioAnswer: """{"changed":[{"id":"w-false","priority":2}]}""");
        using var _h = h;
        using var _a = alloc;
        var ran = false;
        h.RunProgram = (_, _, _, _, _) => { ran = true; return Task.FromResult(new TmanResult(0, "", "", false, false)); };
        var reply = (await Call(h, NewWindow(), "fleet.prio", new { repo = "proj-a", priority = 2, force = "user" })).GetProperty("result");
        Assert.False(reply.GetProperty("future").GetBoolean());
        Assert.False(ran);
        Assert.Single(calls, c => c[0] == "prio");
    }

    // ---- harness ------------------------------------------------------------------------------------

    private async Task<(FleetRpcHandler Handler, FleetAllocations Alloc)> NewHandler(string queueJson, List<IReadOnlyList<string>>? calls = null,
        string prioAnswer = """{"changed":[{"id":"w-false","priority":4}]}""")
    {
        var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        poller.Run = (_, args, _, _) =>
        {
            if (calls is not null) lock (calls) calls.Add(args);
            return Task.FromResult(args[0] switch
            {
                "queue" => new TmanResult(0, queueJson, "", false, false),
                "ls" => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
                "start-now" => new TmanResult(0, $$"""{"changed":[{"id":"{{args[1]}}","queue":"default","priority":0,"startNowAt":"2026-12-19T11:00:00Z"}]}""", "", false, false),
                "prio" => new TmanResult(0, prioAnswer, "", false, false),
                _ => new TmanResult(0, "", "", false, false),
            });
        };
        await poller.PollOnceAsync(CancellationToken.None);
        var handler = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _live.Contains, pid => "name of " + pid, allocations: alloc);
        return (handler, alloc);
    }

    internal sealed record Peer(ServerClient Client, MemoryStream Sink)
    {
        public JsonElement[] Frames()
        {
            byte[] bytes;
            lock (Sink) bytes = Sink.ToArray();
            return Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
        }
    }

    internal static Peer NewPeer()
    {
        var sink = new MemoryStream();
        return new Peer(new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(new FleetRpcHandlerTests.LockedStream(sink), new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    internal static Peer NewWindow()
    {
        var w = NewPeer();
        Assert.True(w.Client.TryDeclareWindow());
        return w;
    }

    private string Terminal(out string pid)
    {
        pid = "p-" + Guid.NewGuid().ToString("N")[..10];
        _live.Add(pid);
        _issued.Add(pid);
        return ProcessTokens.Issue(pid);
    }

    private static int s_id;

    internal static async Task<JsonElement> Call(FleetRpcHandler h, Peer peer, string method, object args)
    {
        var id = Interlocked.Increment(ref s_id) + 300_000;
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, node))!;
        var handled = h.HandleAsync(method, peer.Client, request, CancellationToken.None);
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = peer.Frames().FirstOrDefault(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
            if (hit.ValueKind != JsonValueKind.Undefined) { await handled.WaitAsync(Bound); return hit; }
            if (handled.IsFaulted) await handled;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no reply to {method}");
            await Task.Delay(10);
        }
    }

    internal static string Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString()! : throw new Xunit.Sdk.XunitException("not an error: " + reply);
}
