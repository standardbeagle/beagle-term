using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Provenance;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet's half of provenance: a tman run id names a run (pid, runner pid, labels from the last poll), the probe
/// runs over the machine's own transport, and the snapshot marks every run with where it came from.
/// </summary>
public sealed class FleetProvenanceTests
{
    private const string Ls = """
        {"schema":1,"runs":[
          {"id":"8fa04d6258edba86","name":"bookworm-r4n","state":"running","pid":4321,"runnerPid":4300,"queue":"default",
           "admittedCores":1,"admittedMemMb":1024,"labels":{}},
          {"id":"8fa04d00aaaaaaaa","name":"other","state":"running","pid":5555,"runnerPid":5500,"queue":"default",
           "labels":{"origin":"hub/p6","repo":"x"}}
        ]}
        """;

    private static async Task<FleetAllocations> NewAllocations()
    {
        var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new LocalTmanTransport(s.Name), startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        poller.Run = (_, args, _, _) => Task.FromResult(args[0] switch
        {
            "queue" => new TmanResult(0, """{"schema":2,"host":{"cores":8,"memMb":16384},"queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}""", "", false, false),
            "ls" => new TmanResult(0, Ls, "", false, false),
            _ => new TmanResult(0, "", "", false, false),
        });
        await poller.PollOnceAsync(CancellationToken.None);
        return alloc;
    }

    [Fact]
    public async Task ARunId_NamesItsPidsAndLabels_AndAUniquePrefixWill_ButAnAmbiguousOneWillNot()
    {
        using var alloc = await NewAllocations();
        var source = new FleetProvenanceSource(alloc);

        var run = source.FindRun("testbox", "8fa04d6258edba86")!;
        Assert.Equal("testbox", run.Host);
        Assert.Equal([4321, 4300], run.Pids);
        Assert.Equal("hub/p6", source.FindRun(null, "8fa04d00aa")!.Labels["origin"]);
        Assert.Null(source.FindRun(null, "8fa04d"));          // two runs start so
        Assert.Null(source.FindRun("elsewhere", "8fa04d6258edba86"));
        Assert.Null(source.FindRun(null, "a;rm -rf"));        // not a plain word: never looked up
    }

    [Fact]
    public async Task TheProbe_RunsOverTheMachinesOwnTransport_WithTheScriptOnStdin()
    {
        using var alloc = await NewAllocations();
        string? file = null, stdin = null;
        IReadOnlyList<string>? args = null;
        var source = new FleetProvenanceSource(alloc)
        {
            Run = (f, a, s, _) => { (file, args, stdin) = (f, a, s); return Task.FromResult<string?>("B 4321\nP 4321 1 bash\nE SSH_CLIENT=10.0.0.1 40002 22\n"); },
        };
        Assert.True(source.Reads("testbox"));
        Assert.False(source.Reads("nowhere"));
        var chains = await source.ReadChainAsync("testbox", [4321, 4300], CancellationToken.None);

        if (OperatingSystem.IsWindows()) { Assert.Null(chains); return; } // this host has no sh
        Assert.Equal("sh", file);
        Assert.Equal(["-s", "--", "4321", "4300"], args);
        Assert.Equal(ProcChain.Script, stdin);
        Assert.Equal("10.0.0.1 40002 22", chains![0][0].Get("SSH_CLIENT"));
    }

    [Fact]
    public void AnSshMachine_RunsShAsOneBareLine()
    {
        var t = new SshTmanTransport("build3", "build3");
        var cmd = ((ITmanTransport)t).ShellFor(["-s", "--", "4321"])!.Value;
        Assert.Equal("sh -s -- 4321", cmd.Args[^1]);
        Assert.Equal("build3", cmd.Args[^2]);
        Assert.Null(((ITmanTransport)t).ShellFor(["-s", "$(evil)"]));
    }

    [Fact]
    public async Task TheSnapshot_MarksEachRun_OnceTraced_AndAHoldByItsHolder()
    {
        using var alloc = await NewAllocations();
        var traced = new List<string>();
        var origins = new FleetOrigins((machine, id, _) =>
        {
            lock (traced) traced.Add(machine + "/" + id);
            var t = new TerminalInfo("beagle-inspiron", "p6", "%6", "claude", "claude", "k", "story", null, null, "hub");
            return Task.FromResult<ProvenanceAnswer?>(id.StartsWith("8fa04d62", StringComparison.Ordinal)
                ? new ProvenanceAnswer(ProvenanceAnswer.SshSocket, t, [])
                : new ProvenanceAnswer(ProvenanceAnswer.Unknown, null, [], "nothing"));
        }, () => { });

        var snap = alloc.Build(0).Snapshot;
        var hold = new FleetAllocationWire("h1", "testbox", "agents", "agent", "held", "claude", "claude", [], null, null, null,
            new FleetOwnerWire("hub", "p9", "claude"), 1, 1024, 1, null, null, null, null, null, true, false, false, "beagleterm");
        snap = snap with { Allocations = [.. snap.Allocations, hold] };

        origins.Annotate(snap); // starts the traces
        await origins.Idle.WaitAsync(TestTimeouts.Hang);
        var marked = origins.Annotate(snap).Allocations.ToDictionary(a => a.Id);

        Assert.Equal(new FleetOriginWire("ssh-socket", "beagle-inspiron", "p6", "%6", "claude", "story", "claude", "hub"), marked["8fa04d6258edba86"].Origin);
        Assert.Equal("unknown", marked["8fa04d00aaaaaaaa"].Origin!.Method);
        Assert.Equal(new FleetOriginWire("label", "hub", "p9", Name: "claude"), marked["h1"].Origin);
        // Traced once each: a known answer is kept, an unknown one waits for the retry interval.
        origins.Annotate(snap);
        await origins.Idle.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, traced.Count);
    }
}
