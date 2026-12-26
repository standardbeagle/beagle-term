using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet's lease table on its own: FIFO, name and kind matching, capacity, TTL on a fake clock,
/// holder exit, and that nobody but the holder (or the user) ends a lease.
/// </summary>
public class FleetLeaseTableTests
{
    private static readonly FleetHolder A = new("local", "p-a", "agent a");
    private static readonly FleetHolder B = new("local", "p-b", "agent b");
    private static readonly FleetHolder C = new("wsl-ubuntu", "p-c", "agent c");

    private static FleetLeaseTable Windows(FakeTimeProvider? time = null) => new(time ?? new FakeTimeProvider(), [
        new FleetResource("basebox-win", "e2e-windows"),
        new FleetResource("basebox2-win", "e2e-windows"),
    ]);

    [Fact]
    public void ByName_TheFirstHoldsAndTheSecondWaits_ThenGetsItOnRelease()
    {
        var t = Windows();
        var changes = new List<FleetChange>();
        t.Changed = changes.Add;

        var first = t.Request(A, "basebox-win", "e2e run").Lease!;
        var second = t.Request(B, "basebox-win", null).Lease!;
        Assert.Equal("held", first.State);
        Assert.Equal("basebox-win", first.Resource);
        Assert.Equal("queued", second.State);
        Assert.Equal(1, second.Position);

        Assert.Null(t.Release(first.Id, A, byUser: false).Error);
        Assert.Equal("held", t.Get(second.Id)!.State);
        Assert.Equal(["fleet.leased", "fleet.queued", "fleet.released", "fleet.leased"], changes.Select(c => c.Type));
        Assert.Equal("released", changes[2].Why);
    }

    [Fact]
    public void ByKind_TakesTheFirstFreeOfThatKind_AndQueuesWhenAllAreTaken()
    {
        var t = Windows();
        var a = t.Request(A, "e2e-windows", null).Lease!;
        var b = t.Request(B, "e2e-windows", null).Lease!;
        var c = t.Request(C, "e2e-windows", null).Lease!;
        Assert.Equal("basebox-win", a.Resource);
        Assert.Equal("basebox2-win", b.Resource);
        Assert.Equal("queued", c.State);
        Assert.Equal("e2e-windows", c.Kind);

        t.Release(b.Id, B, byUser: false);
        Assert.Equal("basebox2-win", t.Get(c.Id)!.Resource);
    }

    [Fact]
    public void Waiters_AreServedInTheOrderTheyAsked_WhateverTheyAskedBy()
    {
        var t = Windows();
        var h1 = t.Request(A, "basebox-win", null).Lease!;
        var h2 = t.Request(A, "basebox2-win", null).Lease!;
        var byKind = t.Request(B, "e2e-windows", null).Lease!;   // asked first
        var byName = t.Request(C, "basebox-win", null).Lease!; // asked second, for the same machine
        Assert.Equal(2, t.Get(byName.Id)!.Position);

        t.Release(h1.Id, A, byUser: false);
        Assert.Equal("held", t.Get(byKind.Id)!.State);
        Assert.Equal("queued", t.Get(byName.Id)!.State);

        t.Release(h2.Id, A, byUser: false);
        Assert.Equal("queued", t.Get(byName.Id)!.State); // ab2 is free, but byName wants ab only
        t.Release(byKind.Id, B, byUser: false);
        Assert.Equal("basebox-win", t.Get(byName.Id)!.Resource);
    }

    [Fact]
    public void Capacity_LetsThatManyHoldAtOnce()
    {
        var t = new FleetLeaseTable(new FakeTimeProvider(), [new FleetResource("buildhost3", "linux", 2)]);
        Assert.Equal("held", t.Request(A, "linux", null).Lease!.State);
        Assert.Equal("held", t.Request(B, "buildhost3", null).Lease!.State);
        Assert.Equal("queued", t.Request(C, "linux", null).Lease!.State);
    }

    [Fact]
    public void AnUnknownTarget_IsRefused()
    {
        Assert.Equal("unknown", Windows().Request(A, "mac-mini", null).Error);
    }

    [Fact]
    public void OnlyTheHolder_OrTheUser_EndsALease()
    {
        var t = Windows();
        var lease = t.Request(A, "basebox-win", null).Lease!;
        Assert.Equal("not-yours", t.Release(lease.Id, B, byUser: false).Error);
        Assert.Equal("not-yours", t.Release(lease.Id, null, byUser: false).Error);
        Assert.Equal("not-yours", t.Renew(lease.Id, B).Error);
        // Same process id on another host is another holder.
        Assert.Equal("not-yours", t.Release(lease.Id, A with { Host = "buildhost3" }, byUser: false).Error);
        Assert.Equal("held", t.Get(lease.Id)!.State);

        var changes = new List<FleetChange>();
        t.Changed = changes.Add;
        Assert.Null(t.Release(lease.Id, null, byUser: true).Error);
        Assert.Null(t.Get(lease.Id));
        Assert.Equal("released-by-user", Assert.Single(changes).Why);
    }

