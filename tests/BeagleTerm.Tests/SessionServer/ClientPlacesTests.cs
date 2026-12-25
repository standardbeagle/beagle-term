using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Which place a connection gets (<see cref="ClientPlaces"/>; model tests/Statewalk/models/checked/client-places.kdl):
/// programs never use up the windows' places, and waiting programs never use up those of the ones that ask.
/// </summary>
[Collection("ProcessEnvironment")] // reads BEAGLE_MAX_CLIENTS, which others there set
public sealed class ClientPlacesTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly ClientPlaces _places;
    private readonly List<NoPlace> _refused = [];

    public ClientPlacesTests() => _places = new ClientPlaces(_time);

    private static JsonRpcRequest Ask(string method, object? args = null) =>
        JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;

    private ClientPlaces.Place Arrive()
    {
        var room = _places.ArriveAsync(CancellationToken.None);
        Assert.True(room.IsCompletedSuccessfully);
        return _places.Enter(_refused.Add);
    }

    private (ClientPlaces.Place Place, NoPlace? None) Connect(string method, object? args = null)
    {
        var place = Arrive();
        return (place, place.For(Ask(method, args), authenticated: true));
    }

    /// <summary>Agents take every place they can get, of both kinds.</summary>
    private void FillWithPrograms()
    {
        for (var i = 0; i < ClientPlaces.MaxWaits; i++) Assert.Null(Connect("operation.wait").None);
        for (var i = 0; i < ClientPlaces.MaxCalls; i++) Assert.Null(Connect("process.list").None);
    }

    [Theory]
    [InlineData("health")]
    [InlineData("server.capabilities")]
    public void WithEveryPlaceTakenByPrograms_AWindowGetsIn(string firstRequest)
    {
        FillWithPrograms();

        var (place, none) = Connect(firstRequest, new { place = "window" });

        Assert.Null(none);
        Assert.Equal(PlaceKind.Window, place.Kind);
    }

    [Fact]
    public void AWindowThatSaysSoWithItsKey_GetsAWindowsPlaceWithItsNextRequest()
    {
        FillWithPrograms();
        var place = Arrive();

        Assert.Null(place.For(Ask("auth", new { key = "k", place = "window" }), authenticated: false));
        Assert.Equal(PlaceKind.Arriving, place.Kind);
        Assert.Null(place.For(Ask("process.list"), authenticated: true));

        Assert.Equal(PlaceKind.Window, place.Kind);
    }

    [Fact]
    public void WithEveryWaitTaken_AWaitIsRefused_AndACallIsServed()
    {
        for (var i = 0; i < ClientPlaces.MaxWaits; i++) Connect("operation.wait");

        var (refused, none) = Connect("operation.wait");
        Assert.Equal(new NoPlace(PlaceKind.Wait, ClientPlaces.MaxWaits), none);
        Assert.Equal(PlaceKind.Arriving, refused.Kind); // to be closed
        Assert.Null(Connect("process.list").None);
    }

    [Fact]
    public void AProgramThatStartsToWait_GivesItsCallPlaceBack_OrKeepsItWhenTheWaitIsRefused()
    {
        var (starter, _) = Connect("process.spawn");
        Assert.Null(starter.For(Ask("operation.wait"), authenticated: true));
        Assert.Equal(0, _places.Held(PlaceKind.Call));
        Assert.Equal(1, _places.Held(PlaceKind.Wait));

        for (var i = 1; i < ClientPlaces.MaxWaits; i++) Connect("operation.wait");
        var (other, _) = Connect("process.spawn");
        Assert.Equal(PlaceKind.Wait, other.For(Ask("operation.wait"), authenticated: true)?.Kind);
        Assert.Equal(PlaceKind.Call, other.Kind);
        Assert.Null(other.For(Ask("operation.get"), authenticated: true));
    }

    [Theory]
    [InlineData("msg.recv", 5000, true)]
    [InlineData("msg.recv", 0, false)]
    [InlineData("events.subscribe", null, true)]
    [InlineData("process.watch", null, true)]
    [InlineData("process.createReadonly", null, true)]
    [InlineData("operation.get", null, false)]
    public void WhatCountsAsWaiting(string method, int? waitMs, bool waits) =>
        Assert.Equal(waits, ClientPlaces.IsWait(waitMs is { } ms ? Ask(method, new { waitMs = ms }) : Ask(method)));

    [Fact]
    public void AMachineHeldForAsLongAsTheConnectionLasts_CountsAsWaiting()
    {
        Assert.True(ClientPlaces.IsWait(Ask("fleet.lease", new { target = "m", whileConnected = true })));
        Assert.False(ClientPlaces.IsWait(Ask("fleet.lease", new { target = "m" })));
    }

    [Fact]
    public void AMessageHeldUntilTheTerminalIsReady_CountsAsWaiting()
    {
        Assert.True(ClientPlaces.IsWait(Ask("msg.send", new { to = "p", mode = "typed", whenReady = true })));
        Assert.False(ClientPlaces.IsWait(Ask("msg.send", new { to = "p" })));
    }

    /// <summary>A refused stop is followed by a kill, and a refused probe reads as no server at all.</summary>
    [Theory]
    [InlineData("health")]
    [InlineData("server.capabilities")]
    [InlineData("server.shutdown")]
    [InlineData("server.upgrade")]
    [InlineData("client.supersede")]
    public void AFullServer_StillAnswersHowItIs_AndCanBeToldToStop(string method)
    {
        FillWithPrograms();

        var (place, none) = Connect(method);

        Assert.Null(none);
        Assert.Equal(PlaceKind.Upkeep, place.Kind);
        _time.Advance(ClientPlaces.ArrivingFor); // an upgrade takes longer than that
        Assert.Empty(_refused);
    }

    [Fact]
    public void AfterUpkeep_AConnectionNeedsThePlaceOfWhatItIs()
    {
        FillWithPrograms();
        var (place, _) = Connect("health");

        Assert.Equal(PlaceKind.Call, place.For(Ask("process.list"), authenticated: true)?.Kind);
        Assert.Equal(PlaceKind.Upkeep, place.Kind); // it keeps the connection, and can ask again
        Assert.Null(place.For(Ask("surface.list", new { window = true }), authenticated: true));
        Assert.Equal(PlaceKind.Window, place.Kind);
        Assert.Equal(0, _places.Held(PlaceKind.Upkeep));
    }

    [Fact]
    public void WindowsAreCountedToo()
    {
        for (var i = 0; i < ClientPlaces.MaxWindows; i++) Assert.Null(Connect("health", new { place = "window" }).None);

        Assert.Equal(new NoPlace(PlaceKind.Window, ClientPlaces.MaxWindows), Connect("health", new { place = "window" }).None);
    }

    [Fact]
    public void ATerminalsProgramThatSaysWindow_IsAProgram()
    {
        var token = ProcessTokens.Issue("p-places");
        try
        {
            var (place, _) = Connect("surface.list", new { window = true, callerToken = token });
            Assert.Equal(PlaceKind.Call, place.Kind);
        }
        finally { ProcessTokens.Revoke("p-places"); }
    }

    [Fact]
    public async Task WithNoRoomToArrive_TheNextConnectionWaits_AndGetsInWhenOneHasSaidWhatItIs()
    {
        var arriving = Enumerable.Range(0, ClientPlaces.MaxArriving).Select(_ => Arrive()).ToArray();
        var next = _places.ArriveAsync(CancellationToken.None);
        Assert.False(next.IsCompleted);

        arriving[0].For(Ask("process.list"), authenticated: true);

        await next.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public void OneThatSaysNothing_IsCountedAsAProgram_OrRefusedWhenThereIsNoPlace()
    {
        var silent = Arrive();
        _time.Advance(ClientPlaces.ArrivingFor);
        Assert.Equal(PlaceKind.Call, silent.Kind);

        for (var i = 1; i < ClientPlaces.MaxCalls; i++) Connect("process.list");
        Arrive();
        _time.Advance(ClientPlaces.ArrivingFor);
        Assert.Equal(PlaceKind.Call, Assert.Single(_refused).Kind);
    }

    [Fact]
    public void LeavingGivesThePlaceBackOnce()
    {
        var (place, _) = Connect("process.list");
        var arriving = Arrive();

        place.Dispose();
        place.Dispose();
        arriving.Dispose();
        _time.Advance(ClientPlaces.ArrivingFor);

        Assert.Equal(0, _places.Held(PlaceKind.Call));
        Assert.Equal(0, _places.Held(PlaceKind.Arriving));
        Assert.Empty(_refused);
    }
}
