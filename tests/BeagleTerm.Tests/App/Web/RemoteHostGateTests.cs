using System.Text.Json;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The device gate for remote hosts (W3-contract.md §3.3): a phone may list the hosts and is told when they
/// change; a read or answer it sends to a remote host is the same type it sends to this computer, addressed by
/// the host's route id, and is judged exactly as that type is — including the rule that a session server's own
/// question (consent, overuse) is never acted on from a phone.
/// </summary>
public sealed class RemoteHostGateTests
{
    private static readonly string[] Phone = [DeviceGate.Observe, DeviceGate.Respond];
    private const string Route = "host:me@box:22";
    private static JsonElement P(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void TheHostList_IsAnObserveRead_AndItsReplyAndPushReachTheDevice()
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], "hosts:list", P(new { })));
        Assert.True(WebHost.Gate.AllowedTypes!.Contains("hosts:list"));
        Assert.True(DeviceGate.MaySend("hosts:list:result"));
        Assert.True(DeviceGate.MaySend("hosts:changed"));
        Assert.True(DeviceGate.Pushes.Contains("hosts:changed"));
    }

    [Theory]
    [InlineData("post:list")]
    [InlineData("surface:list")]
    [InlineData("project:list")]
    [InlineData("process:listActivity")]
    [InlineData("process:preview")]
    public void AReadOfARemoteHost_IsAllowedForObserve(string type)
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], type, P(new { sessionManagerId = Route })));
    }

    [Theory]
    [InlineData("post:answer")]
    [InlineData("post:dismiss")]
    [InlineData("surface:dismiss")]
    public void AnAnswerToARemoteHost_NeedsRespond(string type)
    {
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], type, P(new { sessionManagerId = Route, id = "n1" })));
        Assert.Null(DeviceGate.Refuse(Phone, type, P(new { sessionManagerId = Route, id = "n1" })));
    }

    [Fact]
    public void ARemoteSessionServersOwnQuestion_IsNotActedOnFromThePhone_EitherAsAnyOther()
    {
        Assert.Equal("approve", DeviceGate.Refuse(Phone, "surface:action", P(new { sessionManagerId = Route, id = "beagle-consent-1" })));
        Assert.Null(DeviceGate.Refuse(Phone, "surface:action", P(new { sessionManagerId = Route, id = "agent-plan-7" })));
    }

    [Theory]
    [InlineData("sm:connect")]
    [InlineData("connection:replaceServer")]
    [InlineData("workspace:connect")]
    [InlineData("auth:respond")]
    public void NothingThatConnectsOrChangesAHost_IsOnAnyList(string type)
    {
        Assert.False(WebHost.Gate.AllowedTypes!.Contains(type));
    }

    [Fact]
    public void TheWebHostWatchesRemoteHosts_AsARemoteWindow()
    {
        Assert.True(WebHost.RouterOptions.RemoteHosts);
        Assert.True(WebHost.RouterOptions.RemoteWindow);
    }
}
