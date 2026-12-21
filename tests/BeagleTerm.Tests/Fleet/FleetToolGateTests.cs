using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>No test reaches a real runner: every production way of starting a fleet tool is refused in this assembly.</summary>
public sealed class FleetToolGateTests
{
    [Fact]
    public void TheGate_IsClosed_ForTheWholeTestAssembly() => Assert.True(FleetToolGate.IsClosed);

    /// <summary>
    /// And for every daemon a test starts in its own process: a test that started a real one (LocalSessionBridge) left its
    /// fleet poller free to ssh into the machines of the developer's inventory, and the ssh in flight when that daemon was
    /// stopped outlived the run. A child inherits this from the test host.
    /// </summary>
    [Fact]
    public void EveryChildProcess_InheritsAClosedGate() =>
        Assert.Equal("off", Environment.GetEnvironmentVariable(FleetToolGate.OffVariable));

    [Theory]
    [InlineData("off", true)]
    [InlineData(" OFF ", true)]
    [InlineData("on", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheSwitch_ClosesOnlyOnOff(string? value, bool closes) => Assert.Equal(closes, FleetToolGate.SaysOff(value));

    [Theory]
    [InlineData("local")]
    [InlineData("ssh")]
    public async Task AProductionTransport_StartsNoTman(string kind)
    {
        ITmanTransport transport = kind == "local" ? new LocalTmanTransport("testbox") : new SshTmanTransport("runner", "runner");
        var before = FleetToolGate.Refusals;
        var r = await TmanExec.RunAsync(transport, ["kill", "nothing-real", "--reason", "test"], TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(FleetToolGate.Refused, r.Stderr);
        Assert.True(r.StartFailed);
        Assert.True(FleetToolGate.Refusals > before);
    }

    [Fact]
    public async Task FleetRun_IsNotStartedEither()
    {
        var r = await TmanExec.RunProgramAsync(new LocalTmanTransport("testbox"), "fleet-run", ["--help"], TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(FleetToolGate.Refused, r.Stderr);
    }

    [Fact]
    public void TheProductionHoldLauncher_StartsNoTmanHold()
    {
        var before = FleetToolGate.Refusals;
        Assert.Null(new ProcessHoldLauncher().Start("tman", ["hold", "--json"], null, _ => { }));
        Assert.True(FleetToolGate.Refusals > before);
    }

    /// <summary>A new way to start a process in the fleet code goes through the gate, or this fails.</summary>
    [Fact]
    public void EveryProcessStart_InTheFleetCode_AsksTheGate()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BeagleTerm.sln"))) root = root.Parent;
        var dir = Path.Combine(root!.FullName, "src", "BeagleTerm.SessionServer", "Fleet");
        var ungated = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f) is var s && s.Contains("Process.Start(") && !s.Contains("FleetToolGate.Allows("))
            .Select(Path.GetFileName).ToList();
        Assert.Empty(ungated);
    }
}
