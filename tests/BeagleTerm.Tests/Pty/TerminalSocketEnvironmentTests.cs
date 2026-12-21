using BeagleTerm.Pty;
using Xunit;

namespace BeagleTerm.Tests.Pty;

public sealed class TerminalSocketEnvironmentTests
{
    [Fact]
    public void BothSpellings_PointAtTheSameSocketAndKey()
    {
        var env = new Dictionary<string, string>();
        TerminalSocketEnvironment.Apply(env, "/run/s.sock", "k3y", "sess-1");

        Assert.Equal("/run/s.sock", env["BEAGLE_SOCKET"]);
        Assert.Equal("/run/s.sock", env["BEAGLE_TERMINAL_SOCKET"]);
        Assert.Equal("k3y", env["BEAGLE_KEY"]);
        Assert.Equal("k3y", env["BEAGLE_TERMINAL_AUTH"]);
        Assert.Equal("sess-1", env["BEAGLE_SESSION"]);
    }
}
