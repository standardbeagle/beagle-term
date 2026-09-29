using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="WebSocketTransport.IsAllowedOrigin"/> must reject a browser page served from any
/// local dev server that is not the app's own frontend — accepting "any localhost port" would
/// let any local web page drive the backend (arbitrary code execution via terminal:execute /
/// process.spawn).
/// </summary>
[Collection("ProcessEnvironment")] // mutates the allowed-origin-port variable
public sealed class WebSocketTransportOriginTests
{
    [Fact]
    public void NoOrigin_Allowed()
    {
        Assert.True(WebSocketTransport.IsAllowedOrigin(null));
        Assert.True(WebSocketTransport.IsAllowedOrigin(""));
    }

    [Theory]
    [InlineData("http://localhost:5273")]
    [InlineData("http://127.0.0.1:5273")]
    public void DefaultFrontendOrigin_Allowed(string origin)
    {
        Assert.True(WebSocketTransport.IsAllowedOrigin(origin));
    }

    [Theory]
    [InlineData("http://localhost:4000")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://localhost:5280")]
    public void OtherLocalPort_Rejected(string origin)
    {
        Assert.False(WebSocketTransport.IsAllowedOrigin(origin));
    }

    [Theory]
    [InlineData("https://evil.example.com")]
    [InlineData("http://evil.example.com:5273")]
    [InlineData("not-a-uri")]
    public void NonLoopbackOrigin_Rejected(string origin)
    {
        Assert.False(WebSocketTransport.IsAllowedOrigin(origin));
    }

    [Fact]
    public void ConfiguredExtraPort_Allowed()
    {
        var previous = Environment.GetEnvironmentVariable(WebSocketTransport.AllowedOriginPortEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(WebSocketTransport.AllowedOriginPortEnvVar, "4321");
            Assert.True(WebSocketTransport.IsAllowedOrigin("http://localhost:4321"));
            Assert.False(WebSocketTransport.IsAllowedOrigin("http://localhost:9999"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WebSocketTransport.AllowedOriginPortEnvVar, previous);
        }
    }
}
