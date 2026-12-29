using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;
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
            var outcome = await h.Alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None, waits: false, origin: "testbox/p-from")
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

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition never held");
            await Task.Delay(10);
        }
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
    public async Task AnAgentWithAPostedQuestionOpen_GivesItsSlotBackAtOnce_AndGoesOnWithoutWaiting()
    {
        using var h = await Host.WithAgent();
        h.Facts = Done with { OpenQuestion = true };
        h.Look();
        Assert.Empty(h.Alloc.Holds.List());
        h.Facts = Working;
        h.Look();
        Assert.Contains("--running", h.Launcher.Last().Args);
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
        Assert.Contains("origin=testbox/p-from", args);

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
    public async Task ABookingTmanEndsBeforeItAdmitsIt_IsMadeAgain_ButNotOneTheUserCancels()
    {
        using var h = await Host.WithAgent();
        h.Rest();
        h.Facts = Working;
        h.Look();
        h.Launcher.Last().Exit.SetResult(75); // too long in line
        await UntilAsync(() => h.Alloc.Holds.List().Count == 0);
        h.Look();
        Assert.Equal(2, h.Launcher.Started.Count); // not at every look
        h.Look(FleetAllocations.RebookEvery);
        Assert.Equal(3, h.Launcher.Started.Count);

        h.Alloc.Holds.Release(Assert.Single(h.Alloc.Holds.List()).Id, "cancelled-by-user");
        h.Look(FleetAllocations.RebookEvery);
        h.Look(FleetAllocations.RebookEvery);
        Assert.Equal(3, h.Launcher.Started.Count);
    }

    [Fact]
    public async Task TheSuccessor_BooksNothingForAnAgentAtRest_UntilItGoesOn()
    {
        using var h = await Host.WithAgent();
        var handed = new HandedAgentSlot("claude", "lead", "p-parent", Resting: true, Origin: "testbox/p-from");
        h.Alloc.WaitForDonorExit = (_, _) => Task.CompletedTask;
        h.Alloc.OnProcessGone("p-agent"); // only the adopted terminal is looked at
        // Its question was dismissed, so it can no longer say how its turn ended: at rest all the same.
        h.Facts = Done with { TurnEnded = false, WakeUps = null, Asked = null };
        await h.Alloc.BookAdoptedSlotsAsync([("p-adopted", handed)], 4242, _ => true).WaitAsync(TestTimeouts.Hang);
        h.Look();
        h.Look(TimeSpan.FromMinutes(30));
        Assert.Empty(h.Alloc.Holds.List());
        Assert.Equal(handed, h.Alloc.AgentSlotFor("p-adopted")); // a second upgrade hands the rest on

        h.Facts = Working;
        h.Look();
        Assert.Equal("p-adopted", Assert.Single(h.Alloc.Holds.List()).BoundProcessId);
        Assert.Contains("origin=testbox/p-from", h.Launcher.Last().Args);
    }

    [Fact]
    public async Task ARestingAgentsSlot_IsHandedOnInALiveUpgrade_AndForgottenHere()
    {
        using var h = await Host.WithAgent();
        h.Rest();
        var slot = h.Alloc.AgentSlotFor("p-agent");
        Assert.Equal(new HandedAgentSlot("claude", "lead", "p-parent", Resting: true, Origin: "testbox/p-from"), slot);
        // Booked again after the manifest was written: the successor does not know that booking, so it is not moved.
        h.Facts = Working;
        h.Look();
        h.Launcher.Last().Say("""{"schema":1,"event":"admitted","id":"t00000000009","queue":"agents"}""");
        Assert.Equal(0, await h.Alloc.TransferHandedOverAsync([], 777, CancellationToken.None).WaitAsync(TestTimeouts.Hang));

        h.Alloc.ReleaseHandedOver(["p-agent"]);
        Assert.Empty(h.Alloc.Holds.List());
        h.Look();
        Assert.Equal(2, h.Launcher.Started.Count);
    }
}
