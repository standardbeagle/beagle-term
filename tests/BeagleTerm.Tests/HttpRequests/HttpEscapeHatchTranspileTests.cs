using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer.Capabilities.Http;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// The documented escape hatches run the real program. <c>command curl …</c> is refused by the panel's
/// decision AND still runs as a bash line: the transpiler turns it into an invocation of curl rather
/// than leaving PowerShell to look for a command named <c>command</c>. <c>curl.exe …</c> is refused
/// and is a native program name PowerShell runs as it is.
/// </summary>
public sealed class HttpEscapeHatchTranspileTests
{
    [Fact]
    public void CommandCurl_IsNativeAndTranspiled()
    {
        const string line = "command curl -s https://example.test";
        Assert.False(HttpCommandLine.Decide(line).IsWidget);
        var transpiled = PowerShellHost.TranspileBashStatic(line);
        Assert.NotNull(transpiled);
        Assert.Contains("curl", transpiled);
    }

    [Fact]
    public void CurlExe_IsNative()
    {
        Assert.False(HttpCommandLine.Decide("curl.exe -s https://example.test").IsWidget);
    }
}
