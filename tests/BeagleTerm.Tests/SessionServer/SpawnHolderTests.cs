using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A client that hears of the terminal it started holds it by then: what it sends on that reply can be handled before the
/// spawn goes on. Here it is handled at the earliest moment there is, before the client can even read the reply.
/// </summary>
[Trait("Category", "Integration")]
public class SpawnHolderTests
{
    [Fact]
    public async Task AnAcknowledgementOnTheReply_Counts()
    {
        var applied = false;
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var window = await DaemonWireClient.ConnectAsync(daemon, beforeLine: OnReply(daemon, (process, client) =>
            applied = process.AckOutput(client, 0)));

        var process = await SpawnAsync(daemon, window);

        Assert.True(applied, "it holds the terminal it is told of");
        await window.WaitForNotificationAsync("process.output");
        Assert.True(process.Pump.OutputAcksEnabled, "and the server goes on waiting for it");
    }

    [Fact]
    public async Task ADetachOnTheReply_Stays()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var window = await DaemonWireClient.ConnectAsync(daemon, beforeLine: OnReply(daemon, (process, client) =>
            process.DetachIf(client)));

        var process = await SpawnAsync(daemon, window);

        // Read by now, and kept for whoever comes: with a holder it would have gone out.
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (process.BufferedChunkCount == 0 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(process.BufferedChunkCount > 0, "its output is kept");
        Assert.Null(process.AttachedClientId);
    }

    /// <summary>Another window has the terminal before the reply is out: it keeps it, and the one that started it is told.</summary>
    [Fact]
    public async Task WhoTookItBeforeTheReply_KeepsIt_AndTheOneThatStartedItIsTold()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var other = await DaemonWireClient.ConnectAsync(daemon);
        await using var window = await DaemonWireClient.ConnectAsync(daemon, beforeLine: OnReply(daemon, (process, client) =>
        {
            process.DetachIf(client);
            AskAsync(other, "process.attach", new { processId = process.Id, cols = 80, rows = 24 }).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
        }));

        var process = await SpawnAsync(daemon, window);

        var told = await window.WaitForNotificationAsync("process.displaced");
        Assert.Equal(process.AttachedClientId, told.GetProperty("params").GetProperty("byClientId").GetString());
        await other.WaitForNotificationAsync("process.output");
    }

    /// <summary>The reply is lost, and another window has the terminal by then: it hears the end, as whoever holds it does.</summary>
    [Fact]
    public async Task WhoTookItBeforeTheReplyWasLost_HearsItsEnd()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var other = await DaemonWireClient.ConnectAsync(daemon);
        var taken = new TaskCompletionSource<ManagedProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var window = await DaemonWireClient.ConnectAsync(daemon, beforeLine: OnReply(daemon, (process, client) =>
        {
            process.DetachIf(client);
            AskAsync(other, "process.attach", new { processId = process.Id, cols = 80, rows = 24 }).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
            taken.SetResult(process);
            throw new IOException("the window is gone");
        }));

        var asked = SpawnAsync(daemon, window);
        var held = await taken.Task.WaitAsync(TestTimeouts.Hang);
        await other.WaitForNotificationAsync("process.output");
        Assert.NotNull(held.AttachedClientId);

        await AskAsync(other, "process.input", new
        {
            processId = held.Id,
            data = Convert.ToBase64String(OperatingSystem.IsWindows() ? "exit\r"u8 : "\u0004"u8),
        });
        await other.WaitForNotificationAsync("process.exited");
        _ = asked.ContinueWith(t => t.Exception, TaskScheduler.Default); // it never hears
    }

    private static Action<ServerClient, string> OnReply(Daemon daemon, Action<ManagedProcess, ServerClient> act) => (client, line) =>
    {
        using var message = JsonDocument.Parse(line);
        if (message.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("pid", out _) && result.TryGetProperty("processId", out var id)
            && daemon.ProcessHandlerForTests.TryGetLiveProcess(id.GetString()!, out var process))
            act(process, client);
    };

    private static async Task<ManagedProcess> SpawnAsync(Daemon daemon, DaemonWireClient window)
    {
        var sm = await AskAsync(window, "sm.connect", new { connectionKind = "local" });
        var (command, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/d", "/k", "echo hello" })
            : ("/bin/sh", ["-c", "echo hello; exec cat"]);
        var spawned = await AskAsync(window, "process.spawn",
            new { sessionManagerId = sm.GetProperty("sessionManagerId").GetString(), cols = 80, rows = 24, command, args, usePty = true });
        Assert.True(daemon.ProcessHandlerForTests.TryGetLiveProcess(spawned.GetProperty("processId").GetString()!, out var process));
        return process;
    }

    private static async Task<JsonElement> AskAsync(DaemonWireClient window, string method, object parameters)
    {
        var reply = await window.RequestAsync(method, parameters);
        Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
        return reply.GetProperty("result");
    }
}
