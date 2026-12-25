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
public sealed partial class FleetOveruseTests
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
        public bool Service;             // booked with tman run --service: it skips the queue
        public string Kind = "build";
        public string Source = "tman";
        public Dictionary<string, string> Labels = new(StringComparer.Ordinal);
        public string? AgentSession;
        public int? Pid = 4242;
        public long BookedMem = 2048;
        public long? MemNow;
        public FleetOriginWire? Origin;
        public string? Parent;           // tman's parentId: the run this one is nested in
        public (DateTimeOffset At, double WallSeconds, int Runs)? Since;   // admitted then, with this history
        public int? RunnerPid;           // the `tman run` that supervises it: where its ancestry is read from
    }

    /// <summary>A tman hold in the rig's machine: ours (labelled with an incident and an owner) or anyone's.</summary>
    private sealed record RigHold(string Id, string Machine, string? Incident, string? Owner);

    private sealed class FakeHost(Rig rig) : IFleetOveruseHost
    {
        public FleetSnapshotWire Snapshot() => rig.Snap();
        public string? ActivityOf(string processId) => rig.Activity.GetValueOrDefault(processId);
        public string AgentOver(string processId) => rig.StartedBy.GetValueOrDefault(processId, processId);
        public Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct)
        {
            rig.Sent.Add((processId, text, typed));
            var ok = !typed || rig.Activity.GetValueOrDefault(processId) == ActivityClassifier.Idle;
            return Task.FromResult(ok);
        }
        public bool Ask(OveruseQuestion question)
        {
            rig.Asked.Add(question);
            // A window that answers as the question is broadcast, before Ask has returned.
            if (rig.AnswerOnSight is { } choice) rig.AnsweredOnSight = rig.Check.TryAnswer(question.OwnerProcessId, question.Id, choice);
            return true;
        }
        public void Withdraw(string ownerProcessId, string questionId) => rig.Withdrawn.Add(questionId);
        public Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct) { rig.Cancelled.Add(machine + "/" + runId); return Task.FromResult(true); }
        public void Wake(string machine) => rig.Woken.Add(machine);
        public void Emit(string type, string? processId, object data) =>
            rig.Events.Add((string)data.GetType().GetProperty("state")!.GetValue(data)!);
        public Task<OveruseTrace?> TraceAsync(string machine, string runId, CancellationToken ct)
        {
            rig.Traced.Add(machine + "/" + runId);
            return Task.FromResult(rig.Trace);
        }
        public Task<bool?> SendRemoteAsync(string hostKey, string processId, string text, CancellationToken ct)
        {
            rig.SentRemote.Add((hostKey + "/" + processId, text));
            return Task.FromResult(rig.RemoteReachable);
        }
        public string Owner => Rig.OwnerName;
        public Task<string?> RaiseBookingAsync(string machine, string? queue, int pid, double cores, long memMb, string incident, CancellationToken ct)
        {
            rig.Raised.Add((machine, pid, cores, memMb, incident));
            rig.Log.Add("raise:" + cores);
            if (!rig.RaiseWorks) return Task.FromResult<string?>(null);
            var id = "holdid" + (++rig.HoldSeq).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
            rig.Holds.Add(new RigHold(id, machine, incident, Rig.OwnerName));
            return Task.FromResult<string?>(id);
        }
        public Task<bool> ReleaseBookingAsync(string machine, string holdId, CancellationToken ct)
        {
            rig.ReleaseAttempts.Add(machine + "/" + holdId);
            rig.Log.Add("release:" + holdId);
            if (!rig.ReleaseWorks) return Task.FromResult(false);
            rig.Released.Add(machine + "/" + holdId);
            rig.Holds.RemoveAll(h => h.Id == holdId && h.Machine == machine);
            return Task.FromResult(true);
        }
        public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>?> AncestorsAsync(string machine, IReadOnlyList<int> pids, CancellationToken ct)
        {
            rig.AncestryReads.Add((machine, pids.ToList()));
            if (rig.Ancestors is not { } all) return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>?>(null);
            IReadOnlyDictionary<int, IReadOnlyList<int>> found = pids.Where(all.ContainsKey).ToDictionary(p => p, p => all[p]);
            return Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>?>(found);
        }
        public Task<(string Root, IReadOnlyList<string> Findings)?> ScanCapsAsync(string machine, string runId, CancellationToken ct)
        {
            rig.Scanned.Add(machine + "/" + runId);
            return Task.FromResult(rig.Caps);
        }
        public Task<TmanRunRecord?> EndOfAsync(string machine, string runId, CancellationToken ct)
        {
            rig.EndsRead.Add(machine + "/" + runId);
            return Task.FromResult(rig.EndOf(runId));
        }
    }

    private sealed class Rig
    {
        public readonly FakeTimeProvider Time = new(T0);
        public readonly Dictionary<string, string> StartedBy = [];   // an operation → the agent that started it
        public readonly List<Run> Runs = [];
        public readonly List<FleetAgentWire> Agents = [];
        public readonly Dictionary<string, string> Activity = new(StringComparer.Ordinal);
        public readonly List<(string Pid, string Text, bool Typed)> Sent = [];
        public readonly List<OveruseQuestion> Asked = [];
        public readonly List<string> Withdrawn = [];
        public readonly List<string> Cancelled = [];
        public readonly List<string> Woken = [];
        public readonly List<string> Events = [];
        public readonly List<string> Traced = [];
        public readonly List<(string Address, string Text)> SentRemote = [];
        public readonly List<(string Machine, int Pid, double Cores, long MemMb, string Incident)> Raised = [];
        public OveruseTrace? Trace;
        public string? AnswerOnSight;
        public bool? AnsweredOnSight;
        public readonly List<string> Scanned = [];
        public (string Root, IReadOnlyList<string> Findings)? Caps;
        public bool? RemoteReachable = true;   // null: handed over, and nobody can say whether it arrived
        /// <summary>How tman recorded a run's end (EndOfAsync): by default it exited 0 on its own.</summary>
        public Func<string, TmanRunRecord?> EndOf = id => Ended(id, exitCode: 0);
        public readonly List<string> EndsRead = [];
        public int Waiting;
        /// <summary>tman reports the machine is losing time (memory, cpu); null: a tman too old to say.</summary>
        public TmanPressure? Pressure;
        public FleetQueueMeasuredWire? Measured;
        public readonly List<FleetAllocationWire> Waiters = [];
        public double Unattributed;
        public bool Reachable = true;
        public long FreeMemMb = 16384;
        public double FreeCores = 10;
        /// <summary>Each start pid's chain on the machine (the pid first); null: the machine cannot be read.</summary>
        public Dictionary<int, IReadOnlyList<int>>? Ancestors = [];
        public readonly List<(string Machine, List<int> Pids)> AncestryReads = [];
        public const string OwnerName = "test-owner";
        public bool HostMeasured = true;   // tman reports the host's outside load (queue.unattributed)
        public bool RaiseWorks = true;
        public bool ReleaseWorks = true;
        public int HoldSeq;
        public readonly List<RigHold> Holds = [];
        public readonly List<string> Released = [];
        public readonly List<string> ReleaseAttempts = [];
        public readonly List<string> Log = [];
        public readonly FleetOveruse Check;
        private DateTimeOffset _polled = T0;

        public Rig() => Check = NewCheck();

        /// <summary>A second check over the same machines: what a restarted daemon is.</summary>
        public FleetOveruse NewCheck() => new(new FakeHost(this), Time, startTimer: false);

        public FleetSnapshotWire Snap()
        {
            var at = _polled.ToUnixTimeMilliseconds();
            FleetMachineWire Machine(string name, string reach) => new(name, "runner", reach, Reachable || name == Hub ? "ok" : "unreachable", null, at,
                name, "linux", "native", null, null, new FleetCostWire(12, 32768), null,
                [new FleetQueueWire("default", new FleetCostWire(12, 32768), new FleetCostWire(2, 0), new FleetCostWire(FreeCores, FreeMemMb),
                    HostMeasured ? new FleetCostWire(name == Box ? Unattributed : 0, 0) : null, false, 1, name == Box ? Waiting : 0,
                    name == Box ? Measured : null)], null, Pressure: name == Box ? Pressure : null);
            var allocs = Runs.Select(r => new FleetAllocationWire(r.Id, r.Machine, r.Queue, r.Kind, r.State, "dotnet-test", "dotnet",
                new Dictionary<string, string>(r.Labels), r.AgentSession, r.Labels.GetValueOrDefault("agent"), null, null,
                r.Booked, r.BookedMem, null, null, null, null, r.Since?.At.ToUnixTimeMilliseconds(), null, r.Hold, r.Service, false, r.Source, TmanId: r.Id,
                PredictedWallSeconds: r.Since?.WallSeconds, PredictedRuns: r.Since?.Runs,
                CurrentCores: r.CoresNow, CpuSeconds: r.Cpu, Origin: r.Origin, Pid: r.Pid, CurrentMemMb: r.MemNow,
                TmanParentId: r.Parent, RunnerPid: r.RunnerPid)).ToList();
            allocs.AddRange(Holds.Select(h => new FleetAllocationWire(h.Id, h.Machine, "default", "other", "running", "hold", null,
                HoldLabels(h), null, null, null, null, 5, 1024, null, null, null, null, null, null, true, false, false, "tman", TmanId: h.Id)));
            allocs.AddRange(Waiters);
            return new FleetSnapshotWire(1, at, "inst", [], [Machine(Hub, "local"), Machine(Box, "ssh")], allocs, Agents.ToList());
        }

        private static Dictionary<string, string> HoldLabels(RigHold h)
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (h.Incident is not null) labels["overuse"] = h.Incident;
            if (h.Owner is not null) labels["overuse-by"] = h.Owner;
            return labels;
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

        /// <summary>The machine has been slowed for as long as it takes for somebody to have to step in.</summary>
        public async Task SlowedAsync()
        {
            Pressure = new TmanPressure(Memory: true, Cpu: true);
            await PollForAsync(OveruseRule.SlowedFor + Poll);
        }

        public void AddAgent(string pid, string name, string? session = null) =>
            Agents.Add(new FleetAgentWire(Hub + "/" + pid, Hub, pid, name, "claude", "working", session, null, [], []));
    }

    // ---- the rule ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 3)]
    [InlineData(2, 4)]
    [InlineData(4, 6)]
    [InlineData(8, 12)]
    public void Threshold_IsBothOneAndAHalfTimesAndTwoCoresOver(double booked, double expected) =>
        Assert.Equal(expected, OveruseRule.Threshold(booked));

    [Theory]
    [InlineData(null, null)]
    [InlineData(0L, null)]
    [InlineData(1024L, 1536.0)]
    [InlineData(2048L, 2560.0)]
    [InlineData(8192L, 10240.0)]
    public void MemThreshold_IsBothAQuarterAndHalfAGigOver_AndNoneWithoutABooking(long? booked, double? expected) =>
        Assert.Equal(expected, OveruseRule.MemThreshold(booked));

    [Theory]
    [InlineData(9000L, 4096L, 20000L, false)]   // over, and the machine has plenty: not a risk, however large
    [InlineData(9000L, 4096L, 3000L, true)]     // under a tenth of 32 GB left
    [InlineData(14000L, 4096L, 9000L, true)]    // it has grown 9.7 GB past its booking and 8.8 GB is left
    [InlineData(4200L, 4096L, 1000L, false)]    // inside its booking's margin: somebody else's memory
    [InlineData(2000L, 0L, 1000L, false)]       // booked none, and small
    [InlineData(9000L, 0L, 1000L, true)]        // booked none, and large
    [InlineData(9000L, 4096L, null, true)]      // use unknown: twice its booking and a quarter of the machine
    [InlineData(9000L, 6144L, null, false)]
    [InlineData(5530L, 1024L, null, false)]
    public void OomRisk_IsWhatTheMachineHasLeft_AndOnlyWithoutThatTheRunsOwnSize(long mem, long booked, long? available, bool risk) =>
        Assert.Equal(risk, OveruseRule.RisksOom(mem, booked, 32768, available));

    [Fact]
    public void Need_IsTheWorstOfTheThree_AndBeingOverIsNone()
    {
        var (slow, kept) = (OveruseRule.SlowedFor, OveruseRule.WaitLimit);
        var tick = TimeSpan.FromSeconds(1);
        Assert.Null(OveruseRule.NeedOf(false, null, null, null, true, true));
        Assert.Null(OveruseRule.NeedOf(false, slow - tick, slow - tick, kept - tick, true, true));
        Assert.Equal("waiting", OveruseRule.NeedOf(false, null, null, kept, true, false));
        Assert.Equal("slowed", OveruseRule.NeedOf(false, null, slow, kept, true, false));
        Assert.Equal("slowed", OveruseRule.NeedOf(false, slow, null, null, false, true));
        Assert.Null(OveruseRule.NeedOf(false, slow, null, null, true, false));   // memory pressure, and it is over on cores only
        Assert.Null(OveruseRule.NeedOf(false, null, slow, null, false, true));
        Assert.Equal("oom-risk", OveruseRule.NeedOf(true, slow, slow, kept, true, true));
    }

    private static FleetAllocationWire Waiter(string id, double cores, long mem, long? predictedMem = null) =>
        new(id, Box, "default", "test", "waiting", id, "dotnet", [], null, null, null, null, cores, mem, null, null, null, null, null, 1,
            false, false, false, "tman", TmanId: id, PredictedMemMb: predictedMem);

    private static FleetQueueWire QueueWith(double freeCores, long freeMem, FleetQueueMeasuredWire? measured = null) =>
        new("default", new(12, 32768), new(2, 0), new(freeCores, freeMem), new(0, 0), false, 1, 1, measured);

    [Fact]
    public void KeptOut_OnlyWhenTheExcessIsWhatIsMissing()
    {
        // 2 cores free, 5 over the bookings: a 4-core waiter is kept out by the excess; one of 2 fits; one of 9 fits neither way.
        Assert.True(OveruseRule.KeptOut(Waiter("w", 4, 1024), QueueWith(2, 8192), 5, 0, coresOver: true, memOver: false));
        Assert.False(OveruseRule.KeptOut(Waiter("w", 2, 1024), QueueWith(2, 8192), 5, 0, true, false));
        Assert.False(OveruseRule.KeptOut(Waiter("w", 9, 1024), QueueWith(2, 8192), 5, 0, true, false));
        // Short of memory, and this run is over on cores: not its doing. Over on memory: it is.
        Assert.False(OveruseRule.KeptOut(Waiter("w", 1, 8192), QueueWith(2, 4096), 5, 6000, true, false));
        Assert.True(OveruseRule.KeptOut(Waiter("w", 1, 8192), QueueWith(2, 4096), 0, 6000, false, true));
        // Admission by measure: the measured room and the predicted need decide.
        var on = new FleetQueueMeasuredWire("on", null, 8, 2048, 20000);
        Assert.True(OveruseRule.KeptOut(Waiter("w", 1, 8192, predictedMem: 4096), QueueWith(0, 0, on), 0, 3000, false, true));
        Assert.False(OveruseRule.KeptOut(Waiter("w", 1, 8192, predictedMem: 1024), QueueWith(0, 0, on), 0, 3000, false, true));
        // Its pressure guard has the queue closed: the memory in use keeps everything out.
        var closed = new FleetQueueMeasuredWire("on", "memory in use and still growing", 8, 8192, 30000);
        Assert.True(OveruseRule.KeptOut(Waiter("w", 1, 512), QueueWith(8, 8192, closed), 0, 3000, false, true));
        Assert.False(OveruseRule.KeptOut(Waiter("w", 1, 512), QueueWith(8, 8192, closed), 5, 0, true, false));
    }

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
            await rig.PollForAsync(TimeSpan.FromSeconds(45));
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
        var run = new Run { Booked = 0, CoresNow = 1.8 };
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

    [Fact]
    public async Task ARunAnOperationStarted_IsToldToTheAgentThatStartedTheOperation()
    {
        var rig = new Rig { StartedBy = { ["p-op"] = Agent } };
        rig.Activity["p-op"] = ActivityClassifier.Working;
        await StartsOffendingAsync(rig, ActivityClassifier.Idle, run => run.Labels["btproc"] = "p-op");
        await rig.PollAsync();
        Assert.Equal(Agent, rig.Check.Episodes[0].Owner);
        Assert.All(rig.Sent, s => Assert.Equal(Agent, s.Pid));
        Assert.NotEmpty(rig.Sent);
    }

    [Fact]
    public async Task ARunThatCarriesOnlyAName_IsTraced()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle, run => { run.Labels.Remove("btproc"); run.Labels["agent"] = "lead"; });
        await rig.PollAsync();
        Assert.Null(rig.Check.Episodes[0].Owner);
        Assert.Empty(rig.Sent);
        Assert.NotEmpty(rig.Traced);   // where it came from is looked up instead
    }

    // ---- telling the agent, asking the user -------------------------------------------------------

    private static Task<Rig> OffendingAsync(string? ownerActivity, Action<Run>? setup = null, bool harms = true) =>
        StartsOffendingAsync(new Rig(), ownerActivity, setup, harms);

    /// <summary>A run over its booking, on a machine it slows (<paramref name="harms"/>): somebody has to step in from the start.</summary>
    private static async Task<Rig> StartsOffendingAsync(Rig rig, string? ownerActivity, Action<Run>? setup = null, bool harms = true)
    {
        if (harms) await rig.SlowedAsync();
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
        // jest sizes itself from its config, which no environment variable reaches
        Assert.Contains("jest -w 2", sent.Text);
        Assert.Contains("a maxWorkers in the project's jest or vitest config, such as '100%', overrides the environment", sent.Text);
        Assert.DoesNotContain("nested", sent.Text);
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
        // tman charges an ordinary run what its tree uses (Admission.ChargeOf), so a raised booking is not offered for one.
        Assert.Equal(new[] { "cancel", "leave" }, q.Choices.Select(c => c.Id));
        Assert.Contains("basebox", q.Markdown);
        Assert.Contains("was told", q.Markdown);
        Assert.Equal("no-reply", rig.Check.Episodes[0].Escalated);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Asked);
        Assert.Equal("asked", rig.Check.Episodes[0].Stage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunThatHarmsNothing_IsWatched_AndNobodyIsMessaged(bool withAgent)
    {
        // 1,031 of 1,186 incidents in a week messaged somebody; half were over within two minutes.
        var rig = await OffendingAsync(withAgent ? ActivityClassifier.Idle : null, harms: false);
        await rig.PollForAsync(TimeSpan.FromMinutes(30));
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Scanned);
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(("watching", true, (string?)null, (string?)null), (ep.Stage, ep.Auto, ep.Escalated, ep.Need));
        Assert.Empty(rig.Raised);                         // tman already charges an ordinary run what it uses
        Assert.Single(rig.Events, e => e == "watching");  // recorded, and drawn in the panel
        var marked = Assert.Single(rig.Check.Annotate(rig.Snap()).Allocations, a => a.Overuse is not null).Overuse!;
        Assert.Equal(("watching", true, (string?)null), (marked.Stage, marked.Auto, marked.Need));
    }

    [Fact]
    public async Task ARunThatSlowsTheMachine_WithNobodyToTell_IsPutToTheUser_SayingWhy()
    {
        var rig = await OffendingAsync(ownerActivity: null);
        Assert.Equal(new[] { Box + "/r1" }, rig.Traced); // provenance was asked first
        var q = Assert.Single(rig.Asked);
        Assert.Equal(FleetOveruse.WindowOwner, q.OwnerProcessId);
        Assert.Equal(("no-agent", "slowed"), (rig.Check.Episodes[0].Escalated, rig.Check.Episodes[0].Need));
        Assert.Matches("basebox is slowed: .* for [0-9]+ min", q.Markdown);
        Assert.EndsWith("(recommended)", q.Choices.Single(c => c.Id == FleetOveruse.CancelChoice).Label);
    }

    [Fact]
    public async Task APressureBlip_MessagesNobody()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle, harms: false);
        for (var i = 0; i < 5; i++)
        {
            rig.Pressure = new TmanPressure(true, true);
            await rig.PollForAsync(TimeSpan.FromSeconds(105));   // the flag's shortest recorded periods: 75 to 115 s
            rig.Pressure = new TmanPressure(false, false);
            await rig.PollAsync();
        }
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task WorkKeptOutByTheExcess_TellsTheAgent_OnceItHasWaitedLongEnough_WithTheNumbers()
    {
        var rig = new Rig { FreeMemMb = 2048 };
        rig.Waiters.Add(Waiter("w1", 2, 6144));                 // 6 GB wanted, 2 free, 4.8 over: kept out by r1
        rig.Waiters.Add(Waiter("w2", 2, 30000));                // would not fit either way
        rig = await StartsOffendingAsync(rig, ActivityClassifier.Idle, r => { r.CoresNow = 1; r.BookedMem = 2048; r.MemNow = 7000; }, harms: false);
        await rig.PollForAsync(OveruseRule.WaitLimit - Poll * 2);
        Assert.Empty(rig.Sent);
        await rig.PollForAsync(Poll * 3);
        Assert.Contains("other work waits because of it: 1 run on basebox kept out, the longest for 5 min", Assert.Single(rig.Sent).Text);
        Assert.Empty(rig.Asked);                                 // the agent first
        await rig.PollForAsync(FleetOveruse.EscalateAfter);
        var q = Assert.Single(rig.Asked);
        Assert.Contains("other work waits because of it", q.Markdown);
        Assert.Equal("no-reply", rig.Check.Episodes[0].Escalated);
    }

    [Fact]
    public async Task ShortWaitsOneAfterAnother_AreNotALongOne_AndOneMissedReadingDoesNotStartALongOneAgain()
    {
        var rig = new Rig { FreeMemMb = 2048 };
        rig = await StartsOffendingAsync(rig, ActivityClassifier.Idle, r => { r.CoresNow = 1; r.BookedMem = 2048; r.MemNow = 7000; }, harms: false);
        for (var i = 0; i < 8; i++)
        {
            rig.Waiters.Clear();
            rig.Waiters.Add(Waiter("short" + i, 2, 6144));
            await rig.PollForAsync(TimeSpan.FromMinutes(1));
        }
        Assert.Empty(rig.Sent);
        rig.Waiters.Clear();
        rig.Waiters.Add(Waiter("long", 2, 6144));
        await rig.PollForAsync(TimeSpan.FromMinutes(3));
        rig.FreeMemMb = 7000;                                     // for one reading it fits
        await rig.PollAsync();
        rig.FreeMemMb = 2048;
        await rig.PollForAsync(TimeSpan.FromMinutes(2));
        Assert.Single(rig.Sent);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(FleetOveruse.NeedsUser, false)]                 // the agent wants the user: that does not end with the harm
    public async Task TheHarmEnding_WithdrawsTheUsersQuestion_UnlessTheAgentAskedForThem(string? lateReply, bool withdrawn)
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        await rig.PollForAsync(FleetOveruse.EscalateAfter + Poll);
        var q = Assert.Single(rig.Asked);
        if (lateReply is not null) Assert.True(rig.Check.Reply(rig.Check.Episodes[0].Incident, lateReply, null, null).Ok);
        rig.Pressure = new TmanPressure(false, false);
        await rig.PollForAsync(Poll * 2);
        Assert.Equal(withdrawn, rig.Withdrawn.Contains(q.Id));
        Assert.Equal(withdrawn ? "told" : "asked", rig.Check.Episodes[0].Stage);
        Assert.Equal(!withdrawn, rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.LeaveChoice));
        if (!withdrawn) return;
        await rig.SlowedAsync();                                  // back again: the agent first, as before
        Assert.Equal(2, rig.Sent.Count);
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task TheMachineRecovering_StandsTheEscalationDown()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        Assert.Single(rig.Sent);
        rig.Pressure = new TmanPressure(false, false);
        await rig.PollForAsync(FleetOveruse.EscalateAfter * 3);
        Assert.Empty(rig.Asked);
        Assert.Equal("told", rig.Check.Episodes[0].Stage);

        // Slowed again long after: the agent is told again first, and has its 5 minutes again.
        await rig.SlowedAsync();
        Assert.Equal(2, rig.Sent.Count);
        Assert.Empty(rig.Asked);
        await rig.PollForAsync(FleetOveruse.EscalateAfter);
        Assert.Single(rig.Asked);
        Assert.Equal("no-reply", rig.Check.Episodes[0].Escalated);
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
    public async Task AQuestion_IsAnswerableTheMomentItIsPosted()
    {
        // Posting a question broadcasts it at once: an answer that comes back before Ask returns is the user's answer.
        var rig = new Rig { AnswerOnSight = FleetOveruse.CancelChoice };
        await StartsOffendingAsync(rig, ownerActivity: null);
        Assert.Single(rig.Asked);
        Assert.True(rig.AnsweredOnSight);
        await Task.Yield();
        Assert.Equal(new[] { Box + "/r1" }, rig.Cancelled);
    }

    [Fact]
    public async Task QuestionIds_AreNotACounter_SoANextDaemonsFirstQuestionIsNotAPreviousDaemonsCard()
    {
        // A live upgrade carries a terminal's question cards to the next daemon. With a counter its first question
        // was beagle-overuse-1 again, replaced the carried card, and a click on the old one answered the new incident.
        var rig = await OffendingAsync(ownerActivity: null);
        var before = Assert.Single(rig.Asked).Id;
        var next = new Rig();
        await StartsOffendingAsync(next, ownerActivity: null);
        var after = Assert.Single(next.Asked).Id;
        Assert.StartsWith(FleetOveruse.QuestionIdPrefix, after);
        Assert.NotEqual(before, after);
        Assert.False(next.Check.TryAnswer(FleetOveruse.WindowOwner, before, FleetOveruse.CancelChoice));
        Assert.Empty(next.Cancelled);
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
    public async Task TheOwnersTerminalGoing_LeavesNobodyToAnswer_SoTheUserIsAsked()
    {
        var rig = await OffendingAsync(ActivityClassifier.Working);
        rig.Activity.Remove(Agent);
        await rig.TickOnlyAsync(TimeSpan.FromSeconds(5));
        Assert.Single(rig.Asked);
        Assert.Equal(("asked", "no-agent"), (rig.Check.Episodes[0].Stage, rig.Check.Episodes[0].Escalated));
    }

    [Fact]
    public async Task LargeLoadNobodyBooked_IsLoggedAndAnnounced_NeverAQuestion()
    {
        // Its only answer was OK: 135 of them in a day, each clicked away.
        var rig = new Rig { Unattributed = 9 }; // 12-core machine: large from max(4, 3)
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Null(ep.RunId);
        Assert.Contains("started", rig.Events);
        Assert.Empty(rig.Asked);
        Assert.Null(FleetOveruse.EscalationOf(ep, rig.Time.GetUtcNow()));
        Assert.Null(FleetOveruse.AutoHandlingOf(ep));
    }

    [Fact]
    public async Task TheSnapshotMarksAnOverUsingRun()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var marked = rig.Check.Annotate(rig.Snap()).Allocations.Single(a => a.Id == "r1");
        Assert.NotNull(marked.Overuse);
        Assert.Equal((2.0, 7.0, "told", (string?)Agent), (marked.Overuse!.Booked, marked.Overuse.Measured, marked.Overuse.Stage, marked.Overuse.Owner));
    }

    // ---- memory, severity -------------------------------------------------------------------------

    [Fact]
    public async Task MemoryOverItsBooking_IsAnOffence_EvenWithItsCoresInside()
    {
        var rig = new Rig();
        var run = new Run { Booked = 2, CoresNow = 1, BookedMem = 2048, MemNow = 2400 };
        rig.Runs.Add(run);
        await rig.PollForAsync(TimeSpan.FromMinutes(3));
        Assert.Empty(rig.Check.Episodes); // 2400 is under max(2048 x 1.25, 2048 + 512)
        run.MemNow = 4000;
        await rig.PollForAsync(OveruseRule.SustainFor + Poll * 2);
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(new[] { "memory" }, ep.Reasons);
        Assert.Equal(4000L, ep.MemMb);
        var mark = rig.Check.Annotate(rig.Snap()).Allocations.Single(a => a.Id == "r1").Overuse!;
        Assert.Equal(new[] { "memory" }, mark.Reasons);
        Assert.Equal((4000L, 2048L), (mark.MemMb, mark.BookedMemMb));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FleetOveruse.Finishing)]                        // an answer does not give the machine its memory back
    public async Task AnOomRisk_TellsTheAgentAtOnce_AndAsksTheUserAMinuteLater_WithKillRecommended(string? reply)
    {
        var rig = new Rig { Measured = new FleetQueueMeasuredWire("on", null, 10, 0, 31000) };   // 1.7 GB of 32 left
        var run = new Run { Booked = 2, CoresNow = 2, BookedMem = 1024, MemNow = 9000 };
        run.Labels["btproc"] = Agent;
        rig.AddAgent(Agent, "lead");
        rig.Activity[Agent] = ActivityClassifier.Idle;
        rig.Runs.Add(run);
        await rig.PollForAsync(Poll * 2);                        // long before the 60 s an ordinary excess has to last
        Assert.Contains("basebox is close to running out of memory: 1.7G of 32G left, with this run at 8.8G", Assert.Single(rig.Sent).Text);
        Assert.Contains("With no answer in 1 min", rig.Sent[0].Text);
        Assert.Empty(rig.Asked);                                 // the agent first, always
        if (reply is not null) Assert.True(rig.Check.Reply(rig.Check.Episodes[0].Incident, reply, null, null).Ok);
        await rig.PollForAsync(FleetOveruse.SevereEscalateAfter + Poll);
        var q = Assert.Single(rig.Asked);
        Assert.Equal("oom-risk", rig.Check.Episodes[0].Escalated);
        Assert.Contains("This is severe", q.Markdown);
        Assert.Equal(("Kill it now (recommended)", "primary"), q.Choices.Where(c => c.Id == FleetOveruse.CancelChoice).Select(c => (c.Label, c.Style)).Single());
    }

    // ---- the agent's answer -----------------------------------------------------------------------

    [Fact]
    public async Task TheNoteGivesTheIncident_TheOptions_AndHowToAnswer()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var ep = rig.Check.Episodes[0];
        var note = rig.Sent[0].Text;
        Assert.Matches("^ov-[0-9a-f]{12}$", ep.Incident);
        Assert.Contains(ep.Incident, note);
        Assert.Contains("tman kill r1 on basebox", note);
        Assert.Contains("let it finish", note);
        Assert.Contains("fleet-run --cores 7", note);
        Assert.Contains("restart it fixed", note);
        Assert.Contains($"bctl fleet overuse reply {ep.Incident} --action killed|finishing|fixed-future|restarting|needs-user", note);
        Assert.Contains("fleet_overuse_reply", note);
    }

    [Fact]
    public async Task TheNoteNamesWhatFleetCapsFoundInTheRunsProject_WithFileAndLine()
    {
        var rig = new Rig
        {
            Caps = ("/home/u/work/scratch/story/w1", [
                "jest.config.js:83: jest maxWorkers '100%' [high]: a percentage of every CPU the host has. Fix: maxWorkers: ...",
                "playwright.config.ts:12: playwright workers unset [high]: half of os.cpus(). Fix: workers: ...",
            ]),
        };
        var run = new Run { Booked = 2, CoresNow = 7 };
        run.Labels["btproc"] = Agent;
        rig.AddAgent(Agent, "lead");
        rig.Activity[Agent] = ActivityClassifier.Idle;
        rig.Runs.Add(run);
        await rig.SlowedAsync();
        var note = rig.Sent[0].Text;
        Assert.Contains("fleet-caps found what sizes its workers by the machine instead of the booking in /home/u/work/scratch/story/w1", note);
        Assert.Contains("(a) jest.config.js:83: jest maxWorkers '100%'", note);
        Assert.Contains("(b) playwright.config.ts:12", note);
        Assert.Contains("fleet-caps /home/u/work/scratch/story/w1 --fix", note);
        Assert.Equal([Box + "/r1"], rig.Scanned);   // once per incident, before the note
    }

    [Fact]
    public async Task WithoutAScan_TheNoteStillNamesFleetCaps_AndNothingIsListed()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var note = rig.Sent[0].Text;
        Assert.Contains("fleet-caps <checkout> lists every setting that ignores the booking", note);
        Assert.DoesNotContain("fleet-caps found", note);
        Assert.Single(rig.Scanned);
    }

    [Fact]
    public async Task ARunNobodyCanBeToldAbout_IsNotScanned()
    {
        var rig = new Rig();
        rig.Runs.Add(new Run { Booked = 2, CoresNow = 7 });
        await rig.PollForAsync(OveruseRule.SustainFor + Poll + Poll);
        Assert.Empty(rig.Scanned);
    }

    [Fact]
    public void FleetCaps_ParseDropsLowAndNoise_AndBoundsTheList()
    {
        var output = string.Join("\n", Enumerable.Range(1, 9).Select(i => $"f{i}.js:{i}: jest maxWorkers '100%' [high]: why. Fix: x")
            .Prepend("Makefile:1: shell cpu count nproc [low]: no ceiling. Fix: y").Prepend("").Append("garbage"));
        var found = FleetCaps.Parse(output + "\u001b[31m");
        Assert.Equal(FleetCaps.MaxFindings + 1, found.Count);
        Assert.StartsWith("f1.js:1: jest", found[0]);
        Assert.DoesNotContain(found, f => f.Contains("[low]"));
        Assert.Empty(FleetCaps.Parse(null));
        Assert.Contains("(and more: run fleet-caps)", FleetCaps.Sentence(found, "/r"));
        Assert.Equal("", FleetCaps.Sentence([], "/r"));
    }

    [Fact]
    public void TmanJson_KeepsTheRunsProjectRoot_ElseItsCwd()
    {
        var ls = TmanJson.ParseLs("""
            {"schema":1,"runs":[{"id":"a","state":"running","command":"jest","projectRoot":"/w/story/w1","cwd":"/w/story/w1/sub"},
                                {"id":"b","state":"running","command":"jest","cwd":"/w/other"},
                                {"id":"c","state":"running","command":"jest"}]}
            """)!;
        Assert.Equal(["/w/story/w1", "/w/other", null], ls.Select(r => r.ProjectRoot).ToArray());
    }

    [Theory]
    [InlineData(FleetOveruse.Finishing)]
    [InlineData(FleetOveruse.FixedFuture)]
    [InlineData(FleetOveruse.Restarting)]
    public async Task AnAgentThatHandlesIt_KeepsTheUserOutOfIt(string action)
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var ep = rig.Check.Episodes[0];
        var outcome = rig.Check.Reply(ep.Incident, action, "two minutes left", "lead");
        Assert.True(outcome.Ok);
        Assert.Equal(("replied", true), (outcome.Stage, outcome.Open));
        await rig.PollForAsync(TimeSpan.FromMinutes(20));
        Assert.Empty(rig.Asked);
        var mark = rig.Check.Annotate(rig.Snap()).Allocations.Single(a => a.Id == "r1").Overuse!;
        Assert.Equal(("replied", action, "two minutes left"), (mark.Stage, mark.Reply, mark.ReplyNote));
        Assert.Contains("replied", rig.Events);
    }

    [Fact]
    public async Task NeedsUser_AsksTheUserOnTheNextTick_RecommendingARaisedBooking()
    {
        var rig = await OffendingHoldAsync(hostMeasured: false, ownerActivity: ActivityClassifier.Idle);
        var ep = rig.Check.Episodes[0];
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.NeedsUser, "cannot tell if it is nearly done", null).Ok);
        await rig.TickOnlyAsync(FleetOveruse.TickEvery);
        var q = Assert.Single(rig.Asked);
        Assert.Equal("needs-user", ep.Escalated);
        Assert.Contains("cannot tell if it is nearly done", q.Markdown);
        var raise = q.Choices.Single(c => c.Id == FleetOveruse.RaiseChoice);
        Assert.Equal(("Raise its booking to 5 cores (recommended)", "primary"), (raise.Label, raise.Style));
        // One incident, one question: a second answer asks nothing more.
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.NeedsUser, null, null).Ok);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Asked);
    }

    [Fact]
    public async Task Killed_ButStillRunning_IsPutToTheUserAfterTheWindow()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var ep = rig.Check.Episodes[0];
        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        rig.Check.Reply(ep.Incident, FleetOveruse.Killed, null, null);
        await rig.PollForAsync(FleetOveruse.EscalateAfter - Poll);
        Assert.Empty(rig.Asked);
        await rig.PollForAsync(Poll * 2);
        Assert.Single(rig.Asked);
        Assert.Equal("not-killed", ep.Escalated);
    }

    [Fact]
    public async Task Killed_AndGone_EndsTheIncident_AndALateReplyIsAcceptedAndChangesNothing()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var incident = rig.Check.Episodes[0].Incident;
        rig.Check.Reply(incident, FleetOveruse.Killed, null, null);
        rig.Runs.Clear();
        await rig.PollAsync();
        Assert.Empty(rig.Check.Episodes);
        var late = rig.Check.Reply(incident, FleetOveruse.Finishing, null, null);
        Assert.Equal((true, false), (late.Ok, late.Open));
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task AReply_MustNameAnOpenIncident_AndAKnownAction()
    {
        var rig = await OffendingAsync(ActivityClassifier.Idle);
        var incident = rig.Check.Episodes[0].Incident;
        Assert.Equal("not-found", rig.Check.Reply("ov-000000000000", FleetOveruse.Killed, null, null).Reason);
        Assert.Equal("bad-request", rig.Check.Reply(incident, "ignored", null, null).Reason);
        Assert.Equal("bad-request", rig.Check.Reply(null, FleetOveruse.Killed, null, null).Reason);
        var long_ = new string('x', 2000) + "\u001b[2J";
        Assert.True(rig.Check.Reply(incident, FleetOveruse.Finishing, long_, null).Ok);
        Assert.Equal(FleetOveruse.MaxNoteChars, rig.Check.Episodes[0].Reply!.Note!.Length);
    }

    [Fact]
    public async Task WithoutTheRunsProcess_ThereIsNoRaise_AndKillIsRecommended()
    {
        var rig = await OffendingAsync(ownerActivity: null, r => r.Pid = null);
        var q = rig.Asked[0];
        Assert.Equal(new[] { "cancel", "leave" }, q.Choices.Select(c => c.Id));
        Assert.EndsWith("(recommended)", q.Choices[0].Label);
        Assert.False(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.RaiseChoice));
    }

    // ---- attribution through provenance -----------------------------------------------------------

    [Fact]
    public async Task ARunNoLabelNames_IsTracedByProvenance_ToATerminalHere()
    {
        var rig = new Rig { Trace = new OveruseTrace(true, Agent, null, "lead", "provenance:ssh-socket") };
        rig.AddAgent(Agent, "lead");
        rig.Activity[Agent] = ActivityClassifier.Idle;
        await rig.SlowedAsync();
        rig.Runs.Add(new Run());
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal((Agent, "provenance:ssh-socket"), (ep.Owner, ep.OwnerHow));
        Assert.Equal(Agent, Assert.Single(rig.Sent).Pid);
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task ARunTracedToAnotherHost_IsToldThroughItsMailboxThere_AndTheUserIsNotAsked()
    {
        // The bookworm-r4n case: started by `ssh buildhost3 'tman run …'` from a terminal on the hub.
        var rig = new Rig { Trace = new OveruseTrace(false, "p-story", "hub", "claude", "provenance:ssh-socket") };
        await rig.SlowedAsync();
        rig.Runs.Add(new Run { Booked = 1, CoresNow = 11, BookedMem = 1024, MemNow = 5530 });
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        var ep = Assert.Single(rig.Check.Episodes);
        var (address, text) = Assert.Single(rig.SentRemote);
        Assert.Equal("hub/p-story", address);
        Assert.Contains(ep.Incident, text);
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Asked);
        Assert.Equal("hub/p-story", rig.Check.Annotate(rig.Snap()).Allocations.Single(a => a.Id == "r1").Overuse!.OwnerAddress);
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.FixedFuture, null, "relayed").Ok);
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task TheSnapshotsOrigin_IsUsedWithoutTracingAgain()
    {
        var rig = new Rig();
        await rig.SlowedAsync();
        rig.Runs.Add(new Run { Origin = new FleetOriginWire("label", "hub", "p-story", "%6", "claude", "story", null, "hub") });
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        Assert.Empty(rig.Traced);
        Assert.Equal("hub/p-story", Assert.Single(rig.SentRemote).Address);
        Assert.Equal("provenance:label", rig.Check.Episodes[0].OwnerHow);
    }

    [Fact]
    public async Task AnAgentTheWindowCannotReach_IsNoAgent_SoTheUserIsAsked()
    {
        var rig = new Rig { Trace = new OveruseTrace(false, "p-story", "hub", "claude", "provenance:label"), RemoteReachable = false };
        await rig.SlowedAsync();
        rig.Runs.Add(new Run());
        await rig.PollForAsync(OveruseRule.SustainFor + Poll + Poll);
        Assert.Single(rig.SentRemote);
        Assert.Single(rig.Asked);
        Assert.Equal("no-agent", rig.Check.Episodes[0].Escalated);
    }

    // ---- tman's fields ----------------------------------------------------------------------------

    // ---- nested runs: charged to the booking they run in -----------------------------------------

    /// <summary>A `tman run` nested in <paramref name="parent"/> (the tman shim's go/dotnet): it books nothing of its own.</summary>
    private static Run Nested(string id, string parent, double cores, long? mem = null) =>
        new() { Id = id, Parent = parent, Booked = 0, BookedMem = 0, CoresNow = cores, MemNow = mem, Queue = null!, Pid = null };

    [Fact]
    public async Task ANestedRunThatBooksNothing_IsChargedToTheFleetRunItRunsIn_NotAnIncidentOfItsOwn()
    {
        // buildhost3, 2026-12-08: "tman run 'dotnet' used 2.9 cores against 0 booked", inside an 8-core fleet-run.
        var rig = new Rig();
        rig.Runs.Add(new Run { Id = "outer", Booked = 8, CoresNow = 0.2, BookedMem = 8192 });
        rig.Runs.Add(Nested("shim-go", "outer", 2.9, mem: 900));
        rig.Runs.Add(Nested("shim-dotnet", "shim-go", 3.5, mem: 1200)); // nested twice: still the outer booking's
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Check.Episodes);
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task NestedRunsThatTogetherOverrunTheOuterBooking_AreOneIncidentOfTheOuterRun()
    {
        var rig = new Rig();
        rig.Runs.Add(new Run { Id = "outer", Booked = 2, CoresNow = 0.5, Labels = { ["btproc"] = Agent } });
        rig.AddAgent(Agent, "lead");
        rig.Activity[Agent] = ActivityClassifier.Idle;
        rig.Runs.Add(Nested("n1", "outer", 4));
        rig.Runs.Add(Nested("n2", "outer", 4));
        await rig.SlowedAsync();
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(("outer", 2.0, 8.0, 2), (ep.RunId, ep.Booked, ep.Measured, ep.Nested));
        var sent = Assert.Single(rig.Sent);
        Assert.Contains("'dotnet-test' (outer) on basebox, counting the 2 tman runs nested in it, has used 8 cores against 2 booked", sent.Text);
    }

    [Fact]
    public async Task AnOuterTreeThatAlreadyHoldsItsNestedRuns_IsNotCountedTwice()
    {
        // tman's tree of the outer run includes the nested one: 7 cores in all, not 7 + 6, against a threshold of 12.
        var rig = new Rig();
        rig.Runs.Add(new Run { Id = "outer", Booked = 8, CoresNow = 7, BookedMem = 4096, MemNow = 3000 });
        rig.Runs.Add(Nested("n1", "outer", 6, mem: 2800));
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Check.Episodes);
    }

    [Fact]
    public async Task AChainOfNestedRuns_IsCountedOnce_NotOncePerLink()
    {
        // runner-a, 2026-12-19: fleet-run's job ran `tman gate`, whose wrapper ran the shimmed `dotnet test` — a nested
        // run inside a nested run, each tree holding the next. The job's scope held the work to a 4.5-core quota, and the
        // check read 8.9 (gate + dotnet test) against 2 booked, three incidents in a row. Here 3 are booked, so the
        // threshold is max(4.5, 5) = 5: 4.4 cores counted once is no incident, counted twice (8.7) it was one.
        var rig = new Rig();
        rig.Runs.Add(new Run { Id = "outer", Booked = 3, CoresNow = 4.4, BookedMem = 8192, MemNow = 3000 });
        rig.Runs.Add(Nested("gate", "outer", 4.4, mem: 3000));
        rig.Runs.Add(Nested("dotnet-test", "gate", 4.3, mem: 2900));
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Check.Episodes);
    }

    [Fact]
    public void Subjects_SumsTheNestedRunsNearestTheRoot_AndOneWhoseNestedParentIsNotRunning()
    {
        Run[] runs =
        [
            new() { Id = "outer", Booked = 2, CoresNow = 0.1, MemNow = 100 },
            Nested("gate", "outer", 4, mem: 2000),
            Nested("dotnet", "gate", 3.9, mem: 1900),               // in gate's tree: not summed again
            new() { Id = "ended", Parent = "outer", Booked = 0, BookedMem = 0, CoresNow = 0, State = "exited", Queue = null!, Pid = null },
            Nested("orphaned", "ended", 1.5, mem: 500),               // its parent ended, so it left that tree: its own
        ];
        var allocs = runs.Select(r => new FleetAllocationWire(r.Id, Box, r.Queue, r.Kind, r.State, null, null, [], null, null, null, null,
            r.Booked, r.BookedMem, null, null, null, null, null, null, r.Hold, false, false, "tman", TmanId: r.Id,
            CurrentCores: r.CoresNow, CurrentMemMb: r.MemNow, TmanParentId: r.Parent));
        var only = Assert.Single(OveruseRule.Subjects(allocs));
        Assert.Equal(("outer", 3, 5.5, 2500L), (only.Run.Id, only.Nested, only.CurrentCores!.Value, only.CurrentMemMb!.Value));
    }

    [Fact]
    public async Task NestedRunsInAnAdmittedHold_AreJudgedAgainstTheHoldsBooking()
    {
        // `fleet-run hold -- <cmd>` books a hold; tman measures nothing for the hold, so its nested runs are its use.
        var rig = new Rig();
        rig.Runs.Add(new Run { Id = "hold", Hold = true, State = "held", Booked = 2, CoresNow = 0, BookedMem = 1024 });
        rig.Runs.Add(Nested("n1", "hold", 7, mem: 3000));
        await rig.PollForAsync(OveruseRule.SustainFor + Poll + Poll);
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(("hold", 7.0, 3000L, 1), (ep.RunId, ep.Measured, ep.MemMb!.Value, ep.Nested));
        Assert.True(ep.MemOver);
    }

    [Fact]
    public void Subjects_AHoldWithNothingNestedAnAgentSlotAndAnUnlistedParent()
    {
        Run[] runs =
        [
            new() { Id = "idle-hold", Hold = true, State = "held", Booked = 2, CoresNow = 0 },     // nothing to judge
            new() { Id = "slot", Hold = true, State = "held", Queue = FleetAllocations.AgentsQueue, Kind = "agent", CoresNow = 0 },
            Nested("in-slot", "slot", 5),                                                        // the slot's, not judged here
            Nested("orphan", "gone", 5),                                                         // its parent is not listed: its own
            Nested("cycle-a", "cycle-b", 1), Nested("cycle-b", "cycle-a", 1),                    // a loop ends, judged nowhere
        ];
        var allocs = runs.Select(r => new FleetAllocationWire(r.Id, Box, r.Queue, r.Kind, r.State, null, null, [], null, null, null, null,
            r.Booked, r.BookedMem, null, null, null, null, null, null, r.Hold, false, false, "tman", TmanId: r.Id,
            CurrentCores: r.CoresNow, TmanParentId: r.Parent));
        var subjects = OveruseRule.Subjects(allocs);
        var only = Assert.Single(subjects);
        Assert.Equal(("orphan", 0, 5.0), (only.Run.Id, only.Nested, only.CurrentCores!.Value));
    }

    [Fact]
    public void TmanJson_ReadsTheParentANestedRunRunsIn()
    {
        var ls = TmanJson.ParseLs("""
            {"schema":1,"runs":[{"id":"d7e8","state":"running","command":"go","parentId":"7c23","queue":null},
                                {"id":"7c23","state":"running","command":"bash","queue":"default","admittedCores":8,"parentId":""}]}
            """)!;
        Assert.Equal(("7c23", (string?)null), (ls.Single(r => r.Id == "d7e8").ParentId, ls.Single(r => r.Id == "7c23").ParentId));
    }

    [Fact]
    public void TmanJson_ReadsCurrentCoresAndCpuSeconds_AndTheSnapshotCarriesOnlyCurrentCores()
    {
        var ls = TmanJson.ParseLs("""
            {"schema":1,"runs":[{"id":"r1","state":"running","command":"dotnet","admittedCores":2,"currentCores":6.7,"cpuSeconds":655.3,"peakCores":8}]}
            """)!;
        var r = Assert.Single(ls);
        Assert.Equal((6.7, 655.3, 2.0), (r.CurrentCores!.Value, r.CpuSeconds!.Value, r.Cores!.Value));
        Assert.Equal(5530L, TmanJson.ParseLs("""
            {"schema":1,"runs":[{"id":"r1","state":"running","command":"bash","currentMemMb":5530}]}
            """)![0].CurrentMemMb);

        var wire = new FleetAllocationWire("r1", Box, null, "build", "running", null, null, [], null, null, null, null,
            2, null, null, null, null, null, null, null, false, false, false, "tman", CurrentCores: 6.7, CpuSeconds: 655.3);
        var json = System.Text.Json.JsonSerializer.Serialize(wire, BeagleTerm.Terminal.JsonRpcProtocol.SerializerOptions);
        Assert.Contains("\"currentCores\":6.7", json);
        Assert.DoesNotContain("cpuSeconds", json);
    }
}
