using BeagleTerm.Tests.Helpers;
using System.Text.Json;
using BeagleTerm.SessionServer.Surfaces;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>The bounds of <see cref="SurfaceStore"/>: what it refuses, and that a refusal stores nothing.</summary>
public class SurfaceStoreTests
{
    private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement;

    private static SurfaceRecord Record(string owner, string id, int bytes = 10, string placement = "panel", string kind = "markdown") =>
        new(id, owner, new SurfaceEmitter(owner, "bash", null), "mcp", kind, null, placement, Empty, [], "fresh", 1,
            DateTime.UtcNow, bytes);

    [Fact]
    public void Put_PastThePerOwnerCount_IsRefused_ButReplacingOneIsNot()
    {
        var store = new SurfaceStore();
        for (var i = 0; i < SurfaceStore.MaxPerOwner; i++)
            Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record("p1", "s" + i), byUser: true));

        Assert.Equal(SurfaceStore.PutResult.TooMany, store.Put(Record("p1", "one-more"), byUser: true));
        Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record("p1", "s0", bytes: 20), byUser: true));
        Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record("p2", "s0"), byUser: true));
    }

    [Fact]
    public void Put_FasterThanTheRate_IsRefused_UntilTokensRefill()
    {
        var now = DateTime.UtcNow;
        var store = new SurfaceStore(() => now);
        var accepted = 0;
        for (var i = 0; i < 100; i++)
            if (store.Put(Record("p1", "s")) == SurfaceStore.PutResult.Ok) accepted++;
        Assert.Equal((int)SurfaceStore.RateBurst, accepted);

        now += TimeSpan.FromSeconds(1);
        Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record("p1", "s")));
    }

    [Fact]
    public void Put_PastTheStoreTotal_IsRefused_AndHoldsNothingNew()
    {
        var store = new SurfaceStore();
        var big = SurfaceStore.MaxPayloadBytes;
        var n = 0;
        while (store.Put(Record("p" + n / SurfaceStore.MaxPerOwner, "s" + n, big), byUser: true) == SurfaceStore.PutResult.Ok) n++;

        Assert.True(store.TotalBytes <= SurfaceStore.MaxTotalBytes);
        Assert.Equal(SurfaceStore.PutResult.StoreFull, store.Put(Record("p-new", "x", big), byUser: true));
    }

    [Fact]
    public void AFrame_MayBeLargerThanAMarkdownSurface_ButStillBounded()
    {
        var store = new SurfaceStore();
        Assert.Equal(SurfaceStore.PutResult.TooLarge, store.Put(Record("p1", "m", SurfaceStore.MaxPayloadBytes + 1)));
        Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record("p1", "f", SurfaceStore.MaxPayloadBytes + 1, kind: "frame")));
        Assert.Equal(SurfaceStore.PutResult.TooLarge, store.Put(Record("p1", "g", SurfaceStore.MaxPagedFrameBytes + 1, kind: "frame")));
    }

    [Fact]
    public void Raise_PastTheQueue_IsRefused()
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "s"));
        for (var i = 0; i < SurfaceStore.MaxEventsPerOwner; i++) Assert.True(store.Raise("p1", "s", "action", "a", null));
        Assert.False(store.Raise("p1", "s", "action", "a", null));
    }

    [Fact]
    public async Task TakeEvents_ForOneSurface_LeavesTheOthersQueued()
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "a"));
        store.Put(Record("p1", "b"));
        store.Raise("p1", "a", "action", "x", null);
        store.Raise("p1", "b", "action", "y", null);

        var taken = await store.TakeEventsAsync("p1", "b", TimeSpan.Zero, CancellationToken.None);
        Assert.Equal("y", Assert.Single(taken).ActionId);
        Assert.Equal(1, store.EventCount("p1"));
    }

    /// <summary>What a reply carries stays claimed until it is written, and no longer: a claim left over would keep it from the agent that resumes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOwnerThatEndsWhileItsReplyIsWritten_LeavesNothingClaimed(bool heard)
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "pin", placement: "pinned"));
        store.Raise("p1", "pin", "action", "x", null);
        var act = Assert.Single(await store.OfferEventsAsync("p1", "pin", TimeSpan.Zero, claim: false, CancellationToken.None)).EventId;
        var given = store.Giving("p1", "pin");
        Assert.True(store.IsBeingGiven("p1", act));

        store.OwnerGone("p1");
        if (heard) given.Heard();
        else given.Lost();

        Assert.False(store.IsBeingGiven("p1", act));
    }

    [Fact]
    public async Task AWaitThatIsLost_LeavesWhatAnotherIsGiving()
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "s"));
        store.Raise("p1", "s", "action", "x", null);
        var live = store.Giving("p1", "s");

        store.Giving("p1", "s").Lost();
        store.NotHeard("p1", "s");

        Assert.Empty(await store.OfferEventsAsync("p1", "s", TimeSpan.Zero, claim: false, CancellationToken.None));
        live.Lost();
        Assert.Single(await store.OfferEventsAsync("p1", "s", TimeSpan.Zero, claim: false, CancellationToken.None));
    }

    /// <summary>With a pin the ended owner stays in the store, without one it does not: neither leaves the wait open.</summary>
    [Theory]
    [InlineData("panel")]
    [InlineData("pinned")]
    public async Task AWaitEndsWithItsOwner(string placement)
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "s", placement: placement));
        var waiting = store.OfferEventsAsync("p1", "s", TimeSpan.FromHours(1), claim: false, CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        store.OwnerGone("p1");

        Assert.Empty(await waiting.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void OwnerGone_ReleasesTheBytesOfWhatItRemoves()
    {
        var store = new SurfaceStore();
        store.Put(Record("p1", "panel", 100));
        store.Put(Record("p1", "pin", 50, placement: "pinned"));
        store.OwnerGone("p1");

        Assert.Equal(50, store.TotalBytes);
        Assert.Equal(SurfaceStore.PutResult.Closed, store.Put(Record("p1", "late")));
        Assert.True(store.Remove("p1", "pin", "dismissed"));
        Assert.Equal(0, store.TotalBytes);
    }

    // ---- gone owners' pins: bounded by count and by age ---------------------------------------

    [Fact]
    public void EndedPins_PastTheCap_AreRemovedOldestFirst_AndAnnounced()
    {
        var store = new SurfaceStore();
        var removed = new List<(string Owner, string Id, string Reason)>();
        store.Removed = (o, i, r) => removed.Add((o, i, r));
        for (var i = 0; i <= SurfaceStore.MaxEnded; i++)
        {
            store.Put(Record("gone-" + i, "pin", placement: "pinned"), byUser: true);
            store.OwnerGone("gone-" + i);
        }

        Assert.Equal(SurfaceStore.MaxEnded, store.List().Count);
        Assert.Null(store.Get("gone-0", "pin"));
        Assert.NotNull(store.Get("gone-" + SurfaceStore.MaxEnded, "pin"));
        Assert.Equal(("gone-0", "pin", "expired"), Assert.Single(removed));
    }

    [Fact]
    public void EndedPins_PastTheirAge_AreRemoved_ButALiveOwnersPinIsNot()
    {
        var now = DateTime.UtcNow;
        var store = new SurfaceStore(() => now);
        var removed = new List<string>();
        store.Removed = (o, i, r) => removed.Add($"{o}/{i}:{r}");
        store.Put(Record("gone", "pin", placement: "pinned"), byUser: true);
        store.Put(Record("live", "pin", placement: "pinned"), byUser: true);
        store.OwnerGone("gone");
        Assert.True(store.IsOwnerGone("gone"));

        now += SurfaceStore.EndedTtl + TimeSpan.FromMinutes(1);
        var left = store.List();

        Assert.Equal("live", Assert.Single(left).OwnerProcessId);
        Assert.Equal(["gone/pin:expired"], removed);
        Assert.False(store.IsOwnerGone("gone"));
    }

    [Fact]
    public void AStoreFullOfEndedPins_MakesRoomForALiveOwner()
    {
        var store = new SurfaceStore();
        var big = SurfaceStore.MaxPayloadBytes;
        var n = 0;
        while (store.Put(Record("g" + n / SurfaceStore.MaxPerOwner, "s" + n, big, placement: "pinned"), byUser: true)
               == SurfaceStore.PutResult.Ok) n++;
        for (var o = 0; o <= n / SurfaceStore.MaxPerOwner; o++) store.OwnerGone("g" + o);

        Assert.Equal(SurfaceStore.PutResult.Ok, store.Put(Record("p-live", "x", big), byUser: true));
        Assert.NotNull(store.Get("p-live", "x"));
    }
}
