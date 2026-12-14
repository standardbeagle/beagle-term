using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// A session server that CRASHED leaves its terminals running in the PTY host, and the next one takes them over
/// (docs/design/live-upgrade.md §10.7): same process, same ids, same screen, output continuing. What it cannot take over
/// — no note, a note that has already cost servers their lives — it ends, as every crash used to end everything.
/// The daemon's death is in-process here (<c>CrashForTestsAsync</c>: its socket and its host connection go, and it says
/// nothing); windows-crash-recovery.spec.ts kills the real one.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class CrashRecoveryTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bt-crash-" + Guid.NewGuid().ToString("N")[..8]);
    private PtyHostRouting.Options _options = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    private void UseHost(params string[] extra)
    {
        _options = PtyHostTests.NewOptions(_root, extra);
        PtyHostRouting.Configure(_options);
    }

    public async Task DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            var c = await PtyHostClient.ConnectAsync(_options.PipeName, TimeSpan.FromMilliseconds(500), cts.Token);
            if (c is not null)
                await using (c)
                {
                    foreach (var s in await c.ListAsync(cts.Token))
                        c.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
                    await Task.Delay(200);
                }
        }
        catch (Exception) { /* the host is gone */ }
        await PtyHostRouting.ResetForTestsAsync();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void SkipUnlessShell() =>
        Skip.IfNot(OperatingSystem.IsWindows() || File.Exists("/bin/bash"), "needs bash (Linux) or Windows PowerShell");

    private static async Task<Daemon> StartAsync(Daemon daemon)
    {
        daemon.CrashRecovery = true;
        daemon.TakesCrashLeftovers = true;
        await daemon.StartAsync();
        return daemon;
    }

    /// <summary>The server goes as a killed process does, and is then cleaned up in this process (which ends nothing: it holds nothing).</summary>
    private static async Task CrashAsync(Daemon daemon)
    {
        await daemon.CrashForTestsAsync();
        daemon.KeepStateRootOnDisposeForTests = true;
        await daemon.DisposeAsync();
    }

    private static async Task AssertEndsAsync(int pid, string why)
    {
        var sw = Stopwatch.StartNew();
        while (LiveUpgradeTests.IsAlive(pid) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(100);
        Assert.False(LiveUpgradeTests.IsAlive(pid), why);
    }

    [SkippableFact]
    public async Task ACrash_LeavesTheTerminalRunning_AndTheNextServerTakesItOver()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, pid, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            var token = ProcessTokens.TokenOf(processId);
            await first.WriteCrashNotesAsync();

            await CrashAsync(first);
            Assert.True(LiveUpgradeTests.IsAlive(pid), "the terminal outlived the server that crashed");

            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            Assert.True(LiveUpgradeTests.IsAlive(pid), "and the next server did not end it");
            Assert.Equal(processId, ProcessTokens.ProcessOf(token));
            Assert.Contains(Daemon.InstanceId, Daemon.PredecessorInstanceIds); // one process here: the same id on both sides

            await using var client = await DaemonWireClient.ConnectAsync(next);
            var list = LiveUpgradeTests.Result(await client.RequestAsync("process.list", new { sessionManagerId = smId }), "process.list");
            Assert.Contains(processId, list.GetRawText());
            var preview = LiveUpgradeTests.Result(await client.RequestAsync("process.preview", new { processIds = new[] { processId } }), "process.preview").GetRawText();
            Assert.True(preview.Contains(LiveUpgradeTests.Marker), $"the screen is the one it had: {preview}");

            var attach = await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach: {err}");
            var before = LiveUpgradeTests.MaxTick(await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) >= 0, "a tick"));
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) > before + 3, "ticks continuing");
            await client.RequestAsync("process.kill", new { processId });
            await AssertEndsAsync(pid, "process.kill reaches the child through the host session it took over");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ASecondCrash_IsRecoveredToo_AndTheThirdInARowWithoutAStableServer_EndsTheTerminal()
    {
        SkipUnlessShell();
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            var (_, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(server);
            await server.WriteCrashNotesAsync();
            for (var crash = 1; crash <= CrashNote.MaxAttempts; crash++)
            {
                await CrashAsync(server);
                server = await StartAsync(Daemon.CreateSuccessorForTests(server));
                Assert.True(LiveUpgradeTests.IsAlive(pid), $"still running after crash {crash}");
                await server.WriteCrashNotesAsync(); // its own note keeps the count: it has not been up long enough
            }
            await CrashAsync(server);
            server = await StartAsync(Daemon.CreateSuccessorForTests(server));
            await AssertEndsAsync(pid, "a terminal three servers in a row went down with is not taken over a fourth time");
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task ATerminalWithNoNote_IsEnded_AsACrashAlwaysDid()
    {
        SkipUnlessShell();
        UseHost("--advertise-features", "list,kill-tree,detach,stdio"); // a host from before notes
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (_, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await AssertEndsAsync(pid, "nothing could show or stop it, so it is ended");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task AServerStoppedOnPurpose_EndsItsTerminals_NotesOrNot()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        var (_, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
        await first.WriteCrashNotesAsync();
        await first.DisposeAsync();
        await AssertEndsAsync(pid, "a stop is not a crash");
    }

    [SkippableFact]
    public async Task APtyHostThatIsKilled_LosesItsTerminals_AndIsNotSaidToHaveEndedThem()
    {
        SkipUnlessShell();
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            var (processId, _, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(server);
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var host = await PtyHostRouting.ClientForAsync(_options.PipeName, CancellationToken.None);
            using (var process = Process.GetProcessById(host.HostPid)) process.Kill();

            var sw = Stopwatch.StartNew();
            JsonElement list = default;
            while (sw.Elapsed < TestTimeouts.Hang)
            {
                list = LiveUpgradeTests.Result(await client.RequestAsync("sm.listProcesses", new { sessionManagerId = smId }), "sm.listProcesses");
                if (list.TryGetProperty("lostWithHost", out var lost) && lost.GetRawText().Contains(processId)) return;
                await Task.Delay(100);
            }
            Assert.Fail($"the list never said the terminal was lost: {list.GetRawText()}");
        }
        finally { await server.DisposeAsync(); }
    }
}
