using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The window an attach leaves holding a terminal is the one that hears of its end, whatever happens while the attach is
/// under way. The tests act from inside the attach, after its claim: as the displaced window is told, or as the reply goes out.
/// </summary>
[Trait("Category", "Integration")]
public class AttachOwnerTests
{
    /// <summary>Two windows take a terminal over, one from the other: the last one has it, and hears its end.</summary>
    [Fact]
    public async Task TheWindowThatTookItLast_HearsItsEnd()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var last = await DaemonWireClient.ConnectAsync(daemon);
        ManagedProcess? process = null;
        await using var first = await DaemonWireClient.ConnectAsync(daemon, beforeLine: OnDisplaced(() =>
            AttachAsync(last, process!, takeover: process!.AttachedClientId).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult()));
        await using var second = await DaemonWireClient.ConnectAsync(daemon);
        process = await SpawnAsync(daemon, first);

        await AttachAsync(second, process, takeover: process.AttachedClientId);
        await second.WaitForNotificationAsync("process.displaced");
        Assert.Equal(process.AttachedClientId, daemon.ProcessHandlerForTests.HolderClientIdOf(process.Id));

        await AskAsync(last, "process.input", new
        {
            processId = process.Id,
            data = Convert.ToBase64String(OperatingSystem.IsWindows() ? "exit\r"u8 : "\u0004"u8),
        });
        await last.WaitForNotificationAsync("process.exited");
        Assert.DoesNotContain(second.Notifications(), n => DaemonWireClient.MethodOf(n) == "process.exited");
    }

    /// <summary>
    /// After a live upgrade nobody holds a terminal until it is on screen again, and the user's window draws an entry for it all
    /// the same: it hears the end, with the exit code. Another connection does not. Asked later, the host still says it ended.
    /// </summary>
    [Fact]
    public async Task AWindowThatNeverAttachedIt_HearsItsEnd()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        ServerClient? inWindow = null;
        await using var starter = await DaemonWireClient.ConnectAsync(daemon);
        await using var window = await DaemonWireClient.ConnectAsync(daemon, beforeLine: (client, _) => inWindow = client);
        await using var agent = await DaemonWireClient.ConnectAsync(daemon);
        await AskAsync(window, "health", new { });
        Assert.True(inWindow!.TryDeclareWindow());
        await AskAsync(agent, "health", new { });
        var process = await SpawnAsync(daemon, starter);

        await AskAsync(starter, "process.input", new
        {
            processId = process.Id,
            data = Convert.ToBase64String(OperatingSystem.IsWindows() ? "exit\r"u8 : "\u0004"u8),
        });
        var told = await window.WaitForNotificationAsync("process.exited");
        Assert.Equal(process.Id, told.GetProperty("params").GetProperty("processId").GetString());
        Assert.Equal(0, told.GetProperty("params").GetProperty("exitCode").GetInt32());
        await starter.WaitForNotificationAsync("process.exited");
        Assert.DoesNotContain(agent.Notifications(), n => DaemonWireClient.MethodOf(n) == "process.exited");

        var asked = new { sessionId = process.Model.SessionManagerId, sessionManagerId = process.Model.SessionManagerId, resumeFor = new[] { process.Id, "never" } };
        foreach (var method in new[] { "sm.listProcesses", "sm.reconcile" })
        {
            var ended = (await AskAsync(window, method, asked)).GetProperty("ended");
            Assert.Equal(0, ended.GetProperty(process.Id).GetProperty("exitCode").GetInt32());
            Assert.False(ended.TryGetProperty("never", out _));
        }
    }

    /// <summary>
    /// The window goes away while its attach is under way, and what it held was released before the claim was there. It goes as
    /// its reply is written: the attach waits for that, and not for the displaced window to be told, which can come after its end.
    /// </summary>
    [Fact]
    public async Task AWindowThatIsGoneByTheReply_HoldsNothing()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var first = await DaemonWireClient.ConnectAsync(daemon);
        await using var second = await DaemonWireClient.ConnectAsync(daemon, beforeLine: (client, line) =>
        {
            if (IsAttachReply(line)) client.MarkDisconnectCleanupStarted();
        });
        var process = await SpawnAsync(daemon, first);

        await AttachAsync(second, process, takeover: process.AttachedClientId);

        var until = DateTime.UtcNow + TestTimeouts.Hang; // the reply goes out just before
        while (process.AttachedClientId is not null && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.Null(process.AttachedClientId);
        Assert.Null(daemon.ProcessHandlerForTests.HolderClientIdOf(process.Id));
    }

    private static Action<ServerClient, string> OnDisplaced(Action act) => (_, line) =>
    {
        using var message = JsonDocument.Parse(line);
        if (message.RootElement.TryGetProperty("method", out var method) && method.GetString() == "process.displaced") act();
    };

    private static bool IsAttachReply(string line)
    {
        using var message = JsonDocument.Parse(line);
        return message.RootElement.TryGetProperty("result", out var result)
            && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("processId", out _);
    }

    private static Task<JsonElement> AttachAsync(DaemonWireClient window, ManagedProcess process, string? takeover) =>
        AskAsync(window, "process.attach", new { processId = process.Id, cols = 80, rows = 24, takeover });

    private static async Task<ManagedProcess> SpawnAsync(Daemon daemon, DaemonWireClient window)
    {
        var sm = await AskAsync(window, "sm.connect", new { connectionKind = "local" });
        var (command, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/d", "/k", "echo hello" })
            : ("/bin/sh", ["-c", "echo hello; exec cat"]);
        var spawned = await AskAsync(window, "process.spawn",
            new { sessionManagerId = sm.GetProperty("sessionManagerId").GetString(), cols = 80, rows = 24, command, args, usePty = true });
        Assert.True(daemon.ProcessHandlerForTests.TryGetLiveProcess(spawned.GetProperty("processId").GetString()!, out var process));
        await window.WaitForNotificationAsync("process.output"); // the spawn is over
        return process;
    }

    private static async Task<JsonElement> AskAsync(DaemonWireClient window, string method, object parameters)
    {
        var reply = await window.RequestAsync(method, parameters);
        Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
        return reply.GetProperty("result");
    }
}
