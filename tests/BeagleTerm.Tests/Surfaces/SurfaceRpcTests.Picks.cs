using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Surfaces;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>
/// <c>surface.publish {pick: true}</c> and the wait on it (<c>tbl -PassThru</c>, <see cref="SurfacePick"/>). The life of the
/// wait is the statewalk model tbl-pick.kdl; here is what a model does not say: the shapes on the wire, who may ask, what
/// is refused, the bounds.
/// </summary>
public partial class SurfaceRpcTests
{
    private static object PickTable(int rows = 3) => With(Incidents(rows, "tbl"), "pick", true);

    private static Task<JsonElement> ShowAsync(Rig rig) =>
        CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true, window = true });

    private static async Task<string> PublishPickAsync(Rig rig, int rows = 3)
    {
        await ShowAsync(rig);
        var surface = Result(await CallAsync(rig, rig.Cli, "surface.publish", PickTable(rows))).GetProperty("surface");
        Assert.Equal("waiting", surface.GetProperty("pick").GetProperty("state").GetString());
        return surface.GetProperty("pick").GetProperty("id").GetString()!;
    }

    private static Task<JsonElement> WaitPickAsync(Rig rig, string pickId, object? window = null, int waitMs = 0) =>
        CallAsync(rig, rig.Cli, "surface.waitPick", new { name = "tbl", pickId, window, waitMs });

    private static Task<JsonElement> UsePickAsync(Rig rig, string pickId, params string[] rows) =>
        CallAsync(rig, rig.Gui, "surface.usePick", new { ownerProcessId = "p-agent", id = "tbl", pickId, rows });

    private static string State(JsonElement reply) => Result(reply).GetProperty("state").GetString()!;

    [Fact]
    public async Task APick_ReturnsTheTickedRows_InTheTablesOrder_AndTellsTheWindow()
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        Assert.Equal("waiting", State(await WaitPickAsync(rig, pick)));

        Assert.Equal(2, Result(await UsePickAsync(rig, pick, "inc-3", "inc-1")).GetProperty("used").GetInt32());

        var ended = Result(await WaitPickAsync(rig, pick, waitMs: 60_000));
        Assert.Equal("returned", ended.GetProperty("state").GetString());
        Assert.Equal(["inc-1", "inc-3"], ended.GetProperty("rows").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("returned", rig.Handler.Store.Get("p-agent", "tbl")!.Pick!.State);
        // A reply lost on the way is answered again.
        Assert.Equal("returned", State(await WaitPickAsync(rig, pick)));
    }

    [Fact]
    public async Task APick_NeedsAWindow_ATable_AndAnIdOnEveryRow()
    {
        var rig = NewRig();
        Assert.Equal("no-window", Reason(await CallAsync(rig, rig.Cli, "surface.publish", PickTable())));
        Assert.Empty(rig.Handler.Store.List());
        Assert.False(Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents())).GetProperty("window").GetBoolean());

        await ShowAsync(rig);
        Assert.Equal("pick-needs-ids", Reason(await CallAsync(rig, rig.Cli, "surface.publish", PickTable(rows: 0))));
        Assert.Equal("pick-needs-ids", Reason(await CallAsync(rig, rig.Cli, "surface.publish", new
        {
            name = "tbl", pick = true,
            document = new { kind = "table", title = "t", columns = new[] { "a" }, rows = new[] { new { cells = new { a = 1 } } } },
        })));
        Assert.True(Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents())).GetProperty("window").GetBoolean());
    }

    [Fact]
    public async Task UsingRows_IsTheUsersAct_AndTakesOnlyRowsOfTheTable()
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        var use = new { ownerProcessId = "p-agent", id = "tbl", pickId = pick, rows = new[] { "inc-1" } };
        Assert.True((await CallAsync(rig, rig.Cli, "surface.usePick", use)).TryGetProperty("error", out _));
        Assert.True((await CallAsync(rig, rig.Stranger, "surface.usePick", use)).TryGetProperty("error", out _));

        Assert.Equal("bad-rows", Reason(await UsePickAsync(rig, pick)));
        Assert.Equal("bad-rows", Reason(await UsePickAsync(rig, pick, "inc-9")));
        Assert.Equal("bad-rows", Reason(await UsePickAsync(rig, pick, "inc-1", "inc-1")));
        Assert.Equal("pick-ended", Reason(await UsePickAsync(rig, "pick-other", "inc-1")));
        Assert.Equal("waiting", State(await WaitPickAsync(rig, pick)));
    }

    [Fact]
    public async Task WaitingAndCancelling_AreTheOwners()
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        foreach (var method in new[] { "surface.waitPick", "surface.cancelPick" })
            Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, method, new { name = "tbl", pickId = pick })));
        // Another terminal learns nothing of it, and ends nothing.
        var (_, token) = SeedOther(rig);
        var other = new Dictionary<string, object?> { ["name"] = "tbl", ["pickId"] = pick, [ProcessTokens.Param] = token };
        Assert.Equal("unknown", State(await CallAsync(rig, rig.Stranger, "surface.waitPick", other)));
        Assert.False(Result(await CallAsync(rig, rig.Stranger, "surface.cancelPick", other)).GetProperty("cancelled").GetBoolean());

        Assert.True(Result(await CallAsync(rig, rig.Cli, "surface.cancelPick", new { name = "tbl", pickId = pick })).GetProperty("cancelled").GetBoolean());
        Assert.Equal("cancelled", State(await WaitPickAsync(rig, pick)));
        Assert.Equal("pick-ended", Reason(await UsePickAsync(rig, pick, "inc-1")));
    }

    [Theory]
    [InlineData("dismiss", "dismissed")]
    [InlineData("republish", "replaced")]
    [InlineData("desktop", "desktop-closed")]
    public async Task ClosingTheTable_EndsTheWait(string how, string reason)
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        if (how == "dismiss") Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "tbl", by = "user" }));
        if (how == "republish") Result(await CallAsync(rig, rig.Cli, "surface.publish", Incidents(1, "tbl")));
        if (how == "desktop") rig.Handler.Store.ClosePicksOf(["p-agent", "p-none"]);

        var ended = Result(await WaitPickAsync(rig, pick));
        Assert.Equal("closed", ended.GetProperty("state").GetString());
        Assert.Equal(reason, ended.GetProperty("reason").GetString());
        Assert.False(ended.TryGetProperty("rows", out _));
        // The table itself outlives its desktop, as one without ticks.
        Assert.Equal(how != "dismiss", rig.Handler.Store.Get("p-agent", "tbl") is { Pick: null });
    }

    [Fact]
    public async Task ATableFromThePrompt_IsDismissed_WithoutAnActQueuedForItsTerminal()
    {
        var rig = NewRig();
        await ShowAsync(rig);
        Result(await CallAsync(rig, rig.Cli, "surface.publish", With(Incidents(1, "tbl"), "carrier", "prompt")));
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "tbl", by = "user" }));
        Assert.Null(rig.Handler.Store.Get("p-agent", "tbl"));
        var events = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { waitMs = 0 })).GetProperty("events");
        Assert.Equal(0, events.GetArrayLength());
    }

    [Fact]
    public async Task AWaiter_IsToldThatTheWindowLeft_AndTheWaitStands()
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        var waiting = rig.Handler.Store.WaitPickAsync("p-agent", "tbl", pick, sawWindow: true, Bound, CancellationToken.None);
        rig.Handler.CleanupClient(rig.Gui.Client.Id);
        var (now, window) = await waiting.WaitAsync(Bound);
        Assert.Equal((SurfacePick.Waiting, false), (now.State, window));

        waiting = rig.Handler.Store.WaitPickAsync("p-agent", "tbl", pick, sawWindow: false, Bound, CancellationToken.None);
        await ShowAsync(rig);
        (now, window) = await waiting.WaitAsync(Bound);
        Assert.Equal((SurfacePick.Waiting, true), (now.State, window));
    }

    [Fact]
    public async Task AWaitNobodyWaitsOn_Ends_ButNotWhileSomeoneDoes()
    {
        var clock = new FakeTimeProvider();
        var store = new SurfaceStore { PickClock = clock };
        var rig = NewRig(store);
        var pick = await PublishPickAsync(rig);

        clock.Advance(SurfaceStore.PickGrace / 2);
        using var gone = new CancellationTokenSource();
        var waiting = store.WaitPickAsync("p-agent", "tbl", pick, true, Bound, gone.Token);
        clock.Advance(SurfaceStore.PickGrace * 3);
        Assert.False(waiting.IsCompleted);

        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        clock.Advance(SurfaceStore.PickGrace / 2);
        Assert.Equal(SurfacePick.Waiting, store.Get("p-agent", "tbl")!.Pick!.State);
        clock.Advance(SurfaceStore.PickGrace);
        Assert.Equal(SurfacePick.Cancelled, store.Get("p-agent", "tbl")!.Pick!.State);
        Assert.Equal("abandoned", (await store.WaitPickAsync("p-agent", "tbl", pick, true, TimeSpan.Zero, CancellationToken.None)).Pick.Reason);
    }

    [Fact]
    public async Task ALiveUpgrade_CarriesTheWait_AndAnotherDaemonKnowsNothingOfIt()
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        var clock = new FakeTimeProvider();
        var next = new SurfaceStore { PickClock = clock };
        next.ImportOwner(rig.Handler.Store.ExportOwner("p-agent")!);
        Assert.Equal(SurfaceStore.PickUse.Done, next.UsePick("p-agent", "tbl", pick, ["inc-2"]));
        Assert.Equal(["inc-2"], (await next.WaitPickAsync("p-agent", "tbl", pick, true, TimeSpan.Zero, CancellationToken.None)).Pick.Rows!);

        // Handed over after its end: the record still says how.
        var third = new SurfaceStore();
        third.ImportOwner(next.ExportOwner("p-agent")!);
        Assert.Equal(SurfacePick.Returned, (await third.WaitPickAsync("p-agent", "tbl", pick, true, TimeSpan.Zero, CancellationToken.None)).Pick.State);

        // Handed over while its waiter never comes back.
        var fourth = new SurfaceStore { PickClock = clock };
        fourth.ImportOwner(rig.Handler.Store.ExportOwner("p-agent")!);
        clock.Advance(SurfaceStore.PickGrace + TimeSpan.FromSeconds(1));
        Assert.Equal(SurfacePick.Cancelled, fourth.Get("p-agent", "tbl")!.Pick!.State);

        Assert.Equal(SurfaceStore.PickUnknown,
            (await new SurfaceStore().WaitPickAsync("p-agent", "tbl", pick, true, TimeSpan.Zero, CancellationToken.None)).Pick.State);
    }

    [Fact]
    public async Task ALiveUpgrade_CarriesHowAWaitEnded_AlsoWithoutItsTable()
    {
        var rig = NewRig();
        var pick = await PublishPickAsync(rig);
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "tbl", by = "user" }));
        var handed = JsonSerializer.Deserialize<HandedSurfaceOwner>(JsonSerializer.Serialize(rig.Handler.Store.ExportOwner("p-agent")!))!;
        var between = new SurfaceStore();
        between.ImportOwner(handed);
        // A second upgrade before the program is back.
        var next = new SurfaceStore();
        next.ImportOwner(between.ExportOwner("p-agent")!);
        var (end, _) = await next.WaitPickAsync("p-agent", "tbl", pick, true, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal((SurfaceStore.PickClosed, "dismissed"), (end.State, end.Reason));
    }

    [Fact]
    public async Task AfterALiveUpgrade_TheDonorsWindowCountsAsOpen_UntilItIsBackOrLate()
    {
        var clock = new FakeTimeProvider();
        var store = new SurfaceStore { PickClock = clock };
        var rig = NewRig(store);
        store.ExpectWindow();
        var reply = Result(await CallAsync(rig, rig.Cli, "surface.publish", PickTable()));
        Assert.True(reply.GetProperty("window").GetBoolean());
        var pick = reply.GetProperty("surface").GetProperty("pick").GetProperty("id").GetString()!;

        // Late: the waiter is told.
        var waiting = store.WaitPickAsync("p-agent", "tbl", pick, sawWindow: true, Bound, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        clock.Advance(SurfaceStore.WindowReturns);
        Assert.False((await waiting.WaitAsync(Bound)).Window);

        // Back: from then on its connection says.
        store.ExpectWindow();
        await ShowAsync(rig);
        Assert.True(store.HasWindow);
        rig.Handler.CleanupClient(rig.Gui.Client.Id);
        Assert.False(store.HasWindow);
    }

    [Fact]
    public async Task APost_CannotClaimToComeFromThePrompt()
    {
        var rig = NewRig();
        Assert.Equal("bad-carrier", Reason(await CallAsync(rig, rig.Cli, "surface.post",
            new { id = "q", kind = "table", title = "t", carrier = "prompt", data = new { rows = Array.Empty<object>() } })));
    }

    [Fact]
    public async Task EndedWaits_AreRemembered_UpToABound()
    {
        var now = DateTime.UtcNow;
        var store = new SurfaceStore(() => now = now.AddSeconds(1));
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { new { id = "1", cells = new { } } }, columns = Array.Empty<object>() });
        var first = SurfaceStore.NewPick();
        for (var i = 0; i <= SurfaceStore.MaxEndedPicks + 1; i++)
            store.PutAndGet(new SurfaceRecord("tbl", "p", new("p", "", null), "prompt", "table", "t", "panel", data, [], "live", 0, DateTime.UtcNow, 10)
                { Pick = i == 0 ? first : SurfaceStore.NewPick() });
        Assert.Equal(SurfaceStore.PickUnknown, (await store.WaitPickAsync("p", "tbl", first.Id, true, TimeSpan.Zero, CancellationToken.None)).Pick.State);
    }
}
