using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A method a handler registers is a method the daemon routes. <c>project.summary</c> and <c>turn.report</c> were
/// registered, advertised by <c>server.capabilities</c> and green in their handler's own tests, and answered
/// "method not found" on every daemon: dispatch went by prefix, <c>project.</c> belonged to the project registry's
/// handler and <c>turn.</c> to nobody. So the dock's project view never appeared (the window read the answer as "too
/// old to summarize") and no prompt was ever recorded. These go through the real <see cref="SessionServer.DispatchAsync"/>.
/// </summary>
public sealed class DaemonRoutingTests
{
    [Fact]
    public async Task EveryRegisteredMethod_IsRoutedToTheHandlerThatRegisteredIt()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            Assert.Empty(server.AmbiguousMethods());
            var unrouted = server.RegisteredWork().Select(kv => kv.Key)
                .Where(m => m is not ("health" or "auth" or "server.shutdown" or "server.capabilities")
                    && m != BeagleTerm.SessionServer.SessionServer.UpgradeMethod
                    && m != BeagleTerm.SessionServer.SessionServer.ClientSupersedeMethod)
                .Where(m => server.HandlerFor(m) is null).ToList();
            Assert.Empty(unrouted);
            Assert.NotNull(server.HandlerFor("project.summary"));
            Assert.NotNull(server.HandlerFor("turn.report"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.ProjectWork.ProjectWorkRpcHandler>(server.HandlerFor("project.work"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.ProjectWork.ProjectWorkRpcHandler>(server.HandlerFor("project.attention"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.ProjectWork.ProjectOverviewRpcHandler>(server.HandlerFor("project.overview"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.ProjectWork.ProjectGoalRpcHandler>(server.HandlerFor("project.goals"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.ProjectWork.ProjectGoalRpcHandler>(server.HandlerFor("goal.suggest"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.MachineOutlook.MachineOutlookRpcHandler>(server.HandlerFor("machines.outlook"));
            Assert.IsType<BeagleTerm.SessionServer.Capabilities.AccountOutlook.AccountOutlookRpcHandler>(server.HandlerFor("accounts.outlook"));
            Assert.NotSame(server.HandlerFor("project.list"), server.HandlerFor("project.summary"));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("project.summary", """{"window":true}""")]
    [InlineData("turn.report", """{"event":"stop"}""")]
    [InlineData("project.list", "{}")]
    public async Task TheProjectViewMethods_ReachTheirHandler_ThroughTheDaemonsDispatch(string method, string args)
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var output = new MemoryStream();
            var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
            client.SetAuthenticated();
            var request = JsonRpcProtocol.TryParseRequest($$"""{"jsonrpc":"2.0","id":7,"method":"{{method}}","params":{{args}}}""")!;

            await server.DispatchAsync(client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

            var reply = ResponseFor(output, 7);
            if (reply.TryGetProperty("error", out var error))
            {
                Assert.NotEqual(JsonRpcProtocol.MethodNotFound, error.GetProperty("code").GetInt32());
                // turn.report without a terminal's token is refused by the handler, which is how we know it got there.
                Assert.Equal("turn.report", method);
                Assert.Equal(CallerIdentity.NoIdentity.Reason, error.GetProperty("data").GetProperty("reason").GetString());
            }
            else if (method == "project.summary")
            {
                Assert.Equal(JsonValueKind.Array, reply.GetProperty("result").GetProperty("projects").ValueKind);
            }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    private static JsonElement ResponseFor(MemoryStream output, int id)
    {
        foreach (var line in Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line.Trim());
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.GetInt32() == id)
                return doc.RootElement.Clone();
        }
        Assert.Fail($"No response with id {id}:\n{Encoding.UTF8.GetString(output.ToArray())}");
        return default;
    }
}
