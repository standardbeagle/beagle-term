using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Conversations;

/// <summary>
/// <c>conversations.list</c> of a real server, with terminals whose program is a stand-in named <c>claude</c>: over a restart of the
/// server, and after the user closes them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConversationListServerTests
{
    [SkippableFact]
    public async Task ATerminalLostToARestart_StaysListed_OnAnOpenAndOnADetachedDesktop_UntilTheUserClosesIt()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        string[] ids = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        Daemon? next = null;
        try
        {
            var claude = Path.Combine(root, "claude");
            await File.WriteAllTextAsync(claude, "#!/bin/bash\nread -r _\n");
            File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var terminals = new string[2];
            await using (var client = await DaemonWireClient.ConnectAsync(server))
            {
                for (var i = 0; i < 2; i++)
                {
                    await OkAsync(client, "desktop.create", new { id = "d" + i, name = "d" + i });
                    terminals[i] = await SpawnAsync(client, claude, ids[i], root);
                    await OkAsync(client, "desktop.addProcess", new
                    {
                        desktopId = "d" + i, process = new { id = "tile" + i, name = "claude", type = "pty", command = claude, daemonProcessId = terminals[i], daemonInstanceId = Daemon.InstanceId },
                    });
                }
                await OkAsync(client, "desktop.detach", new { id = "d1" });
                await UntilListedAsync(client, 2, "running");
            }
            await server.DisposeAsync();
            // Both servers are this process. What the first wrote of its end is made another's, as it is after a restart.
            foreach (var file in new[] { RestartRecord.FileName, ShutdownLedger.FileName }.Select(n => Path.Combine(root, n)).Where(File.Exists))
                await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace(Daemon.InstanceId, "gone")
                    .Replace($"\"Pid\":{Environment.ProcessId},", $"\"Pid\":{int.MaxValue},"));

            next = Daemon.CreateSuccessorForTests(server);
            next.AdoptsFromDonor = false;
            await using var window = await DaemonWireClient.ConnectAsync(next);
            var lost = await UntilListedAsync(window, 2, "process-gone");
            for (var i = 0; i < 2; i++)
            {
                var c = lost.Single(l => l.GetProperty("process").GetString() == terminals[i]);
                Assert.Equal((ids[i], "claude", "d" + i, i == 1), (c.GetProperty("conversation").GetString(), c.GetProperty("provider").GetString(),
                    c.GetProperty("desktop").GetString(), c.GetProperty("detached").GetBoolean()));
            }

            await OkAsync(window, "desktop.removeProcess", new { processId = "tile0" });
            Assert.Equal(ids[1], (await UntilListedAsync(window, 1, "process-gone"))[0].GetProperty("conversation").GetString());
            // It only moved: nobody closed it.
            await OkAsync(window, "desktop.removeProcess", new { processId = "tile1", reason = "moved" });
            var moved = (await UntilListedAsync(window, 1, "process-gone"))[0];
            Assert.Equal(JsonValueKind.Null, moved.GetProperty("desktop").ValueKind);
        }
        finally
        {
            await server.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    [SkippableFact]
    public async Task ATerminalTheUserClosesWhileItRuns_IsGoneFromTheList()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var claude = Path.Combine(server.IsolatedStateRootForTests!, "claude");
        await File.WriteAllTextAsync(claude, "#!/bin/bash\nread -r _\n");
        File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var id = await SpawnAsync(client, claude, Guid.NewGuid().ToString(), server.IsolatedStateRootForTests!);
        await UntilListedAsync(client, 1, "running");
        await OkAsync(client, "process.kill", new { processId = id });
        await UntilListedAsync(client, 0, "");
    }

    [Fact]
    public async Task AChatTheWindowCouldNotReattach_StaysListed_UntilTheUserClosesIt()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await using var client = await DaemonWireClient.ConnectAsync(server);
        await OkAsync(client, "desktop.create", new { id = "d", name = "d" });
        await OkAsync(client, "desktop.recordAttachment", new { desktopId = "d", id = "chat", kind = "claude", sourceKind = "local" });
        BeagleTerm.SessionServer.ProgramResumeStore.Save(server.TranscriptsForTests!, "chat", new(["claude", "--resume", Guid.NewGuid().ToString()], "/work/app"));
        await UntilListedAsync(client, 1, "process-gone");

        // What a window sends when the chat was not found, as after a restart.
        await OkAsync(client, "desktop.forgetAttachment", new { id = "chat" });
        Assert.Equal(JsonValueKind.Null, (await UntilListedAsync(client, 1, "process-gone"))[0].GetProperty("desktop").ValueKind);

        await OkAsync(client, "process.transcript", new { processId = "chat", forget = true });
        await UntilListedAsync(client, 0, "");
    }

    [Fact]
    public async Task AnAgentChatAServerCutOff_IsGoneOnceTheUserClosesIt()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await File.WriteAllTextAsync(Path.Combine(server.IsolatedStateRootForTests!, ShutdownLedger.FileName), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["acp:chat"] = new { Cut = "gone", Kind = "acp", Agent = "acp", Conversation = "acp:" + Guid.NewGuid(), Cwd = "/work/app", Chat = true, RecordedAt = DateTimeOffset.UtcNow },
        }));
        await using var client = await DaemonWireClient.ConnectAsync(server);
        Assert.Equal("chat", (await UntilListedAsync(client, 1, "process-gone"))[0].GetProperty("process").GetString());
        await OkAsync(client, "acp.close", new { sessionId = "chat" });
        await UntilListedAsync(client, 0, "");
    }

    private static async Task<JsonElement> OkAsync(DaemonWireClient client, string method, object args)
    {
        var reply = await client.RequestAsync(method, args);
        Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
        return reply.GetProperty("result");
    }

    private static async Task<string> SpawnAsync(DaemonWireClient client, string program, string conversation, string cwd)
    {
        var manager = (await OkAsync(client, "sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString();
        return (await OkAsync(client, "process.spawn", new { sessionManagerId = manager, command = program, args = new[] { "--resume", conversation }, cwd, cols = 80, rows = 24 }))
            .GetProperty("processId").GetString()!;
    }

    /// <summary>A record is written a moment after what it tells of.</summary>
    private static async Task<List<JsonElement>> UntilListedAsync(DaemonWireClient client, int count, string state)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var answer = await OkAsync(client, "conversations.list", new { });
            var listed = answer.GetProperty("conversations").EnumerateArray().ToList();
            if (answer.GetProperty("complete").GetBoolean() && listed.Count == count && listed.TrueForAll(c => c.GetProperty("state").GetString() == state)) return listed;
            if (waited.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"it never listed {count} {state}: {answer}");
            await Task.Delay(50);
        }
    }
}
