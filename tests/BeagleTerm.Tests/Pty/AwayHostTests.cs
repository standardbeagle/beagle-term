using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A host that outlasts the reconnect ramp is away, not failed: it is probed, attach-only, until it is back, a person
/// is needed, the user says stop, or nothing uses it. Run on the shared manager base, so it holds for SSH and WSL.
/// </summary>
public class AwayHostTests
{
    private const int Ramp = 30;

    private static Exception Absent() => new ConnectionFailedException(ConnectionFailureReason.HostUnreachable, "no route");

    /// <summary>Connects, then drops the connection; <paramref name="host"/> answers every connect after that.</summary>
    private static async Task<Task> DropAsync(FakeHostManager manager, Func<FakeHostConnection, Task> host)
    {
        var connection = await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        lock (manager.Policies) manager.Policies.Clear();
        lock (manager.States) manager.States.Clear();
        // Held until the loop is in hand, so a fast run cannot end before the test looks at it.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Host = async c => { await gate.Task.WaitAsync(TestTimeouts.Hang); await host(c); };
        connection.Drop();
        var loop = manager.Loop("box");
        gate.SetResult();
        return loop;
    }

    /// <summary>What the host's tag shows; it goes with every state but Connected, so each connect has to say it again.</summary>
    [Fact]
    public async Task AHostOnAnEarlyBuild_IsReportedAfterConnected_ByTheFirstConnectAndByEachReconnect()
    {
        using var manager = new FakeHostManager();
        var mark = new BeagleTerm.Utilities.EarlyBuildMark("early", DateTimeOffset.UnixEpoch.AddDays(1));
        var reports = new List<(string Key, BeagleTerm.Utilities.EarlyBuildMark Mark, ConnectionStateKind After)>();
        manager.EarlyBuildAttached += (_, e) => { lock (reports) reports.Add((e.ConnectionKey, e.Mark, manager.StatesSoFar()[^1].State)); };
        Task Marked(FakeHostConnection c) { c.Keeps(mark); return Task.CompletedTask; }
        manager.Host = Marked;

        var loop = await DropAsync(manager, Marked);
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(mark, manager.EarlyBuilds["box"]); // for a page that loads later
        lock (reports) Assert.Equal(new[] { ("box", mark, ConnectionStateKind.Connected), ("box", mark, ConnectionStateKind.Connected) }, reports);
    }

    [Fact]
    public async Task AHostThatReturnsAfterTenHours_ComesBackByItself_AndWasOnlyEverAttachedTo()
    {
        using var manager = new FakeHostManager();
        var back = TimeSpan.FromHours(10);

        var loop = await DropAsync(manager, _ => manager.Clock.Elapsed >= back ? Task.CompletedTask : throw Absent());
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, manager.Reconnected);   // what reattaches its terminals and desktops
        Assert.Equal(0, manager.GaveUp);        // nothing waiting on it was told it is lost
        // Virtual time: the probe that found it was the first one after it returned.
        Assert.Equal(AwayHostPolicy.MaxProbe, TimeSpan.FromMinutes(5));
        Assert.Equal(1, Math.Ceiling((manager.Clock.Elapsed - back) / AwayHostPolicy.MaxProbe));

        var policies = manager.PoliciesSoFar();
        Assert.All(policies.Take(Ramp), p => Assert.Equal(RemoteConnectPolicy.Full, p));
        Assert.All(policies.Skip(Ramp), p => Assert.Equal(RemoteConnectPolicy.AttachOnly, p));
        Assert.True(policies.Count > Ramp + 100);

