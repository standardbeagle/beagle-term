using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>server.capabilities</c> answers from the daemon's own dispatch table: every method it serves and
/// every feature a handler declared beside the method that implements it — never a list kept apart
/// from the code, which is what lets <c>bctl capabilities</c> report it without drifting.
/// </summary>
public sealed class ServerCapabilitiesTests
{
    [Fact]
    public async Task TheAnswerIsTheDispatchTable_WithTheFeaturesHandlersDeclared()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            var methods = server.RegisteredMethods().ToHashSet(StringComparer.Ordinal);
            var reply = ServerCapabilities.Build(server.RegisteredMethods(), server.RegisteredFeatures(), window: false,
                BeagleTerm.SessionServer.SessionServer.InstanceId);

            // Itself, and what agnt asked about: term watch rides process.watch, open --panel window.call.
            Assert.Contains(ServerCapabilities.Method, reply.Methods);
            Assert.Contains("process.watch", reply.Methods);
            Assert.Contains("window.call", reply.Methods);
            Assert.Contains("msg.send", reply.Methods);
            Assert.Contains("msg.send.whenReady", reply.Features);
            // Status badges: set on process.reportActivity, pressed through process.pressBadge.
            Assert.Contains("process.pressBadge", reply.Methods);
            Assert.Contains("process.reportActivity.badges", reply.Features);
            // Read-only terminals: made with process.createReadonly, fed with process.feed.
            Assert.Contains("process.createReadonly", reply.Methods);
            Assert.Contains("process.feed", reply.Methods);
            Assert.Contains("process.createReadonly.feed", reply.Features);
            // Browser watch: browser.watch streams a panel's telemetry; bodies is its opt-in.
            Assert.Contains("browser.watch", reply.Methods);
            Assert.Contains("browser.watch.bodies", reply.Features);
            // A remote window (the web host relaying a paired device) is kept from local-window acts: the web host
            // declares one on a remote host only when the daemon says so (RemoteHostWatch).
            Assert.Contains(BeagleTerm.App.RemoteAccess.RemoteHostWatch.RemoteWindowFeature, reply.Features);
            Assert.Equal(BeagleTerm.SessionServer.SessionServer.RemoteWindowFeature, BeagleTerm.App.RemoteAccess.RemoteHostWatch.RemoteWindowFeature);

            // W5: a relay types for a phone only into a daemon that applies the device input rules (ScreenHandler).
            Assert.Contains(BeagleTerm.App.Handlers.ScreenHandler.DeviceInputFeature, reply.Features);
            Assert.Equal(BeagleTerm.SessionServer.ProcessRpcHandler.DeviceInputFeature, BeagleTerm.App.Handlers.ScreenHandler.DeviceInputFeature);

            Assert.Contains(BeagleTerm.App.Handlers.ScreenHandler.AtPromptInputFeature, reply.Features);
            Assert.Equal(BeagleTerm.SessionServer.ProcessRpcHandler.AtPromptInputFeature, BeagleTerm.App.Handlers.ScreenHandler.AtPromptInputFeature);

            // Exactly the dispatch table: nothing added, nothing missing, sorted and unique.
            Assert.Equal(methods.Order(StringComparer.Ordinal), reply.Methods);
            Assert.Equal(reply.Features.Distinct().Order(StringComparer.Ordinal), reply.Features);

            Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId, reply.InstanceId);
            Assert.Equal(Environment.ProcessId, reply.Pid);
            Assert.False(string.IsNullOrWhiteSpace(reply.Version));
            Assert.False(reply.Window);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public void AFeatureIsReportedOnlyWhereAHandlerDeclaredIt()
    {
        var reply = ServerCapabilities.Build(new[] { "b.m", "a.m", "a.m" }, new[] { "x.f", "x.f" }, window: true, "id1");
        Assert.Equal(new[] { "a.m", "b.m" }, reply.Methods);
        Assert.Equal(new[] { "x.f" }, reply.Features);
        Assert.True(reply.Window);
        Assert.Equal("id1", reply.InstanceId);
    }
}

/// <summary>The RPC itself, over an in-process wire client.</summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class ServerCapabilitiesRpcTests
{
    [Fact]
    public async Task OverTheWire_TheRpcAnswersWithTheSameShape()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var result = (await client.RequestAsync(ServerCapabilities.Method)).GetProperty("result");

            Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId, result.GetProperty("instanceId").GetString());
            Assert.False(result.GetProperty("window").GetBoolean());
            Assert.False(string.IsNullOrEmpty(result.GetProperty("version").GetString()));
            Assert.False(string.IsNullOrEmpty(result.GetProperty("instance").GetString()));
            Assert.Contains(result.GetProperty("methods").EnumerateArray(), m => m.GetString() == "process.watch");
            Assert.Contains(result.GetProperty("features").EnumerateArray(), f => f.GetString() == "msg.send.whenReady");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
