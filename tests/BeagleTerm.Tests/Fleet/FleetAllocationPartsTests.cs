using System.Net;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>The pure parts of fleet allocation: inventory, tman JSON, remote command lines, polling verdicts, the snapshot.</summary>
public sealed class FleetAllocationPartsTests
{
    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "fixtures"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", name));
    }

    // ---- inventory ----------------------------------------------------------------------------------

    [Fact]
    public void DevSetupsInventory_Parses_EverySurfaceWithItsHostOsAndSurface()
    {
        var (machines, problem) = FleetInventory.Parse(Fixture("fleet-machines.kdl"), "nowhere", "linux", isMe: _ => false);
        Assert.Null(problem);
        var hub = machines.Single(m => m.Name == "basehub");
        Assert.Equal(("hub", "ssh", "basehub", "linux", "native", (int?)4), (hub.Role, hub.Reach, hub.Host, hub.Os, hub.Surface, hub.AgentSlots));
        var win = machines.Single(m => m.Name == "basebox-win");
        Assert.Equal(("e2e", (string?)"win-e2e", "basebox", "windows"), (win.Role, win.Kind, win.Host, win.Os));
        Assert.Equal("dev", machines.Single(m => m.Name == "buildhost1").Role);
        Assert.Equal("mem", machines.Single(m => m.Name == "basebox").Fit);
        // Two surfaces, one physical host.
        Assert.Equal(2, machines.Count(m => m.Host == "basebox"));
    }

    [Fact]
    public void ThisMachine_IsDecidedByAddress_NeverByName()
    {
        // The hub's hostname is not its label: a name match must not make it local, the address must.
        var text = Fixture("fleet-machines.kdl");
        var byName = FleetInventory.Parse(text, "basehub", "linux", isMe: _ => false).Machines;
        Assert.Equal("ssh", byName.Single(m => m.Name == "basehub").Reach);
        var byAddress = FleetInventory.Parse(text, "basehub", "linux", isMe: alias => alias == "basehub").Machines;
        Assert.Equal("local", byAddress.Single(m => m.Name == "basehub").Reach);
        Assert.Single(byAddress, m => m.Reach == "local");
    }

    [Fact]
    public void AWindowsBoxAndItsWslDistroSharingAnAddress_TheSurfaceOfThisOsIsLocal()
    {
        var machines = FleetInventory.Parse(Fixture("fleet-machines.kdl"), "BASEBOX", "windows",
            isMe: alias => alias is "basebox" or "basebox-win").Machines;
        Assert.Equal("basebox-win", Assert.Single(machines, m => m.Reach == "local").Name);
        Assert.Equal("ssh", machines.Single(m => m.Name == "basebox").Reach);
    }

    [Fact]
    public void Inventory_AcceptsCrlfComments_IgnoresUnknownKeys_AndResolvesUserReserve()
    {
        var text = "/* fleet */\r\nmachine \"box\" { ssh \"box\"; role \"runner\"; frobnicate 3; host \"box\"; os \"linux\"; surface \"native\"\r\n"
            + "  user-reserve { cores 2; mem \"6g\" }\r\n}\r\nmachine \"bad\" { ssh \"-oProxyCommand=x\" }\r\n";
        var (machines, problem) = FleetInventory.Parse(text, "elsewhere", "linux", isMe: _ => false);
        Assert.Null(problem);
        Assert.Equal(2, machines.Count);
        var box = machines.Single(m => m.Name == "box");
        // An ssh target ssh would read as an option is refused — and the entry is still shown, unreachable, saying why.
        var bad = machines.Single(m => m.Name == "bad");
        Assert.Equal(("none", (string?)null), (bad.Reach, bad.Ssh));
        Assert.NotNull(bad.Unreachable);
        Assert.Equal((double?)2, box.UserReserve!.Cores);
        Assert.Equal((long?)(6 * 1024), box.UserReserve.MemMb);
    }

    [Fact]
    public void NoInventory_IsThisHostAlone()
    {
        using var dir = TestTempDir.Create("fleet-noinv");
        var (machines, problem) = FleetInventory.Load(dir.File("no-such", "machines.kdl"), "here", "linux");
        Assert.Null(problem);
        Assert.Equal("local", Assert.Single(machines).Reach);
    }

    [Fact]
    public void Locality_ComparesAddresses_LoopbackCounts()
    {
        var mine = new HashSet<IPAddress> { IPAddress.Parse("192.168.1.20") };
        Assert.True(FleetLocality.Matches("192.168.1.20", mine, _ => []));
        Assert.True(FleetLocality.Matches("box.lan", mine, _ => [IPAddress.Parse("192.168.1.20")]));
        Assert.True(FleetLocality.Matches("localhost", mine, _ => [IPAddress.Loopback]));
        Assert.False(FleetLocality.Matches("other.lan", mine, _ => [IPAddress.Parse("192.168.1.30")]));
        Assert.False(FleetLocality.Matches("unresolvable", mine, _ => []));
        Assert.Equal("10.0.0.5", FleetLocality.HostnameOf("user beagle\nhostname 10.0.0.5\nport 22\n"));
    }

    // ---- tman JSON ----------------------------------------------------------------------------------

    private const string NewQueue = """
        {"schema":2,"host":{"cores":16,"memMb":32768,"userReserve":{"cores":4,"memMb":6144}},
         "queues":[
          {"name":"agents","budget":{"cores":8,"memMb":8192,"slots":4},"booked":{"cores":1,"memMb":1024,"slots":1},
           "free":{"cores":7,"memMb":7168,"slots":3},"effective":{"cores":6,"memMb":8192,"slots":4},
           "admitted":[{"id":"h1","state":"admitted","hold":true,"labels":{"kind":"agent","bthold":"fa-abc"},"slots":1}],
           "waiting":[{"id":"r2","state":"queued","command":"/usr/bin/dotnet test --token=SECRET","position":1}]},
          {"name":"default","budget":{"cores":12,"memMb":24576,"slots":null},"booked":{"cores":0,"memMb":0},"free":{"cores":12,"memMb":24576}}]}
        """;

    private const string OldQueue = """
        {"queues":[{"name":"default","budget":{"cores":12,"memMb":24576},"booked":{"cores":2,"memMb":2048},"free":{"cores":10,"memMb":22528},
          "admitted":[{"id":"r1","state":"running","command":"make -j8","cores":2,"memMb":2048}]}],
         "holds":[{"id":"h9","queue":"default","hold":true,"cores":1,"memMb":512}]}
        """;

    /// <summary>The backlog goes over two agents on this word alone, so it is given only by a queue that counts each start.</summary>
    [Theory]
    [InlineData(4, 3, true, false, BacklogRoom.Free)]
    [InlineData(4, 3, false, false, BacklogRoom.Unknown)] // the gate is off: nothing the backlog starts is booked
    [InlineData(4, 0, false, false, BacklogRoom.Full)]
    [InlineData(null, null, true, false, BacklogRoom.Unknown)] // cores and memory only, and nobody knows what it needs
    [InlineData(null, null, true, true, BacklogRoom.Free)]
    public void RoomForOneMoreAgent_IsKnownOnlyWhereItsStartIsCounted(int? slots, int? free, bool books, bool estimated, string expected)
    {
        var queue = TmanJson.ParseQueue(NewQueue)!.Queue("agents")! with { WaitingCount = 0, Budget = new TmanCost(8, 8192, slots), Free = new TmanCost(7, 7168, free) };
        var item = new BacklogItem
        {
            Id = "bl_a", Project = "/p", ProjectName = "p", Agent = BacklogAgents.Claude, Prompt = "a", Title = "a",
            Estimate = estimated ? new BacklogEstimate(1, 1024) : null,
        };
        Assert.Equal(expected, FleetBacklogCapacity.RoomIn(queue, "here", item, books).State);
    }

    [Fact]
    public void QueueJson_NewShape_ReadsSlotsEffectiveBudgetAndUserReserve_AndKeepsOnlyTheProgramName()
    {
        var r = TmanJson.ParseQueue(NewQueue)!;
        Assert.Equal((double?)16, r.HostCores);
        Assert.Equal(6144L, r.UserReserve!.MemMb);
        var agents = r.Queue("agents")!;
        Assert.Equal((int?)4, agents.Budget.Slots);
        Assert.Equal(6.0, agents.Effective!.Cores);
        Assert.Null(r.Queue("default")!.Budget.Slots);
        var waiting = agents.Entries.Single(e => e.Id == "r2");
        Assert.Equal(("waiting", (string?)"dotnet", (int?)1), (waiting.State, waiting.Program, waiting.Position));
        Assert.Equal("held", agents.Entries.Single(e => e.Id == "h1").State);
        Assert.Equal("fa-abc", agents.Entries.Single(e => e.Id == "h1").Labels["bthold"]);
        Assert.True(r.HasSlots);
        var caps = TmanCaps.From(r, holdJson: true, watch: true);
        Assert.Contains("agents", caps.SlotQueues);
        Assert.DoesNotContain("default", caps.SlotQueues);
    }

    [Fact]
    public void QueueJson_OldShape_WithoutSlotsOrReserve_AndTopLevelHolds()
    {
        var r = TmanJson.ParseQueue(OldQueue)!;
        Assert.Null(r.UserReserve);
        Assert.False(r.HasSlots);
        var q = r.Queue("default")!;
        Assert.Contains(q.Entries, e => e.Id == "r1" && e.State == "running" && e.Program == "make");
        Assert.Contains(q.Entries, e => e.Id == "h9" && e.State == "held");
        Assert.Null(TmanJson.ParseQueue("tman: unknown flag --json"));
    }

    [Fact]
    public void HoldLines_JsonEventsAndTheOlderStderrLine()
    {
        Assert.Equal(((string?)"h1", (int?)2, false, false), TmanJson.HoldLine("""{"schema":1,"event":"waiting","id":"h1","queue":"agents","position":2}"""));
        Assert.True(TmanJson.HoldLine("""{"event":"admitted","id":"h1"}""").Admitted);
        Assert.True(TmanJson.HoldLine("""{"event":"ended","id":"h1"}""").Ended);
        Assert.True(TmanJson.HoldLine("tman: holding 0.5 cores / 512 MB in default").Admitted);
        Assert.False(TmanJson.HoldLine("some noise").Admitted);
        Assert.Equal((long?)7, TmanJson.WatchRev("""{"rev":7,"event":"changed"}"""));
    }

    // ---- remote command lines -----------------------------------------------------------------------

    [Fact]
    public void RemoteCommandLine_IsOneLineEveryShellReadsAlike_OrRefused()
    {
        Assert.Equal("tman queue --json", TmanExec.RemoteCommandLine(["queue", "--json"]));
        Assert.Equal("tman kill h1 --reason \"cancelled from BeagleTerm by user\"",
            TmanExec.RemoteCommandLine(["kill", "h1", "--reason", "cancelled from BeagleTerm by user"]));
        foreach (var bad in new[] { "a\"b", "$(id)", "100%", "x`y", "a!b", "c^d", "e\\f", "line\nbreak" })
            Assert.Null(TmanExec.RemoteCommandLine(["kill", bad]));
    }

    [Theory]
    [InlineData(0, nameof(TmanKillOutcome.Killed))]
    [InlineData(3, nameof(TmanKillOutcome.NotLive))]  // the run had already ended (tman printed "no matching live runs" and exited 0 before)
    [InlineData(1, nameof(TmanKillOutcome.Failed))]   // part of its tree survived
    [InlineData(127, nameof(TmanKillOutcome.Failed))] // a flag this tman does not know
    public void AKillsExit_SaysWhetherItKilled_FoundNothing_OrFailed(int exit, string expected)
    {
        Assert.Equal(expected, TmanExec.KillOutcome(exit).ToString());
    }

    [Fact]
    public void SshTransport_BatchMode_NeverWritesKnownHosts_TargetAfterDoubleDash()
    {
        var (file, args) = new SshTmanTransport("box", "box").CommandFor(["ls", "--json"]);
        Assert.Equal(TmanExec.SshClient, file);
        Assert.Contains("BatchMode=yes", args);
        Assert.Contains("StrictHostKeyChecking=yes", args);
        Assert.Contains("UpdateHostKeys=no", args);
        Assert.DoesNotContain(args, a => a.Contains("accept-new", StringComparison.Ordinal));
        var dd = args.ToList().IndexOf("--");
        Assert.Equal(new[] { "box", "tman ls --json" }, args.Skip(dd + 1));
        Assert.Throws<ArgumentException>(() => new SshTmanTransport("x", "-oProxyCommand=evil"));
        Assert.Throws<ArgumentException>(() => new SshTmanTransport("box", "box").CommandFor(["kill", "$(id)"]));
    }

    [Theory]
    [InlineData(127, "", true)]
    [InlineData(9009, "", true)]
    [InlineData(1, "'tman' is not recognized as an internal or external command,", true)]
    [InlineData(1, "CommandNotFoundException", true)]
    [InlineData(1, "sh: 1: tman: not found", true)]
    [InlineData(1, "tman: no such queue", false)]
    [InlineData(0, "", false)]
    public void NoTman_IsRecognisedInShCmdAndPowerShell(int exit, string stderr, bool expected) =>
        Assert.Equal(expected, TmanExec.SaysNoTman(exit, stderr));

    // ---- polling ------------------------------------------------------------------------------------

    private sealed class FakeTransport(string machine, bool viaSsh) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh { get; } = viaSsh;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    [Fact]
    public async Task AnSshMachineThatTimesOut_IsStaleForAWhile_ThenUnreachable_AndNoTmanIsItsOwnState()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
        var answer = new TmanResult(0, OldQueue, "", false, false);
        using var poller = new FleetMachinePoller(new FakeTransport("box", viaSsh: true), TimeSpan.FromSeconds(15), time)
        {
            Run = (_, args, _, _) => Task.FromResult(args[0] == "queue" ? answer : args[0] == "ls" ? new TmanResult(0, "{\"runs\":[]}", "", false, false) : new TmanResult(0, "", "", false, false)),
        };
        Assert.Equal("ok", (await poller.PollOnceAsync(CancellationToken.None)).State);

        answer = new TmanResult(-1, "", "", TimedOut: true, StartFailed: false);
        time.Advance(TimeSpan.FromSeconds(15));
        var stale = await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal("stale", stale.State);
        Assert.NotNull(stale.Queue);

        time.Advance(TimeSpan.FromMinutes(2));
        var gone = await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(("unreachable", (string?)"did not answer in time"), (gone.State, gone.Error));

        answer = new TmanResult(255, "", "ssh: connect to host box port 22: Connection refused", false, false);
        Assert.Equal("unreachable", (await poller.PollOnceAsync(CancellationToken.None)).State);

        answer = new TmanResult(127, "", "bash: tman: command not found", false, false);
        var none = await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal("no-tman", none.State);
        Assert.False(none.Caps.HasTman);
    }

    [Fact]
    public void AnSshFailure_IsReportedByItsLastLines_NotTheConfigNoiseBeforeThem()
    {
        var stderr = "The system cannot find the path specified.\r\n"
            + "No ED25519 host key is known for basebox-win and you have requested strict checking.\r\n"
            + "Host key verification failed.\r\n";
        var error = FleetMachinePoller.ErrorText(stderr);
        Assert.Contains("No ED25519 host key is known for basebox-win", error);
        Assert.EndsWith("Host key verification failed.", error);
        Assert.Null(FleetMachinePoller.ErrorText("\r\n"));
        Assert.True(FleetMachinePoller.ErrorText(new string('x', 5000))!.Length <= 301);
    }

    // ---- the snapshot -------------------------------------------------------------------------------

    [Fact]
    public void Snapshot_ARunInTwoQueues_IsBookedAtItsOwnQueuesBooking_NotItsSlot()
    {
        // runner-a, 2026-12-16: `--also-queue five-pg` lists five's test-run in default (3.7 cores / 8 GB) and in five-pg
        // (a slot, 0 / 0). The queue listed last won, and the over-use check read "booked 0 cores/0M" for every one.
        var specs = FleetInventory.Parse(Fixture("fleet-machines.kdl"), "x", "linux", isMe: a => a == "basehub").Machines;
        var hub = specs.Single(m => m.Name == "basehub");
        const string entry = "\"id\":\"tr1\",\"name\":\"test-run\",\"command\":\"/usr/bin/sh\",\"pid\":200,\"runnerPid\":150,\"state\":\"running\"";
        var report = TmanJson.ParseQueue("{\"schema\":2,\"host\":{\"cores\":32,\"memMb\":26298},\"queues\":["
            + "{\"name\":\"default\",\"budget\":{\"cores\":31,\"memMb\":26298},\"admitted\":[{" + entry + ",\"cores\":3.7,\"memMb\":8192,\"slots\":0}]},"
            + "{\"name\":\"five-pg\",\"budget\":{\"cores\":31,\"memMb\":27172,\"slots\":2},\"admitted\":[{" + entry + ",\"cores\":0,\"memMb\":0,\"slots\":1}]}]}")!;
        var ls = TmanJson.ParseLs("{\"schema\":1,\"runs\":[{" + entry + ",\"queue\":\"default\",\"admittedCores\":3.7,\"admittedMemMb\":8192,\"currentCores\":9}]}")!;
        var now = DateTimeOffset.Parse("2026-12-16T12:00:00Z");
        var machines = specs.Select(s => (s, s == hub
            ? new MachinePoll("ok", null, now, report, ls, TmanCaps.From(report, true, true))
            : new MachinePoll("unreachable", null, now, null, null, TmanCaps.Unknown))).ToList();
        var snap = FleetAggregator.Build(new FleetFacts("inst", now, "basehub", machines, [], [], [], [], new Dictionary<string, string>()), 1);

        var run = Assert.Single(snap.Allocations, a => a.Id == "tr1");
        Assert.Equal(("default", 3.7, 8192L, 150), (run.Queue, run.Cores!.Value, run.MemMb!.Value, run.RunnerPid!.Value));

        // Without ls naming its queue, the larger booking of the two still wins.
        Assert.Equal(3.7, FleetAggregator.Booking(report.Queues[1].Entries[0], report.Queues[0].Entries[0]).Cores);
        Assert.Equal(3.7, FleetAggregator.Booking(report.Queues[0].Entries[0], report.Queues[1].Entries[0]).Cores);
    }

    [Fact]
    public void Snapshot_MergesTmanAndOurHolds_GroupsHosts_AndBuildsTheAgentTree()
    {
        var specs = FleetInventory.Parse(Fixture("fleet-machines.kdl"), "x", "linux", isMe: a => a == "basehub").Machines;
        var hub = specs.Single(m => m.Name == "basehub");
        var report = TmanJson.ParseQueue(NewQueue)!;
        var caps = TmanCaps.From(report, true, true);
        var now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
        var machines = specs.Select(s => (s, s == hub
            ? new MachinePoll("ok", null, now, report, [], caps)
            : new MachinePoll("unreachable", "did not answer in time", now, null, null, TmanCaps.Unknown))).ToList();

        var hold = new FleetHold
        {
            Id = "fa-abc",
            Spec = new ReserveSpec("basehub", "agents", "subagent", Slots: 1, Holder: new FleetHolder(FleetHolder.LocalHost, "p-lead", "lead"),
                AgentSession: "s-1", AgentLabel: "Explore"),
            QueuedAt = now,
            State = "held",
            TmanId = "h1",
            BookedQueue = "agents",
            BookedSlots = 1,
        };
        var agents = new List<FleetAgentFact>
        {
            new("p-lead", "lead", "claude", "working", null, null, "s-1"),
            new("p-mate", "mate", "codex", "ready", "p-lead", null, null),
        };
        var snap = FleetAggregator.Build(new FleetFacts("inst", now, "basehub", machines, [], [], [hold], agents,
            new Dictionary<string, string>()), 3);

        Assert.Equal(3L, snap.Rev);
        Assert.Equal(now.ToUnixTimeMilliseconds(), snap.At);
        // Our hold appears once, as ours, not again as tman's h1; tman's waiting run keeps only its program name.
        var ours = Assert.Single(snap.Allocations, a => a.Id == "fa-abc");
        Assert.Equal(("beagleterm", "held", (string?)"h1"), (ours.Source, ours.State, ours.TmanId));
        Assert.Contains("unreserve", ours.Actions!);
        Assert.DoesNotContain(snap.Allocations, a => a.Id == "h1");
        var run = Assert.Single(snap.Allocations, a => a.Id == "r2");
        Assert.Equal("dotnet", run.Program);
        Assert.DoesNotContain(snap.Allocations, a => (a.Program ?? "").Contains("SECRET", StringComparison.Ordinal));

        var hubWire = snap.Machines.Single(m => m.Name == "basehub");
        Assert.Equal(("basehub", 16.0, (int?)4), (hubWire.Host, hubWire.Capacity!.Cores, hubWire.AgentSlots));
        Assert.Equal(6144L, hubWire.UserReserve!.MemMb);
        Assert.Equal("unreachable", snap.Machines.Single(m => m.Name == "buildhost3").State);
        var ab = snap.Hosts.Single(h => h.Name == "basebox");
        Assert.Equal(new[] { "basebox", "basebox-win" }, ab.Surfaces.Order());

        var lead = snap.Agents.Single(a => a.ProcessId == "p-lead");
        var mate = snap.Agents.Single(a => a.ProcessId == "p-mate");
        Assert.Equal(lead.Id, mate.ParentId);
        var sub = snap.Agents.Single(a => a.Id == "sub/fa-abc");
        Assert.Equal(lead.Id, sub.ParentId);
        Assert.Contains(sub.Id, lead.ChildIds);
    }

    [Fact]
    public void HoldArgs_DegradeToWhatThatTmanSupports()
    {
        var spec = new ReserveSpec("box", "agents", "agent", AgentLabel: "my agent!", Parent: "p-1");
        var slotsCaps = new TmanCaps("ok", new HashSet<string> { "agents" }, new HashSet<string> { "agents" }, HoldJson: true, Watch: false, HoldWait: true);
        var a = FleetHolds.HoldArgs(spec, "fa-1", slotsCaps, ownerPid: 42);
        Assert.Equal(new[] { "hold", "--queue", "agents", "--slots", "1" }, a.Take(5));
        Assert.Contains("--wait", a);
        Assert.Contains("agent=my-agent", a);
        Assert.Contains("bthold=fa-1", a);
        Assert.Contains("owner=beagleterm", a);

        // An older tman: no agents queue, no slots, no --json: a cores/mem cost in the default queue.
        var old = FleetHolds.HoldArgs(spec, "fa-1", new TmanCaps("ok", new HashSet<string> { "default" }, new HashSet<string>(), false, false), ownerPid: 42);
        Assert.DoesNotContain("--queue", old);
        Assert.DoesNotContain("--slots", old);
        Assert.DoesNotContain("--json", old);
        Assert.DoesNotContain("--wait", old);
        Assert.Equal("0.5", old[old.IndexOf("--cores") + 1]);
        // Remote: no --pid (the pid is this host's), so no --wait either.
        Assert.DoesNotContain("--wait", FleetHolds.HoldArgs(spec, "fa-1", slotsCaps, ownerPid: null));
    }

    [Fact]
    public void Kinds_AreInferredFromTheProgram()
    {
        Assert.Equal("test", FleetKinds.Infer("dotnet", ["test"]));
        Assert.Equal("build", FleetKinds.Infer("cargo", ["build"]));
        Assert.Contains("subagent", FleetKinds.All);
    }
}