        var states = manager.StatesSoFar();
        Assert.Equal(ConnectionStateKind.Connected, states[^1].State);
        Assert.DoesNotContain(states, s => s.State is ConnectionStateKind.Failed or ConnectionStateKind.Disconnected);
        // One calm report per probe: when it was last there, no count, no stage, no error text.
        var away = states.Where(s => s.Away).ToList();
        Assert.Equal(policies.Count - Ramp, away.Count);
        Assert.Equal(away.Count, states.SkipWhile(s => !s.Away).Count() - 1);
        Assert.All(away, s =>
        {
            Assert.Equal(ConnectionStateKind.Reconnecting, s.State);
            Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), s.LastSeen);
            Assert.Null(s.Attempt);
            Assert.Null(s.MaxAttempts);
            Assert.Null(s.Error);
            Assert.Null(s.StageMessage);
        });
        Assert.Equal(ConnectionFailureReason.HostUnreachable, away[^1].FailureReason);
    }

    [Theory]
    [InlineData(1)]         // refused at once: no second try at somebody's account
    [InlineData(Ramp + 5)]  // refused when the host came back
    public async Task AFailureThatNeedsThePerson_StopsAndAsks(int refusedAt)
    {
        foreach (var reason in new[] { ConnectionFailureReason.AuthFailed, ConnectionFailureReason.HostKeyNotTrusted })
        {
            using var manager = new FakeHostManager();
            var tries = 0;
            var loop = await DropAsync(manager, _ => throw (++tries < refusedAt
                ? Absent() : new ConnectionFailedException(reason)));
            await loop.WaitAsync(TestTimeouts.Hang);

            Assert.Equal(refusedAt, tries);
            var last = manager.StatesSoFar()[^1];
            Assert.Equal(ConnectionStateKind.Failed, last.State);
            Assert.Equal(reason, last.FailureReason);
            Assert.Equal(1, manager.GaveUp);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheUsersStop_EndsTheProbing(bool disconnect)
    {
        using var manager = new FakeHostManager();
        var tries = 0;
        var loop = await DropAsync(manager, _ =>
        {
            if (++tries == Ramp + 3)
            {
                if (disconnect) manager.Disconnect("box"); else manager.CancelReconnect("box");
            }
            throw Absent();
        });
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Ramp + 3, tries);
        Assert.Equal(1, manager.GaveUp);
        Assert.Contains(manager.StatesSoFar(), s =>
            s.State == (disconnect ? ConnectionStateKind.Disconnected : ConnectionStateKind.Failed));
        Assert.False(manager.IsAway("box"));
    }

    [Fact]
    public async Task AHostNothingUsesAnyMore_IsLeftAlone_WithoutAFailure()
    {
        using var manager = new FakeHostManager();
        var tries = 0;
        manager.HostNeeded = _ => tries < Ramp + 4;
        var loop = await DropAsync(manager, _ => { tries++; throw Absent(); });
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Ramp + 4, tries);
        Assert.Equal(ConnectionStateKind.Disconnected, manager.StatesSoFar()[^1].State);
        Assert.Equal(1, manager.GaveUp); // whoever still waits is released
    }

    [Fact]
    public async Task AManagerNobodyToldWhatIsNeeded_FailsAtTheEndOfTheRamp()
    {
        using var manager = new FakeHostManager { HostNeeded = null };
        var loop = await DropAsync(manager, _ => throw Absent());
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Ramp, manager.PoliciesSoFar().Count);
        Assert.Equal(ConnectionStateKind.Failed, manager.StatesSoFar()[^1].State);
    }

    [Fact]
    public async Task AReconnectByTheUser_GetsFullAttemptsAgain_OnAHostThatIsBackWithoutItsServer()
    {
        // Rebooted overnight: the probes find it and may not start anything; the person asking may.
        using var manager = new FakeHostManager();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await DropAsync(manager, c =>
        {
            if (c.ConnectPolicy == RemoteConnectPolicy.Full && manager.PoliciesSoFar().Count > Ramp) return Task.CompletedTask;
            if (manager.PoliciesSoFar().Count == Ramp + 2) asked.TrySetResult();
            throw new ConnectionFailedException(ConnectionFailureReason.DaemonNotRunning);
        });
        await asked.Task.WaitAsync(TestTimeouts.Hang);

        Assert.True(manager.TriggerReconnect("box"));
        await first.WaitAsync(TestTimeouts.Hang);
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);

        Assert.Equal(RemoteConnectPolicy.Full, manager.PoliciesSoFar()[^1]);
        Assert.Equal(ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        Assert.Equal(1, manager.Reconnected);
        Assert.Equal(0, manager.GaveUp);
    }

    // The three below were found by the state models (tests/Statewalk/models/host-*.kdl), which run more orders.

    [Fact]
    public async Task StopTrying_IsNotFollowedByTheConnectOfATerminalThatWaitedForTheLoop()
    {
        using var manager = new FakeHostManager();
        var asked = new SemaphoreSlim(0);
        var loop = await DropAsync(manager, _ => { asked.Release(); return new TaskCompletionSource().Task; });
        Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
        var terminal = manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var tries = manager.PoliciesSoFar().Count;

        manager.CancelReconnect("box");
        await loop.WaitAsync(TestTimeouts.Hang);

        await Assert.ThrowsAsync<IOException>(() => terminal.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(tries, manager.PoliciesSoFar().Count);
        Assert.Equal(ConnectionStateKind.Failed, manager.StatesSoFar()[^1].State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheUsersStop_EndsTheQuestionWhetherTheHostIsSetUp(bool disconnect)
    {
        using var manager = new FakeHostManager();
        var asked = new SemaphoreSlim(0);
        var loop = await DropAsync(manager, c =>
        {
            if (c.ConnectPolicy == RemoteConnectPolicy.AttachOnly) { asked.Release(); return new TaskCompletionSource().Task; }
            throw ConnectionFailedException.HostSetupNeeded(
                new HostSetupProblem(HostSetupKind.MissingLibrary, "a library is missing", null, null), null);
        });
        await loop.WaitAsync(TestTimeouts.Hang);
        Assert.True(await asked.WaitAsync(TestTimeouts.Hang));

        if (disconnect) manager.Disconnect("box"); else manager.CancelReconnect("box");

        Assert.False(manager.IsWatchingSetup("box"));
        Assert.Equal(disconnect, manager.IsDetachedByUser("box"));
    }

    [Fact]
    public async Task ADisconnectAsTheHostComesBack_LeavesTheTabDisconnected()
    {
        using var manager = new FakeHostManager();
        var heard = new List<ConnectionStateKind>();
        manager.ConnectionStateChanged += (_, e) =>
        {
            // The user disconnects while Connected is on its way to the tab.
            if (e.State == ConnectionStateKind.Connected && manager.Reconnected == 0 && heard.Contains(ConnectionStateKind.Reconnecting))
                manager.Disconnect("box");
            heard.Add(e.State);
        };
        var loop = await DropAsync(manager, _ => Task.CompletedTask);
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ConnectionStateKind.Disconnected, heard[^1]);
        Assert.Contains(ConnectionStateKind.Connected, heard);
        Assert.Equal(0, manager.Reconnected); // nothing is reattached over a connection that is gone
        Assert.Equal(1, manager.GaveUp);
    }

    // ---- a loop that was overtaken says nothing more ----

    /// <summary>
    /// The old loop has looked that the host is still its own and is about to say "reconnecting"; before it does, the
    /// user's press runs to its end. The old loop's word then came last: a host that was back read "reconnecting" until
    /// the window was reloaded, and so did one the user had left.
    /// </summary>
    [Theory]
    [InlineData(2, "reconnect")]
    [InlineData(Ramp + 2, "reconnect")]
    [InlineData(2, "stop, reconnect")]
    [InlineData(Ramp + 2, "stop, reconnect")]
    [InlineData(2, "disconnect")]
    [InlineData(Ramp + 2, "disconnect")]
    [InlineData(2, "stop, disconnect")]
    [InlineData(Ramp + 2, "stop, disconnect")]
    public async Task ALoopThatWasOvertakenAsItWasAboutToSpeak_SaysNothingMore(int attempt, string pressed)
    {
        using var manager = new FakeHostManager();
        var about = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var speak = new ManualResetEventSlim(false);
        manager.AttemptStarting = n => { if (n == attempt && about.TrySetResult()) speak.Wait(TestTimeouts.Hang); };
        var back = false;
        var old = await DropAsync(manager, _ => Volatile.Read(ref back) ? Task.CompletedTask : throw Absent());
        await about.Task.WaitAsync(TestTimeouts.Hang);
        Volatile.Write(ref back, true);

        if (pressed.StartsWith("stop", StringComparison.Ordinal)) manager.CancelReconnect("box");
        var leaves = pressed.EndsWith("disconnect", StringComparison.Ordinal);
        if (leaves) manager.Disconnect("box");
        else
        {
            Assert.True(manager.ReconnectNow("box"));
            await manager.Loop("box").WaitAsync(TestTimeouts.Hang);
            Assert.Equal(ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        }
        var before = manager.StatesSoFar().Count;
        speak.Set();
        await old.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(before, manager.StatesSoFar().Count);
        Assert.Equal(leaves ? ConnectionStateKind.Disconnected : ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        Assert.Equal(leaves ? 0 : 1, manager.Reconnected);
        Assert.Equal(leaves ? 1 : 0, manager.GaveUp); // whoever waited is told once, by whoever owns the answer
        Assert.Equal(0, manager.HandOversPendingForTests);
    }

    [Fact]
    public async Task ALoopThatWasOvertakenAsItFoundTheHostUnneeded_DoesNotSayDisconnected()
    {
        using var manager = new FakeHostManager();
        var about = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var speak = new ManualResetEventSlim(false);
        manager.HostNeeded = _ => { if (about.TrySetResult()) speak.Wait(TestTimeouts.Hang); return false; };
        var back = false;
        var old = await DropAsync(manager, _ => Volatile.Read(ref back) ? Task.CompletedTask : throw Absent());
        await about.Task.WaitAsync(TestTimeouts.Hang);
        Volatile.Write(ref back, true);

        Assert.True(manager.ReconnectNow("box"));
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);
        speak.Set();
        await old.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        Assert.Equal(0, manager.GaveUp);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(Ramp + 2, false)]
    [InlineData(2, true)]
    [InlineData(Ramp + 2, true)]
    public async Task AReplacementThatIsCancelledBesideAStoppedLoop_StillEndsInAnAnswer(int attempt, bool leaves)
    {
        using var manager = new FakeHostManager();
        var about = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var speak = new ManualResetEventSlim(false);
        manager.AttemptStarting = n => { if (n == attempt && about.TrySetResult()) speak.Wait(TestTimeouts.Hang); };
        var back = false;
        var old = await DropAsync(manager, _ => Volatile.Read(ref back) ? Task.CompletedTask : throw Absent());
        await about.Task.WaitAsync(TestTimeouts.Hang);
        Volatile.Write(ref back, true);

        manager.CancelReconnect("box"); // told to stop, and not at its end yet
        using var cancel = new CancellationTokenSource();
        var replacing = manager.ReplaceBridgeAsync(new FakeHostConfig("box"), cancel.Token); // waits on that loop's attempt
        Assert.False(replacing.IsCompleted);
        if (leaves) manager.Disconnect("box"); else cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacing.WaitAsync(TestTimeouts.Hang));

        if (!leaves)
        {
            Assert.NotSame(old, manager.Loop("box")); // the stopped loop will not say how it ended
            await manager.Loop("box").WaitAsync(TestTimeouts.Hang);
        }
        speak.Set();
        await old.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(leaves ? ConnectionStateKind.Disconnected : ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        Assert.Equal(leaves ? 0 : 1, manager.Reconnected);
        Assert.Equal(leaves ? 1 : 0, manager.GaveUp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkThatDropsAsItsLoopEnds_IsNotForgotten(bool leaves)
    {
        using var manager = new FakeHostManager();
        FakeHostConnection? latest = null;
        var ended = 0;
        // The loop has connected and told everybody; only its place in the registry is left.
        manager.LoopEnding = _ =>
        {
            if (Interlocked.Increment(ref ended) != 1) return;
            if (leaves) manager.Evicted = () => manager.Disconnect("box");
            latest!.Drop();
        };
        var old = await DropAsync(manager, c => { latest = c; return Task.CompletedTask; });
        await old.WaitAsync(TestTimeouts.Hang);
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);

        Assert.Equal(leaves ? ConnectionStateKind.Disconnected : ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        Assert.Equal(leaves ? 1 : 2, manager.Reconnected);
        Assert.Equal(leaves ? 1 : 0, manager.GaveUp);
        Assert.Equal(!leaves, manager.TryGetConnectedBridge(new FakeHostConfig("box")) is not null);
    }

    [Fact]
    public async Task ADisconnectThatIsOvertakenByAReconnect_DoesNotSayDisconnectedAfterIt()
    {
        using var manager = new FakeHostManager();
        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var leaving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var say = new ManualResetEventSlim(false);
        manager.Leaving = () => { leaving.TrySetResult(); say.Wait(TestTimeouts.Hang); };
        var disconnect = Task.Run(() => manager.Disconnect("box"));
        await leaving.Task.WaitAsync(TestTimeouts.Hang);

        manager.TriggerReconnect("box");
        await manager.GetOrCreateAsync(new FakeHostConfig("box")).WaitAsync(TestTimeouts.Hang);
        say.Set();
        await disconnect.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
    }

    [Theory]
    [InlineData(false)] // the Reconnect finds the connection still there (WSL)
    [InlineData(true)]  // the Reconnect starts a loop of its own (SSH)
    public async Task AReconnectThatTheDisconnectStillEnds_LeavesTheTabDisconnected(bool loop)
    {
        using var manager = new FakeHostManager();
        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var tried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Host = _ => { tried.TrySetResult(); return new TaskCompletionSource().Task; };
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var goOn = new ManualResetEventSlim(false);
        manager.HeldForTests = () => { held.TrySetResult(); goOn.Wait(TestTimeouts.Hang); };
        var disconnect = Task.Run(() => manager.Disconnect("box"));
        await held.Task.WaitAsync(TestTimeouts.Hang);

        manager.TriggerReconnect("box");
        if (loop)
        {
            Assert.True(manager.ReconnectAfresh("box"));
            await tried.Task.WaitAsync(TestTimeouts.Hang);
        }
        else await manager.GetOrCreateAsync(new FakeHostConfig("box")).WaitAsync(TestTimeouts.Hang);
        var running = manager.Loop("box");
        goOn.Set();
        await disconnect.WaitAsync(TestTimeouts.Hang);
        await running.WaitAsync(TestTimeouts.Hang);

        Assert.Null(manager.TryGetConnectedBridge(new FakeHostConfig("box")));
        Assert.Equal(ConnectionStateKind.Disconnected, manager.StatesSoFar()[^1].State);
    }

    [Theory]
    [InlineData(false)] // the host has not answered yet
    [InlineData(true)]  // it has: the tab heard Connected, and the connection is not in the registry yet
    public async Task ADisconnectThatEndsDuringTheNextConnect_IsNotTheLastWord(bool said)
    {
        using var manager = new FakeHostManager();
        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var telling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var tell = new ManualResetEventSlim(false);
        manager.Leaving = () => { telling.TrySetResult(); tell.Wait(TestTimeouts.Hang); };
        var disconnect = Task.Run(() => manager.Disconnect("box"));
        await telling.Task.WaitAsync(TestTimeouts.Hang);

        var there = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var publish = new ManualResetEventSlim(false);
        manager.Host = _ => { if (!said) there.TrySetResult(); return said ? Task.CompletedTask : answer.Task; };
        manager.ConnectionStateChanged += (_, e) =>
        {
            if (said && e.State == ConnectionStateKind.Connected && there.TrySetResult()) publish.Wait(TestTimeouts.Hang);
        };
        manager.TriggerReconnect("box");
        var connect = Task.Run(() => manager.GetOrCreateAsync(new FakeHostConfig("box")));
        await there.Task.WaitAsync(TestTimeouts.Hang);
        tell.Set();
        await disconnect.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(ConnectionStateKind.Disconnected, manager.StatesSoFar()[^1].State); // true at this moment

        answer.TrySetResult();
        publish.Set();
        await connect.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
    }

    [Fact]
    public async Task ALoopThatWasReplacedAsItWentOn_LeavesItsSuccessorsAttemptToWaitOn()
    {
        using var manager = new FakeHostManager();
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var goOn = new ManualResetEventSlim(false);
        manager.HostNeeded = _ => { if (looked.TrySetResult()) goOn.Wait(TestTimeouts.Hang); return true; };
        var replaced = false;
        var old = await DropAsync(manager, _ => Volatile.Read(ref replaced) ? new TaskCompletionSource().Task : throw Absent());
        await looked.Task.WaitAsync(TestTimeouts.Hang); // it has looked for a cancel, and is about to register its next attempt
        Volatile.Write(ref replaced, true);
        Assert.True(manager.ReconnectNow("box"));
        goOn.Set();
        await old.WaitAsync(TestTimeouts.Hang);

        var terminal = manager.GetOrCreateAsync(new FakeHostConfig("box"));
        manager.CancelReconnect("box"); // "Stop trying" reaches the terminal, which waits on the new loop

        await Assert.ThrowsAnyAsync<IOException>(() => terminal.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task AReconnectOfAHostThatIsConnected_SaysSo()
    {
        using var manager = new FakeHostManager();
        var connection = await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        lock (manager.States) manager.States.Clear();

        Assert.False(manager.TriggerReconnect("box")); // nothing to restart

        Assert.Equal(ConnectionStateKind.Connected, Assert.Single(manager.StatesSoFar()).State);
        Assert.True(manager.IsPublished("box", connection));
    }

    // ---- a disconnect stays, whatever the link is doing at that moment ----

    private static async Task AssertLeftAsync(FakeHostManager manager)
    {
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);
        Assert.True(manager.IsDetachedByUser("box"));
        Assert.Equal(ConnectionStateKind.Disconnected, manager.StatesSoFar()[^1].State);
        Assert.Null(manager.TryGetConnectedBridge(new FakeHostConfig("box")));
        Assert.Equal(1, manager.GaveUp); // whatever waited on the link is told, once
        var refused = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => manager.GetOrCreateAsync(new FakeHostConfig("box")));
        Assert.Equal(ConnectionFailureReason.DetachedByUser, refused.Reason);
    }

    [Fact]
    public async Task ADisconnectTheInstantTheLinkDrops_IsKept()
    {
        using var manager = new FakeHostManager();
        var connection = await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        lock (manager.Policies) manager.Policies.Clear();
        // The dropped connection is out of the registry and its reconnect loop is not started yet.
        manager.Evicted = () => manager.Disconnect("box");

        connection.Drop();

        await AssertLeftAsync(manager);
        Assert.Empty(manager.PoliciesSoFar()); // nothing contacted the host
    }

    [Fact]
    public async Task ADisconnectTheInstantAReplacementTakesTheOldConnectionOut_IsKept()
    {
        using var manager = new FakeHostManager();
        var connection = await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        lock (manager.Policies) manager.Policies.Clear();
        connection.Disconnected += (_, _) => manager.Disconnect("box");

        await Assert.ThrowsAsync<ConnectionFailedException>(
            () => manager.ReplaceBridgeAsync(new FakeHostConfig("box")));

        await AssertLeftAsync(manager);
        Assert.Empty(manager.PoliciesSoFar());
    }

    [Fact]
    public async Task ATerminalWaitingOnALoopThatIsReplaced_WaitsOnTheNewOne()
    {
        using var manager = new FakeHostManager();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await DropAsync(manager, c =>
        {
            if (c.ConnectPolicy == RemoteConnectPolicy.AttachOnly) probing.TrySetResult();
            else if (probing.Task.IsCompleted) asked.TrySetResult();
            else throw Absent();
            return new TaskCompletionSource().Task; // it never answers
        });
        await probing.Task.WaitAsync(TestTimeouts.Hang);
        var terminal = manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var dials = manager.PoliciesSoFar().Count;

        Assert.True(manager.AskedFor("box"));
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        manager.CancelReconnect("box"); // "Stop trying" reaches the terminal too

        await Assert.ThrowsAsync<IOException>(() => terminal.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(dials + 1, manager.PoliciesSoFar().Count); // the new loop's attempt, and no other
    }

    /// <summary>
    /// The same, with the terminal running again only once the user has ended the new loop too, or the one that replaced
    /// that: nothing is left to find, and it must not take that for a host nobody is connecting to and dial it.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task ATerminalThatHearsOfTheReplacementOnlyAfterItEnded_DoesNotDialTheHostItself(int replacements, bool disconnect)
    {
        using var manager = new FakeHostManager();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var asked = new SemaphoreSlim(0);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await DropAsync(manager, c =>
        {
            if (ended.Task.IsCompleted) throw Absent(); // a connect nobody asked for
            if (c.ConnectPolicy == RemoteConnectPolicy.AttachOnly) probing.TrySetResult();
            else if (probing.Task.IsCompleted) asked.Release();
            else throw Absent();
            return new TaskCompletionSource().Task; // it never answers
        });
        await probing.Task.WaitAsync(TestTimeouts.Hang);
        // The terminal runs again only once the loops are over: the thread pool running it late, as under load.
        manager.JoinerWokeForTests = _ => ended.Task.Wait(TestTimeouts.Hang);
        var terminal = manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var dials = manager.PoliciesSoFar().Count;

        for (var i = 0; i < replacements; i++)
        {
            manager.ReplaceLoop("box");
            Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
        }
        var last = manager.Loop("box");
        if (disconnect) manager.Disconnect("box"); else manager.CancelReconnect("box");
        await last.WaitAsync(TestTimeouts.Hang);
        ended.SetResult();

        var told = await Record.ExceptionAsync(() => terminal.WaitAsync(TestTimeouts.Hang));
        if (disconnect) Assert.True(told is OperationCanceledException or ConnectionFailedException { Reason: ConnectionFailureReason.DetachedByUser }, $"{told}");
        else Assert.IsType<IOException>(told);
        Assert.Equal(dials + replacements, manager.PoliciesSoFar().Count); // the new loops' attempts, and no other
    }

    /// <summary>The new loop has the host back before the terminal runs again: the terminal gets that connection.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ATerminalThatHearsOfTheReplacementOnlyAfterItConnected_GetsItsConnection(int replacements)
    {
        using var manager = new FakeHostManager();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var asked = new SemaphoreSlim(0);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answers = 0;
        await DropAsync(manager, c =>
        {
            if (c.ConnectPolicy == RemoteConnectPolicy.AttachOnly) probing.TrySetResult();
            else if (probing.Task.IsCompleted)
            {
                asked.Release();
                if (Interlocked.Increment(ref answers) == replacements) return Task.CompletedTask;
            }
            else throw Absent();
            return new TaskCompletionSource().Task; // it never answers
        });
        await probing.Task.WaitAsync(TestTimeouts.Hang);
        manager.JoinerWokeForTests = _ => connected.Task.Wait(TestTimeouts.Hang);
        var terminal = manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var dials = manager.PoliciesSoFar().Count;

        for (var i = 0; i < replacements; i++)
        {
            manager.ReplaceLoop("box");
            Assert.True(await asked.WaitAsync(TestTimeouts.Hang));
        }
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);
        connected.SetResult();

        Assert.True(manager.IsPublished("box", await terminal.WaitAsync(TestTimeouts.Hang)));
        Assert.Equal(dials + replacements, manager.PoliciesSoFar().Count);
    }

    [Fact]
    public async Task ATerminalThatWakesAfterTheNewLoopWasStopped_IsToldItStopped_AndConnectsNothing()
    {
        using var manager = new FakeHostManager();
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = false;
        await DropAsync(manager, c =>
        {
            if (Volatile.Read(ref stopped)) throw new InvalidOperationException("a connect after Stop trying");
            if (c.ConnectPolicy == RemoteConnectPolicy.AttachOnly) probing.TrySetResult();
            else if (probing.Task.IsCompleted) asked.TrySetResult();
            else throw Absent();
            return new TaskCompletionSource().Task; // it never answers
        });
        await probing.Task.WaitAsync(TestTimeouts.Hang);
        // The terminal wakes when the away loop it waits on is replaced, and is held there until the new loop is over:
        // the thread pool running it late, as it does under load.
        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        manager.JoinerWokeForTests = _ => { if (woke.TrySetResult()) release.Wait(TestTimeouts.Hang); };
        var terminal = manager.GetOrCreateAsync(new FakeHostConfig("box"));

        Assert.True(manager.AskedFor("box"));
        await woke.Task.WaitAsync(TestTimeouts.Hang);
        var successor = manager.Loop("box");
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        var dials = manager.PoliciesSoFar().Count;
        Volatile.Write(ref stopped, true);
        manager.CancelReconnect("box");
        await successor.WaitAsync(TestTimeouts.Hang);
        release.Set();

        await Assert.ThrowsAsync<IOException>(() => terminal.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(dials, manager.PoliciesSoFar().Count);
    }

    [Fact]
    public async Task AReconnectNowLandingAsALoopEnds_LeavesNoHandOverBehind()
    {
        using var manager = new FakeHostManager();
        CancellationTokenSource? first = null;
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var mayEnd = new ManualResetEventSlim(false);
        manager.LoopCreated = cts => first ??= cts;
        // The first loop parks at the very end of its finally: it has taken any hand-over, and its bookkeeping is still there.
        manager.LoopEnding = cts => { if (ReferenceEquals(cts, first) && ending.TrySetResult()) mayEnd.Wait(TestTimeouts.Hang); };
        var loop = await DropAsync(manager, _ => Task.CompletedTask); // the host is back at the first attempt
        await ending.Task.WaitAsync(TestTimeouts.Hang);

        Assert.True(manager.ReconnectNow("box"));
        var successor = manager.Loop("box");
        mayEnd.Set();
        await loop.WaitAsync(TestTimeouts.Hang);
        await successor.WaitAsync(TestTimeouts.Hang); // finds the host connected and ends

        Assert.Equal(0, manager.HandOversPendingForTests);
    }

    [Fact]
    public async Task ADisconnectOfAHostThatAlreadyFailed_IsKept()
    {
        using var manager = new FakeHostManager();
        manager.Host = _ => throw new ConnectionFailedException(ConnectionFailureReason.AuthFailed);
        await Assert.ThrowsAsync<ConnectionFailedException>(() => manager.GetOrCreateAsync(new FakeHostConfig("box")));

        manager.Disconnect("box");

        Assert.True(manager.IsDetachedByUser("box"));
        Assert.Equal(ConnectionStateKind.Disconnected, manager.StatesSoFar()[^1].State);
    }

    [Fact]
    public async Task AnSshHostTheUserDisconnected_RefusesABackgroundConnect_UntilReconnect()
    {
        var config = new WorkspaceTransportConfig { Hostname = "host.invalid", Port = 22, Username = "nobody" };
        var dials = 0;
        using var manager = new WorkspaceConnectionManager { HostForTest = (_, _) => { dials++; return Task.CompletedTask; } };
        await manager.GetOrCreateAsync(config);

        manager.Disconnect(config.ConnectionKey!);

        var refused = await Assert.ThrowsAsync<ConnectionFailedException>(() => manager.GetOrCreateAsync(config));
        Assert.Equal(ConnectionFailureReason.DetachedByUser, refused.Reason);
        Assert.Equal(1, dials);

        // Reconnect lifts it. The disconnect forgot the config, so the caller connects.
        Assert.False(manager.TriggerReconnect(config.ConnectionKey!));
        await manager.GetOrCreateAsync(config);
        Assert.Equal(2, dials);
    }

    // ---- what the user opens next is the user asking for the host ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatTheUserOpens_LiftsOnlyADisconnectTheirWindowHadHeardOf(bool ssh)
    {
        var config = new WorkspaceTransportConfig { Hostname = "host.invalid", Port = 22, Username = "nobody" };
        using var other = new FakeHostManager();
        using var overSsh = new WorkspaceConnectionManager { HostForTest = (_, _) => Task.CompletedTask };
        ISessionBridgeManager manager = ssh ? overSsh : other;
        var key = ssh ? config.ConnectionKey! : "box";
        async Task ConnectAsync() { if (ssh) await overSsh.GetOrCreateAsync(config); else await other.GetOrCreateAsync(new FakeHostConfig("box")); }
        var heard = new List<string>();
        manager.ConnectionStateChanged += (_, e) => { if (e.DisconnectId is { } id) heard.Add(id); };
        await ConnectAsync();

        manager.Disconnect(key);
        string[] before = [.. heard]; // an open pressed here is on its way as the user disconnects again
        manager.Disconnect(key, "named-by-the-window");

        Assert.Equal("named-by-the-window", heard[^1]);
        Assert.False(manager.OpenedByUser(key, before));
        await Assert.ThrowsAsync<ConnectionFailedException>(ConnectAsync);

        Assert.True(manager.OpenedByUser(key, heard));
        await ConnectAsync();
        Assert.Empty(manager.DisconnectedByUser);
    }

    /// <summary>
    /// Reconnect on a host with nothing open names only the key. Disconnect leaves nothing to restart, so lifting the
    /// hold was all it did: the page said there was nothing to reconnect and the host stayed down.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectingADisconnectedHostWithNothingOpen_ConnectsIt(bool ssh)
    {
        var config = new WorkspaceTransportConfig { Hostname = "host.invalid", Port = 22, Username = "nobody" };
        using var other = new FakeHostManager();
        using var overSsh = new WorkspaceConnectionManager { HostForTest = (_, _) => Task.CompletedTask };
        ISessionBridgeManager manager = ssh ? overSsh : other;
        var key = ssh ? config.ConnectionKey! : "box";
        if (ssh) await overSsh.GetOrCreateAsync(config); else await other.GetOrCreateAsync(new FakeHostConfig("box"));
        manager.Disconnect(key);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ConnectionStateChanged += (_, e) => { if (e.State == ConnectionStateKind.Connected) connected.TrySetResult(); };

        Assert.False(manager.ConnectAgain(key)); // still held: only the user lifts it
        Assert.False(manager.TriggerReconnect(key));
        Assert.True(manager.ConnectAgain(key));

        await connected.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(manager.ConnectAgain("never-served"));
    }

    [Fact]
    public void TheProbeInterval_GrowsToFiveMinutes_AndIsSpread()
    {
        Assert.Equal([30, 60, 120, 240, 300, 300],
            new[] { 1, 2, 3, 4, 5, 5000 }.Select(p => (int)Math.Round(AwayHostPolicy.ProbeDelay(p, 0.5).TotalSeconds)));
        Assert.Equal(240, Math.Round(AwayHostPolicy.ProbeDelay(9, 0).TotalSeconds));
        Assert.InRange(AwayHostPolicy.ProbeDelay(9, 0.999).TotalSeconds, 355, 360);
    }

    [Fact]
    public void TheDefaultDistro_IsReadFromItsMark_NotFromTheTranslatedState()
    {
        const string listing = "  NAME              STATE           VERSION\n* Ubuntu 24.04      Angehalten      2\n  Ubuntu            Wird ausgeführt 2\n";
        Assert.Equal("Ubuntu 24.04", BeagleTerm.Utilities.WslCli.ParseDefaultDistro(listing, ["Ubuntu", "Ubuntu 24.04"]));
        Assert.Null(BeagleTerm.Utilities.WslCli.ParseDefaultDistro("  Ubuntu  Stopped 2\n", ["Ubuntu"]));
    }
}
