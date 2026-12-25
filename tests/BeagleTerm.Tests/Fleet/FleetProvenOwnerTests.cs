using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetQueueControlTests;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Whose a run is when an agent started it through an operation (<c>op start</c>), against a real session server: real processes, started
/// over its wire with the starting terminal's token, and its own record of who started which. The fleet beside it is the daemon's own
/// parts over a fake tman and a test clock. The run is labelled with the operation, as fleet-run labels it; the agent's terminal is
/// known to be over it only because the daemon recorded that.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class FleetProvenOwnerTests : IAsyncLifetime
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);
    private readonly Daemon _daemon = Daemon.CreateIsolatedForTests();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentQueue<string> _killed = new();
    private DaemonWireClient _client = null!;
    private string _manager = "";
    private FleetAllocations _alloc = null!;
    private FleetOveruse _check = null!;
    private FleetRpcHandler _fleet = null!;
    private string _runLabels = "{}";
    private string _runSession = "null";
    private double _cpu;

    public async Task InitializeAsync()
    {
        await _daemon.StartAsync();
        _client = await DaemonWireClient.ConnectAsync(_daemon);
        _manager = LiveUpgradeTests.Result(await _client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
            .GetProperty("sessionManagerId").GetString()!;

        var processes = _daemon.ProcessHandlerForTests;
        _alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new NotedTman(s.Name, _killed), time: _time, startPolling: false, localName: "testbox");
        _alloc.Poller(_alloc.LocalMachine)!.Run = (_, args, _, _) => Task.FromResult(new TmanResult(0, args[0] switch
        {
            "queue" => $$"""
                {"schema":1,"host":{"cores":12,"memMb":32768},"queues":[{"name":"default","budget":{"cores":12,"memMb":32768},"booked":{"cores":2,"memMb":2048},
                  "free":{"cores":10,"memMb":30720},"waiting":[],"admitted":[{"id":"r1","state":"running","command":"dotnet test","cores":2,"memMb":2048,
                  "currentCores":7,"cpuSeconds":{{_cpu.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"currentMemMb":1024,"agentSession":{{_runSession}},"labels":{{_runLabels}}}]}]}
                """,
            "ls" => "{\"runs\":[],\"holds\":[]}",
            _ => "{}",
        }, "", false, false));
        _check = new FleetOveruse(new FleetOveruseHost(_alloc, processes, _daemon.HandlerForTests<MessageRpcHandler>(),
            _daemon.HandlerForTests<SurfaceRpcHandler>().Store, bus: null), _time, startTimer: false);
        _alloc.UseOveruse(_check);
        // Everything the rule reads of the terminals is what the daemon gave its own fleet handler.
        _fleet = new FleetRpcHandler(new FleetLeaseTable(), null, new DesktopChangeFeed(), pid => processes.TryGetLiveProcess(pid, out _),
            processes.NameOf, _time, _alloc)
        {
            StartersOf = _daemon.HandlerForTests<FleetRpcHandler>().StartersOf,
        };
    }

    public async Task DisposeAsync()
    {
        _fleet.Dispose();
        _check.Dispose();
        _alloc.Dispose();
        await _client.DisposeAsync();
        await _daemon.DisposeAsync();
    }

    /// <summary>A process the daemon runs, started by the program that shows <paramref name="startedWith"/>, as <c>bctl op start</c> does.</summary>
    private async Task<(string Id, string Token)> StartAsync(string? startedWith = null, string? name = null)
    {
        var (command, args) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/q", "/k" }) : ("sh", new[] { "-c", "sleep 600" });
        var id = LiveUpgradeTests.Result(await _client.RequestAsync("process.spawn",
            new { sessionManagerId = _manager, command, args, usePty = true, cols = 80, rows = 24, name, callerToken = startedWith }), "process.spawn")
            .GetProperty("processId").GetString()!;
        return (id, ProcessTokens.Issue(id));
    }

    private static string By(string processId) => JsonSerializer.Serialize(new Dictionary<string, string> { ["btproc"] = processId, ["kind"] = "test" });

    /// <summary>r1, labelled so, runs at 7 cores on a booking of 2 until there is an incident.</summary>
    private async Task<string> IncidentAsync(string labels)
    {
        _runLabels = labels;
        for (var i = 0; i < 20 && _check.Episodes.Count == 0; i++)
        {
            _time.Advance(Poll);
            _cpu += 7 * Poll.TotalSeconds;
            await _alloc.Poller(_alloc.LocalMachine)!.PollOnceAsync(CancellationToken.None);
            await _check.TickAsync(CancellationToken.None);
        }
        return Assert.Single(_check.Episodes).Incident;
    }

    private Task<JsonElement> ReplyAsync(string incident, string? token, string action = "finishing") =>
        Call(_fleet, NewPeer(), "fleet.overuseReply", new { incident, action, callerToken = token });

    [Fact]
    public async Task ALanesTerminal_AnswersForTheRunItsOperationStarted_AndNoOtherTerminalDoes()
    {
        var lane = await StartAsync(name: "lane-a");
        var turn = await StartAsync(startedWith: lane.Token);
        var run = await StartAsync(startedWith: turn.Token);
        var other = await StartAsync(name: "lane-b");
        var othersRun = await StartAsync(startedWith: other.Token);
        var incident = await IncidentAsync(By(run.Id));

        // Only the run's own terminal or the user's window may answer.
        foreach (var stranger in new[] { other, othersRun })
        {
            var refused = await ReplyAsync(incident, stranger.Token);
            Assert.Equal("not-yours", Reason(refused));
            Assert.Contains("only it, or the user", refused.GetProperty("error").GetProperty("message").GetString());
        }
        Assert.Equal("no-identity", Reason(await ReplyAsync(incident, token: null)));
        Assert.Equal("no-identity", Reason(await Call(_fleet, NewPeer(), "fleet.overuseReply",
            new { incident, action = "finishing", onBehalfOf = new { host = "local", processId = lane.Id } })));
        Assert.Null(_check.Episodes[0].Reply);

        // The lane's terminal, two operations up; and the operation that waits for the run.
        Assert.Equal("replied", (await ReplyAsync(incident, lane.Token)).GetProperty("result").GetProperty("stage").GetString());
        Assert.Equal("finishing", _check.Episodes[0].Reply!.Action);
        Assert.True((await ReplyAsync(incident, run.Token, "fixed-future")).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task ARunWithNoKnownTerminal_IsAnsweredByTheUserOnly()
    {
        var lane = await StartAsync(name: "lane-a");
        var incident = await IncidentAsync("""{"agent":"lane-a","parent":"lane-a","kind":"test"}""");
        Assert.Equal("not-yours", Reason(await ReplyAsync(incident, lane.Token)));
        Assert.Null(_check.Episodes[0].Owner);

        Assert.True((await Call(_fleet, NewWindow(), "fleet.overuseReply", new { incident, action = "finishing" })).TryGetProperty("result", out _));
        Assert.Equal("the user", _check.Episodes[0].Reply!.By);
    }

    [Fact]
    public async Task ARunWithASession_IsAnsweredByTheTerminalThatStartedIt_AndNoOtherCancelsIt()
    {
        var lane = await StartAsync(name: "lane-a");
        var run = await StartAsync(startedWith: lane.Token);
        var other = await StartAsync(name: "lane-b");
        _runSession = "\"s-lane\"";
        // The session plays no part in whose the run is.
        _alloc.LearnSession(other.Id, "s-lane");
        var incident = await IncidentAsync(By(run.Id));
        Assert.Equal("s-lane", _alloc.Snapshot().Allocations.Single(a => a.Id == "r1").AgentSession);

        Assert.Equal("not-yours", Reason(await ReplyAsync(incident, other.Token)));
        Assert.Equal("not-yours", Reason(await Call(_fleet, NewPeer(), "fleet.cancel", new { allocationId = "r1", callerToken = other.Token })));
        Assert.DoesNotContain(_killed, k => k.StartsWith("kill r1", StringComparison.Ordinal));
        Assert.True((await ReplyAsync(incident, lane.Token)).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task ALanesTerminal_AnswersForItsRun_AfterTheOperationThatStartedItHasEnded()
    {
        var lane = await StartAsync(name: "lane-a");
        var run = await StartAsync(startedWith: lane.Token);
        var other = await StartAsync(name: "lane-b");
        var incident = await IncidentAsync(By(run.Id));

        await EndAsync(run.Id);
        Assert.Equal([lane.Id], _fleet.StartersOf!(run.Id));
        Assert.Equal("not-yours", Reason(await ReplyAsync(incident, other.Token)));
        Assert.True((await ReplyAsync(incident, lane.Token, "killed")).TryGetProperty("result", out _));
    }

    private async Task EndAsync(string processId)
    {
        await _client.RequestAsync("process.kill", new { processId });
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; _daemon.ProcessHandlerForTests.TryGetLiveProcess(processId, out _); await Task.Delay(20))
            Assert.True(DateTime.UtcNow < until, "the operation is still there");
    }

    [Fact]
    public async Task ALanesTerminal_CancelsTheRunItsOperationStarted_AndNoOtherTerminalDoes()
    {
        var lane = await StartAsync();
        var run = await StartAsync(startedWith: lane.Token);
        var other = await StartAsync();
        await IncidentAsync(By(run.Id));

        Assert.Equal("not-yours", Reason(await Call(_fleet, NewPeer(), "fleet.cancel", new { allocationId = "r1", callerToken = other.Token })));
        Assert.Empty(_killed);
        // The fake tman notes the kill and runs nothing, so the cancel itself comes to nothing; it was let through.
        await Call(_fleet, NewPeer(), "fleet.cancel", new { allocationId = "r1", callerToken = lane.Token });
        Assert.Contains(_killed, k => k.StartsWith("kill r1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatAnEndedTerminalStarted_StaysTheOnesThatStartedIt()
    {
        var lane = await StartAsync();
        var turn = await StartAsync(startedWith: lane.Token);
        var run = await StartAsync(startedWith: turn.Token);
        Assert.Equal([turn.Id, lane.Id], _fleet.StartersOf!(run.Id));

        await _client.RequestAsync("process.kill", new { processId = turn.Id });
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; _fleet.StartersOf(run.Id).Contains(turn.Id); await Task.Delay(20))
            Assert.True(DateTime.UtcNow < until, "the ended operation is still named");
        Assert.Equal([lane.Id], _fleet.StartersOf(run.Id));
    }

    [Fact]
    public async Task WhatAHostSaysOfATerminal_NamesWhoStartedIt()
    {
        var lane = await StartAsync();
        var run = await StartAsync(startedWith: lane.Token);
        var told = LiveUpgradeTests.Result(await _client.RequestAsync("provenance.describe", new { processId = run.Id }), "provenance.describe");
        Assert.Equal([lane.Id], BeagleTerm.SessionServer.Provenance.ProvenanceRpcHandler.ReadTerminal(told)!.StartedBy!);
        told = LiveUpgradeTests.Result(await _client.RequestAsync("provenance.describe", new { processId = lane.Id }), "provenance.describe");
        Assert.Null(BeagleTerm.SessionServer.Provenance.ProvenanceRpcHandler.ReadTerminal(told)!.StartedBy);
    }

    /// <summary>Notes the command a cancel runs, and runs nothing.</summary>
    private sealed class NotedTman(string machine, ConcurrentQueue<string> noted) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => false;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs)
        {
            noted.Enqueue(string.Join(' ', tmanArgs));
            throw new ArgumentException("not run in a test");
        }
    }
}
