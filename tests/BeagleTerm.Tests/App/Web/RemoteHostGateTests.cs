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
    [InlineData("process:describe-work")]
    public void AReadOfARemoteHost_IsAllowedForObserve(string type)
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], type, P(new { sessionManagerId = Route })));
    }

    [Theory]
    [InlineData("post:answer")]
    [InlineData("project:answerPrompt")]
    [InlineData("post:dismiss")]
    [InlineData("post:snooze")]
    [InlineData("surface:dismiss")]
    [InlineData("process:settle-outcome")]
    [InlineData("process:set-attention")]
    public void AnAnswerToARemoteHost_NeedsRespond(string type)
    {
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], type, P(new { sessionManagerId = Route, id = "n1" })));
        Assert.Null(DeviceGate.Refuse(Phone, type, P(new { sessionManagerId = Route, id = "n1" })));
    }

    /// <summary>A phone may have the computer open one of that computer's own pages, from a terminal's link; any other it opens itself.</summary>
    [Theory]
    [InlineData("http://localhost:5173/a?b=c", null)]
    [InlineData("https://127.0.0.1/", null)]
    [InlineData("http://[::1]:3000/", null)]
    [InlineData("http://0.0.0.0:3000/", null)]
    [InlineData("http://app.localhost:3000/", null)]
    [InlineData("http://evillocalhost/", "address")]
    [InlineData("https://example.com/", "address")]
    [InlineData("http://localhost.example.com/", "address")]
    [InlineData("http://localhost@example.com/", "address")]
    [InlineData("http://user:pw@localhost/", "address")]
    [InlineData("http://192.168.0.1/", "address")]
    [InlineData("file://localhost/etc/hosts", "address")]
    [InlineData("javascript:alert(1)", "address")]
    [InlineData("", "address")]
    public void OpeningAPageOnTheComputer_IsForItsOwnPagesOnly(string url, string? refused)
    {
        Assert.Equal(refused, DeviceGate.Refuse(Phone, "process:open-url", P(new { processId = "p-1", url, sessionManagerId = Route })));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "process:open-url", P(new { processId = "p-1", url })));
        Assert.Equal("address", DeviceGate.Refuse(Phone, "process:open-url", P(new { url })));
        var tooLong = "http://localhost/" + new string('a', 2048);
        Assert.Equal("address", DeviceGate.Refuse(Phone, "process:open-url", P(new { processId = "p-1", url = tooLong })));
        Assert.True(DeviceGate.MaySend("process:open-url:result"));
    }

    /// <summary>
    /// The phone clears its inbox with the desktop window's own writes, so a cleared row is gone in every window and
    /// after a reload: a post with <c>post:dismiss</c>, an agent's ended turn with <c>process:settle-outcome</c> (which
    /// the gate refused, so a "Finished its turn" row could not be cleared from a phone at all). Its reply reaches the
    /// device; a phone with only observe may not clear.
    /// </summary>
    [Fact]
    public void ClearingAnEndedTurn_IsARespondWrite_AndItsReplyReachesTheDevice()
    {
        Assert.Null(DeviceGate.Refuse(Phone, "process:settle-outcome", P(new { processId = "p-1" })));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "process:settle-outcome", P(new { processId = "p-1" })));
        Assert.True(WebHost.Gate.AllowedTypes!.Contains("process:settle-outcome"));
        Assert.True(DeviceGate.MaySend("process:settle-outcome:result"));
        Assert.True(DeviceGate.MaySend("process:settle-outcome:error"));
    }

    /// <summary>
    /// "New terminal here" starts the user's shell, which is as much power as typing into any shell: only the Full
    /// terminal scope sends it — never observe or respond alone — on this computer and on a remote host alike, and
    /// its reply reaches the device.
    /// </summary>
    [Fact]
    public void ANewTerminal_IsTheFullTerminalScopesAlone_AndItsReplyReachesTheDevice()
    {
        var local = P(new { project = "repo:/w/demo" });
        var remote = P(new { project = "repo:/w/demo", sessionManagerId = Route });
        foreach (var payload in new[] { local, remote })
        {
            Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "process:spawnInProject", payload));
            Assert.Equal("scope", DeviceGate.Refuse(Phone, "process:spawnInProject", payload));
            Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Approve], "process:spawnInProject", payload));
            Assert.Null(DeviceGate.Refuse([.. Phone, DeviceGate.Terminal], "process:spawnInProject", payload));
        }
        Assert.True(WebHost.Gate.AllowedTypes!.Contains("process:spawnInProject"));
        Assert.True(DeviceGate.MaySend("process:spawnInProject:result"));
        Assert.True(DeviceGate.MaySend("process:spawnInProject:error"));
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