    [Fact]
    public void AHolderThatGoes_EndsEverythingItHeldOrWaitedFor_AndTheNextWaiterGetsIt()
    {
        var t = Windows();
        var held = t.Request(A, "basebox-win", null).Lease!;
        var waiting = t.Request(A, "basebox-win", null).Lease!;
        var other = t.Request(B, "basebox-win", null).Lease!;
        var changes = new List<FleetChange>();
        t.Changed = changes.Add;

        var ended = t.ReleaseHolder(A with { Name = null }, "holder-exited");
        Assert.Equal([held.Id, waiting.Id], ended.Select(l => l.Id));
        Assert.All(changes.Where(c => c.Type == "fleet.released"), c => Assert.Equal("holder-exited", c.Why));
        Assert.Equal("held", t.Get(other.Id)!.State);
    }

    [Fact]
    public void ALeaseNobodyRenews_ExpiresAfterItsTtl_AndRenewingKeepsIt()
    {
        var time = new FakeTimeProvider();
        var t = Windows(time);
        var kept = t.Request(A, "basebox-win", null).Lease!;
        var lost = t.Request(B, "basebox2-win", null).Lease!;
        var next = t.Request(C, "basebox2-win", null, TimeSpan.FromHours(1)).Lease!;

        time.Advance(TimeSpan.FromSeconds(90));
        Assert.Null(t.Renew(kept.Id, A).Error);
        Assert.Empty(t.ExpireStale());

        time.Advance(TimeSpan.FromSeconds(31)); // B: 121 s since its last word, past the 2 min default
        var expired = t.ExpireStale();
        Assert.Equal(lost.Id, Assert.Single(expired).Id);
        Assert.NotNull(t.Get(kept.Id));
        Assert.Equal("basebox2-win", t.Get(next.Id)!.Resource);
        Assert.Equal("not-found", t.Renew(lost.Id, B).Error);
    }

    [Fact]
    public void ATtl_IsClampedToItsBounds()
    {
        Assert.Equal(FleetLeaseTable.MinTtl, FleetLeaseTable.ClampTtl(TimeSpan.FromSeconds(1)));
        Assert.Equal(FleetLeaseTable.MaxTtl, FleetLeaseTable.ClampTtl(TimeSpan.FromDays(3)));
        Assert.Equal(FleetLeaseTable.DefaultTtl, FleetLeaseTable.ClampTtl(null));
    }

