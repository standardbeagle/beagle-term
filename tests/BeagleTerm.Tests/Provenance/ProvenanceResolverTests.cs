using BeagleTerm.SessionServer.Provenance;
using Xunit;

namespace BeagleTerm.Tests.Provenance;

/// <summary>
/// The one rule for where a process came from (<see cref="ProvenanceResolver"/>), each method on its own, against a
/// fake world: labels, inherited environment, the ssh socket (one hop and two), and the unknowns.
/// </summary>
public class ProvenanceResolverTests
{
    private static ProcStep Step(int pid, int ppid, string comm, params (string K, string V)[] env) =>
        new(pid, ppid, comm, env.ToDictionary(e => e.K, e => e.V));

    private sealed class World : IProvenanceWorld
    {
        public Dictionary<string, IReadOnlyList<IReadOnlyList<ProcStep>>> Chains { get; } = new();
        public Dictionary<string, TerminalInfo> Terminals { get; } = new();
        public Dictionary<int, SocketAnswer> Sockets { get; } = new();
        public List<string> Asked { get; } = [];

        public Task<IReadOnlyList<IReadOnlyList<ProcStep>>?> ReadChainAsync(string host, IReadOnlyList<int> pids, CancellationToken ct)
        {
            Asked.Add($"read {host} {string.Join(',', pids)}");
            return Task.FromResult(Chains.TryGetValue(host, out var c) ? c : null);
        }

        public Task<TerminalInfo?> DescribeAsync(string? host, string processId, CancellationToken ct)
        {
            Asked.Add($"describe {host} {processId}");
            return Task.FromResult(Terminals.TryGetValue(processId, out var t) ? t : null);
        }

        public Task<SocketAnswer?> BySocketAsync(SocketOwner.SshEnd end, CancellationToken ct)
        {
            Asked.Add($"socket {end}");
            return Task.FromResult(Sockets.TryGetValue(end.ClientPort, out var a) ? a : null);
        }
    }

    private static readonly TerminalInfo StoryClaude =
        new("basehub", "p6", "%6", "claude", "claude", "github.com/x/story", "story", "d1", "Story", "hub");

    [Fact]
    public async Task Label_Origin_NamesTheTerminal_WithoutReadingTheHost()
    {
        var w = new World { Terminals = { ["p6"] = StoryClaude } };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [100], new Dictionary<string, string> { ["origin"] = "basehub/p6" }, default);

