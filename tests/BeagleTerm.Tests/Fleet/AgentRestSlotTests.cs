using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// An agent terminal's slot while its agent rests (FleetAllocations.Rest, model spawn-admission): given back while the
/// terminal stays, booked again when the agent goes on. Agents that had finished days before held slots on a host whose
/// 12 were all taken, and its backlog could start nothing.
/// </summary>
public sealed class AgentRestSlotTests
{
    private const string Help = "usage: tman hold [--slots N] [--pid <pid>] [--running]";
    private static readonly BacklogAgentFacts Working = new("working", OwnWord: true);
    private static readonly BacklogAgentFacts Done = new("ready", OwnWord: true, TurnEnded: true, WakeUps: 0, Asked: false);

    private sealed class Host : IDisposable
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.Zero));
        public FakeLauncher Launcher { get; } = new();
        public FleetAllocations Alloc { get; private set; } = null!;
        public BacklogAgentFacts? Facts { get; set; } = Working;
        public bool Lives { get; set; } = true;
        public bool Unreadable { get; set; }

        /// <summary>A host whose one agent terminal, <c>p-agent</c>, holds a slot.</summary>
        public static async Task<Host> WithAgent(bool admitted = true)
        {
            var h = new Host();
            h.Alloc = await NewAllocations(h.Launcher, help: Help, time: h.Clock);
            // As the user's own terminal: it starts at once and its hold may still be in line.
            var outcome = await h.Alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None, waits: false)
                .WaitAsync(TestTimeouts.Hang);
            if (admitted) h.Launcher.Last().Say("tman: holding 1 slot in agents");
            h.Alloc.Holds.Bind(outcome.Hold!, "p-agent");
            return h;
        }

        public void Look(TimeSpan? after = null)
        {
            Clock.Advance(after ?? FleetAllocations.RestEvery);
            Alloc.LookAtRests(_ => Unreadable ? throw new InvalidOperationException() : Facts, _ => Lives);
        }

        public void Rest()
        {
            Facts = Done;
            Look();
            Look(BacklogService.IdleGrace);
        }

        public void Dispose() => Alloc.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFinishedAgent_GivesItsSlotBack_AfterTheGrace(bool admitted)
    {
        using var h = await Host.WithAgent(admitted);
        h.Facts = Done;
        h.Look();
        h.Look(BacklogService.IdleGrace - TimeSpan.FromSeconds(1));
        Assert.Single(h.Alloc.Holds.List());

        h.Look(TimeSpan.FromSeconds(1));
        Assert.Empty(h.Alloc.Holds.List());
        Assert.True(h.Launcher.Last().Stopped);
        h.Look();
        Assert.Single(h.Launcher.Started); // at rest it is booked no more
    }

    [Fact]
    public async Task AnAgentThatGoesOn_IsBookedAgain_OnceAndAsRunningWork()
    {
        using var h = await Host.WithAgent();
        h.Rest();
        h.Facts = Working;
        h.Look();
        h.Look();

        Assert.Equal("p-agent", Assert.Single(h.Alloc.Holds.List()).BoundProcessId);
        Assert.Equal(2, h.Launcher.Started.Count);
        var args = h.Launcher.Last().Args;
        Assert.Contains("--running", args);
        Assert.Contains("agent=lead", args);
        Assert.Contains("parent=p-parent", args);

        // Its new booking is still in line; the next rest gives that back too.
        h.Rest();
        Assert.Empty(h.Alloc.Holds.List());
    }

    [Theory]
    [InlineData("working")]
    [InlineData("no hooks")]
    [InlineData("a subagent works")]
    [InlineData("unreadable")]
    public async Task AnAgentNotKnownToRest_KeepsItsSlot(string which)
    {
        using var h = await Host.WithAgent();
        h.Unreadable = which == "unreadable";
        h.Facts = which switch
        {
            "no hooks" => Done with { OwnWord = false },
            "a subagent works" => Done with { Subtasks = 1, Behind = true, Helpers = true },
            _ => Working,
        };
        for (var i = 0; i < 5; i++) h.Look(TimeSpan.FromMinutes(10));
        Assert.Single(h.Alloc.Holds.List());
        Assert.Single(h.Launcher.Started);
    }

    [Fact]
    public async Task ATerminalThatExitsAtRest_IsNeverBookedAgain()
    {
        using var h = await Host.WithAgent();
        h.Rest();
        h.Lives = false;
        h.Alloc.OnProcessGone("p-agent");
        h.Facts = Working;
        h.Look();
        Assert.Single(h.Launcher.Started);
        Assert.Null(h.Alloc.AgentSlotFor("p-agent"));
    }

    [Fact]
    public async Task ASlotTheUserCancelled_IsNotBookedAgain()
    {
        using var h = await Host.WithAgent();
        h.Alloc.Holds.Release(h.Alloc.Holds.List().Single().Id, "cancelled-by-user");
        h.Rest();
        h.Facts = Working;
        h.Look();
        Assert.Single(h.Launcher.Started);
    }

    [Fact]
    public async Task ARestingAgentsSlot_IsHandedOnInALiveUpgrade_AndForgottenHere()
    {
        using var h = await Host.WithAgent();
        h.Rest();
        var slot = h.Alloc.AgentSlotFor("p-agent");
        Assert.Equal(("claude", "lead", "p-parent", null), (slot!.Program, slot.AgentLabel, slot.Parent, slot.TmanId));

        h.Alloc.ReleaseHandedOver(["p-agent"]);
        h.Facts = Working;
        h.Look();
        Assert.Single(h.Launcher.Started);
    }
}