    [Fact]
    public async Task WaitForGrant_ReturnsWhenTheLeaseIsGranted()
    {
        var t = Windows();
        var h = t.Request(A, "basebox-win", null).Lease!;
        var w = t.Request(B, "basebox-win", null).Lease!;
        var waiting = t.WaitForGrantAsync(w.Id, TestTimeouts.Hang, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        t.Release(h.Id, A, byUser: false);
        await waiting.WaitAsync(TestTimeouts.Hang);
        Assert.Equal("held", t.Get(w.Id)!.State);
    }

    [Fact]
    public void AResourceInUse_CannotBeRemovedOrNarrowed()
    {
        var t = Windows();
        var lease = t.Request(A, "basebox-win", null).Lease!;
        Assert.Equal((false, "in-use"), t.RemoveResource("basebox-win"));
        Assert.NotNull(t.AddResource(new FleetResource("basebox-win", "other-kind")));
        t.Release(lease.Id, A, byUser: false);
        Assert.Equal((true, (string?)null), t.RemoveResource("basebox-win"));
        Assert.Equal((false, (string?)null), t.RemoveResource("basebox-win"));
    }

    [Fact]
    public void AddingAResource_GrantsWhatWaitedForItsKind()
    {
        var t = new FleetLeaseTable(new FakeTimeProvider(), [new FleetResource("w1", "e2e-windows")]);
        t.Request(A, "w1", null);
        var waiting = t.Request(B, "e2e-windows", null).Lease!;
        Assert.Null(t.AddResource(new FleetResource("w2", "e2e-windows")));
        Assert.Equal("w2", t.Get(waiting.Id)!.Resource);
    }

    [Fact]
    public void AResource_IsNotNarrowedBelowWhatIsHeldOnIt()
    {
        var t = new FleetLeaseTable(new FakeTimeProvider(), [new FleetResource("buildhost3", "linux", 3)]);
        t.Request(A, "buildhost3", null);
        t.Request(B, "buildhost3", null);
        Assert.NotNull(t.AddResource(new FleetResource("buildhost3", "linux", 1)));
        Assert.Equal(3, Assert.Single(t.Resources).Capacity);
        Assert.Null(t.AddResource(new FleetResource("buildhost3", "linux", 2)));
    }

    [Fact]
    public void OneHolder_HasAtMostItsShareOfLeases_AndOthersStillGetTheirs()
    {
        var t = Windows();
        for (var i = 0; i < FleetLeaseTable.MaxLeasesPerHolder; i++)
            Assert.Null(t.Request(A, "basebox-win", null).Error);
        Assert.Equal("busy", t.Request(A, "basebox-win", null).Error);
        Assert.Null(t.Request(B, "basebox-win", null).Error);
    }

    [Fact]
    public void Renew_WithATtl_ChangesIt_AndWithoutOneKeepsIt()
    {
        var time = new FakeTimeProvider();
        var t = Windows(time);
        var lease = t.Request(A, "basebox-win", null).Lease!;
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromHours(1), t.Renew(lease.Id, A, TimeSpan.FromHours(1)).Lease!.ExpiresAt);
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromHours(1), t.Renew(lease.Id, A).Lease!.ExpiresAt);
    }

    [Fact]
    public void ReleaseOnly_GivesTheMachineToTheNextWaiter()
    {
        var t = Windows();
        var held = t.Request(A, "basebox-win", null).Lease!;
        var next = t.Request(B, "basebox-win", null).Lease!;
        Assert.Equal(held.Id, t.ReleaseOnly(A, "released").Released!.Id);
        Assert.Equal("held", t.Get(next.Id)!.State);
    }

    [Fact]
    public void ShortenQueued_LeavesAHeldLease_AndOneThatEndsSooner_AsTheyAre()
    {
        var t = Windows();
        var held = t.Request(A, "basebox-win", null).Lease!;
        var endsSooner = t.Request(B, "basebox-win", null, FleetLeaseTable.MinTtl).Lease!;
        Assert.False(t.ShortenQueued(held.Id, TimeSpan.FromSeconds(5)));
        Assert.Equal(held.ExpiresAt, t.Get(held.Id)!.ExpiresAt);
        Assert.True(t.ShortenQueued(endsSooner.Id, FleetLeaseTable.MinTtl * 2));
        Assert.Equal(endsSooner.ExpiresAt, t.Get(endsSooner.Id)!.ExpiresAt);
    }

    [Fact]
    public async Task WaitForGrant_ReturnsWhenTheLeaseEnds()
    {
        var t = Windows();
        t.Request(A, "basebox-win", null);
        var w = t.Request(B, "basebox-win", null).Lease!;
        var waiting = t.WaitForGrantAsync(w.Id, TestTimeouts.Hang, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        t.Release(w.Id, B, byUser: false);
        await waiting.WaitAsync(TestTimeouts.Hang);
        Assert.Null(t.Get(w.Id));
    }

    [Fact]
    public void ARestart_KeepsTheOrderAndTheGrantTime_AndHoldsNoMoreThanFits()
    {
        var time = new FakeTimeProvider();
        var before = new FleetLeaseTable(time, [new FleetResource("buildhost3", "linux", 2), new FleetResource("gone", "mac")]);
        var first = before.Request(A, "buildhost3", null).Lease!;
        var second = before.Request(B, "buildhost3", null).Lease!;
        var third = before.Request(C, "buildhost3", null).Lease!;
        before.Request(C, "gone", null);
        var written = before.Export();
        Assert.Equal([first.Id, second.Id, third.Id], written.Take(3).Select(r => r.Id));

        // The owner comes back later, with less room on one machine and without the other.
        time.Advance(TimeSpan.FromSeconds(20));
        var after = new FleetLeaseTable(time, [new FleetResource("buildhost3", "linux", 1)]);
        Assert.Equal(3, after.Restore(written));
        Assert.Equal(["held", "queued", "queued"], new[] { first, second, third }.Select(l => after.Get(l.Id)!.State));
        Assert.Equal(first.GrantedAt, after.Get(first.Id)!.GrantedAt);
        Assert.Equal([1, 2], new[] { second, third }.Select(l => after.Get(l.Id)!.Position!.Value));
    }

    [Fact]
    public void ASubscriberThatThrows_StopsNeitherTheChangeNorTheNextOne()
    {
        var t = Windows();
        var held = t.Request(A, "basebox-win", null).Lease!;
        var next = t.Request(B, "basebox-win", null).Lease!;
        var told = new List<string>();
        t.Changed = c => { told.Add(c.Type); throw new InvalidOperationException("a subscriber's own fault"); };
        Assert.Null(t.Release(held.Id, A, byUser: false).Error);
        Assert.Equal(["fleet.released", "fleet.leased"], told);
        Assert.Equal("held", t.Get(next.Id)!.State);
    }

    [Fact]
    public void AReason_IsOneBoundedLine()
    {
        var lease = Windows().Request(A, "e2e-windows", "line one\nline two\u0007" + new string('x', 500)).Lease!;
        Assert.DoesNotContain('\n', lease.Reason);
        Assert.DoesNotContain('\u0007', lease.Reason);
        Assert.Equal(FleetLeaseTable.MaxReasonChars, lease.Reason!.Length);
    }
}
