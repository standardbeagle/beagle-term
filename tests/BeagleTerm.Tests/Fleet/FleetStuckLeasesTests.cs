using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The lease that looks stuck (docs/features/fleet-leases.md): what the table records of a command's silence, when
/// <see cref="StuckLeaseRule"/> speaks, and how far <see cref="FleetStuckLeases"/> goes. The order of the steps is the model's
/// (tests/Statewalk/models/lease-stuck.kdl); here are the cases it leaves out.
/// </summary>
public sealed class FleetStuckLeasesTests
{
    private static readonly FleetHolder Holder = new("hub", "p-hold", "agent a") { Address = "ssh/hub" };

    private sealed class Rig : IFleetStuckLeasesHost, IDisposable
    {
        public readonly FakeTimeProvider Time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        public readonly List<FleetLeaseView> Rows = [];
        public readonly List<FleetAllocationWire> Runs = [];
        public readonly List<(FleetHolder To, string Text)> Told = [];
        public readonly List<OveruseQuestion> Open = [];
        public readonly FleetStuckLeases Check;
        public double? Background = 0.1;
        public bool Reachable = true;

        public Rig() => Check = new FleetStuckLeases(this, Time, startTimer: false);

        public DateTimeOffset Now => Time.GetUtcNow();

        public FleetLeaseView Lease(bool measured = true, TimeSpan? quietFor = null) => new("l1", Holder, "box-win", "e2e run", "held", "box-win", "e2e-windows",
            Now, Now, Now.AddMinutes(2), null) { Measured = measured, QuietSince = quietFor is { } q ? Now - q : null };

        public FleetAllocationWire Run(string machine = "runner-b", string state = "running", double? cores = 3, bool his = true, bool hold = false) => new(
            "r1", machine, "default", "test", state, "suite", "dotnet", [], null, null, null, his ? new FleetOwnerWire("hub", Holder.ProcessId, null) : null,
            4, 4096, null, null, null, Now.ToUnixTimeMilliseconds(), null, null, hold, false, false, "tman", CurrentCores: cores);

        public async Task PassAsync(TimeSpan span)
        {
            for (var left = span; left > TimeSpan.Zero; left -= TimeSpan.FromMinutes(1))
            {
                Time.Advance(TimeSpan.FromMinutes(1));
                await Check.TickAsync(CancellationToken.None);
            }
        }

        public FleetStuckWire? Mark => Check.Annotate(Snapshot()).Allocations.Single(a => a.Id == "l1").Stuck;

        public FleetSnapshotWire Snapshot() => new(1, Now.ToUnixTimeMilliseconds(), "hub", [], [],
            [.. Rows.Select(l => new FleetAllocationWire(l.Id, l.Resource ?? l.Target, null, "e2e", l.State, null, null, [], null, null, null, null,
                null, null, null, null, null, null, null, null, false, false, false, "lease")), .. Runs], []);
        public IReadOnlyList<FleetLeaseView> Leases() => Rows;
        public double? BackgroundCores(FleetSnapshotWire snap, string machine) => Background;
        public bool IsHere(string processId) => false;
        public Task<bool> TellAsync(FleetHolder holder, string text, CancellationToken ct)
        {
            if (Reachable) Told.Add((holder, text));
            return Task.FromResult(Reachable);
        }
        public bool Ask(OveruseQuestion question) { Open.Add(question); return true; }
        public void Withdraw(string ownerProcessId, string questionId) => Open.RemoveAll(q => q.Id == questionId);
        public void Changed() { }
        public void Dispose() => Check.Dispose();
    }

    private static readonly TimeSpan Half = TimeSpan.FromMinutes(31);

    [Fact]
    public void Table_SaysWhenACommandFallsSilent_AndWhenItWorksAgain_NotOncePerRenewal()
    {
        var time = new FakeTimeProvider();
        var table = new FleetLeaseTable(time, [new FleetResource("box-win", "e2e")]);
        var said = new List<string>();
        table.Changed = c => { if (c.Type == FleetLeaseTable.ActivityEvent) said.Add(c.Why!); };
        var lease = table.Request(Holder, "box-win", null).Lease!;
        Assert.False(lease.Measured);

        void Beat(int minutes, bool? active)
        {
            for (var i = 0; i < minutes; i++) { time.Advance(TimeSpan.FromMinutes(1)); Assert.Null(table.Renew(lease.Id, Holder, null, active).Error); }
        }
        Beat(3, null);
        Assert.False(table.Get(lease.Id)!.Measured);
        Beat(1, false); // the first report starts the count
        var from = time.GetUtcNow();
        Beat(9, false);
        Assert.Null(table.Get(lease.Id)!.QuietSince);
        Beat(5, false);
        Assert.Equal(from, table.Get(lease.Id)!.QuietSince);
        Beat(3, true);
        Assert.Null(table.Get(lease.Id)!.QuietSince);
        Assert.Equal(["active", "quiet", "active"], said);
    }

