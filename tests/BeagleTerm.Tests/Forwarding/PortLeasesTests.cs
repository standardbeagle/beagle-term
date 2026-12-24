using System.Text.Json;
using BeagleTerm.App.Handlers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Forwarding;

/// <summary><c>bctl port forward</c>'s half in the window (<see cref="PortLeases"/>).</summary>
public sealed class PortLeasesTests
{
    private sealed class FakeForwards : IPortForwards
    {
        public HashSet<int> Active { get; } = [];
        public List<string> Log { get; } = [];
        public int? Elsewhere { get; set; }
        public bool Unreachable { get; set; }
        public ReachedPort? Ensure(string? host, int port)
        {
            Log.Add($"ensure {host} {port}");
            return Unreachable ? null : new ReachedPort(Elsewhere ?? port, true, Active.Add(port) ? $"own {port}" : null);
        }
        public void Stop(string? host, int port, object own) { Assert.Equal($"own {port}", own); Log.Add($"stop {host} {port}"); Active.Remove(port); }
    }

    private readonly FakeForwards _forwards = new();
    private readonly FakeTimeProvider _time = new();
    private readonly PortLeases _leases;
    public PortLeasesTests() => _leases = new PortLeases(_forwards, _time);

    private Task<BeagleTerm.App.WindowHub.Answer> Ask(string cmd, object args, string host = "h1") => Task.FromResult(_leases.Answer(cmd, host, JsonSerializer.SerializeToElement(args)));

    [Fact]
    public async Task APort_IsForwardedOnTheAskingHost_AndStopsWithItsRelease()
    {
        Assert.True((await Ask("forwardPort", new { port = 4000, holder = "a" })).Ok);
        Assert.Contains(4000, _forwards.Active);
        await Ask("releasePort", new { port = 4000, holder = "a" });
        Assert.Equal(["ensure h1 4000", "stop h1 4000"], _forwards.Log);
    }

    [Fact]
    public async Task TheForward_StaysUntilItsLastHolderLetsGo()
    {
        await Ask("forwardPort", new { port = 4000, holder = "a" });
        await Ask("forwardPort", new { port = 4000, holder = "b" });
        await Ask("releasePort", new { port = 4000, holder = "a" });
        await Ask("releasePort", new { port = 4000, holder = "a" });
        Assert.Contains(4000, _forwards.Active);
        await Ask("releasePort", new { port = 4000, holder = "b" });
        Assert.Empty(_forwards.Active);
    }

    [Fact]
    public async Task AForwardTheUserAlreadyHad_IsLeftAlone()
    {
        _forwards.Active.Add(4000);
        await Ask("forwardPort", new { port = 4000 });
        await Ask("releasePort", new { port = 4000 });
        Assert.Contains(4000, _forwards.Active);
    }

    [Fact]
    public async Task AnotherNumber_IsARefusal_AndLeavesNothing()
    {
        _forwards.Elsewhere = 5001;
        var answer = await Ask("forwardPort", new { port = 4000 });
        Assert.Equal((false, "failed", "Port 4000 is in use on the window's computer"), (answer.Ok, answer.Reason, answer.Detail));
        Assert.Empty(_forwards.Active);
    }

    [Fact]
    public async Task AHolderThatWentAway_LosesItsLease_AndOneThatAsksAgainKeepsIt()
    {
        await Ask("forwardPort", new { port = 4000 });
        _time.Advance(PortLeases.Term - TimeSpan.FromSeconds(1));
        await Ask("forwardPort", new { port = 4000 });
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Contains(4000, _forwards.Active);
        _time.Advance(PortLeases.Term);
        Assert.Empty(_forwards.Active);
    }

    [Fact]
    public async Task ABadPortOrAnUnreachableHost_IsSaid()
    {
        foreach (var args in new object[] { new { }, new { port = 0 }, new { port = 70000 }, new { port = "4000" } })
            Assert.Equal("invalid", (await Ask("forwardPort", args)).Reason);
        _forwards.Unreachable = true;
        Assert.Equal("failed", (await Ask("forwardPort", new { port = 4000 })).Reason);
    }

    [Fact]
    public async Task Leases_AreBounded_HoweverManyHoldersNameOnePort()
    {
        for (var i = 0; i < PortLeases.MaxLeases; i++) Assert.True((await Ask("forwardPort", new { port = 4000, holder = $"h{i}" })).Ok);
        Assert.Equal("Too many ports are held", (await Ask("forwardPort", new { port = 4000, holder = "one more" })).Detail);
        Assert.True((await Ask("forwardPort", new { port = 4000, holder = "h0" })).Ok);
    }

    [Fact]
    public async Task APortTheUserClosed_IsNotOpenedAgainByARenewal()
    {
        await Ask("forwardPort", new { port = 4000 });
        _forwards.Active.Remove(4000);
        Assert.Equal("Port 4000 was closed on the window's computer", (await Ask("forwardPort", new { port = 4000 })).Detail);
        Assert.Empty(_forwards.Active);
    }

    private sealed class FailingStop : IPortForwards
    {
        public int Stops;
        public ReachedPort? Ensure(string? host, int port) => new ReachedPort(port, true, "own");
        public void Stop(string? host, int port, object own) { Stops++; throw new InvalidOperationException("gone"); }
    }

    [Fact]
    public void AnExpiry_WhoseStopThrows_DoesNotEscapeTheTimer()
    {
        var forwards = new FailingStop();
        using var leases = new PortLeases(forwards, _time);
        Assert.Null(leases.Take("h1", 4000, "a"));

        _time.Advance(PortLeases.Term);

        Assert.Equal(1, forwards.Stops);
    }
}
