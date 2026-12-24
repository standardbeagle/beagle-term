using System.Diagnostics;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// The restart record of a real server with real shells. The restart of the computer is SIMULATED: the file as it was while the
/// shell ran, read under another boot identity, with no ledger beside it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RestartRecordServerTests
{
    private static readonly BootIdentity AnotherStart = new("another-start-of-this-computer", BootIdentity.Current.Session, DateTimeOffset.UnixEpoch);

    [SkippableFact]
    public async Task AShellsFolderAndProgram_AreOnDiskWhileNothingIsWrong_AndItsRestartOpensThere()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "reads the program in front from /proc");
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        var moved = Directory.CreateDirectory(Path.Combine(root, "work", "project")).FullName;
        var after = Path.Combine(root, "after-the-restart.json");
        Daemon? next = null;
        try
        {
            string processId;
            await using (var client = await DaemonWireClient.ConnectAsync(server))
            {
                processId = await SpawnBashAsync(client, root);
                await TypeAsync(client, processId, $"cd '{moved}'; sleep 300\n");
                await UntilAsync(() =>
                {
                    server.WriteRestartRecord();
                    return Read(Path.Combine(root, RestartRecord.FileName)).Peek(processId) is { Entry: var e } && e.Folder == moved && e.Running?.Argv is ["sleep", "300"];
                });
                File.Copy(Path.Combine(root, RestartRecord.FileName), after);
            }
            var lost = Read(after).Peek(processId)!;
            Assert.Equal(LossCauses.Machine, lost.Cause);
            Assert.True(lost.Entry.Shell);
            Assert.Equal(root, lost.Entry.StartedIn);
            await server.DisposeAsync();

            next = Daemon.CreateSuccessorForTests(server);
            next.ProcessHandlerForTests.Ledger = null;
            next.ProcessHandlerForTests.RestartRecord = Read(after);
            await using var window = await DaemonWireClient.ConnectAsync(next);
            // It names no folder: the record knows it. One it names after a restart of the computer is the user's choice.
            var (id, cwd) = await SpawnAsync(window, null, processId);
            Assert.Equal(moved, cwd);
            Assert.Null(Read(after).Peek(processId));
            // The program is a fact, not an act: a shell opened, and nothing was typed into it.
            await window.RequestAsync("process.kill", new { processId = id });
        }
        finally
        {
            await server.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    [SkippableFact]
    public async Task ATerminalTheUserCloses_IsGoneFromTheRecordAtOnce()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var path = Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var closed = await SpawnBashAsync(client, null);
        var kept = await SpawnBashAsync(client, null);
        await UntilAsync(() =>
        {
            server.WriteRestartRecord();
            return Read(path).Peek(closed) is not null && Read(path).Peek(kept) is not null;
        });

        await client.RequestAsync("process.kill", new { processId = closed });

        await UntilAsync(() => !File.ReadAllText(path).Contains(closed, StringComparison.Ordinal));
        server.WriteRestartRecord();
        Assert.DoesNotContain(closed, await File.ReadAllTextAsync(path));
        Assert.NotNull(Read(path).Peek(kept));
    }

    /// <summary>The file as the server of the next start of the computer reads it.</summary>
    private static RestartRecord Read(string path) => new(path, _ => false, _ => false, instanceId: "the-next-server", boot: AnotherStart);

    private static async Task UntilAsync(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException("the record never said it");
            await Task.Delay(100);
        }
    }

    private static async Task TypeAsync(DaemonWireClient client, string processId, string text)
    {
        var reply = await client.RequestAsync("process.input", new { processId, data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) });
        Assert.False(reply.TryGetProperty("error", out var e), $"process.input: {e}");
    }

    private static async Task<string> SpawnBashAsync(DaemonWireClient client, string? cwd) => (await SpawnAsync(client, cwd, null)).Id;

    private static async Task<(string Id, string? Cwd)> SpawnAsync(DaemonWireClient client, string? cwd, string? continueOf)
    {
        var sm = await client.RequestAsync("sm.connect", new { connectionKind = "local" });
        Assert.False(sm.TryGetProperty("error", out var e1), $"sm.connect: {e1}");
        var smId = sm.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var spawn = await client.RequestAsync("process.spawn",
            new { sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24, cwd, continueOf });
        Assert.False(spawn.TryGetProperty("error", out var e2), $"process.spawn: {e2}");
        var result = spawn.GetProperty("result");
        return (result.GetProperty("processId").GetString()!, result.GetProperty("cwd").GetString());
    }
}
