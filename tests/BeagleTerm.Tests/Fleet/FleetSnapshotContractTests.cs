using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The snapshot's wire shape is a contract with the Fleet panel, which was written against fixtures
/// before the daemon existed. This pins the daemon's half: the facts below — a physical host with a
/// Windows surface and its WSL distro, a runner that did not answer, an E2E box with a lease, a full
/// slots queue with the spawn gate's hold second in line, a window reservation, an agent terminal —
/// are serialised exactly as the wire does it and compared with <c>tests/fixtures/fleet-snapshot.v1.json</c>.
/// The frontend's <c>fleet-contract.test.ts</c> renders the SAME file through the store and the panel,
/// so a field renamed or reshaped on either side fails a test.
/// </summary>
public sealed class FleetSnapshotContractTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static string FixturePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "fixtures"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "tests", "fixtures", "fleet-snapshot.v1.json");
    }

    // tman's own shape (tman docs/json.md, schema 1): `budget` is the EFFECTIVE budget, `declaredBudget`
    // the config's; slots are null where a queue has no count budget; a command line is reduced to its
    // program name at ingestion (the token below must never reach the wire).
    private const string HubQueue = """
        {"schema":1,"host":{"cores":16,"memMb":32768,"userReserve":{"cores":2,"memMb":4096}},
         "queues":[
          {"name":"agents","budget":{"cores":16,"memMb":32768,"slots":1},"declaredBudget":{"cores":16,"memMb":32768,"slots":1},
           "booked":{"cores":0,"memMb":0,"slots":1},"free":{"cores":14,"memMb":28672,"slots":0},
           "unattributed":{"cores":1,"memMb":2048},"exclusiveHeld":false,"admittedCount":1,"waitingCount":2,
           "admitted":[{"id":"h-lead","state":"admitted","hold":true,"slots":1,"labels":{"kind":"agent","agent":"lead"},
                        "queuedAt":"2026-12-01T09:00:00Z","admittedAt":"2026-12-01T09:00:01Z","agentSession":"s-lead"}],
           "waiting":[{"id":"h-other","state":"queued","hold":true,"slots":1,"position":1,"labels":{"kind":"agent","agent":"other"},
                       "queuedAt":"2026-12-01T09:58:00Z"},
                      {"id":"h-gate","state":"queued","hold":true,"slots":1,"position":2,
                       "labels":{"kind":"agent","agent":"claude","owner":"beagleterm","bthold":"fa-gate000001"},"queuedAt":"2026-12-01T09:59:30Z"}]},
          {"name":"default","budget":{"cores":13,"memMb":26624,"slots":null},"declaredBudget":{"cores":16,"memMb":32768,"slots":null},
           "booked":{"cores":4,"memMb":4096,"slots":0},"free":{"cores":9,"memMb":22528,"slots":null},
           "unattributed":{"cores":1,"memMb":2048},"exclusiveHeld":false,"admittedCount":2,"waitingCount":0,
           "admitted":[{"id":"r-test","state":"running","command":"dotnet test --token=SECRET","cores":2,"memMb":2048,"peakCores":1.5,"peakMemMb":1800,
                        "labels":{"kind":"test","agent":"fleet-int"},"agentSession":"s-lead",
                        "queuedAt":"2026-12-01T09:55:00Z","admittedAt":"2026-12-01T09:55:00Z"},
                       {"id":"h-win","state":"admitted","hold":true,"cores":2,"memMb":2048,
                        "labels":{"kind":"build","owner":"beagleterm","bthold":"fa-win000001"}}]}]}
        """;

    private const string BoxQueue = """
        {"schema":1,"host":{"cores":8,"memMb":16384},
         "queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}
        """;

    internal static FleetSnapshotWire Build()
    {
        var hub = new FleetMachineSpec("e2e-hub", "local", null, null, "hub", null, null, "desk", "windows", "native", null, AgentSlots: 1);
        var wsl = new FleetMachineSpec("desk-wsl", "ssh", "desk-wsl", null, "dev", null, null, "desk", "linux", "wsl", null);
        var runner = new FleetMachineSpec("buildhost3", "ssh", "buildhost3", null, "runner", "cpu", null, "buildhost3", "linux", "native", null);
        var box = new FleetMachineSpec("basebox-win", "ssh", "basebox-win", null, "e2e", null, "win-e2e", "basebox", "windows", "native",
            new FleetReserve(2, 4096, null, null));

        var hubReport = TmanJson.ParseQueue(HubQueue)!;
        var boxReport = TmanJson.ParseQueue(BoxQueue)!;
        var machines = new List<(FleetMachineSpec, MachinePoll)>
        {
            // The hub's home drive is nearly full: a volume at `error` and the disk alert. The others' disks are unknown.
            (hub, new MachinePoll("ok", null, Now.AddSeconds(-2), hubReport, [], TmanCaps.From(hubReport, false, false), new FleetDiskReading("C:\\", 488000, 3000))),
            (wsl, new MachinePoll("no-tman", "tman is not installed there", Now.AddSeconds(-2), null, null, TmanCaps.NoTman)),
            (runner, new MachinePoll("unreachable", "did not answer in time", Now.AddMinutes(-1), null, null, TmanCaps.Unknown)),
            (box, new MachinePoll("ok", null, Now.AddSeconds(-5), boxReport, [], TmanCaps.From(boxReport, false, false))),
        };

        var lease = new FleetLeaseView("lease-1", new FleetHolder(FleetHolder.LocalHost, "p-lead", "lead"), "basebox-win", "e2e abc12345", "held",
            "basebox-win", "win-e2e", Now.AddMinutes(-10), Now.AddMinutes(-10).AddSeconds(1), Now.AddMinutes(20), null);

        // The spawn gate's slot for a `claude` terminal, second in line; and a reservation the window made.
        var gate = new FleetHold
        {
            Id = "fa-gate000001",
            Spec = new ReserveSpec("e2e-hub", "agents", "agent", Slots: 1, Reason: "agent terminal", Program: "claude", AgentLabel: "claude", Parent: "p-lead"),
            QueuedAt = Now.AddSeconds(-30),
            State = "waiting",
            TmanId = "h-gate",
            Position = 2,
            BookedQueue = "agents",
            BookedSlots = 1,
        };
        var window = new FleetHold
        {
            Id = "fa-win000001",
            Spec = new ReserveSpec("e2e-hub", "default", "build", Cores: 2, MemMb: 2048, Reason: "keep for my build",
                Holder: FleetRpcHandler.WindowHolder("client-1"), AgentLabel: "user"),
            QueuedAt = Now.AddMinutes(-10),
            State = "held",
            AdmittedAt = Now.AddMinutes(-10).AddSeconds(1),
            TmanId = "h-win",
            BookedQueue = "default",
            BookedCores = 2,
            BookedMemMb = 2048,
        };
        var agents = new List<FleetAgentFact> { new("p-lead", "lead", "claude", "working", null, null, "s-lead") };

        // Recent use (the dock's sparklines): the hub polled three minutes ago and now, with nothing
        // between (a gap); the E2E box once, its Windows tman measuring nothing but bookings.
        var usage = new FleetUsageHistory();
        usage.Record("e2e-hub", machines[0].Item2 with { PolledAt = Now.AddMinutes(-3) });
        foreach (var (spec, poll) in machines) usage.Record(spec.Name, poll);

        return FleetAggregator.Build(new FleetFacts("inst-contract", Now, "e2e-hub", machines, [lease],
            [new FleetResource("basebox-win", "win-e2e")], [gate, window], agents, new Dictionary<string, string>(),
            Usage: usage), 12);
    }

    [Fact]
    public void TheSnapshotOnTheWire_IsTheFixtureThePanelRenders()
    {
        var actual = JsonNode.Parse(JsonRpcProtocol.SerializeValue(Build()))!;
        var expected = JsonNode.Parse(File.ReadAllText(FixturePath()))!.AsObject();
        expected.Remove("$comment");
        Assert.True(JsonNode.DeepEquals(expected, actual),
            "The daemon's FleetSnapshot no longer matches tests/fixtures/fleet-snapshot.v1.json, which the Fleet panel's "
            + "fleet-contract.test.ts renders. Decide which side is wrong before updating the file. The daemon wrote:\n"
            + actual.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public void ACommandLine_NeverReachesTheWire()
    {
        Assert.DoesNotContain("SECRET", JsonRpcProtocol.SerializeValue(Build()), StringComparison.Ordinal);
    }
}
