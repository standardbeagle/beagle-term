using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet's queues under real conditions: reports taken from two working build machines (scrubbed,
/// <c>tests/fixtures/tman-queue</c>), answers cut off or garbled, machines that stop answering, and a quiet fleet whose
/// snapshot must hold still.
/// </summary>
public sealed class FleetQueueRobustnessTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-19T12:00:00Z");
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "tman-queue", name));
    }

    private static TmanResult Ok(string json) => new(0, json, "", false, false);
    private static readonly TmanResult TimedOut = new(-1, "", "", TimedOut: true, StartFailed: false);

    /// <summary>The local machine's poller answering whatever <paramref name="queue"/> says now.</summary>
    private static (FleetAllocations Alloc, FleetMachinePoller Poller, FakeTimeProvider Time) Rig(Func<TmanResult> queue)
    {
        var time = new FakeTimeProvider(T0);
        var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(), time: time,
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "build-a");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => queue(),
            "ls" => Ok("{\"runs\":[],\"holds\":[]}"),
            _ => Ok(""),
        });
        return (alloc, poller, time);
    }

    // ---- real reports ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("build-a.queue.json", 38, 8)]
    [InlineData("build-b.queue.json", 8, 7)]
    public void ARealReport_IsReadWhole(string file, int admitted, int waiting)
    {
        var report = TmanJson.ParseQueue(Fixture(file))!;
        var q = report.Queue("default")!;
        Assert.Equal((admitted, waiting), (q.Entries.Count(e => e.State != "waiting"), q.Entries.Count(e => e.State == "waiting")));
        Assert.Equal("on", q.Measured!.Mode);
        Assert.All(q.Entries.Where(e => e.State == "waiting"), e =>
        {
            Assert.NotNull(e.Queueing?.Priority);
            Assert.NotNull(e.QueuedAt);
        });
    }

    [Fact]
    public void FleetRunsStatus_CarriesTheSameReports()
    {
        using var doc = JsonDocument.Parse(Fixture("fleet-run-status.json"));
        var runners = doc.RootElement.GetProperty("runners").EnumerateArray().ToList();
        Assert.Equal(2, runners.Count);
        Assert.All(runners, r => Assert.NotNull(TmanJson.ParseQueue(r.GetProperty("queue").GetRawText())!.Queue("default")));
    }

    [Fact]
    public async Task ARealWaiterThatFitsByMeasure_IsAFalseBottleneck_AndCanBeStarted()
    {
        var (alloc, poller, _) = Rig(() => Ok(Fixture("build-b.queue.json")));
        using var _a = alloc;
        await poller.PollOnceAsync(CancellationToken.None);
        var snap = alloc.Snapshot();
        Assert.Equal("on", snap.Machines.Single().TrustMode);
        var waiting = snap.Allocations.Where(a => a.State == "waiting").ToList();
        Assert.Equal(7, waiting.Count);
        Assert.Equal("2bb879f760ef305b", Assert.Single(waiting, a => a.Bottleneck == "false").Id);
        Assert.All(waiting, a => Assert.Equal(new[] { "cancel", "start-now", "prio" }, a.Actions));
    }

    [Theory]
    [InlineData("", null)]                                             // an older tman: full bookings prove nothing
    [InlineData("\"measured\":{\"mode\":\"off\"},", null)]
    [InlineData("\"measured\":{\"mode\":\"on\"},", "shortage")]
    [InlineData("\"measured\":{\"mode\":\"on\",\"closed\":\"memory pressure\"},", "shortage")]
    public async Task ARealShortage_IsClaimedOnlyWhereTheRoomIsMeasured(string measured, string? expected)
    {
        var (alloc, poller, _) = Rig(() => Ok("{\"schema\":1,\"queues\":[{\"name\":\"default\"," + measured + """
            "budget":{"cores":4,"memMb":8192},"booked":{"cores":4,"memMb":8192},"free":{"cores":0,"memMb":0},
            "waiting":[{"id":"w1","state":"queued","command":"make","cores":1,"memMb":512,"position":1}]}]}
            """));
        using var _a = alloc;
        await poller.PollOnceAsync(CancellationToken.None);
        var w = Assert.Single(alloc.Snapshot().Allocations);
        Assert.Equal("memory full", w.WaitReason);
        Assert.Equal(expected, w.Bottleneck);
    }

    // ---- a quiet fleet ---------------------------------------------------------------------------------

    [Fact]
    public async Task FiguresThatMoveOnEveryPoll_DoNotMoveTheRevision()
    {
        // The same queue read again: tman's measured room, the waits and the predicted seconds have moved, nothing else.
        static string At(int tick) => $$"""
            {"schema":1,"queues":[{"name":"default","budget":{"cores":4,"memMb":8192},"booked":{"cores":4,"memMb":4096},"free":{"cores":0,"memMb":4096},
              "measured":{"mode":"on","freeCores":{{2 + tick * 0.1}},"freeMemMb":{{9000 + tick}},"inUseMb":{{5000 - tick}},"busyCores":1,"toComeMb":{{tick}},"closed":null},
              "waiting":[{"id":"w1","state":"queued","command":"make","cores":1,"memMb":512,"position":1,"queuedAt":"2026-12-19T11:50:00Z","priority":0,
                          "waitedSeconds":{{600 + tick * 2}},"predictedStartAt":"2026-12-19T12:30:{{10 + tick}}Z"}]}]}
            """;
        var tick = 0;
        var (alloc, poller, time) = Rig(() => Ok(At(tick)));
        using var _a = alloc;
        await poller.PollOnceAsync(CancellationToken.None);
        var rev = alloc.Snapshot().Rev;
        var content = alloc.Build(0).Content;
        for (tick = 1; tick <= 20; tick++)
        {
            time.Advance(TimeSpan.FromSeconds(2));   // inside one minute: the usage chart moves on once a minute
            await poller.PollOnceAsync(CancellationToken.None);
            Assert.Equal(content, alloc.Build(0).Content);
            Assert.Equal(rev, alloc.Snapshot().Rev);
        }
        // The clock still says it was read again.
        Assert.True(alloc.Snapshot().At > T0.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task APush_IsWhatChanged_ToASubscriberThatTakesSteps_AndTheSnapshotToOneThatDoesNot()
    {
        static string At(int priority) => $$"""
            {"schema":1,"queues":[{"name":"default","budget":{"cores":4,"memMb":8192},"booked":{"cores":4,"memMb":4096},"free":{"cores":0,"memMb":4096},
              "waiting":[{"id":"w1","state":"queued","command":"make","cores":1,"memMb":512,"position":1,"priority":{{priority}}}]}]}
            """;
        var priority = 0;
        var (alloc, poller, time) = Rig(() => Ok(At(priority)));
        using var _a = alloc;
        var stepped = new List<JsonElement>();
        var whole = new List<JsonElement>();
        static Func<string, Task> Into(List<JsonElement> to) => line => { to.Add(JsonDocument.Parse(line).RootElement.GetProperty("params").Clone()); return Task.CompletedTask; };
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.True(alloc.Subscribe("new", Into(stepped), steps: true));
        Assert.True(alloc.Subscribe("old", Into(whole)));
        alloc.PushIfChanged();
        stepped.Clear();
        whole.Clear();
        var held = alloc.Snapshot();

        // A read between two pushes takes a revision of its own: the push still starts where the last one ended.
        priority = 3;
        time.Advance(TimeSpan.FromSeconds(2));
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(held.Rev + 1, alloc.Snapshot().Rev);
        priority = 5;   // in the same second: the push timer runs on this clock too
        await poller.PollOnceAsync(CancellationToken.None);
        alloc.PushIfChanged();

        var push = Assert.Single(stepped);
        Assert.Equal((held.Rev, held.Rev + 2), (push.GetProperty("base").GetInt64(), push.GetProperty("rev").GetInt64()));
        Assert.Equal(held.InstanceId, push.GetProperty("instanceId").GetString());
        var op = Assert.Single(push.GetProperty("steps")[1].GetProperty("ops").EnumerateArray());
        Assert.Equal((5, "priority"), (op.GetProperty("v").GetInt32(), op.GetProperty("p")[2].GetString()));
        Assert.Equal(time.GetUtcNow().ToUnixTimeMilliseconds(), push.GetProperty("clock").GetProperty("at").GetInt64());
        Assert.Single(push.GetProperty("clock").GetProperty("polled").EnumerateObject());
        Assert.Equal(held.Rev + 2, Assert.Single(whole).GetProperty("snapshot").GetProperty("rev").GetInt64());

        // Nothing changed: nothing is pushed, and a reader that says what it holds is sent only the clock.
        time.Advance(TimeSpan.FromSeconds(2));
        await poller.PollOnceAsync(CancellationToken.None);
        alloc.PushIfChanged();
        Assert.Single(stepped);
        Assert.Empty(Assert.IsType<FleetStepsWire>(alloc.SnapshotSince(held.Rev + 2, held.InstanceId)).Steps);
        Assert.Equal(2, Assert.IsType<FleetStepsWire>(alloc.SnapshotSince(held.Rev, held.InstanceId)).Steps.Count);

        // A revision the daemon cannot step from, another daemon's, or none: the snapshot.
        Assert.IsType<FleetSnapshotWire>(alloc.SnapshotSince(held.Rev + 99, held.InstanceId));
        Assert.IsType<FleetSnapshotWire>(alloc.SnapshotSince(held.Rev, "another-daemon"));
        Assert.IsType<FleetSnapshotWire>(alloc.SnapshotSince(null, null));
    }

    // ---- bad answers -----------------------------------------------------------------------------------

    public static TheoryData<string> BadAnswers() => new()
    {
        "", "{", "null", "[]", "{}", "{\"error\":\"busy\"}", "{\"schema\":1,\"queues\":null}",
    };

    [Theory]
    [MemberData(nameof(BadAnswers))]
    public async Task AnAnswerThatIsNotAReport_KeepsTheLastOne_Stale_ThenUnreachable(string bad)
    {
        var answer = Ok(Fixture("build-a.queue.json"));
        var (alloc, poller, time) = Rig(() => answer);
        using var _a = alloc;
        await poller.PollOnceAsync(CancellationToken.None);

        answer = Ok(bad);
        time.Advance(Interval);
        await poller.PollOnceAsync(CancellationToken.None);
        var snap = alloc.Snapshot();
        Assert.Equal("stale", snap.Machines.Single().State);
        Assert.Equal(T0.ToUnixTimeMilliseconds(), snap.Machines.Single().PolledAt);   // when it last really answered
        var waiting = snap.Allocations.Where(a => a.State == "waiting").ToList();
        Assert.Equal(8, waiting.Count);
        Assert.All(waiting, a => Assert.Equal(new[] { "cancel" }, a.Actions));        // shown, not offered to move

        time.Advance(Interval * 3);
        await poller.PollOnceAsync(CancellationToken.None);
        snap = alloc.Snapshot();
        Assert.Equal("unreachable", snap.Machines.Single().State);
        Assert.Empty(snap.Allocations);

        answer = Ok(Fixture("build-a.queue.json"));
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal("ok", alloc.Snapshot().Machines.Single().State);
    }

    [Fact]
    public void ARealReportCutOffAnywhere_IsNoReport_AndNeverThrows()
    {
        var whole = Fixture("build-b.queue.json").TrimEnd();
        for (var i = 1; i <= 40; i++) Assert.Null(TmanJson.ParseQueue(whole[..(whole.Length * i / 41)]));
    }

    [Fact]
    public async Task FieldsOfTheWrongType_ReadAsAbsent()
    {
        const string odd = """
            {"schema":"1","host":[],"holds":[null,3,"x"],
             "queues":[null,7,{"name":5},{"name":"default","budget":"4","booked":null,"measured":"on","probe":[],
               "admitted":{"id":"x"},
               "waiting":[null,"w0",{"state":"queued"},
                 {"id":"w1","state":"queued","cores":"2","priority":"high","measuredSince":true,"startNowAt":{},"waitingOn":4,
                  "predicted":[1],"predictedStartAt":"soon","labels":["repo"],"position":null}]}]}
            """;
        var (alloc, poller, _) = Rig(() => Ok(odd));
        using var _a = alloc;
        Assert.Equal("ok", (await poller.PollOnceAsync(CancellationToken.None)).State);
        var w = Assert.Single(alloc.Snapshot().Allocations);
        Assert.Equal("w1", w.Id);
        Assert.Null(w.Priority);
        Assert.Null(w.Bottleneck);
        Assert.Null(w.EstimatedStartAt);
        Assert.Equal(new[] { "cancel" }, w.Actions);
    }

    // ---- machines that do not answer -------------------------------------------------------------------

    [Fact]
    public async Task OneMachineTimingOut_LeavesTheOthersWhole_AndGetsNoQueueCommand()
    {
        var dir = Directory.CreateTempSubdirectory("bt-queue-robust-");
        try
        {
            var inv = Path.Combine(dir.FullName, "fleet.kdl");
            await File.WriteAllTextAsync(inv, "machine \"tablet-a\" { ssh \"tablet-a\"; role \"runner\"; host \"tablet-a\"; os \"linux\"; surface \"native\" }\n");
            var time = new FakeTimeProvider(T0);
            using var alloc = new FleetAllocations(aggregates: true, inventoryPath: inv, new FleetAllocationRpcTests.FakeLauncher(), time: time,
                transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "build-a", isMe: _ => false);
            var tabletAnswers = true;
            var prios = new List<string>();
            foreach (var p in alloc.Pollers)
            {
                var machine = p.Machine;
                p.Run = (_, args, _, _) =>
                {
                    if (args[0] == "prio") lock (prios) prios.Add(machine);
                    if (machine == "tablet-a" && !tabletAnswers) return Task.FromResult(TimedOut);
                    return Task.FromResult(args[0] switch
                    {
                        "queue" => Ok(Fixture(machine == "tablet-a" ? "build-b.queue.json" : "build-a.queue.json")),
                        "ls" => Ok("{\"runs\":[],\"holds\":[]}"),
                        "prio" => Ok("""{"changed":[{"id":"w","priority":-1}]}"""),
                        _ => Ok(""),
                    });
                };
                await p.PollOnceAsync(CancellationToken.None);
            }
            tabletAnswers = false;
            time.Advance(Interval);
            foreach (var p in alloc.Pollers) await p.PollOnceAsync(CancellationToken.None);

            var snap = alloc.Snapshot();
            Assert.Equal("ok", snap.Machines.Single(m => m.Name == "build-a").State);
            Assert.Equal("stale", snap.Machines.Single(m => m.Name == "tablet-a").State);
            Assert.Equal(8, snap.Allocations.Count(a => a.Machine == "build-a" && a.State == "waiting" && a.Actions!.Contains("start-now")));
            var onTablet = snap.Allocations.Where(a => a.Machine == "tablet-a" && a.State == "waiting").ToList();
            Assert.Equal(7, onTablet.Count);

            using var h = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _ => false, pid => pid, allocations: alloc);
            h.RunProgram = (_, _, _, _, _) => Task.FromResult(TimedOut);
            var window = FleetQueueControlTests.NewWindow();
            Assert.Equal("unreachable", FleetQueueControlTests.Reason(await FleetQueueControlTests.Call(h, window, "fleet.startNow",
                new { machine = "tablet-a", allocationId = onTablet[0].Id, force = "user" })));
            Assert.Equal("unreachable", FleetQueueControlTests.Reason(await FleetQueueControlTests.Call(h, window, "fleet.prio",
                new { machine = "tablet-a", allocationId = onTablet[0].Id, priority = 1, force = "user" })));

            // A project's priority still reaches the machines that answer.
            var reply = await FleetQueueControlTests.Call(h, window, "fleet.prio", new { repo = "proj-a", priority = -1, force = "user" });
            Assert.Single(reply.GetProperty("result").GetProperty("changed").EnumerateArray());
            Assert.Equal(new[] { "build-a" }, prios);
        }
        finally { dir.Delete(recursive: true); }
    }

    // ---- a long queue ----------------------------------------------------------------------------------

    [Fact]
    public async Task HundredsOfWaiters_AreAllInTheSnapshot()
    {
        var waiting = string.Join(",", Enumerable.Range(1, 400).Select(i =>
            $$$"""{"id":"w{{{i}}}","state":"queued","command":"make","cores":1,"memMb":512,"position":{{{i}}},"priority":0,"labels":{"repo":"proj-{{{i % 3}}}"}}"""));
        var (alloc, poller, _) = Rig(() => Ok("{\"schema\":1,\"queues\":[{\"name\":\"default\",\"budget\":{\"cores\":4,\"memMb\":8192},\"waiting\":[" + waiting + "]}]}"));
        using var _a = alloc;
        await poller.PollOnceAsync(CancellationToken.None);
        var snap = alloc.Snapshot();
        Assert.Equal(400, snap.Allocations.Count);
        Assert.Equal(400, snap.Machines.Single().Queues.Single().WaitingCount);
    }
}
