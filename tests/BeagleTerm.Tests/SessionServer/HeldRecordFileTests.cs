using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// While a record file is held (a scanner on Windows), the daemon's one transcript writer waits for it. Terminals and
/// commands must not. The writer is stopped here for as long as the test runs, which is worse than any held file.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PsRunspaceSerial")]
public sealed class HeldRecordFileTests
{
    [Fact]
    public async Task WhileTheWriterIsHeld_TerminalsPrint_AndCommandsRun()
    {
        await using var daemon = Daemon.CreateIsolatedForTests();
        await using var client = await DaemonWireClient.ConnectAsync(daemon);
        var sm = Ok(await client.RequestAsync("sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString();
        var (app, args) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/q", "/k" }) : ("/bin/sh", ["-i"]);
        var terminal = Ok(await client.RequestAsync("process.spawn", new { sessionManagerId = sm, cols = 80, rows = 24, command = app, args, usePty = true }))
            .GetProperty("processId").GetString()!;

        var store = daemon.TranscriptsForTests!;
        await store.ResetAsync("held", "file", new TranscriptHeader { DaemonInstanceId = Daemon.InstanceId }, ["line"]);
        using var letGo = new ManualResetEventSlim();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = store.RemoveLinesAsync("held", "file", _ =>
        {
            reached.TrySetResult();
            letGo.Wait(TestTimeouts.Hang);
            return true;
        });
        try
        {
            await reached.Task.WaitAsync(TestTimeouts.Hang);

            Ok(await client.RequestAsync("process.input", new { processId = terminal, data = Convert.ToBase64String("echo still-printing\r"u8.ToArray()) }));
            await UntilAsync(() => Output(client, terminal).Contains("still-printing", StringComparison.Ordinal));

            Ok(await client.RequestAsync("sm.exec", new { sessionManagerId = sm, sessionId = sm, command = "'still-' + 'running'", bashMode = false }));
            await client.WaitForNotificationAsync("sm.complete");
            Assert.Contains(client.Notifications(), n => n.GetRawText().Contains("still-running", StringComparison.Ordinal));

            Assert.False(held.IsCompleted, "the writer was held all along");
        }
        finally { letGo.Set(); }
        await held.WaitAsync(TestTimeouts.Hang);
    }

    private static JsonElement Ok(JsonElement reply)
    {
        Assert.False(reply.TryGetProperty("error", out var error), $"{error}");
        return reply.GetProperty("result");
    }

    private static string Output(DaemonWireClient client, string id) => Encoding.UTF8.GetString(client.Notifications()
        .Where(n => n.GetProperty("method").GetString() == "process.output" && n.GetProperty("params").GetProperty("processId").GetString() == id)
        .SelectMany(n => n.GetProperty("params").GetProperty("data").GetBytesFromBase64()).ToArray());

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var hang = TestTimeouts.HangToken();
        while (!condition()) await Task.Delay(20, hang.Token);
    }
}