        Assert.Equal(ProvenanceAnswer.Label, a.Method);
        Assert.Equal("%6", a.Terminal!.PaneAddress);
        Assert.DoesNotContain(w.Asked, s => s.StartsWith("read", StringComparison.Ordinal));
        Assert.Contains("describe basehub p6", w.Asked);
    }

    [Fact]
    public async Task Label_Btproc_IsFleetRunsOwnLabel()
    {
        var w = new World { Terminals = { ["p6"] = StoryClaude } };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [], new Dictionary<string, string> { ["btproc"] = "p6", ["agent"] = "w1" }, default);
        Assert.Equal(ProvenanceAnswer.Label, a.Method);
        Assert.Equal("story", a.Terminal!.ProjectName);
    }

    [Fact]
    public async Task Label_ForAGoneTerminal_StillSaysWhichOne()
    {
        var a = await ProvenanceResolver.ResolveAsync(new World(), "buildhost3", [], new Dictionary<string, string> { ["origin"] = "hub/p9" }, default);
        Assert.Equal(ProvenanceAnswer.Label, a.Method);
        Assert.Null(a.Terminal);
        Assert.Equal("p9", a.ProcessId);
        Assert.Equal("hub", a.OriginHost);
        Assert.Contains("no longer running", a.Note);
    }

    [Fact]
    public async Task Ancestry_BeagleOrigin_InTheProcessEnvironment()
    {
        var w = new World
        {
            Chains = { ["buildhost3"] = [[Step(100, 50, "make", ("BEAGLE_ORIGIN", "buildhost3/p2")), Step(50, 1, "bash")]] },
            Terminals = { ["p2"] = StoryClaude with { ProcessId = "p2", Host = "buildhost3" } },
        };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [100], null, default);
        Assert.Equal(ProvenanceAnswer.Ancestry, a.Method);
        Assert.Equal("p2", a.Terminal!.ProcessId);
        Assert.Equal("env:BEAGLE_ORIGIN", a.Chain[0].Via);
    }

    [Fact]
    public async Task Ancestry_BareProcessId_IsTheRunHostsOwnTerminal()
    {
        var w = new World { Chains = { ["buildhost3"] = [[Step(100, 1, "dotnet", ("BEAGLE_PROCESS_ID", "p3"))]] } };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [100], null, default);
        Assert.Equal(ProvenanceAnswer.Ancestry, a.Method);
        Assert.Equal("p3", a.ProcessId);
        Assert.Contains("describe buildhost3 p3", w.Asked);
    }

    [Fact]
    public async Task Ancestry_OriginInInheritedTmanLabels()
    {
        var w = new World { Chains = { ["buildhost3"] = [[Step(100, 1, "dotnet", ("TMAN_LABELS", "task=T1,origin=hub/p4"))]] } };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [100], null, default);
        Assert.Equal(ProvenanceAnswer.Ancestry, a.Method);
        Assert.Equal("p4", a.ProcessId);
    }

    /// <summary>
    /// The bookworm-r4n case: <c>ssh buildhost3 'tman run …'</c> from the hub carries no environment, so the run has only
    /// sshd's <c>SSH_CLIENT</c>/<c>SSH_CONNECTION</c>; the hub's daemon finds its ssh client by that source port.
    /// </summary>
    [Fact]
    public async Task SshSocket_TheRunsSshConnection_LeadsToTheClientsTerminal()
    {
        var w = new World
        {
            Chains = { ["buildhost3"] = [[Step(500, 499, "bash",
                ("SSH_CLIENT", "100.64.0.12 41522 22"), ("SSH_CONNECTION", "100.64.0.12 41522 100.64.0.21 22"))]] },
            Sockets = { [41522] = new SocketAnswer("basehub", 777, StoryClaude, [Step(777, 2636244, "ssh")], "hub") },
        };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [500], null, default);

        Assert.Equal(ProvenanceAnswer.SshSocket, a.Method);
        Assert.Equal("story", a.Terminal!.ProjectName);
        Assert.Equal("%6", a.Terminal.PaneAddress);
        Assert.Contains("socket 100.64.0.12:41522 -> 100.64.0.21:22", w.Asked);
        Assert.Equal(["env:SSH_CLIENT", "ssh-socket"], a.Chain.Select(c => c.Via));
        Assert.Equal("ssh", a.Chain[1].Comm);
    }

    [Fact]
    public async Task SshSocket_SshInsideSsh_FollowsEachHop()
    {
        // buildhost3 <- ssh from jump (no terminal there; jump itself was reached by ssh from the hub) <- hub's claude.
        var w = new World
        {
            Chains = { ["buildhost3"] = [[Step(500, 1, "bash", ("SSH_CLIENT", "10.0.0.2 40001 22"))]] },
            Sockets =
            {
                [40001] = new SocketAnswer("jump", 60, null, [Step(60, 59, "ssh", ("SSH_CLIENT", "10.0.0.1 40002 22")), Step(59, 1, "bash")]),
                [40002] = new SocketAnswer("basehub", 777, StoryClaude, [Step(777, 1, "ssh")], "hub"),
            },
        };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [500], null, default);
        Assert.Equal(ProvenanceAnswer.SshSocket, a.Method);
        Assert.Equal("p6", a.Terminal!.ProcessId);
        Assert.Equal(["buildhost3", "jump", "jump", "basehub"], a.Chain.Select(c => c.Host));
    }

    [Fact]
    public async Task SshSocket_ALoop_StopsAfterMaxHops()
    {
        var w = new World { Chains = { ["a"] = [[Step(1, 0, "x", ("SSH_CLIENT", "10.0.0.9 40000 22"))]] } };
        w.Sockets[40000] = new SocketAnswer("a", 2, null, [Step(2, 0, "ssh", ("SSH_CLIENT", "10.0.0.9 40000 22"))]);
        var a = await ProvenanceResolver.ResolveAsync(w, "a", [1], null, default);
        Assert.Equal(ProvenanceAnswer.Unknown, a.Method);
        Assert.Contains("ssh hops", a.Note);
    }

    [Fact]
    public async Task SshSocket_NobodyOwnsTheConnection_IsUnknown()
    {
        var w = new World { Chains = { ["buildhost3"] = [[Step(500, 1, "bash", ("SSH_CLIENT", "100.64.0.12 41522 22"))]] } };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [500], null, default);
        Assert.Equal(ProvenanceAnswer.Unknown, a.Method);
        Assert.Contains("no BeagleTerm host owns", a.Note);
    }

    [Fact]
    public async Task TheNearestEnvironmentDecides_AnAncestorsIsOlder()
    {
        // The run arrived by ssh; ITS parent (sshd's side, inherited from a daemon launch) carries a process id. The
        // nearest readable environment is the run's own, so the ssh hop is followed, not the stale id.
        var w = new World
        {
            Chains = { ["buildhost3"] = [[Step(500, 400, "bash", ("SSH_CLIENT", "10.0.0.1 40002 22")), Step(400, 1, "x", ("BEAGLE_PROCESS_ID", "stale"))]] },
            Sockets = { [40002] = new SocketAnswer("hub", 777, StoryClaude, []) },
        };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [500], null, default);
        Assert.Equal(ProvenanceAnswer.SshSocket, a.Method);
    }

    [Fact]
    public async Task Unknown_WhenNothingCanBeRead()
    {
        Assert.Equal(ProvenanceAnswer.Unknown, (await ProvenanceResolver.ResolveAsync(new World(), "nowhere", [1], null, default)).Method);
        var gone = await ProvenanceResolver.ResolveAsync(new World { Chains = { ["h"] = [] } }, "h", [1], null, default);
        Assert.Contains("gone", gone.Note);
        var hidden = await ProvenanceResolver.ResolveAsync(new World { Chains = { ["h"] = [[Step(1, 0, "root-owned")]] } }, "h", [1], null, default);
        Assert.Contains("cannot be read", hidden.Note);
        var bare = await ProvenanceResolver.ResolveAsync(new World { Chains = { ["h"] = [[Step(1, 0, "cron", ("TMAN_LABELS", "task=x"))]] } }, "h", [1], null, default);
        Assert.Equal(ProvenanceAnswer.Unknown, bare.Method);
        Assert.Equal("env:none", bare.Chain[^1].Via);
    }

    [Fact]
    public async Task TheRunnersEnvironment_CountsWhenTheRunHasNone()
    {
        // A queued run has no process yet (pid 0): its runner's environment is the starter's.
        var w = new World { Chains = { ["buildhost3"] = [[], [Step(432265, 1, "tman", ("BEAGLE_ORIGIN", "hub/p6"))]] }, Terminals = { ["p6"] = StoryClaude } };
        var a = await ProvenanceResolver.ResolveAsync(w, "buildhost3", [0, 432265], null, default);
        Assert.Equal(ProvenanceAnswer.Ancestry, a.Method);
    }

    [Fact]
    public void TheWireAnswer_ReadsBackAsItWasSent()
    {
        var sent = new ProvenanceAnswer(ProvenanceAnswer.SshSocket, StoryClaude,
            [new ProvenanceHop("buildhost3", 500, "bash", "env:SSH_CLIENT", "x"), new ProvenanceHop("basehub", 777, "ssh", "ssh-socket")]);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(ProvenanceRpcHandler.Wire(sent), ProvenanceRpcHandler.Json);
        var back = ProvenanceRpcHandler.ReadAnswer(json);
        Assert.Equal(sent.Method, back.Method);
        Assert.Equal(StoryClaude with { HostKey = "hub" }, back.Terminal);
        Assert.Equal(sent.Chain, back.Chain);
    }
}