    [Fact]
    public void Table_KeepsTheSilence_AcrossItsOwnersRestart()
    {
        var time = new FakeTimeProvider();
        var table = new FleetLeaseTable(time, [new FleetResource("box-win", "e2e")]);
        var lease = table.Request(Holder, "box-win", null).Lease!;
        table.Renew(lease.Id, Holder, null, false);
        for (var i = 0; i < 12; i++) { time.Advance(TimeSpan.FromMinutes(1)); table.Renew(lease.Id, Holder, null, false); }
        var since = table.Get(lease.Id)!.QuietSince;
        Assert.NotNull(since);

        var next = new FleetLeaseTable(time, [new FleetResource("box-win", "e2e")]);
        next.Restore(table.Export());
        Assert.Equal(since, next.Get(lease.Id)!.QuietSince);
    }

    [Fact]
    public void Table_DoesNotBringBackAnOldSilence_ForACommandThatWorked()
    {
        var time = new FakeTimeProvider();
        var table = new FleetLeaseTable(time, [new FleetResource("box-win", "e2e")]);
        var lease = table.Request(Holder, "box-win", null).Lease!;
        table.Renew(lease.Id, Holder, null, true);
        var saved = table.Export(); // written now; nothing changes for an hour, so nothing is written again
        for (var i = 0; i < 60; i++) { time.Advance(TimeSpan.FromMinutes(1)); table.Renew(lease.Id, Holder, null, true); }

        var next = new FleetLeaseTable(time, [new FleetResource("box-win", "e2e")]);
        next.Restore(saved);
        Assert.Null(next.Get(lease.Id)!.QuietSince);
        next.Renew(lease.Id, Holder, null, false);
        Assert.Null(next.Get(lease.Id)!.QuietSince);
    }

