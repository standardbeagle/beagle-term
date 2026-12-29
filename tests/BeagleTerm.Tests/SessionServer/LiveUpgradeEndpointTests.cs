using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// One daemon per instance, even when its socket file is removed under it. On a Windows tablet (2026-12-17) the runtime
/// directory was cleaned under a running daemon; the next window found no socket and started a second daemon, which
/// bound the path. The first kept a Claude terminal nobody could reach, the two rewrote the discovery entry over each
/// other, and the next install's live upgrade named the first, reached the second through the socket, upgraded it
/// (moved=0) and reported the first as "left running". These pin the daemon's side: it binds a removed socket again,
/// and a daemon another one has displaced stops claiming the path, never deletes the other's files, and ends when it
/// runs nothing — without ending a terminal it does run.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeEndpointTests
{
    private static async Task<JsonElement> HealthOverSocketAsync(Daemon server)
    {
        await using var client = await DaemonWireClient.ConnectSocketAsync(server.SocketPath);
        var health = await client.RequestAsync("health", new { });
        Assert.False(health.TryGetProperty("error", out var err), $"health: {err}");
        return health.GetProperty("result");
    }

    [Fact]
    public async Task ASocketFileRemovedUnderARunningServer_IsBoundAgain_AndTheServerStaysTheOneClientsReach()
    {
        var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync();
        try
        {
            await using var connected = await DaemonWireClient.ConnectSocketAsync(server.SocketPath);
            Assert.Equal(EndpointCheck.Intact, await server.CheckEndpointAsync(verify: true));

            File.Delete(server.SocketPath); // the directory cleaned under it

            Assert.Equal(EndpointCheck.Restored, await server.CheckEndpointAsync(verify: false));
            Assert.True(File.Exists(server.SocketPath), "the path is bound again");
            await HealthOverSocketAsync(server); // a NEW client reaches it: nobody needs to start a second daemon
            var still = await connected.RequestAsync("health", new { });
            Assert.False(still.TryGetProperty("error", out var err), $"the client connected before is still served: {err}");
            Assert.Equal(EndpointCheck.Intact, await server.CheckEndpointAsync(verify: true));
            Assert.False(server.Displaced);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// The server forgets a client as soon as it closes. Looked up after that, its own answer passed for another server's, now
    /// and then, and it stood down with nobody at its path.
    /// </summary>
    [Fact]
    public async Task AServerThatAsksItsOwnPath_KnowsItsOwnAnswerEveryTime()
    {
        var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync();
        try
        {
            for (var i = 0; i < 300; i++)
                Assert.False(await server.AnswersHereAsync(CancellationToken.None) is false, $"check {i} took this server for another");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task AServerAnotherHasDisplaced_StopsClaimingThePath_LeavesTheOthersFiles_AndWithNothingRunningStops()
    {
        var first = Daemon.CreateIsolatedForTests();
        await first.StartAsync();
        var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.EnableRemoteShutdown(reason => stopped.TrySetResult(reason));
        Daemon? second = null;
        try
        {
            File.Delete(first.SocketPath);
            // What the window did on the tablet: no socket, so a second daemon, which binds the free path.
            second = Daemon.CreateSuccessorForTests(first);
            await second.StartAsync();

            Assert.Equal(EndpointCheck.Displaced, await first.CheckEndpointAsync(verify: true));
            Assert.True(first.Displaced);
            Assert.Equal("displaced", await stopped.Task.WaitAsync(TestTimeouts.Hang));
            // A later check never takes the path back from the server that serves it.
            Assert.Equal(EndpointCheck.NotServing, await first.CheckEndpointAsync(verify: true));

            await first.DisposeAsync();
            Assert.True(File.Exists(second.SocketPath), "the displaced server's exit left the serving one's socket alone");
            await HealthOverSocketAsync(second);
            Assert.Equal(EndpointCheck.Intact, await second.CheckEndpointAsync(verify: true));
        }
        finally
        {
            await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
        }
    }

    /// <summary>
    /// The remote restart waits two seconds for the stopped server and then starts the next one. A teardown that takes longer
    /// ends beside it, before this server has looked at its path again: the files there are the next one's.
    /// </summary>
    [Fact]
    public async Task AServerStillEndingWhenTheNextOneServes_LeavesTheNextOnesFiles()
    {
        var ending = Daemon.CreateIsolatedForTests();
        await ending.StartAsync();
        var pidFile = Path.ChangeExtension(ending.SocketPath, ".pid");
        var files = new[] { ending.SocketPath, pidFile, ending.SocketPath + ".key" };
        Daemon? next = null;
        try
        {
            foreach (var file in files) File.Delete(file); // as the restart script does
            next = Daemon.CreateSuccessorForTests(ending);
            await next.StartAsync();
            await File.WriteAllTextAsync(pidFile, "1"); // in one test process both servers have the same pid

            await ending.DisposeAsync();

            Assert.All(files, file => Assert.True(File.Exists(file), $"{Path.GetFileName(file)} of the next server is gone"));
            await HealthOverSocketAsync(next);
        }
        finally
        {
            await ending.DisposeAsync();
            if (next is not null)
            {
                await File.WriteAllTextAsync(pidFile, Environment.ProcessId.ToString()); // its own again, so it removes its files
                await next.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The restart script removes the socket right after its stop signal. Bound again by the server it stopped, the path would
    /// be taken when the next server starts, which then refuses to.
    /// </summary>
    [Fact]
    public async Task AServerToldToStop_DoesNotBindItsRemovedSocketAgain()
    {
        var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync();
        try
        {
            server.RecordAndSaveOnSignal();
            File.Delete(server.SocketPath);

            Assert.Equal(EndpointCheck.NotServing, await server.CheckEndpointAsync(verify: false));
            Assert.False(File.Exists(server.SocketPath), "the path stays free for the next server");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ADisplacedServerThatRunsATerminal_KeepsIt_AndIsNotStopped()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "a ticking terminal needs Linux here");
        var first = Daemon.CreateIsolatedForTests();
        await first.StartAsync();
        var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.EnableRemoteShutdown(reason => stopped.TrySetResult(reason));
        Daemon? second = null;
        try
        {
            var window = await DaemonWireClient.ConnectAsync(first);
            await using var closing = window;
            var (processId, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(first, "endpoint-displaced");

            File.Delete(first.SocketPath);
            second = Daemon.CreateSuccessorForTests(first);
            await second.StartAsync();

            Assert.Equal(EndpointCheck.Displaced, await first.CheckEndpointAsync(verify: true));
            Assert.True(first.HandlerForTests<BeagleTerm.SessionServer.Fleet.FleetRpcHandler>().IsDisplaced, "the leases on file are the other server's");
            Assert.False(stopped.Task.IsCompleted, "a displaced server with a terminal is not stopped: that would end the terminal");
            Assert.True(LiveUpgradeTests.IsAlive(pid), "the terminal keeps running");

            LiveUpgradeTests.Result(await window.RequestAsync("process.kill", new { processId }), "process.kill");
            // The terminal's PowerShell shell is still the window's to use. With the window gone nothing can reach it any more.
            await window.DisposeAsync();
            var until = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
            while (!stopped.Task.IsCompleted && Environment.TickCount64 < until)
            {
                await first.CheckEndpointAsync(verify: false);
                await Task.Delay(50);
            }
            Assert.True(stopped.Task.IsCompleted, "the displaced server ends once its last terminal and its last window have gone");
        }
        finally
        {
            await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
        }
    }

    /// <summary>A terminal of the older kind (<c>session.create</c>) counts as much: the displaced server used to stop with it.</summary>
    [SkippableFact]
    public async Task ADisplacedServerThatRunsASession_KeepsIt()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a real terminal of Linux");
        var first = Daemon.CreateIsolatedForTests();
        await first.StartAsync();
        var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.EnableRemoteShutdown(reason => stopped.TrySetResult(reason));
        Daemon? second = null;
        try
        {
            await using var window = await DaemonWireClient.ConnectAsync(first);
            LiveUpgradeTests.Result(await window.RequestAsync("session.create", new { command = "cat", cwd = "/", cols = 80, rows = 24 }), "session.create");
            File.Delete(first.SocketPath);
            second = Daemon.CreateSuccessorForTests(first);
            await second.StartAsync();

            Assert.Equal(EndpointCheck.Displaced, await first.CheckEndpointAsync(verify: true));
            Assert.Equal(EndpointCheck.Displaced, await first.CheckEndpointAsync(verify: false));
            Assert.False(stopped.Task.IsCompleted, "stopping it would end the terminal");
        }
        finally
        {
            await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
        }
    }

    /// <summary>A user's idle PowerShell tab is kept until the user shuts it down, here too, while the window that shows it is connected.</summary>
    [Fact]
    public async Task ADisplacedServerWithAUsersIdleShell_StaysUntilItsWindowHasGone()
    {
        var first = Daemon.CreateIsolatedForTests();
        await first.StartAsync();
        var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.EnableRemoteShutdown(reason => stopped.TrySetResult(reason));
        Daemon? second = null;
        try
        {
            await using (var window = await DaemonWireClient.ConnectAsync(first))
            {
                LiveUpgradeTests.Result(await window.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "endpoint-shell" }), "sm.connect");
                File.Delete(first.SocketPath);
                second = Daemon.CreateSuccessorForTests(first);
                await second.StartAsync();

                Assert.Equal(EndpointCheck.Displaced, await first.CheckEndpointAsync(verify: true));
                Assert.Equal(EndpointCheck.Displaced, await first.CheckEndpointAsync(verify: false));
                Assert.False(stopped.Task.IsCompleted, "stopping it would end the shell");
            }
            var until = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
            while (!stopped.Task.IsCompleted && Environment.TickCount64 < until)
            {
                await first.CheckEndpointAsync(verify: false);
                await Task.Delay(50);
            }
            Assert.True(stopped.Task.IsCompleted, "nobody can reach the shell any more");
        }
        finally
        {
            await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
        }
    }

    /// <summary>
    /// The successor failed, nobody serves the path, and its lock stays taken (a server that hangs while it starts, no descriptors
    /// left). The terminals were paused for as long as that lasted.
    /// </summary>
    [SkippableFact]
    public async Task APathWhoseLockStaysTaken_DoesNotKeepTheTerminalsPaused()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var ended = 0;
        donor.BindLockWait = donor.SuccessorAnswerTimeout = TimeSpan.FromMilliseconds(200);
        donor.AdopterLives = _ => ended == 0;
        donor.EndAdopter = (_, _) => ++ended > 0;
        FileStream? held = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-locked");
            await using var window = await DaemonWireClient.ConnectAsync(donor);
            var outcome = await donor.UpgradeAsync(path =>
            {
                _ = Task.Run(async () =>
                {
                    using var launch = await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path]);
                    held = new FileStream(donor.SocketPath + ".bind", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                });
                return 0;
            }, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            Assert.False(outcome.Upgraded);
            Assert.False(donor.HandedOver);
            Assert.False(donor.Displaced);
            Assert.Equal(1, ended); // it could bind the path later and take the terminals over
            Assert.False(donor.KeepsResumeRecordsForTests, "a program that ends now ended by itself");
            Assert.Equal(EndpointCheck.Undecided, await donor.CheckEndpointAsync(verify: false));

            held!.Dispose();
            Assert.Equal(EndpointCheck.Restored, await donor.CheckEndpointAsync(verify: false));
            await HealthOverSocketAsync(donor);
            await window.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            held?.Dispose();
            await donor.DisposeAsync();
        }
    }

    /// <summary>The donor lets go of every terminal once a server says that it follows it, so one that could not take them over never says so.</summary>
    [Fact]
    public async Task AServerThatCouldNotTakeTheTerminalsOver_DoesNotSayItFollowsTheirServer()
    {
        Daemon.ForgetLineageForTests();
        var successor = Daemon.CreateIsolatedForTests();
        try
        {
            using var package = new AdoptionPackage(new HandoverManifest { DonorInstanceId = "the-donor", Processes = [null!] }, [], [], []);
            Assert.ThrowsAny<Exception>(() => successor.AdoptHandover(package));
            Assert.Empty(Daemon.PredecessorInstanceIds);
        }
        finally
        {
            await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The successor holds the path, runs, and never says that it follows this server. Letting go for it was a guess, and going on
    /// beside it let it take the terminals over later: it is ended first, and the path is bound again.
    /// </summary>
    [SkippableFact]
    public async Task ASuccessorThatNeverSaysItServes_IsEnded_AndTheServerCarriesOn()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Socket? silent = null;
        var ended = new List<int>();
        donor.AdopterLives = _ => ended.Count == 0;
        donor.SuccessorAnswerTimeout = TimeSpan.FromMilliseconds(300);
        donor.EndAdopter = (pid, _) =>
        {
            ended.Add(pid);
            silent!.Dispose();
            return true;
        };
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-silent");
            await using var window = await DaemonWireClient.ConnectAsync(donor);
            var outcome = await donor.UpgradeAsync(path =>
            {
                _ = Task.Run(async () =>
                {
                    using var launch = await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path]);
                    silent = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    silent.Bind(new UnixDomainSocketEndPoint(donor.SocketPath));
                    silent.Listen(16);
                });
                return Environment.ProcessId; // what the exchange proves about its peer; this test's own process
            }, CancellationToken.None);

            Assert.Equal([Environment.ProcessId], ended);
            Assert.False(outcome.Upgraded);
            Assert.False(donor.HandedOver);
            Assert.False(donor.Displaced, "the path is this server's again");
            await HealthOverSocketAsync(donor);
            await window.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            silent?.Dispose();
            await donor.DisposeAsync();
        }
    }

    /// <summary>
    /// The successor never says that it follows this server, and once it is ended somebody else holds the path, silent: a server
    /// that is starting. The path was given up for that one, which then failed to start: nobody new could reach the terminals.
    /// </summary>
    [SkippableFact]
    public async Task ASilentServerAtThePathAfterTheSuccessorEnded_IsNotTakenForOneThatServes()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Socket? silent = null;
        var ended = 0;
        donor.AdopterLives = _ => ended == 0;
        donor.SuccessorAnswerTimeout = TimeSpan.FromMilliseconds(300);
        donor.EndAdopter = (_, _) =>
        {
            silent!.Dispose();
            File.Delete(donor.SocketPath);
            silent = Hold(donor.SocketPath); // a window's server, in the moment the path was free
            return ++ended > 0;
        };
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-silent-other");
            await using var window = await DaemonWireClient.ConnectAsync(donor);
            var outcome = await donor.UpgradeAsync(path =>
            {
                _ = Task.Run(async () =>
                {
                    using var launch = await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path]);
                    silent = Hold(donor.SocketPath);
                });
                return Environment.ProcessId; // what the exchange proves about its peer; this test's own process
            }, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

            Assert.Equal(1, ended);
            Assert.False(outcome.Upgraded);
            Assert.False(donor.Displaced, "nobody said the path is theirs");
            Assert.Equal(EndpointCheck.Undecided, await donor.CheckEndpointAsync(verify: false));

            silent!.Dispose();
            File.Delete(donor.SocketPath);
            Assert.Equal(EndpointCheck.Restored, await donor.CheckEndpointAsync(verify: false));
            await HealthOverSocketAsync(donor);
            await window.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            silent?.Dispose();
            await donor.DisposeAsync();
        }

        static Socket Hold(string path)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(path));
            socket.Listen(16);
            return socket;
        }
    }

    /// <summary>
    /// A signal ends the old server while the new one has not said yet whether it serves. The terminal died with the old server and
    /// nothing said that it had been cut off; or, had it been handed over, a record would start it a second time.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerEndedDuringTheHandOver_LeavesTheTerminalRunningOrOnRecord(bool serves)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        var donor = Daemon.CreateIsolatedForTests();
        donor.KeepStateRootOnDisposeForTests = true;
        donor.HandoverStopBound = TestTimeouts.Hang;
        var root = donor.IsolatedStateRootForTests!;
        Daemon? successor = null;
        try
        {
            await donor.StartAsync();
            var (processId, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-ended");
            var received = new TaskCompletionSource<LiveUpgradeLaunch?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var upgrade = donor.UpgradeAsync(path =>
            {
                _ = Task.Run(async () =>
                {
                    try { received.SetResult(await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path])); }
                    catch (Exception ex) { received.SetException(ex); }
                });
                return 0;
            }, CancellationToken.None);
            using var launch = (await received.Task.WaitAsync(TestTimeouts.Hang))!;
            Assert.False(OnRecord(), "it is moving");

            donor.RecordAndSaveOnSignal();
            Assert.True(OnRecord(), "the server can be killed from here on");
            var ending = donor.DisposeAsync().AsTask();
            if (serves)
            {
                successor = Daemon.CreateSuccessorForTests(donor);
                launch.Expect(successor);
                await successor.StartAsync();
                await launch.CompleteAsync(successor);
            }
            else await launch.AbortAsync("it could not start");

            Assert.Equal(serves, (await upgrade.WaitAsync(TestTimeouts.Hang)).Upgraded);
            await ending.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(!serves, OnRecord());
            if (serves) Assert.Null(Record.Exception(() => System.Diagnostics.Process.GetProcessById(pid).Dispose()));

            bool OnRecord() => new ShutdownLedger(Path.Combine(root, ShutdownLedger.FileName), "the-next").Peek(processId) is not null;
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The new server was told that it may take over and has not said that it does when the old one ends. It is ended first: it took
    /// over terminals that the old one was taking down, and dropped the records that would have brought them back. One that cannot
    /// be ended may have them already, so they are left to it, and it drops the records itself.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerThatEndsBeforeTheSuccessorServes_EndsIt_OrLeavesItTheTerminals(bool canBeEnded)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        var donor = Daemon.CreateIsolatedForTests();
        donor.KeepStateRootOnDisposeForTests = true;
        donor.HandoverStopBound = TimeSpan.Zero;
        var root = donor.IsolatedStateRootForTests!;
        Daemon? successor = null;
        try
        {
            await donor.StartAsync();
            var (processId, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-ends-first");
            var received = new TaskCompletionSource<LiveUpgradeLaunch?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var upgrade = donor.UpgradeAsync(path =>
            {
                _ = Task.Run(async () =>
                {
                    try { received.SetResult(await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path])); }
                    catch (Exception ex) { received.SetException(ex); }
                });
                return 0;
            }, CancellationToken.None);
            using var launch = (await received.Task.WaitAsync(TestTimeouts.Hang))!;
            bool? ranThen = null;
            donor.EndAdopter = (_, _) =>
            {
                ranThen = LiveUpgradeTests.IsAlive(pid);
                if (canBeEnded) launch.Dispose();
                return canBeEnded;
            };

            donor.RecordAndSaveOnSignal();
            await donor.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);

            Assert.True(ranThen, "the successor was not ended, or only after the terminal");
            Assert.Equal(!canBeEnded, (await upgrade.WaitAsync(TestTimeouts.Hang)).Upgraded);
            Assert.True(OnRecord(), "nobody said that it serves");
            if (canBeEnded) return;

            Assert.True(LiveUpgradeTests.IsAlive(pid), "the successor may have it");
            successor = Daemon.CreateSuccessorForTests(donor);
            launch.Expect(successor);
            await successor.StartAsync();
            await launch.CompleteAsync(successor);
            Assert.False(OnRecord(), "it runs there");

            bool OnRecord() => new ShutdownLedger(Path.Combine(root, ShutdownLedger.FileName), "the-next").Peek(processId) is not null;
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The server is binding its path again when an upgrade begins. Bound after the path was released to the successor, it would
    /// be this server's own answer there that makes it give the path up.
    /// </summary>
    [SkippableFact]
    public async Task AnUpgrade_WaitsForALookAtThePathThatIsUnderWay()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        await using var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-look-under-way");
        var held = await LocalSocketGuard.LockForBindAsync(donor.SocketPath, TestTimeouts.Hang, CancellationToken.None);
        File.Delete(donor.SocketPath);
        donor.BindLockWait = TestTimeouts.Hang;
        var look = donor.CheckEndpointAsync(verify: false);
        Assert.False(look.IsCompleted);

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var upgrade = donor.UpgradeAsync(_ =>
        {
            started.SetResult(look.IsCompleted);
            throw new IOException("no successor in this test");
        }, CancellationToken.None);
        await Task.WhenAny(started.Task, Task.Delay(500));
        held?.Dispose();

        Assert.True(await started.Task.WaitAsync(TestTimeouts.Hang), "the successor was started while this server was still binding its path");
        Assert.Equal(EndpointCheck.Restored, await look.WaitAsync(TestTimeouts.Hang));
        Assert.False((await upgrade.WaitAsync(TestTimeouts.Hang)).Upgraded);
        await using var window = await DaemonWireClient.ConnectAsync(donor);
        await window.RequestAsync("process.kill", new { processId });
    }

    /// <summary>
    /// The successor failed and the path cannot be bound again: a directory that is no longer writable, a full disk. The server
    /// carries on for the clients it has, and used to be out of reach of every new one until it was restarted.
    /// </summary>
    [SkippableFact]
    public async Task APathThatCannotBeBoundAgainAfterAFailedUpgrade_IsTriedAgain()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a terminal moves by its descriptor on Linux only");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "endpoint-lost");
            await using var window = await DaemonWireClient.ConnectAsync(donor);
            var outcome = await donor.UpgradeAsync(path =>
            {
                _ = Task.Run(async () =>
                {
                    using var launch = await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path]);
                    Directory.CreateDirectory(donor.SocketPath + "/in-the-way");
                    await launch!.AbortAsync("the test");
                });
                return 0;
            }, CancellationToken.None);
            Assert.False(outcome.Upgraded);
            Assert.False(donor.HandedOver);
            Assert.Equal(EndpointCheck.Undecided, await donor.CheckEndpointAsync(verify: false));

            Directory.Delete(donor.SocketPath, recursive: true);
            // Somebody holds the path and says nothing: a server that is starting may be about to give it up again.
            using (var silent = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                silent.Bind(new UnixDomainSocketEndPoint(donor.SocketPath));
                silent.Listen(4);
                var hangsUp = Task.Run(async () =>
                {
                    try { while (true) (await silent.AcceptAsync()).Dispose(); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                });
                Assert.Equal(EndpointCheck.Undecided, await donor.CheckEndpointAsync(verify: false));
                Assert.False(donor.Displaced, "nobody said the path is theirs");
                silent.Dispose();
                await hangsUp.WaitAsync(TestTimeouts.Hang);
            }
            Assert.Equal(EndpointCheck.Restored, await donor.CheckEndpointAsync(verify: false));
            await HealthOverSocketAsync(donor);
            await window.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            if (Directory.Exists(donor.SocketPath)) Directory.Delete(donor.SocketPath, recursive: true);
            await donor.DisposeAsync();
        }
    }
}
