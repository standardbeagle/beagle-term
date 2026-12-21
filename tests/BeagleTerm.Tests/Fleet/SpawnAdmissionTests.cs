using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Who waits for an agent slot (<see cref="SpawnAdmission"/>): the user's own spawns from the window start at once;
/// anything an agent or a launcher asks for waits. Decided from the caller's identity, never from a claim.
/// </summary>
public sealed class SpawnAdmissionTests
{
    private static JsonRpcRequest Spawn(object args) =>
        new(1, "process.spawn", JsonSerializer.SerializeToElement(args));

    private static readonly Caller Window = new(null, IsWindow: true);
    private static readonly Caller WindowOnThePhone = new(null, IsWindow: true, WindowOrigin.Remote);
    private static readonly Caller Terminal = new("0123456789abcdef", IsWindow: false);
    private static readonly Caller Nobody = new(null, IsWindow: false);

    [Fact]
    public void ACommandTheUserTypesInTheWindow_StartsAtOnce()
    {
        Assert.Equal(SpawnAdmission.Rule.StartsAtOnce, SpawnAdmission.Decide(Window, Spawn(new { command = "claude" })));
        Assert.Equal(SpawnAdmission.Rule.StartsAtOnce, SpawnAdmission.Decide(WindowOnThePhone, Spawn(new { command = "claude" })));
    }

    [Fact]
    public void ATerminalsOwnCall_Waits() =>
        Assert.Equal(SpawnAdmission.Rule.Waits, SpawnAdmission.Decide(Terminal, Spawn(new { command = "claude", callerToken = "t" })));

    [Fact]
    public void AConnectionThatIsNoWindow_Waits() =>
        Assert.Equal(SpawnAdmission.Rule.Waits, SpawnAdmission.Decide(Nobody, Spawn(new { command = "claude" })));

    [Theory]
    [InlineData("template")]
    [InlineData("rerun")]
    public void ALaunchTheUserClickedInTheWindow_StartsAtOnce(string launch) =>
        Assert.Equal(SpawnAdmission.Rule.StartsAtOnce,
            SpawnAdmission.Decide(Window, Spawn(new { command = "claude", launch, byUser = true })));

    [Fact]
    public void ALaunchTheDaemonMakesItself_Waits()
    {
        // A backlog drain or an operation re-run after a replace: a launch with no click behind it.
        Assert.Equal(SpawnAdmission.Rule.Waits, SpawnAdmission.Decide(Window, Spawn(new { command = "claude", launch = "operation" })));
        // The daemon's own relay client is no window, so a re-run that carried the original's byUser still waits.
        Assert.Equal(SpawnAdmission.Rule.Waits, SpawnAdmission.Decide(Nobody, Spawn(new { command = "claude", launch = "operation", byUser = true })));
    }

    [Fact]
    public void ByUser_FromATerminal_BuysNothing() =>
        Assert.Equal(SpawnAdmission.Rule.Waits,
            SpawnAdmission.Decide(Terminal, Spawn(new { command = "claude", launch = "template", byUser = true, callerToken = "t" })));

    [Theory]
    [InlineData("callerToken")]   // a token this daemon did not issue: still a terminal asking, not the user
    [InlineData("onBehalfOf")]    // the window relaying for a terminal
    [InlineData("launch")]        // a launch with no click behind it
    public void TheWindowAskingForSomeoneElse_Waits(string field)
    {
        var args = new Dictionary<string, object> { ["command"] = "claude", [field] = field == "onBehalfOf" ? new { processId = "p" } : "x" };
        Assert.Equal(SpawnAdmission.Rule.Waits, SpawnAdmission.Decide(Window, Spawn(args)));
    }
}
