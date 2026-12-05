using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>Who may announce or cancel a shutdown (AGENTS.md security requirement 6), and what the wire answers.</summary>
public sealed class ShutdownRpcHandlerTests
{
    private sealed class Host : IShutdownHost
    {
        public IReadOnlyList<ShutdownTerminal> Terminals() => [new("p1", "%1", "claude", "working")];
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) => Task.FromResult(true);
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;
    }

    private static (ShutdownRpcHandler Handler, ShutdownPlanner Planner, ServerClient Client, MemoryStream Wire) Make()
    {
        var planner = new ShutdownPlanner(new Host(), new FakeTimeProvider(), startTimer: false);
        var wire = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(wire) { AutoFlush = true });
        return (new ShutdownRpcHandler(planner), planner, client, wire);
    }

    private static JsonRpcRequest Request(string method, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new JsonRpcRequest(1, method, doc.RootElement.Clone());
    }

    private static string Reply(MemoryStream wire) => System.Text.Encoding.UTF8.GetString(wire.ToArray());

    [Fact]
    public async Task ATerminalPresentingItsToken_IsRefused_ToAnnounceAndToCancel_AndNothingStarts()
    {
        var (handler, planner, client, wire) = Make();
        var token = ProcessTokens.Issue("p-agent-" + Guid.NewGuid().ToString("N"));

        await handler.HandleAsync(ShutdownRpcHandler.Announce, client,
            Request(ShutdownRpcHandler.Announce, $$"""{"callerToken":"{{token}}","immediately":true}"""), CancellationToken.None);
        Assert.Contains("terminal-refused", Reply(wire));
        Assert.Null(planner.Current());
    }

    [Fact]
    public async Task ATerminalCannotCancelAPlan()
    {
        var (handler, planner, client, wire) = Make();
        await planner.AnnounceAsync(new ShutdownRequest("stop", "r", TimeSpan.FromSeconds(30), false, false, null, "window"));
        var token = ProcessTokens.Issue("p-agent-" + Guid.NewGuid().ToString("N"));

        await handler.HandleAsync(ShutdownRpcHandler.Cancel, client,
            Request(ShutdownRpcHandler.Cancel, $$"""{"callerToken":"{{token}}"}"""), CancellationToken.None);

        Assert.Contains("terminal-refused", Reply(wire));
        Assert.NotNull(planner.Current());
    }

    [Fact]
    public async Task AConnectionThatEverPresentedAToken_StaysRefused_EvenWithoutOneLater()
    {
        var (handler, _, client, wire) = Make();
        var token = ProcessTokens.Issue("p-agent-" + Guid.NewGuid().ToString("N"));
        await handler.HandleAsync(ShutdownRpcHandler.Announce, client,
            Request(ShutdownRpcHandler.Announce, $$"""{"callerToken":"{{token}}"}"""), CancellationToken.None);
        wire.SetLength(0);

        await handler.HandleAsync(ShutdownRpcHandler.Announce, client, Request(ShutdownRpcHandler.Announce, "{}"), CancellationToken.None);
        Assert.Contains("terminal-refused", Reply(wire));
    }

    [Fact]
    public async Task AnOperatorWithNoToken_MayAnnounceAndCancel_AndStatusIsOpenToAll()
    {
        var (handler, planner, client, wire) = Make();
        await handler.HandleAsync(ShutdownRpcHandler.Announce, client,
            Request(ShutdownRpcHandler.Announce, """{"action":"replace","reason":"newer build","graceSeconds":30}"""), CancellationToken.None);
        Assert.DoesNotContain("terminal-refused", Reply(wire));
        Assert.Contains("\"pending\":true", Reply(wire));
        var plan = planner.Current()!;
        Assert.Equal("operator", plan.RequestedBy);
        Assert.Equal("newer build", plan.Reason);

        // A terminal may READ the status (it was told in its mailbox anyway).
        var token = ProcessTokens.Issue("p-agent-" + Guid.NewGuid().ToString("N"));
        var (_, _, agent, agentWire) = Make();
        await handler.HandleAsync(ShutdownRpcHandler.Status, agent,
            Request(ShutdownRpcHandler.Status, $$"""{"callerToken":"{{token}}"}"""), CancellationToken.None);
        Assert.Contains("\"pending\":true", Reply(agentWire));

        wire.SetLength(0);
        await handler.HandleAsync(ShutdownRpcHandler.Cancel, client, Request(ShutdownRpcHandler.Cancel, $$"""{"id":"{{plan.Id}}"}"""), CancellationToken.None);
        Assert.Contains("\"cancelled\":true", Reply(wire));
        Assert.Null(planner.Current());
    }

    [Fact]
    public async Task ABadActionIsRefusedBeforeAnythingStarts()
    {
        var (handler, planner, client, wire) = Make();
        await handler.HandleAsync(ShutdownRpcHandler.Announce, client, Request(ShutdownRpcHandler.Announce, """{"action":"explode"}"""), CancellationToken.None);
        Assert.Contains("bad-action", Reply(wire));
        Assert.Null(planner.Current());
    }

    [Fact]
    public void GraceIsReadAsSeconds_Bounded_AndIgnoredWhenNotANumber()
    {
        Assert.Equal(TimeSpan.FromSeconds(45), ShutdownRpcHandler.GraceOf(Request("x", """{"graceSeconds":45}""")));
        Assert.Equal(ShutdownPlanner.MaxGrace, ShutdownRpcHandler.GraceOf(Request("x", """{"graceSeconds":99999999}""")));
        Assert.Null(ShutdownRpcHandler.GraceOf(Request("x", """{"graceSeconds":-1}""")));
        Assert.Null(ShutdownRpcHandler.GraceOf(Request("x", """{"graceSeconds":"soon"}""")));
    }
}
