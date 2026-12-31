using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// A waiting agent slot that tman does not admit although its queue has room — tman up to 0.8.1 judges
/// a waiter by the budget it read when it started waiting — is re-taken by the daemon: the room rule
/// (FIFO, the whole line ahead must fit), the policy (grace, cooldown, bound), the re-take itself (the
/// old booking ended first, the wait never answered as cancelled, never two bookings), "Retry now",
/// and the kept request behind "Start again".
/// </summary>
public sealed class SlotRetakeTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    /// <summary>An <c>agents</c> queue: <paramref name="booked"/> admitted holds, then the given waiters in line.</summary>
    private static string Report(int budget, int booked, params string[] waitingLabels)
    {
        var admitted = Enumerable.Range(0, booked).Select(i => new Dictionary<string, object?>
        {
            ["id"] = "h-busy" + i, ["state"] = "admitted", ["hold"] = true, ["slots"] = 1,
            ["labels"] = new Dictionary<string, string> { ["kind"] = "agent" },
        });
        var waiting = waitingLabels.Select((label, i) => new Dictionary<string, object?>
        {
            ["id"] = "th-" + i, ["state"] = "queued", ["hold"] = true, ["slots"] = 1, ["position"] = i + 1,
            ["queuedAt"] = T0.AddSeconds(i).ToString("O"),
            ["labels"] = new Dictionary<string, string> { ["kind"] = "agent", ["bthold"] = label },
        });
        return JsonSerializer.Serialize(new
        {
            schema = 2,
            queues = new object[]
            {
                new
                {
                    name = "agents",
                    budget = new { cores = 8, memMb = 8192, slots = budget },
                    booked = new { cores = 0, memMb = 0, slots = booked },
                    free = new { cores = 8, memMb = 8192, slots = budget - booked },
                    admitted, waiting,
                },
            },
        });
    }

    private sealed class Rig : IDisposable
    {
        public required FleetAllocations Alloc { get; init; }
        public required FakeLauncher Launcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public string Queue { get; set; } = "";
        public List<string[]> TmanCalls { get; } = [];
        public FleetMachinePoller Poller => Alloc.Poller(Alloc.LocalMachine)!;
        public Task PollAsync() => Poller.PollOnceAsync(CancellationToken.None);
        public void Dispose() => Alloc.Dispose();

        /// <summary>Moves the fake clock in steps, letting the gate's loop run between them.</summary>
        public async Task AdvanceAsync(TimeSpan by)
        {
            for (var t = TimeSpan.Zero; t < by; t += TimeSpan.FromMilliseconds(500))
            {
                Time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(5);
            }
        }

        /// <summary>
        /// Moves the fake clock until <paramref name="condition"/> holds. A fixed advance can be over before a busy machine has let the
        /// gate's loop run, and with the clock standing still what it waits for never comes.
        /// </summary>
        public async Task AdvanceUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + Bound;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("did not happen in time");
                await AdvanceAsync(TimeSpan.FromMilliseconds(500));
            }
        }
    }

    private static async Task<Rig> NewRig(bool holdWait = false)
    {
        var time = new FakeTimeProvider(T0);
        var launcher = new FakeLauncher();
        var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, launcher,
            transportOf: s => new FakeTransport(s.Name), time: time, startPolling: false, localName: "testbox");
        var rig = new Rig { Alloc = alloc, Launcher = launcher, Time = time, Queue = Report(1, 1) };
        rig.Poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => new TmanResult(0, rig.Queue, "", false, false),
            "ls" => new TmanResult(0, "{\"runs\":[],\"holds\":[]}", "", false, false),
            "help" when holdWait => new TmanResult(0, "usage: tman hold [--json] [--wait]", "", false, false),
            _ => new TmanResult(0, "", "", false, false),
        });
        alloc.Holds.RunTman = (_, args, _, _) =>
        {
            lock (rig.TmanCalls) rig.TmanCalls.Add(args.ToArray());
            return Task.FromResult(new TmanResult(0, "", "", false, false));
        };
        await rig.PollAsync();
        return rig;
    }

    private static async Task<T> Until<T>(Func<T?> find) where T : class
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            if (find() is { } v) return v;
            await Task.Delay(5);
        }
        throw new Xunit.Sdk.XunitException("did not happen in time");
    }

    private static async Task UntilTrue(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("did not happen in time");
            await Task.Delay(5);
        }
    }

    // ---- the room rule ------------------------------------------------------------------------------

    [Fact]
    public void Room_CountsTheWholeLineAhead_InArrivalOrder()
    {
        var report = TmanJson.ParseQueue(Report(3, 1, "theirs", "mine"))!;
        var room = SlotRoom.For(report, "agents", "mine");
        Assert.True(room.Fits);
        Assert.Equal((2, (int?)2, (int?)3, (int?)2), (room.Position!.Value, room.FreeSlots, room.BudgetSlots, room.NeedSlots));

        // One free slot: the head fits, the second in line does not — it would only jump the queue.
        var one = TmanJson.ParseQueue(Report(2, 1, "theirs", "mine"))!;
        Assert.Equal("full", SlotRoom.For(one, "agents", "mine").State);
        Assert.True(SlotRoom.For(one, "agents", "theirs").Fits);
    }

    [Fact]
    public void Room_IsNotJudgedForABookingTmanDoesNotListAsWaiting()
    {
        var report = TmanJson.ParseQueue(Report(2, 1, "mine"))!;
        Assert.Equal("not-listed", SlotRoom.For(report, "agents", "someone-else").State);
        Assert.Equal("no-queue", SlotRoom.For(report, "builds", "mine").State);
        var admitted = TmanJson.ParseQueue("""
            {"queues":[{"name":"agents","budget":{"cores":1,"memMb":1,"slots":2},"booked":{"cores":0,"memMb":0,"slots":1},"free":{"cores":1,"memMb":1,"slots":1},
              "admitted":[{"id":"h1","state":"admitted","hold":true,"labels":{"bthold":"mine"}}]}]}
            """)!;
        Assert.Equal("not-waiting", SlotRoom.For(admitted, "agents", "mine").State);
    }

    // ---- the policy ---------------------------------------------------------------------------------

    [Fact]
    public void Policy_WaitsOutTheGrace_ThenNamesWhy_AndIsBounded()
    {
        var policy = new SlotRetakePolicy();
        var full = SlotRoom.For(TmanJson.ParseQueue(Report(1, 1, "mine"))!, "agents", "mine");
        var raised = SlotRoom.For(TmanJson.ParseQueue(Report(2, 1, "mine"))!, "agents", "mine");
        Assert.Null(policy.Observe(full, T0));
        Assert.Null(policy.Observe(raised, T0.AddSeconds(1)));
        // A tman that re-reads its budget admits inside the grace; nothing is done before it is out.
        Assert.Null(policy.Observe(raised, T0.AddSeconds(1) + SlotRetakePolicy.Grace - TimeSpan.FromSeconds(1)));
        Assert.Equal("slots-added", policy.Observe(raised, T0.AddSeconds(1) + SlotRetakePolicy.Grace));
        policy.Retaken(T0.AddSeconds(30), auto: true);

        // Room that came and went starts the grace again.
        Assert.Null(policy.Observe(raised, T0.AddSeconds(40)));
        Assert.Null(policy.Observe(full, T0.AddSeconds(55)));
        Assert.Null(policy.Observe(raised, T0.AddSeconds(70)));
        // Inside the cooldown, even past the grace: nothing.
        var p2 = new SlotRetakePolicy();
        Assert.Null(p2.Observe(raised, T0));
        p2.Retaken(T0, auto: true);
        Assert.Null(p2.Observe(raised, T0.AddSeconds(1)));
        Assert.Null(p2.Observe(raised, T0.AddSeconds(30)));
        Assert.Equal("room", p2.Observe(raised, T0.AddSeconds(61)));

        // At most MaxAuto re-takes of one wait.
        var p3 = new SlotRetakePolicy();
        var at = T0;
        for (var i = 0; i < SlotRetakePolicy.MaxAuto; i++)
        {
            Assert.Null(p3.Observe(raised, at));
            at += SlotRetakePolicy.Cooldown + SlotRetakePolicy.Grace;
            Assert.NotNull(p3.Observe(raised, at));
            p3.Retaken(at, auto: true);
        }
        at += SlotRetakePolicy.Cooldown + SlotRetakePolicy.Grace;
        Assert.Null(p3.Observe(raised, at));
        Assert.Null(p3.Observe(raised, at + TimeSpan.FromHours(1)));
    }

    // ---- the gate -----------------------------------------------------------------------------------

    [Fact]
    public async Task AWaiterAnOldTmanNeverAdmits_IsReTakenWhenSlotsAreAdded_AndStartsWithoutACancel()
    {
        using var rig = await NewRig();
        var told = new List<(int? Position, string? Retaken)>();
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null,
            (h, retaken) => { lock (told) told.Add((h.Position, retaken)); return Task.CompletedTask; }, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Queue = Report(1, 1, hold.Label);
        await rig.PollAsync();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Single(rig.Launcher.Started);

        // The user raises the budget; the old tman's waiter never notices.
        rig.Queue = Report(2, 1, hold.Label);
        await rig.PollAsync();
        await rig.AdvanceAsync(SlotRetakePolicy.Grace - TimeSpan.FromSeconds(3));
        Assert.Single(rig.Launcher.Started);
        await rig.AdvanceUntilAsync(() => rig.Launcher.Started.Count == 2);

        // The old booking was ended, the new one carries the next label, and the wait went on.
        Assert.True(rig.Launcher.Started[0].Stopped);
        Assert.Contains($"bthold={hold.Id}.1", rig.Launcher.Started[1].Args);
        Assert.Equal("waiting", hold.State);
        Assert.Equal("slots-added", hold.RetakenWhy);
        Assert.False(gate.IsCompleted);
        await UntilTrue(() => { lock (told) return told.Any(t => t.Retaken == "slots-added"); });

        rig.Launcher.Last().Say("tman: holding 1 slot in agents");
        var outcome = await gate.WaitAsync(Bound);
        Assert.True(outcome.Start);
        Assert.Same(hold, outcome.Hold);
        Assert.Single(rig.Alloc.Holds.List());
    }

    [Fact]
    public async Task SlotsAddedRightAfterTheWaitBegan_AreStillTheReason()
    {
        using var rig = await NewRig();
        // What the daemon knows as the wait begins: one slot. The budget is raised before the gate has read a report of its own.
        rig.Queue = Report(1, 1, "someone-else");
        await rig.PollAsync();
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null, (_, _) => Task.CompletedTask, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Queue = Report(2, 1, hold.Label);
        await rig.PollAsync();

        await rig.AdvanceUntilAsync(() => rig.Launcher.Started.Count == 2);

        Assert.Equal("slots-added", hold.RetakenWhy);
        Assert.False(gate.IsCompleted);
        rig.Alloc.Holds.Release(hold.Id, "cancelled");
        await gate;
    }

    [Fact]
    public async Task ATmanThatAdmitsByItself_IsNeverReTaken()
    {
        using var rig = await NewRig();
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Queue = Report(2, 1, hold.Label);
        await rig.PollAsync();
        await rig.AdvanceAsync(TimeSpan.FromSeconds(8));
        // A fixed tman re-reads the budget at its next check and admits: well inside the grace.
        rig.Launcher.Last().Say("tman: holding 1 slot in agents");
        Assert.True((await gate.WaitAsync(Bound)).Start);
        await rig.AdvanceAsync(SlotRetakePolicy.Grace * 2);
        Assert.Single(rig.Launcher.Started);
    }

    [Fact]
    public async Task SecondInLine_BehindAWaiterThatAlsoFits_KeepsItsPlace_WhenThereIsRoomForOnlyOne()
    {
        using var rig = await NewRig();
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Queue = Report(2, 1, "someone-elses", hold.Label);
        await rig.PollAsync();
        await rig.AdvanceAsync(SlotRetakePolicy.Grace * 2);
        Assert.Single(rig.Launcher.Started);
        Assert.False(gate.IsCompleted);
        rig.Alloc.Holds.Release(hold.Id, "cancelled-by-user");
        Assert.Equal("cancelled", (await gate.WaitAsync(Bound)).Refusal);
    }

    [Fact]
    public async Task AReTake_OnATmanThatOwnsItsHolds_EndsTheOldBookingById_BeforeBookingAgain()
    {
        using var rig = await NewRig(holdWait: true);
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        Assert.True(hold.Detached);
        rig.Launcher.Last().Say("""{"event":"waiting","id":"tm-old","position":2}""");
        var ended = -1;
        rig.Alloc.Holds.RunTman = (_, args, _, _) =>
        {
            lock (rig.TmanCalls) { rig.TmanCalls.Add(args.ToArray()); ended = rig.Launcher.Started.Count; }
            return Task.FromResult(new TmanResult(0, "", "", false, false));
        };

        Assert.True(await rig.Alloc.Holds.RetakeAsync(hold.Id, "retry").WaitAsync(Bound));
        Assert.Equal(new[] { "release", "tm-old" }, rig.TmanCalls.Single());
        Assert.Equal(1, ended); // asked to end while only the old booking existed
        Assert.Equal(2, rig.Launcher.Started.Count);
        Assert.Null(hold.TmanId);

        // The superseded booking's process exiting says nothing about the hold.
        rig.Launcher.Started[0].Exit.TrySetResult(0);
        await Task.Delay(20);
        Assert.Equal("waiting", hold.State);
        Assert.False(gate.IsCompleted);

        // A report that still lists it (tman admitted it in the same moment) ends it again, once.
        rig.Queue = Report(2, 1, hold.Label);
        var stale = TmanJson.ParseQueue(Report(2, 1, hold.Label, $"{hold.Id}"))!;
        rig.Alloc.Holds.ApplyReport(rig.Alloc.LocalMachine, stale);
        rig.Alloc.Holds.ApplyReport(rig.Alloc.LocalMachine, stale);
        await UntilTrue(() => { lock (rig.TmanCalls) return rig.TmanCalls.Count == 2; });
        Assert.Equal(new[] { "release", "th-1" }, rig.TmanCalls[1]);

        rig.Launcher.Last().Exit.TrySetResult(0); // tman hold --wait: admitted
        Assert.True((await gate.WaitAsync(Bound)).Start);
    }

    [Fact]
    public async Task AWindowToldWhileTheNewBookingIsStillBeingMade_HearsTheReason()
    {
        using var rig = await NewRig(holdWait: true);
        var told = new List<string?>();
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null,
            (_, retaken) => { lock (told) told.Add(retaken); return Task.CompletedTask; }, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Launcher.Last().Say("""{"event":"waiting","id":"tm-old","position":2}""");
        await rig.AdvanceAsync(TimeSpan.FromSeconds(3));
        int before;
        lock (told) before = told.Count;
        Assert.True(before > 0);

        // Ending the old booking takes a while, and the gate's loop reports in the meantime.
        var release = new TaskCompletionSource<TmanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Alloc.Holds.RunTman = (_, _, _, _) => release.Task;
        var retake = rig.Alloc.Holds.RetakeAsync(hold.Id, "retry");
        await rig.AdvanceAsync(TimeSpan.FromSeconds(3));
        await UntilTrue(() => { lock (told) return told.Count > before; });
        release.SetResult(new TmanResult(0, "", "", false, false));
        Assert.True(await retake.WaitAsync(Bound));
        await rig.AdvanceAsync(TimeSpan.FromSeconds(3));

        // Said once, with the reason: not lost, and not repeated once the booking is made.
        lock (told) Assert.Equal(new[] { "retry" }, told.Skip(before).Where(r => r is not null));
        rig.Launcher.Last().Exit.TrySetResult(0);
        Assert.True((await gate.WaitAsync(Bound)).Start);
    }

    [Fact]
    public async Task ACancelDuringAReTake_StartsNothingAndLeavesNoBooking()
    {
        using var rig = await NewRig(holdWait: true);
        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Launcher.Last().Say("""{"event":"waiting","id":"tm-old","position":2}""");
        var release = new TaskCompletionSource<TmanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Alloc.Holds.RunTman = (_, _, _, _) => release.Task;
        var retake = rig.Alloc.Holds.RetakeAsync(hold.Id, "retry");
        rig.Alloc.Holds.Release(hold.Id, "cancelled-by-user");
        release.SetResult(new TmanResult(0, "", "", false, false));
        Assert.False(await retake.WaitAsync(Bound));
        Assert.Single(rig.Launcher.Started);
        Assert.Equal("cancelled", (await gate.WaitAsync(Bound)).Refusal);
    }

    // ---- fleet.retry --------------------------------------------------------------------------------

    private static async Task<JsonElement> Call(FleetRpcHandler h, ServerClient client, MemoryStream sink, string method, object args)
    {
        var id = Random.Shared.Next(1_000_000, 2_000_000);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, node))!;
        await h.HandleAsync(method, client, request, CancellationToken.None).WaitAsync(Bound);
        string text;
        lock (sink) text = Encoding.UTF8.GetString(sink.ToArray());
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Last(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
    }

    [Fact]
    public async Task RetryNow_ReTakesOnlyWithRoom_AndOtherwiseKeepsThePlace()
    {
        using var rig = await NewRig();
        using var handler = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), _ => false, pid => "name of " + pid, allocations: rig.Alloc);
        var sink = new MemoryStream();
        var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        Assert.True(window.TryDeclareWindow());

        var gate = rig.Alloc.AdmitAgentAsync("claude", null, null, null, null, CancellationToken.None);
        var hold = await Until(() => rig.Alloc.Holds.List().FirstOrDefault());
        rig.Queue = Report(1, 1, "ahead", hold.Label);

        var kept = (await Call(handler, window, sink, "fleet.retry", new { allocationId = hold.Id })).GetProperty("result");
        Assert.False(kept.GetProperty("retaken").GetBoolean());
        Assert.Equal("no-room", kept.GetProperty("why").GetString());
        Assert.Equal(2, kept.GetProperty("position").GetInt32());
        Assert.Single(rig.Launcher.Started);

        // The user freed slots: Retry needs no grace.
        rig.Queue = Report(3, 1, "ahead", hold.Label);
        var retaken = (await Call(handler, window, sink, "fleet.retry", new { allocationId = hold.Id })).GetProperty("result");
        Assert.True(retaken.GetProperty("retaken").GetBoolean());
        Assert.Equal(2, rig.Launcher.Started.Count);
        Assert.Equal("retry", hold.RetakenWhy);

        var gone = await Call(handler, window, sink, "fleet.retry", new { allocationId = "fa-nope" });
        Assert.Equal("not-found", gone.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        rig.Alloc.Holds.Release(hold.Id, "cancelled-by-user");
        await gate.WaitAsync(Bound);
    }

    // ---- the kept request behind "Start again" ------------------------------------------------------

    [Fact]
    public void ARefusedSpawn_IsKeptWithoutItsPerRequestFields_AndTakenOnce_ByItsClient()
    {
        var time = new FakeTimeProvider(T0);
        var kept = new RefusedSpawns(time);
        var asked = JsonSerializer.SerializeToElement(new
        {
            sessionManagerId = "sm-old", command = "claude", args = new[] { "--resume" }, cwd = "/work",
            env = new Dictionary<string, string> { ["BEAGLE_REPORT_TO"] = "p-lead" }, secrets = new[] { "ANTHROPIC_API_KEY" },
            correlationId = "c-1", cols = 100, rows = 30, callerToken = "secret-token",
        });
        var id = kept.Remember("client-1", asked)!;
        Assert.StartsWith("rs-", id);

        Assert.Null(kept.Take(id, "client-2", null));
        var again = JsonSerializer.SerializeToElement(new { sessionManagerId = "sm-new", correlationId = "c-2", cols = 120, rows = 40, respawnOf = id });
        var merged = kept.Take(id, "client-1", again)!.Value;
        Assert.Equal("claude", merged.GetProperty("command").GetString());
        Assert.Equal("--resume", merged.GetProperty("args")[0].GetString());
        Assert.Equal("/work", merged.GetProperty("cwd").GetString());
        Assert.Equal("p-lead", merged.GetProperty("env").GetProperty("BEAGLE_REPORT_TO").GetString());
        Assert.Equal("ANTHROPIC_API_KEY", merged.GetProperty("secrets")[0].GetString());
        Assert.Equal(("sm-new", "c-2", 120), (merged.GetProperty("sessionManagerId").GetString(), merged.GetProperty("correlationId").GetString(), merged.GetProperty("cols").GetInt32()));
        // The first caller's token is never replayed, and the respawn does not respawn itself.
        Assert.False(merged.TryGetProperty("callerToken", out _));
        Assert.False(merged.TryGetProperty("respawnOf", out _));
        Assert.Null(kept.Take(id, "client-1", again));

        var old = kept.Remember("client-1", asked)!;
        time.Advance(RefusedSpawns.Ttl + TimeSpan.FromMinutes(1));
        Assert.Null(kept.Take(old, "client-1", again));
        for (var i = 0; i < RefusedSpawns.Max + 5; i++) kept.Remember("client-1", asked);
        Assert.Equal(RefusedSpawns.Max, kept.Count);
    }
}
