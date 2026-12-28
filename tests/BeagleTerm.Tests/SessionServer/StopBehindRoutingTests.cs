using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Stop of a running command while the next one, typed behind it, waits to be routed. Routing waits for the runspace the
/// first command holds, so a Stop that waited its turn behind it waited for the command it was to stop.
/// </summary>
[Trait("Category", "Integration")]
public class StopBehindRoutingTests
{
    [Fact]
    public async Task Stop_WhileTheNextCommandWaitsToBeRouted_StopsTheRunningOne()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var window = await DaemonWireClient.ConnectAsync(daemon);
        var sessionId = (await AskAsync(window, "sm.connect", new { connectionKind = "local" }))
            .GetProperty("sessionManagerId").GetString();
        // Ends only when it is stopped: the test is over long before.
        var running = await AskAsync(window, "sm.exec",
            new { sessionId, command = "'started'; Start-Sleep -Seconds 3600", bashMode = false });
        await window.WaitForFrameAsync(f => DaemonWireClient.MethodOf(f) is "sm.output" or "sm.object", "the command's first line");

        // One connection reads its requests in order, so the Stop arrives while the line before it is being routed.
        var routed = window.RequestAsync("sm.execRouted", new { sessionId, command = "no-such-command-8c1f", bashMode = false });
        var stopped = await AskAsync(window, "sm.cancel",
            new { sessionId, executionId = running.GetProperty("executionId").GetString() });

        Assert.True(stopped.GetProperty("cancelled").GetBoolean());
        // Refused as "the session is busy", 30 seconds on, when the Stop has to wait for it.
        var answer = await routed.WaitAsync(TestTimeouts.Hang);
        Assert.False(answer.TryGetProperty("error", out var error), $"the next command: {error}");
    }

    private static async Task<JsonElement> AskAsync(DaemonWireClient window, string method, object parameters)
    {
        var reply = await window.RequestAsync(method, parameters);
        Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
        return reply.GetProperty("result");
    }
}
