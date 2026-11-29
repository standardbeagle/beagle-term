using Xunit;
using BeagleTerm.PowerShell.Network;

namespace BeagleTerm.Tests.PowerShell.NetworkTests;

/// <summary>
/// <c>ss -p</c>'s process column with a name that has a space in it. The parsers split the line on
/// spaces and read <c>pid=</c> from the token that began with <c>users:</c>, which for
/// <c>"Web Content"</c> was <c>users:(("Web</c> — the connection came back with no process.
/// </summary>
public class SsParsingTests
{
    [Fact]
    public void Connection_FromAProcessWithASpaceInItsName_KeepsItsPid()
    {
        const string output =
            "Netid State Recv-Q Send-Q Local Address:Port Peer Address:Port Process\n" +
            "tcp   ESTAB 0      0      127.0.0.1:5000     127.0.0.1:40000   users:((\"Web Content\",pid=4242,fd=31))\n";

        var entry = Assert.Single(NetworkService.ParseSsConnections(output));

        Assert.Equal(5000, entry.LocalPort);
        Assert.Equal(4242, entry.ProcessId);
    }

    [Fact]
    public void Listener_FromAProcessWithASpaceInItsName_KeepsItsPid()
    {
        const string output =
            "State  Recv-Q Send-Q Local Address:Port Peer Address:Port Process\n" +
            "LISTEN 0      128    0.0.0.0:7000       0.0.0.0:*         users:((\"tmux: server\",pid=77,fd=5))\n";

        var entry = Assert.Single(NetworkService.ParseSsListeners(output, isTcp: true));

        Assert.Equal(7000, entry.Port);
        Assert.Equal(77, entry.ProcessId);
    }

    [Theory]
    [InlineData("users:((\"a\",pid=12,fd=3))", 12)]
    [InlineData("users:((\"x pid=9\",pid=12,fd=3))", 12)]
    [InlineData("no process column", null)]
    [InlineData("users:((\"a\",fd=3))", null)]
    public void Pid_IsTheOneAfterTheName(string line, int? expected)
        => Assert.Equal(expected, NetworkService.ExtractPidFromUsers(line));
}
