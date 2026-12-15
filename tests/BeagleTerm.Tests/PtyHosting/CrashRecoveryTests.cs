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
/// — no note this build can read — it ends, as every crash used to end everything.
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

    private static async Task<int?> AttemptsOfAsync(string processId)
    {
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        var host = await PtyHostRouting.ExistingAsync(cts.Token);
        foreach (var s in await host!.ListAsync(cts.Token))
            if (await host.ReadNoteAsync(s.Session, cts.Token) is { } kept && CrashNote.Read(kept.Note) is { } note && note.Process!.Id == processId)
                return note.Attempts;
        return null;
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
    public async Task ATerminalThreeServersInARowWentDownWith_IsStillTakenOver_WithoutItsSavedScreen()
    {
        SkipUnlessShell();
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            var (processId, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(server);
            async Task<bool> HeldAsync()
            {
                await using var client = await DaemonWireClient.ConnectAsync(server);
                return LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText().Contains(processId);
            }
            async Task NextAsync()
            {
                await CrashAsync(server);
                server = Daemon.CreateSuccessorForTests(server);
                await StartAsync(server);
            }
            await server.WriteCrashNotesAsync();
            for (var crash = 1; crash <= CrashNote.MaxAttempts; crash++)
            {
                await NextAsync();
                Assert.True(await HeldAsync(), $"taken over after crash {crash}");
                await server.WriteCrashNotesAsync(); // its own note keeps the count: it has not been up long enough
            }

            // One started on this server has been through nothing: the old one's count is not its own.
            var (newer, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(server);
            await server.WriteCrashNotesAsync();
            Assert.Equal(0, await AttemptsOfAsync(newer));
            Assert.Equal(CrashNote.MaxAttempts, await AttemptsOfAsync(processId));

            await NextAsync();
            Assert.True(await HeldAsync(), "the fourth holds it too: never left out, and never ended for the count");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.Empty(server.LeftRunning.StillRunning);
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>
    /// A terminal whose host does not answer for it at start is running, not lost: the server says so on every question
    /// about it, never "not found" (which a window reads as proof that it ended), and takes it over as soon as it answers.
    /// </summary>
    [SkippableFact]
    public async Task ATerminalThatDoesNotAnswerAtStart_IsSaidToRun_AndARetryTakesItOver()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, pid, managerId) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var silent = true;
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.UnansweredForTests = id => id == processId && Volatile.Read(ref silent);
            await StartAsync(next);
            await using var client = await DaemonWireClient.ConnectAsync(next);

            var reconcile = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = managerId }), "sm.reconcile");
            Assert.Equal(processId, Assert.Single(reconcile.GetProperty("stillRunning").GetProperty("ids").EnumerateArray()).GetString());
            var refused = (await client.RequestAsync("process.attach", new { processId })).GetRawText();
            Assert.Contains("Still running", refused);
            Assert.DoesNotContain("not found", refused);
            Assert.True(LiveUpgradeTests.IsAlive(pid));

            Volatile.Write(ref silent, false);
            LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId }), "process.attach");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.Empty(next.LeftRunning.StillRunning);
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A terminal reached late is back once this server holds it. Its PowerShell session is still to be built then, which can
    /// take a minute on a busy machine: nobody is told meanwhile that the terminal is not back, and no request that asks
    /// about its session is answered as if the session were gone.
    /// </summary>
    [SkippableFact]
    public async Task ATerminalReachedLate_IsBack_WhileItsPowerShellSessionIsStillBuilt()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (processId, _, managerId) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var silent = true;
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.RebuildGateForTests = built.Task;
            next.UnansweredForTests = _ => Volatile.Read(ref silent);
            await StartAsync(next);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            await using var other = await DaemonWireClient.ConnectAsync(next);
            Assert.Equal(processId, Assert.Single(next.LeftRunning.StillRunning));

            Volatile.Write(ref silent, false);
            var reconcile = other.RequestAsync("sm.reconcile", new { sessionManagerId = managerId });
            LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId }), "process.attach");
            Assert.Empty(next.LeftRunning.StillRunning);
            Assert.Contains(processId, (await client.WaitForNotificationAsync("process.recovered")).GetRawText());

            await Task.Delay(300);
            Assert.False(reconcile.IsCompleted, "its session is not known here yet, and that is not an answer");
            built.SetResult();
            var answer = LiveUpgradeTests.Result(await reconcile, "sm.reconcile");
            Assert.True(answer.GetProperty("known").GetBoolean());
            Assert.Contains(processId, answer.GetProperty("alive").GetRawText());
        }
        finally
        {
            built.TrySetResult();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>The terminals taken over at start have their PowerShell sessions built for a while after it. One that was not reached is not kept waiting for those.</summary>
    [SkippableFact]
    public async Task ATerminalNotReachedAtStart_DoesNotWaitForTheSessionsOfTheOthers()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (early, _, earlyManager) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            var (late, _, lateManager) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var silent = true;
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.RebuildGateForTests = built.Task;
            next.UnansweredForTests = id => id == late && Volatile.Read(ref silent);
            await StartAsync(next);
            await using var client = await DaemonWireClient.ConnectAsync(next);

            Volatile.Write(ref silent, false);
            LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId = late }), "process.attach");
            Assert.Empty(next.LeftRunning.StillRunning);

            built.SetResult();
            foreach (var (processId, managerId) in new[] { (early, earlyManager), (late, lateManager) })
            {
                var answer = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = managerId }), "sm.reconcile");
                Assert.True(answer.GetProperty("known").GetBoolean());
                Assert.Contains(processId, answer.GetProperty("alive").GetRawText());
            }
        }
        finally
        {
            built.TrySetResult();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The host itself does not answer at start (a busy machine): it runs, so its terminals do. Nothing is called lost, no
    /// upgrade leaves them behind, and they are taken over once it answers.
    /// </summary>
    [SkippableFact]
    public async Task AHostThatDoesNotAnswerAtStart_LosesNothing()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, pid, managerId) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            Assert.True(PtyHostRouting.HostRuns());
            await CrashAsync(first);

            var silent = true;
            PtyHostRouting.SilentForTests = () => Volatile.Read(ref silent);
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero; // it never answers while the server starts
            await StartAsync(next);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            var reconcile = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = managerId }), "sm.reconcile");
            Assert.True(reconcile.GetProperty("stillRunning").GetProperty("unnamed").GetBoolean());
            Assert.DoesNotContain("not found", (await client.RequestAsync("process.attach", new { processId })).GetRawText());
            var upgrade = await next.UpgradeAsync(_ => throw new InvalidOperationException("no successor may be started"), CancellationToken.None);
            Assert.False(upgrade.Upgraded);

            Volatile.Write(ref silent, false);
            // Nobody asks: the server takes it over by itself and says so, which is when a window attaches it again.
            var recovered = await client.WaitForNotificationAsync("process.recovered");
            Assert.Contains(processId, recovered.GetRawText());
            LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId }), "process.attach");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.False(next.LeftRunning.Unnamed);
        }
        finally
        {
            PtyHostRouting.SilentForTests = null;
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A host that is only slow: the server waits for it rather than serve without its terminals, which is what left a
    /// window with empty terminals for programs that were running.
    /// </summary>
    [SkippableFact]
    public async Task AHostThatIsSlowAtStart_IsWaitedFor_AndEveryTerminalIsHeldBeforeAWindowConnects()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var hostAsked = 0;
            PtyHostRouting.SilentForTests = () => Interlocked.Increment(ref hostAsked) <= 1;
            var terminalAsked = 0;
            next = Daemon.CreateSuccessorForTests(first);
            next.UnansweredForTests = _ => Interlocked.Increment(ref terminalAsked) <= 1;
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.True(hostAsked > 1 && terminalAsked > 1);
            Assert.Empty(next.LeftRunning.StillRunning);
            Assert.False(next.LeftRunning.Unnamed);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            Assert.Contains(processId, LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
        }
        finally
        {
            PtyHostRouting.SilentForTests = null;
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>The timer's pass may be under way when notes are asked for: the call returns once its own are written, not at once.</summary>
    [SkippableFact]
    public async Task NotesAskedForDuringAPass_AreWrittenWhenTheCallReturns()
    {
        SkipUnlessShell();
        UseHost();
        var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync(); // without its timer: the only passes are the two below
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(server);
            // The first is waiting for the host's answer by the time it gives the task back.
            var running = server.WriteCrashNotesAsync();
            var asked = server.WriteCrashNotesAsync();
            var (returnedAtOnce, stillRunning) = (asked.IsCompleted, !running.IsCompleted);
            await asked;
            await running;
            Assert.False(returnedAtOnce && stillRunning, "it returned with another pass still writing");
            Assert.Equal(0, await AttemptsOfAsync(processId));
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>Attaches the one terminal in the host to another connection, which is what the host sees of a dead server until it reads the end of its pipe.</summary>
    private async Task<PtyHostClient> HoldElsewhereAsync()
    {
        var holder = await PtyHostClient.ConnectAsync(_options.PipeName, TestTimeouts.Hang, CancellationToken.None);
        Assert.NotNull(holder);
        var session = Assert.Single(await holder!.ListAsync(CancellationToken.None));
        await holder.AttachAsync(session.Session, 0, session.Pid, CancellationToken.None);
        return holder;
    }

    /// <summary>
    /// The host may answer the next server before it has noticed that the last one is gone. It says the terminal is held
    /// then; a server that believed it never showed the terminal again, and nothing ended it.
    /// </summary>
    [SkippableFact]
    public async Task AHostThatHasNotNoticedTheCrash_IsWaitedFor()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        PtyHostClient? holder = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            holder = await HoldElsewhereAsync();

            next = Daemon.CreateSuccessorForTests(first);
            next.HolderGoneWait = TestTimeouts.Hang;
            var starting = StartAsync(next);
            await Task.Delay(300);
            Assert.False(starting.IsCompleted, "it serves only once it knows whose the terminal is");
            await holder.DisposeAsync();
            await starting.WaitAsync(TestTimeouts.Hang);

            await using var client = await DaemonWireClient.ConnectAsync(next);
            Assert.Contains(processId, LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
        }
        finally
        {
            if (holder is not null) await holder.DisposeAsync();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ATerminalAnotherServerHolds_IsLeftToIt()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        PtyHostClient? holder = null;
        try
        {
            var (_, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            holder = await HoldElsewhereAsync();

            next = Daemon.CreateSuccessorForTests(first);
            next.HolderGoneWait = TimeSpan.FromMilliseconds(300);
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.True(Assert.Single(await holder.ListAsync(CancellationToken.None)).Attached);
            Assert.Empty(next.LeftRunning.StillRunning);
            Assert.False(next.LeftRunning.Unnamed);
        }
        finally
        {
            if (holder is not null) await holder.DisposeAsync();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The server takes terminals over before it accepts a client. Building their PowerShell sessions is not part of that:
    /// it takes seconds on a cold server, the window killed servers that were doing it, and did so until the terminal was
    /// given up on.
    /// </summary>
    [SkippableFact]
    public async Task TakingOver_DoesNotWaitForAPowerShellSession()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        var never = new TaskCompletionSource();
        // The one place that builds a PowerShell session is occupied for as long as the test says.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread? builder = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            builder = new Thread(() => PowerShellWarmup.Serialize("test", () => { entered.SetResult(); never.Task.Wait(); return 0; })) { IsBackground = true };
            builder.Start();
            await entered.Task.WaitAsync(TestTimeouts.Hang);

            next = Daemon.CreateSuccessorForTests(first);
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            var held = LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText();
            Assert.Contains(processId, held);
        }
        finally
        {
            never.TrySetResult();
            builder?.Join(TestTimeouts.Hang);
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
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
                // sm.reconcile, which answers for a manager it does not hold too (the test's terminal has no shell of its own).
                list = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = smId }), "sm.reconcile");
                if (list.TryGetProperty("lostWithHost", out var lost) && lost.GetRawText().Contains(processId)) return;
                await Task.Delay(100);
            }
            Assert.Fail($"the list never said the terminal was lost: {list.GetRawText()}");
        }
        finally { await server.DisposeAsync(); }
    }
}
