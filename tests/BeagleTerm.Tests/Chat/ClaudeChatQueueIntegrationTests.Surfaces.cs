using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Chat;

public sealed partial class ClaudeChatQueueIntegrationTests
{
    /// <summary>A <c>/claude</c> chat is a process, so it owns surfaces as a terminal does; an <c>/acp</c> chat: AcpCardWaitTests.</summary>
    [Fact]
    public async Task AClaudeChat_HasAPlanApproved()
    {
        if (FakeClaude() is not { } claude) return;
        await using var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync();
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var (pid, _) = await SpawnAsync(client, await ConnectAsync(client), claude);
        await using var agent = await DaemonWireClient.ConnectAsync(server);
        await using var window = await DaemonWireClient.ConnectAsync(server);
        Ok(await window.RequestAsync("surface.list", new { window = true }), "surface.list");

        var token = ProcessTokens.Issue(pid);
        Ok(await agent.RequestAsync("surface.post", new
        {
            callerToken = token, carrier = "mcp", id = "plan", kind = "markdown", title = "Approve the plan?",
            data = new { markdown = "1. Move the table" }, actions = new[] { new { id = "approve", label = "Approve" } },
        }), "surface.post");
        var waiting = agent.Send("surface.waitEvent", new { callerToken = token, surfaceId = "plan", waitMs = 600_000, ack = Array.Empty<string>() });
        Ok(await window.RequestAsync("surface.action", new { ownerProcessId = pid, id = "plan", actionId = "approve" }), "surface.action");

        var heard = Assert.Single(Ok(await agent.AwaitReplyAsync(waiting), "surface.waitEvent").GetProperty("events").EnumerateArray());
        Assert.Equal("approve", heard.GetProperty("actionId").GetString());
    }
}