    [Fact]
    public async Task ASilentCommand_OnAnIdleMachine_IsMarkedAfterHalfAnHour_AndItsHolderToldOnce()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        await rig.PassAsync(TimeSpan.FromMinutes(29));
        Assert.Null(rig.Mark);
        await rig.PassAsync(TimeSpan.FromHours(6));
        Assert.Equal("told", rig.Mark!.Stage);
        var (to, text) = Assert.Single(rig.Told);
        Assert.Equal("ssh/hub", to.Address);
        Assert.Contains(rig.Mark.Incident, text);
        Assert.Contains("box-win", text);
        Assert.Contains("Nothing is stopped or released for you", text);
        Assert.Empty(rig.Open); // nobody waits for the machine: the user has nothing to decide
    }

    [Theory]
    [InlineData("running", 3.0, true)]
    [InlineData("running", null, true)]    // not measured is not idle
    [InlineData("waiting", null, true)]    // it waits its turn in another machine's queue
    [InlineData("running", 0.0, false)]    // that run only waits too
    public async Task ARunTheHolderStarted_IsItsWork(string state, double? cores, bool counts)
    {
        using var rig = new Rig();
        rig.Runs.Add(rig.Run(state: state, cores: cores));
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        await rig.PassAsync(TimeSpan.FromHours(5));
        Assert.Equal(counts, rig.Mark is null);
    }

    [Fact]
    public async Task AnybodysRunOnTheLeasedMachine_IsWork_ButABookingIsNot()
    {
        using var rig = new Rig();
        rig.Runs.Add(rig.Run(machine: "box-win", his: false));
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        await rig.PassAsync(TimeSpan.FromHours(3));
        Assert.Null(rig.Mark);
        rig.Runs[0] = rig.Run(machine: "box-win", his: false, hold: true);
        await rig.PassAsync(Half);
        Assert.NotNull(rig.Mark);
    }

    [Fact]
    public async Task ARunItsTerminalStartedAfterTheCommandFellSilent_DoesNotExcuseIt()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        await rig.PassAsync(TimeSpan.FromMinutes(5));
        rig.Runs.Add(rig.Run());
        await rig.PassAsync(Half);
        Assert.NotNull(rig.Mark);
    }

    [Theory]
    [InlineData(4.0)]
    [InlineData(null)]
    public async Task ABusyOrUnreadableMachine_TakesTwoHours_AndAnUnmeasuredLeaseIsNeverMarkedOnIt(double? background)
    {
        using var measured = new Rig { Background = background };
        measured.Rows.Add(measured.Lease(quietFor: TimeSpan.Zero));
        await measured.PassAsync(TimeSpan.FromMinutes(110));
        Assert.Null(measured.Mark);
        await measured.PassAsync(TimeSpan.FromMinutes(15));
        Assert.NotNull(measured.Mark);

        using var unmeasured = new Rig { Background = background };
        unmeasured.Rows.Add(unmeasured.Lease(measured: false));
        await unmeasured.PassAsync(TimeSpan.FromHours(12));
        Assert.Null(unmeasured.Mark);
    }

    [Fact]
    public async Task AnUnmeasuredLease_IsMarkedAfterTwoIdleHours_AndAWorkingCommandNever()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(measured: false));
        await rig.PassAsync(TimeSpan.FromMinutes(119));
        Assert.Null(rig.Mark);
        await rig.PassAsync(TimeSpan.FromMinutes(5));
        Assert.False(rig.Mark!.Measured);
        Assert.Contains("bctl fleet release l1", rig.Told.Single().Text);

        using var working = new Rig();
        working.Rows.Add(working.Lease());
        await working.PassAsync(TimeSpan.FromHours(12));
        Assert.Null(working.Mark);
    }

    [Fact]
    public async Task ALongSilenceFirstSeenNow_IsLookedAtBeforeAnythingIsSaid()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.FromHours(9)) with { GrantedAt = rig.Now - TimeSpan.FromHours(10) });
        await rig.PassAsync(TimeSpan.FromMinutes(9));
        Assert.Null(rig.Mark);
        await rig.PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(rig.Rows[0].QuietSince!.Value.ToUnixTimeMilliseconds(), rig.Mark!.Since);
    }

    private static FleetLeaseView Waiter(Rig rig, string target = "e2e-windows") => new("l2", new FleetHolder("hub", "p-wait", "agent b"), target, null, "queued", null,
        "e2e-windows", rig.Now, null, rig.Now.AddMinutes(2), 1);

    [Fact]
    public async Task AHolderThatCannotBeTold_IsTriedAgain_AndTheUserIsAskedOnlyOnceSomebodyWaits()
    {
        using var rig = new Rig { Reachable = false };
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        await rig.PassAsync(TimeSpan.FromHours(2));
        Assert.Equal("started", rig.Mark!.Stage);
        Assert.Empty(rig.Open);

        rig.Rows.Add(Waiter(rig));
        await rig.PassAsync(TimeSpan.FromMinutes(14));
        Assert.Empty(rig.Open);
        await rig.PassAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(("asked", "no-agent", 1), (rig.Mark!.Stage, rig.Mark.Escalated, rig.Mark.Waiting));
        var q = Assert.Single(rig.Open);
        Assert.StartsWith(FleetStuckLeases.QuestionIdPrefix, q.Id);
        Assert.Equal(FleetOveruse.WindowOwner, q.OwnerProcessId);

        rig.Rows.RemoveAt(1); // whoever waited went away
        await rig.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(rig.Open);

        rig.Reachable = true;
        await rig.PassAsync(TimeSpan.FromMinutes(6));
        Assert.Single(rig.Told);
    }

    [Fact]
    public async Task Killed_IsBelievedForAQuarterOfAnHour()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        rig.Rows.Add(Waiter(rig, "box-win"));
        await rig.PassAsync(Half);
        Assert.True(rig.Check.Reply(rig.Mark!.Incident, "killed", null, null, Holder).Ok);
        await rig.PassAsync(TimeSpan.FromMinutes(13));
        Assert.Empty(rig.Open);
        await rig.PassAsync(TimeSpan.FromMinutes(4));
        Assert.Equal("not-killed", rig.Mark!.Escalated);
    }

    [Fact]
    public async Task ALeaseOutOfSightForAWhile_IsNotTalkedAboutTwice()
    {
        using var rig = new Rig();
        var lease = rig.Lease(quietFor: TimeSpan.Zero);
        rig.Rows.Add(lease);
        await rig.PassAsync(Half);
        var incident = rig.Mark!.Incident;
        rig.Rows.Clear();
        await rig.PassAsync(TimeSpan.FromMinutes(20));
        rig.Rows.Add(lease);
        await rig.PassAsync(Half);
        Assert.Equal(("told", incident), (rig.Mark!.Stage, rig.Mark.Incident));
        Assert.Single(rig.Told);
    }

    [Fact]
    public async Task AfterItsComputerSlept_NothingIsSaidOfTheTimeNobodyLooked()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(measured: false));
        await rig.PassAsync(TimeSpan.FromMinutes(20));
        rig.Time.Advance(TimeSpan.FromHours(8));
        await rig.PassAsync(TimeSpan.FromMinutes(115));
        Assert.Null(rig.Mark);
        Assert.Empty(rig.Told);
        await rig.PassAsync(TimeSpan.FromMinutes(10));
        Assert.True(rig.Now.ToUnixTimeMilliseconds() - rig.Mark!.Since < TimeSpan.FromHours(3).TotalMilliseconds);

        // One already spoken of: the same silence, so nothing is said twice, and the question is back only after a fresh look.
        using var told = new Rig();
        told.Rows.Add(told.Lease(quietFor: TimeSpan.Zero));
        await told.PassAsync(Half);
        told.Time.Advance(TimeSpan.FromHours(8));
        await told.PassAsync(TimeSpan.FromMinutes(5));
        Assert.Null(told.Mark);
        await told.PassAsync(TimeSpan.FromMinutes(10));
        Assert.Equal("told", told.Mark!.Stage);
        Assert.Single(told.Told);
    }

    [Fact]
    public async Task ASilenceThatEndedUnseen_IsNotCountedIntoTheNextOne()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        await rig.PassAsync(TimeSpan.FromHours(3));
        var first = rig.Mark!;
        rig.Rows[0] = rig.Rows[0] with { QuietSince = rig.Now - TimeSpan.FromMinutes(12) };
        await rig.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Null(rig.Mark);
        await rig.PassAsync(TimeSpan.FromMinutes(20));
        Assert.NotEqual(first.Incident, rig.Mark!.Incident);
        Assert.True(rig.Now.ToUnixTimeMilliseconds() - rig.Mark.Since < TimeSpan.FromMinutes(40).TotalMilliseconds);
        Assert.Equal(2, rig.Told.Count);
    }

    [Fact]
    public async Task OnlyTheHolderAnswers_AndNeedsUserReplacesTheQuestionThatIsUp()
    {
        using var rig = new Rig();
        rig.Rows.Add(rig.Lease(quietFor: TimeSpan.Zero));
        rig.Rows.Add(Waiter(rig));
        await rig.PassAsync(Half + TimeSpan.FromMinutes(17));
        var before = Assert.Single(rig.Open);
        var incident = rig.Mark!.Incident;
        Assert.Equal("not-yours", rig.Check.Reply(incident, "finishing", null, null, Holder with { ProcessId = "p-wait" }).Reason);
        Assert.Equal("not-yours", rig.Check.Reply(incident, "finishing", null, null, Holder with { Host = "elsewhere" }).Reason);
        Assert.Equal("not-yours", rig.Check.Reply(incident, "finishing", null, null, null).Reason);
        Assert.Equal(before, Assert.Single(rig.Open));

        Assert.True(rig.Check.Reply(incident, "needs-user", "is this deploy still wanted?", null, Holder).Ok);
        await rig.PassAsync(TimeSpan.FromMinutes(1));
        var asked = Assert.Single(rig.Open);
        Assert.NotEqual(before.Id, asked.Id);
        Assert.Equal("needs-user", rig.Mark!.Escalated);
        Assert.True(rig.Check.TryAnswer(asked.OwnerProcessId, asked.Id, FleetStuckLeases.LeaveChoice));
        Assert.Equal(("left", (string?)null), (rig.Mark!.Stage, rig.Mark.Escalated));
    }

    [Fact]
    public void Reply_NamesAnIncidentAndAKnownAction()
    {
        using var rig = new Rig();
        Assert.Equal("bad-request", rig.Check.Reply("sl-1", "shrug", null, null, Holder).Reason);
        Assert.Equal("not-found", rig.Check.Reply("sl-1", "finishing", null, null, Holder).Reason);
        Assert.False(rig.Check.TryAnswer("x", FleetStuckLeases.QuestionIdPrefix + "1", FleetStuckLeases.LeaveChoice));
    }
}
