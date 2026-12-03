using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet's over-use check (<see cref="FleetOveruse"/>): the detection rule and its debounce, who owns
/// a run, how the owner is told (typed when idle; mailbox now and one typed nudge when it next goes idle),
/// and when the user is asked. Driven tick by tick on a fake clock against a fake host.
/// </summary>
public sealed class FleetOveruseTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private const string Hub = "hub";
    private const string Box = "basebox";
    private const string Agent = "0123456789abcdef0123456789abcdef";
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);

    private sealed class Run
    {
        public string Id = "r1";
        public string Machine = Box;
        public double Booked = 2;
        public double CoresNow = 7;      // what the tree keeps busy from now on
        public double Cpu;               // cpuSeconds, advanced by the rig
        public string State = "running";
        public string Queue = "default";
        public bool Hold;
        public string Kind = "build";
        public string Source = "tman";
        public Dictionary<string, string> Labels = new(StringComparer.Ordinal);
        public string? AgentSession;
    }

    private sealed class FakeHost(Rig rig) : IFleetOveruseHost
    {
        public FleetSnapshotWire Snapshot() => rig.Snap();
        public string? ActivityOf(string processId) => rig.Activity.GetValueOrDefault(processId);
        public Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct)
        {
            rig.Sent.Add((processId, text, typed));
            var ok = !typed || rig.Activity.GetValueOrDefault(processId) == ActivityClassifier.Idle;
            return Task.FromResult(ok);
        }
        public bool Ask(OveruseQuestion question) { rig.Asked.Add(question); return true; }
        public void Withdraw(string ownerProcessId, string questionId) => rig.Withdrawn.Add(questionId);
        public Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct) { rig.Cancelled.Add(machine + "/" + runId); return Task.FromResult(true); }
        public void Wake(string machine) => rig.Woken.Add(machine);
        public void Emit(string type, string? processId, object data) =>
            rig.Events.Add((string)data.GetType().GetProperty("state")!.GetValue(data)!);
    }

    private sealed class Rig
    {
        public readonly FakeTimeProvider Time = new(T0);
        public readonly List<Run> Runs = [];
        public readonly List<FleetAgentWire> Agents = [];
        public readonly Dictionary<string, string> Activity = new(StringComparer.Ordinal);
        public readonly List<(string Pid, string Text, bool Typed)> Sent = [];
        public readonly List<OveruseQuestion> Asked = [];
        public readonly List<string> Withdrawn = [];
        public readonly List<string> Cancelled = [];
        public readonly List<string> Woken = [];
        public readonly List<string> Events = [];
        public double Unattributed;
        public bool Reachable = true;
        public readonly FleetOveruse Check;
        private DateTimeOffset _polled = T0;

        public Rig() => Check = new FleetOveruse(new FakeHost(this), Time, startTimer: false);

        public FleetSnapshotWire Snap()
        {
            var at = _polled.ToUnixTimeMilliseconds();
            FleetMachineWire Machine(string name, string reach) => new(name, "runner", reach, Reachable || name == Hub ? "ok" : "unreachable", null, at,
                name, "linux", "native", null, null, new FleetCostWire(12, 32768), null,
                [new FleetQueueWire("default", new FleetCostWire(12, 32768), new FleetCostWire(2, 0), new FleetCostWire(10, 0),
                    new FleetCostWire(name == Box ? Unattributed : 0, 0), false, 1, 0)], null);
            var allocs = Runs.Select(r => new FleetAllocationWire(r.Id, r.Machine, r.Queue, r.Kind, r.State, "dotnet-test", "dotnet",
                new Dictionary<string, string>(r.Labels), r.AgentSession, r.Labels.GetValueOrDefault("agent"), null, null,
                r.Booked, 2048, null, null, null, null, null, null, r.Hold, false, false, r.Source, TmanId: r.Id,
                CurrentCores: r.CoresNow, CpuSeconds: r.Cpu)).ToList();
            return new FleetSnapshotWire(1, at, "inst", [], [Machine(Hub, "local"), Machine(Box, "ssh")], allocs, Agents.ToList());
        }

        /// <summary>One poll <paramref name="every"/> later (the runs burn their cores meanwhile), then a tick.</summary>
        public async Task PollAsync(TimeSpan? every = null)
        {
            var step = every ?? Poll;
            Time.Advance(step);
            _polled = Time.GetUtcNow();
            foreach (var r in Runs) r.Cpu += r.CoresNow * step.TotalSeconds;
            await Check.TickAsync(CancellationToken.None);
        }

        public async Task PollForAsync(TimeSpan span, TimeSpan? every = null)
        {
            var step = every ?? Poll;
            for (var t = TimeSpan.Zero; t < span; t += step) await PollAsync(step);
        }

        /// <summary>A poll now, the runs' cpu as the test set it.</summary>
        public async Task PollWithoutBurnAsync()
        {
            _polled = Time.GetUtcNow();
            await Check.TickAsync(CancellationToken.None);
        }

        /// <summary>Time passes and the daemon ticks, but tman has not been polled again.</summary>
        public async Task TickOnlyAsync(TimeSpan after)
        {
            Time.Advance(after);
            await Check.TickAsync(CancellationToken.None);
        }

        public void AddAgent(string pid, string name, string? session = null) =>
            Agents.Add(new FleetAgentWire(Hub + "/" + pid, Hub, pid, name, "claude", "working", session, null, [], []));
    }

    // ---- the rule ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 1.5)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(4, 6)]
    [InlineData(8, 12)]
    public void Threshold_IsTheLargestOfProportionalAbsoluteAndFloor(double booked, double expected) =>
        Assert.Equal(expected, OveruseRule.Threshold(booked));

    [Fact]
    public async Task ARunOverItsBooking_StartsAnEpisodeOnlyOnceItHasStayedOverForTheSustainWindow()
    {
        var rig = new Rig();
        rig.Runs.Add(new Run { Booked = 2, CoresNow = 7 });
        // The first reading is tman's sample at the first poll; every later one is a mean back to the poll before.
        await rig.PollForAsync(OveruseRule.SustainFor);
        Assert.Empty(rig.Check.Episodes);
        await rig.PollAsync();
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal((Box, "r1", 2.0, 7.0), (ep.Machine, ep.RunId, ep.Booked, ep.Measured));
        Assert.Contains("started", rig.Events);
    }

    [Fact]
    public async Task TheMeasureIsTheMeanOverThePollInterval_NotTmansOneSecondSample()
    {
        var rig = new Rig();
        var run = new Run { Booked = 2, CoresNow = 2 };
        rig.Runs.Add(run);
        await rig.PollAsync();
        // A 1-second spike reported as currentCores while the tree's cpu over the interval is within budget.
        for (var i = 0; i < 20; i++)
        {
            rig.Time.Advance(Poll);
            run.Cpu += 2 * Poll.TotalSeconds;
            run.CoresNow = 9;
            await rig.PollWithoutBurnAsync();
        }
        Assert.Empty(rig.Check.Episodes);
    }

    [Fact]
    public async Task ABurstThatDropsBackInsideTheWindow_IsNotAnOffence()
    {
        var rig = new Rig();
        var run = new Run { Booked = 2, CoresNow = 7 };
        rig.Runs.Add(run);
        for (var round = 0; round < 4; round++)
        {
            run.CoresNow = 7;
            await rig.PollForAsync(TimeSpan.FromMinutes(2));
            run.CoresNow = 1;
            await rig.PollAsync();
        }
        Assert.Empty(rig.Check.Episodes);
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task AnEpisodeIsDebounced_ThenEndsWhenTheRunDropsBack_AndReArms()
    {
        var rig = new Rig();
        var run = new Run { Booked = 2, CoresNow = 7 };
        rig.Runs.Add(run);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Events, e => e == "started");

        run.CoresNow = 2;
        await rig.PollAsync();
        Assert.Single(rig.Check.Episodes); // one reading under is not yet the end
        await rig.PollAsync();
        Assert.Empty(rig.Check.Episodes);
        Assert.Single(rig.Events, e => e == "ended");

        run.CoresNow = 7;
        await rig.PollForAsync(TimeSpan.FromMinutes(4));
        Assert.Equal(2, rig.Events.Count(e => e == "started"));
    }

    [Fact]
    public async Task ARunThatGoes_EndsItsEpisode_ButAnUnreachableMachineEndsNothing()
    {
        var rig = new Rig();
        rig.Runs.Add(new Run { Booked = 2, CoresNow = 7 });
        await rig.PollForAsync(TimeSpan.FromMinutes(4));
        Assert.Single(rig.Check.Episodes);
        rig.Reachable = false;
        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        Assert.Single(rig.Check.Episodes);
        rig.Reachable = true;
        rig.Runs.Clear();
        await rig.PollAsync();
        Assert.Empty(rig.Check.Episodes);
        Assert.Contains("ended", rig.Events);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("agents-queue")]
    [InlineData("waiting")]
    [InlineData("agent-kind")]
    [InlineData("beagleterm-reservation")]
    public async Task HoldsReservationsAndAgentSlots_AreNeverMeasured(string what)
    {
        var rig = new Rig();
        var run = new Run { Booked = 0, CoresNow = 10 };
        switch (what)
        {
            case "hold": run.Hold = true; run.State = "held"; break;
            case "agents-queue": run.Queue = "agents"; break;
            case "waiting": run.State = "waiting"; break;
            case "agent-kind": run.Kind = "agent"; break;
            case "beagleterm-reservation": run.Source = "beagleterm"; break;
        }
        rig.Runs.Add(run);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Check.Episodes);
    }

    [Fact]
    public async Task ARunBookedAtZero_CountsAgainstTheFloor()
    {
        var rig = new Rig();
        var run = new Run { Booked = 0, CoresNow = 1.2 };
        rig.Runs.Add(run);
        await rig.PollForAsync(TimeSpan.FromMinutes(5));
        Assert.Empty(rig.Check.Episodes);
        run.CoresNow = 3;
        await rig.PollForAsync(TimeSpan.FromMinutes(4));
        Assert.Single(rig.Check.Episodes);
    }

    [Fact]
    public async Task AMachineWithASuspectRun_IsPolledAtFullRateEvenWhenNobodyIsLooking()
    {
        var rig = new Rig();
        rig.Runs.Add(new Run { Booked = 2, CoresNow = 7 });
        await rig.PollAsync(TimeSpan.FromMinutes(5));
        await rig.PollAsync(TimeSpan.FromMinutes(5));
        rig.Woken.Clear();
        await rig.TickOnlyAsync(FleetOveruse.SuspectPollEvery);
        Assert.Contains(Box, rig.Woken);
    }

    // ---- the owner --------------------------------------------------------------------------------

    private static FleetAllocationWire Alloc(Dictionary<string, string> labels, string? session = null, FleetOwnerWire? owner = null) =>
        new("r1", Box, "default", "build", "running", "x", "dotnet", labels, session, labels.GetValueOrDefault("agent"), labels.GetValueOrDefault("parent"),
            owner, 2, null, null, null, null, null, null, null, false, false, false, "tman");

    private static FleetAgentWire AgentWire(string pid, string name, string? session = null) =>
        new(Hub + "/" + pid, Hub, pid, name, "claude", "working", session, null, [], []);

    [Fact]
    public void Owner_BtprocFirst_ThenTheSnapshotsOwner_ThenTheClaudeSession_ThenAUniqueName()
    {
        var agents = new[] { AgentWire("p-sess", "lead", "s-1"), AgentWire("p-name", "worker"), AgentWire("p-bt", "other") };
        bool Live(string p) => p.StartsWith("p-", StringComparison.Ordinal);
        var all = new Dictionary<string, string> { ["btproc"] = "p-bt", ["session"] = "s-1", ["agent"] = "worker" };
        Assert.Equal(("p-bt", "btproc"), FleetOveruse.ResolveOwner(Alloc(all), agents, Hub, Live));
        Assert.Equal(("p-own", "owner"), FleetOveruse.ResolveOwner(
            Alloc(new() { ["session"] = "s-1" }, owner: new FleetOwnerWire(Hub, "p-own", null)), agents, Hub, Live));
        // A btproc that is not a live terminal here (another daemon's) falls through to the session.
        Assert.Equal(("p-sess", "session"), FleetOveruse.ResolveOwner(
            Alloc(new() { ["btproc"] = "gone", ["session"] = "s-1", ["agent"] = "worker" }), agents, Hub, Live));
        Assert.Equal(("p-sess", "session"), FleetOveruse.ResolveOwner(Alloc(new(), session: "s-1"), agents, Hub, Live));
        Assert.Equal(("p-name", "name"), FleetOveruse.ResolveOwner(Alloc(new() { ["agent"] = "WORKER" }), agents, Hub, Live));
        Assert.Equal(((string?)null, "none"), FleetOveruse.ResolveOwner(Alloc(new() { ["agent"] = "nobody" }), agents, Hub, Live));
    }

    [Fact]
    public void Owner_AnAmbiguousNameIsNoAnswer()
    {
        var agents = new[] { AgentWire("p-1", "worker"), AgentWire("p-2", "worker") };
        Assert.Equal(((string?)null, "none"), FleetOveruse.ResolveOwner(Alloc(new() { ["agent"] = "worker" }), agents, Hub, _ => true));
    }

    // ---- telling the agent, asking the user -------------------------------------------------------

    private static async Task<Rig> OffendingAsync(string? ownerActivity, Action<Run>? setup = null)
    {
        var rig = new Rig();
        var run = new Run { Booked = 2, CoresNow = 7 };
        if (ownerActivity is not null)
        {
            run.Labels["btproc"] = Agent;
            rig.AddAgent(Agent, "lead");
            rig.Activity[Agent] = ownerActivity;
        }
        setup?.Invoke(run);
        rig.Runs.Add(run);
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        Assert.Single(rig.Check.Episodes);
        return rig;
    }

    [Fact]
    public async Task AnIdleOwner_GetsTheWholeNoteTyped_Once_AndNothingInItsMailbox()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var sent = Assert.Single(rig.Sent);
        Assert.True(sent.Typed);
        Assert.Equal(Agent, sent.Pid);
        Assert.Contains("$FLEET_RUN_CORES", sent.Text);
        Assert.Contains("fleet-run --cores", sent.Text);
        Assert.Contains("basebox", sent.Text);
        await rig.PollForAsync(TimeSpan.FromMinutes(2));
        Assert.Single(rig.Sent);
        Assert.Empty(rig.Asked);
        Assert.Equal("told", rig.Check.Episodes[0].Stage);
    }

    [Fact]
    public async Task ABusyOwner_GetsItsMailboxNow_AndOneTypedNudgeWhenItNextGoesIdle()
    {
        var rig = await OffendingAsync(ActivityClassifier.Working);
        var mail = Assert.Single(rig.Sent);
        Assert.False(mail.Typed);
        Assert.Contains("fleet-run --cores", mail.Text);

        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        Assert.Single(rig.Sent); // still mid-turn: nothing typed

        rig.Activity[Agent] = ActivityClassifier.NeedsInput; // a prompt is up: Enter would answer it
        await rig.TickOnlyAsync(TimeSpan.FromSeconds(5));
        Assert.Single(rig.Sent);

        rig.Activity[Agent] = ActivityClassifier.Idle;
        await rig.TickOnlyAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, rig.Sent.Count);
        Assert.True(rig.Sent[1].Typed);
        Assert.Contains("mailbox", rig.Sent[1].Text);

        await rig.TickOnlyAsync(TimeSpan.FromSeconds(5));
        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, rig.Sent.Count(s => s.Typed)); // at most one typed line per episode
    }

    [Fact]
    public async Task AnOwnerWhoseRunStaysOver_IsEscalatedToTheUser_OnItsTerminal_OnceAfterTheWindow()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        await rig.PollForAsync(FleetOveruse.EscalateAfter - TimeSpan.FromSeconds(30));
        Assert.Empty(rig.Asked);
        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        var q = Assert.Single(rig.Asked);
        Assert.Equal(Agent, q.OwnerProcessId);
        Assert.Equal(new[] { "cancel", "leave" }, q.Choices.Select(c => c.Id));
        Assert.Contains("basebox", q.Markdown);
        Assert.Contains("was told", q.Markdown);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Asked);
        Assert.Equal("asked", rig.Check.Episodes[0].Stage);
    }

    [Fact]
    public async Task ARunNobodyHereStarted_IsPutToTheUserAtOnce_InTheFleetPanel()
    {
        var rig = await OffendingAsync(ownerActivity: null);
        Assert.Empty(rig.Sent);
        var q = Assert.Single(rig.Asked);
        Assert.Equal(FleetOveruse.WindowOwner, q.OwnerProcessId);
        Assert.Contains("nobody has been told", q.Markdown);
    }

    [Fact]
    public async Task TheUsersCancel_CancelsTheRunAndTakesTheQuestionDown_AndIsFinal()
    {
        var rig = await OffendingAsync(ownerActivity: null);
        var q = rig.Asked[0];
        Assert.False(rig.Check.TryAnswer("someone-else", q.Id, FleetOveruse.CancelChoice));
        Assert.True(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.CancelChoice));
        Assert.False(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.LeaveChoice));
        await Task.Yield();
        Assert.Equal(new[] { Box + "/r1" }, rig.Cancelled);
        Assert.Equal(new[] { q.Id }, rig.Withdrawn);
        Assert.Contains("cancelled", rig.Events);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task LeaveIt_OrADismiss_CancelsNothing_AndTheEpisodeAsksNoMore()
    {
        foreach (var choice in new[] { FleetOveruse.LeaveChoice, null })
        {
            var rig = await OffendingAsync(ownerActivity: null);
            var q = rig.Asked[0];
            Assert.True(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, choice));
            Assert.Empty(rig.Cancelled);
            Assert.Equal("left", rig.Check.Episodes[0].Stage);
            await rig.PollForAsync(TimeSpan.FromMinutes(10));
            Assert.Single(rig.Asked);
            rig.Runs.Clear();
            await rig.PollAsync();
            Assert.Single(rig.Withdrawn); // taken down when answered, not again at the end
        }
    }

    [Fact]
    public async Task AnEpisodeThatEndsWithTheQuestionStillOpen_TakesItDown()
    {
        var rig = await OffendingAsync(ownerActivity: null);
        rig.Runs[0].CoresNow = 1;
        await rig.PollForAsync(Poll * 2);
        Assert.Empty(rig.Check.Episodes);
        Assert.Equal(new[] { rig.Asked[0].Id }, rig.Withdrawn);
    }

    [Fact]
    public async Task TheOwnersTerminalGoing_SendsTheQuestionToTheUserNow()
    {
        var rig = await OffendingAsync(ActivityClassifier.Working);
        rig.Activity.Remove(Agent);
        await rig.TickOnlyAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FleetOveruse.WindowOwner, Assert.Single(rig.Asked).OwnerProcessId);
    }

    [Fact]
    public async Task LargeLoadNobodyBooked_IsANoteToTheUser_OncePerEpisode_WithNothingToCancel()
    {
        var rig = new Rig { Unattributed = 2 };
        await rig.PollForAsync(TimeSpan.FromMinutes(5));
        Assert.Empty(rig.Asked);
        rig.Unattributed = 9; // 12-core machine: large from max(4, 3)
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        var q = Assert.Single(rig.Asked);
        Assert.Equal(new[] { "ok" }, q.Choices.Select(c => c.Id));
        Assert.False(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.CancelChoice));
        Assert.True(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.OkChoice));
    }

    [Fact]
    public async Task TheSnapshotMarksAnOverUsingRun()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var marked = rig.Check.Annotate(rig.Snap()).Allocations.Single(a => a.Id == "r1");
        Assert.NotNull(marked.Overuse);
        Assert.Equal((2.0, 7.0, "told", (string?)Agent), (marked.Overuse!.Booked, marked.Overuse.Measured, marked.Overuse.Stage, marked.Overuse.Owner));
    }

    // ---- tman's fields ----------------------------------------------------------------------------

    [Fact]
    public void TmanJson_ReadsCurrentCoresAndCpuSeconds_AndTheSnapshotCarriesOnlyCurrentCores()
    {
        var ls = TmanJson.ParseLs("""
            {"schema":1,"runs":[{"id":"r1","state":"running","command":"dotnet","admittedCores":2,"currentCores":6.7,"cpuSeconds":655.3,"peakCores":8}]}
            """)!;
        var r = Assert.Single(ls);
        Assert.Equal((6.7, 655.3, 2.0), (r.CurrentCores!.Value, r.CpuSeconds!.Value, r.Cores!.Value));

        var wire = new FleetAllocationWire("r1", Box, null, "build", "running", null, null, [], null, null, null, null,
            2, null, null, null, null, null, null, null, false, false, false, "tman", CurrentCores: 6.7, CpuSeconds: 655.3);
        var json = System.Text.Json.JsonSerializer.Serialize(wire, BeagleTerm.Terminal.JsonRpcProtocol.SerializerOptions);
        Assert.Contains("\"currentCores\":6.7", json);
        Assert.DoesNotContain("cpuSeconds", json);
    }
}
