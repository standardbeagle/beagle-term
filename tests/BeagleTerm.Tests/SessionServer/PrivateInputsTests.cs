using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>What a server takes from outside is what it was named, never what happens to be there.</summary>
public class PrivateInputsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("relative/file")]
    public void TheSlowStartFile_IsOnlyAnAbsolutePath(string? value) => Assert.Null(SlowStartForTests.FileFrom(value));

    [Fact]
    public void TheSlowStartFile_IsTheOneTheVariableNames()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "slow-start"));
        Assert.Equal(path, SlowStartForTests.FileFrom(path));
    }

    /// <summary>A handover goes to the successor that was started; without a pid to compare (0: the tests) to whoever connects.</summary>
    [Theory]
    [InlineData(4242, 4242u, true)]
    [InlineData(4242, 1u, false)]
    [InlineData(4242, null, false)]
    [InlineData(0, null, true)]
    [InlineData(0, 1u, true)]
    public void AHandover_IsAcceptedOnlyFromTheSuccessor(int adopterPid, uint? clientPid, bool accepted) =>
        Assert.Equal(accepted, PipeHandoverWire.RefusalFor(adopterPid, clientPid) is null);
}
