using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The local bridge manager never ATTEMPTED a reconnect: losing the bridge dropped it and raised
/// <c>BridgeReconnectFailed</c> on the spot, so <c>BridgeReconnected</c> — wired all the way
/// through <c>WorkspacePtyTransport</c>'s reattach and EventBridge's "connected" state — could
/// never fire. Every local session was declared unrecoverable the instant the daemon blinked,
/// while the next RPC quietly spawned a fresh daemon behind the user's back.
///
/// <para>These tests pin the bounded loop: success raises Reconnected exactly once, exhaustion
/// raises Failed exactly once, and two overlapping losses run ONE loop.</para>
/// </summary>
public sealed class LocalSessionBridgeManagerReconnectTests
{
    /// <summary>Bridge whose loss can be raised on demand.</summary>
    private sealed class FakeBridge : ISessionBridge
    {
        public FakeBridge(string? instanceId = null) => InstanceId = instanceId;

        public string Host => "local";
        public string? InstanceId { get; }
        public int Disposals;

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => Hung ? new TaskCompletionSource<JsonRpcResponse>().Task : Task.FromResult(new JsonRpcResponse(1L, null, null));

        /// <summary>The server is there and answers nothing.</summary>
        public volatile bool Hung;

        public Task SendNotificationAsync(string method, object? @params = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public bool IsClosed { get; private set; }

        /// <summary>As the real one: closed first, then said once, to whoever listens at that moment.</summary>
        public void RaiseDisconnected(string reason = "socket closed")
        {
            IsClosed = true;
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs(reason));
        }

        public void Dispose()
        {
            Interlocked.Increment(ref Disposals);
            _ = NotificationReceived; // keep the compiler from warning on an unraised event
        }
    }

    /// <summary>Manager with an instant backoff and a scripted bridge factory.</summary>
    private static LocalSessionBridgeManager NewManager(
        Func<CancellationToken, Task<ISessionBridge?>> factory)
        => new()
        {
            BackoffMs = [1, 1, 1],
            BridgeFactory = factory
        };

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    [Fact]
    public async Task BridgeLoss_ThatReconnects_RaisesReconnectedOnce_AndNeverFailed()
    {
        var first = new FakeBridge("daemon-a");
        var replacement = new FakeBridge("daemon-a");
        var built = 0;

        using var manager = NewManager(_ =>
        {
            var n = Interlocked.Increment(ref built);
            return Task.FromResult<ISessionBridge?>(n == 1 ? first : replacement);
        });

        Assert.True(await manager.TryInitializeAsync());
        Assert.True(manager.IsAvailable);

        var reconnected = 0;
        var failed = 0;
        ISessionBridge? published = null;
        manager.BridgeReconnected += (_, e) => { Interlocked.Increment(ref reconnected); published = e.NewBridge; };
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        first.RaiseDisconnected();

        Assert.True(await WaitFor(() => Volatile.Read(ref reconnected) == 1));
        Assert.Equal(0, Volatile.Read(ref failed));
        Assert.Same(replacement, published);
        Assert.Same(replacement, manager.CurrentBridge);
        Assert.True(manager.IsAvailable);

        // Give a stray second raise no chance to sneak in.
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref reconnected));
    }

    [Fact]
    public async Task ReconnectOntoADifferentDaemonInstance_StillSucceeds()
    {
        // A restart is not a failure. The GUI proves the restart from daemonInstanceId during
        // restore and keeps the casualties as interruptions; refusing the bridge here would leave
        // the user with no daemon at all.
        var first = new FakeBridge("daemon-a");
        var restarted = new FakeBridge("daemon-b");
        var built = 0;

        using var manager = NewManager(_ =>
        {
            var n = Interlocked.Increment(ref built);
            return Task.FromResult<ISessionBridge?>(n == 1 ? first : restarted);
        });

        Assert.True(await manager.TryInitializeAsync());

        var reconnected = 0;
        manager.BridgeReconnected += (_, _) => Interlocked.Increment(ref reconnected);

        first.RaiseDisconnected();

        Assert.True(await WaitFor(() => Volatile.Read(ref reconnected) == 1));
        Assert.Same(restarted, manager.CurrentBridge);
    }

    [Fact]
    public async Task BridgeLoss_WithEveryAttemptFailing_RaisesFailedOnce_AfterExhaustion()
    {
        var first = new FakeBridge();
        var built = 0;

        using var manager = NewManager(_ =>
        {
            var n = Interlocked.Increment(ref built);
            if (n == 1) return Task.FromResult<ISessionBridge?>(first);
            throw new IOException("daemon is gone");
        });

        Assert.True(await manager.TryInitializeAsync());

        var reconnected = 0;
        var failed = 0;
        Exception? lastException = null;
        manager.BridgeReconnected += (_, _) => Interlocked.Increment(ref reconnected);
        manager.BridgeReconnectFailed += (_, e) =>
        {
            Interlocked.Increment(ref failed);
            lastException = e.LastException;
        };

        first.RaiseDisconnected();

        Assert.True(await WaitFor(() => Volatile.Read(ref failed) == 1));
        Assert.Equal(0, Volatile.Read(ref reconnected));
        Assert.IsType<IOException>(lastException);

        // Three attempts were actually made (the initial build plus one per attempt) — the old
        // code raised Failed having tried nothing at all.
        Assert.Equal(4, Volatile.Read(ref built));
        Assert.False(manager.IsAvailable);

        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref failed));
    }

    [Fact]
    public async Task TwoOverlappingLosses_RunExactlyOneReconnectLoop()
    {
        var first = new FakeBridge();
        var built = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var manager = NewManager(async _ =>
        {
            var n = Interlocked.Increment(ref built);
            if (n == 1) return first;
            // Hold the first reconnect attempt open so the second loss lands while it is running.
            await gate.Task;
            throw new IOException("still gone");
        });

        Assert.True(await manager.TryInitializeAsync());

        var failed = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        first.RaiseDisconnected();
        Assert.True(await WaitFor(() => Volatile.Read(ref built) == 2)); // the loop is inside the factory

        // A second loss for the same key while a loop owns it must not start another.
        first.RaiseDisconnected();
        Assert.True(await WaitFor(() => Volatile.Read(ref built) == 2)); // the loop is inside the factory, gated
        Assert.Equal(2, Volatile.Read(ref built));

        gate.SetResult();

        Assert.True(await WaitFor(() => Volatile.Read(ref failed) == 1));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref failed));   // one loop, one verdict
        Assert.Equal(4, Volatile.Read(ref built));    // 1 initial + 3 attempts
    }

    [Fact]
    public async Task RpcRebuildsBridgeDuringBackoff_RaisesReconnectedOnce_AndLoopStandsDown()
    {
        // An RPC landing in the loop's backoff goes GetOrCreateBridgeAsync → TryInitializeAsync and
        // publishes a bridge. It used to do that silently, and the loop then lost its CAS and
        // returned without raising anything — the daemon restart was never surfaced.
        var first = new FakeBridge("daemon-a");
        var rebuilt = new FakeBridge("daemon-b");
        var built = 0;

        using var manager = new LocalSessionBridgeManager
        {
            BackoffMs = [300, 1, 1],
            BridgeFactory = _ =>
            {
                var n = Interlocked.Increment(ref built);
                return Task.FromResult<ISessionBridge?>(n == 1 ? first : rebuilt);
            }
        };

        Assert.True(await manager.TryInitializeAsync());

        var reconnected = 0;
        var failed = 0;
        ISessionBridge? announced = null;
        manager.BridgeReconnected += (_, e) => { Interlocked.Increment(ref reconnected); announced = e.NewBridge; };
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        first.RaiseDisconnected();
        var viaRpc = await manager.GetOrCreateBridgeAsync(new LocalTransportConfig());

        Assert.Same(rebuilt, viaRpc);
        Assert.True(await WaitFor(() => Volatile.Read(ref reconnected) == 1));
        Assert.Same(rebuilt, announced);

        // Past the loop's backoff: it must stand down, not build a second bridge or raise again.
        await Task.Delay(500);
        Assert.Equal(1, Volatile.Read(ref reconnected));
        Assert.Equal(0, Volatile.Read(ref failed));
        Assert.Equal(2, Volatile.Read(ref built));
        Assert.Same(rebuilt, manager.CurrentBridge);
    }

    [Fact]
    public async Task LoopLosesItsCasToAnRpc_WinnerIsAnnouncedExactlyOnce()
    {
        var first = new FakeBridge();
        var loopBridge = new FakeBridge();
        var rpcBridge = new FakeBridge();
        var built = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var manager = NewManager(async _ =>
        {
            var n = Interlocked.Increment(ref built);
            if (n == 1) return first;
            if (n == 2) { await gate.Task; return loopBridge; } // the loop's attempt, held open
            return rpcBridge;
        });

        Assert.True(await manager.TryInitializeAsync());

        var reconnected = 0;
        ISessionBridge? announced = null;
        manager.BridgeReconnected += (_, e) => { Interlocked.Increment(ref reconnected); announced = e.NewBridge; };

        first.RaiseDisconnected();
        Assert.True(await WaitFor(() => Volatile.Read(ref built) == 2));

        Assert.Same(rpcBridge, await manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
        gate.SetResult();

        Assert.True(await WaitFor(() => Volatile.Read(ref loopBridge.Disposals) == 1));
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref reconnected));
        Assert.Same(rpcBridge, announced);
        Assert.Same(rpcBridge, manager.CurrentBridge);
    }

    /// <summary>Asked about a bridge as it is published: the moment at which it is lost here.</summary>
    private sealed class LosesItOnceAsked(Func<int, bool> when, Action lose) : BeagleTerm.Utilities.IServerReplacementConfirmer
    {
        private int _asked;
        public bool AutoUpgradesLive
        {
            get { if (when(Interlocked.Increment(ref _asked))) lose(); return false; }
        }
        public Task<bool> ConfirmReplaceAsync(string connectionKey, BeagleTerm.Utilities.ServerReplacementContext context, CancellationToken ct) => Task.FromResult(false);
    }

    /// <summary>An older server that drops the connection when it is asked to hand over.</summary>
    private sealed class OlderBridge(string instance, string[] before, List<string> asked, bool cutsOff = false) : ISessionBridge
    {
        public string Host => "local";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public bool IsClosed { get; private set; }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            lock (asked) asked.Add(method);
            object? reply = method switch
            {
                "server.capabilities" => new { version = "old" },
                "health" => new { instanceId = instance, predecessorInstanceIds = before },
                "server.shutdownPreview" => cutsOff
                    ? (object)new { total = 0, liveUpgrade = true, noImpact = false, chats = 1, chatClasses = new { defers = 0, resumes = 0, asks = 1 } }
                    : new { total = 0, liveUpgrade = true, noImpact = true },
                "server.announceShutdown" => new { id = "sd-2", proceeding = true },
                "server.shutdownStatus" => new { proceeding = true, plan = new { id = "sd-1", action = "replace", requestedBy = "window",
                    liveUpgrade = true, reason = ShutdownNegotiation.AutomaticReason } },
                _ => null,
            };
            if (method == "server.upgrade")
            {
                IsClosed = true;
                Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("socket closed"));
                throw new IOException("the connection is gone");
            }
            return Task.FromResult(new JsonRpcResponse(1L,
                reply is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(reply), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => _ = NotificationReceived;
    }

    private sealed class UpgradesByItself : BeagleTerm.Utilities.IServerReplacementConfirmer
    {
        public bool AutoUpgradesLive => true;
        public Task<bool> ConfirmReplaceAsync(string connectionKey, BeagleTerm.Utilities.ServerReplacementContext context, CancellationToken ct) => Task.FromResult(false);
        public Task<BeagleTerm.Utilities.ServerReplacementAnswer> AskReplaceAsync(string connectionKey, BeagleTerm.Utilities.ServerReplacementContext context, CancellationToken ct)
            => Task.FromResult(BeagleTerm.Utilities.ServerReplacementAnswer.Approved);
    }

    /// <summary>
    /// An upgrade that costs the connection and changes nothing is not tried again on the next connection: not on the same server, nor on
    /// a successor that runs yet another build. A server that has nothing to do with the first is another matter. It makes no difference that the user agreed to it.
    /// </summary>
    [Theory]
    [InlineData("a", null, 1, false)]
    [InlineData("a", null, 1, true)]
    [InlineData("b", "a", 1, false)]
    [InlineData("c", null, 2, false)]
    public async Task AnUpgradeWithoutEffect_IsNotTriedAgainOnThatServer(string next, string? tookOverFrom, int tries, bool userAgreed)
    {
        var asked = new List<string>();
        var built = 0;
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(Interlocked.Increment(ref built) == 1
            ? new OlderBridge("a", [], asked, userAgreed) : new OlderBridge(next, tookOverFrom is null ? [] : [tookOverFrom], asked, userAgreed)));
        manager.ExpectedServerVersion = () => "new";
        manager.SuccessorProgram = () => ["session-server"];
        manager.ReplacementConfirmer = new UpgradesByItself();
        var ended = 0;
        manager.LiveUpgradeStatusChanged += (_, e) => { if (e.Detail == LocalSessionBridgeManager.TriedAlready) Interlocked.Increment(ref ended); };

        Assert.True(await manager.TryInitializeAsync());

        Assert.True(await WaitFor(() => Volatile.Read(ref ended) > 0), "it went on trying");
        lock (asked)
        {
            Assert.Equal(tries, asked.Count(m => m == "server.upgrade"));
            Assert.Contains("server.cancelShutdown", asked); // nor does its plan hold the queues any longer
        }
    }

    [Fact]
    public async Task AServerLostTheMomentItIsConnected_IsReconnected()
    {
        // The loop that published it was still running and was taken for the one that would reconnect; it was ending, and
        // the window stayed without a server.
        var built = 0;
        using var manager = NewManager(_ => { Interlocked.Increment(ref built); return Task.FromResult<ISessionBridge?>(new FakeBridge()); });
        Assert.True(await manager.TryInitializeAsync());
        var first = (FakeBridge)manager.CurrentBridge!;
        manager.ReplacementConfirmer = new LosesItOnceAsked(
            n => n == 2, () => ((FakeBridge)manager.CurrentBridge!).RaiseDisconnected()); // 1: the bridge there is; 2: the next one
        ISessionBridge? announced = null;
        manager.BridgeReconnected += (_, e) => Volatile.Write(ref announced, e.NewBridge);
        first.RaiseDisconnected();

        Assert.True(await WaitFor(() => Volatile.Read(ref built) == 3 && manager.IsAvailable), "nobody reconnected");
        Assert.True(await WaitFor(() => ReferenceEquals(Volatile.Read(ref announced), manager.CurrentBridge)), "the server that is there was never announced");
    }

    [Fact]
    public async Task AServerLostAsAnOnDemandConnectFinishes_IsNotAnnouncedAsTheWayBack_AndTheNextOneIs()
    {
        var bridges = new[] { new FakeBridge(), new FakeBridge(), new FakeBridge() };
        var built = 0;
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(bridges[Math.Min(Interlocked.Increment(ref built), 3) - 1]));
        Assert.True(await manager.TryInitializeAsync());
        // A request connects the second one as the first is lost, before any loop has started; the second is lost as it is asked about.
        manager.ReplacementConfirmer = new LosesItOnceAsked(n => n == 2, () => bridges[1].RaiseDisconnected());
        var announced = new System.Collections.Concurrent.ConcurrentQueue<ISessionBridge>();
        manager.BridgeReconnected += (_, e) => announced.Enqueue(e.NewBridge);

        var asked = false;
        manager.BridgeDropped += (_, _) =>
        {
            if (asked) return;
            asked = true;
            _ = Record.ExceptionAsync(() => manager.GetOrCreateBridgeAsync(new LocalTransportConfig())); // it may find none, or the third
        };

        bridges[0].RaiseDisconnected();

        Assert.True(await WaitFor(() => announced.Contains(bridges[2])), "the server that is there was never announced");
        Assert.Same(bridges[2], Assert.Single(announced));
        Assert.Same(bridges[2], manager.CurrentBridge);
    }

    private static FakeBridge LostBeforeAnyoneListens()
    {
        var bridge = new FakeBridge();
        bridge.RaiseDisconnected();
        return bridge;
    }

    [Fact]
    public async Task AServerLostBeforeItsBridgeIsListenedTo_IsReplaced_ForTheFirstConnect()
    {
        var dead = LostBeforeAnyoneListens();
        var next = new FakeBridge();
        var built = 0;
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(Interlocked.Increment(ref built) == 1 ? dead : next));

        Assert.Same(next, await manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
        Assert.Equal(1, Volatile.Read(ref dead.Disposals));
    }

    [Fact]
    public async Task AServerLostBeforeItsBridgeIsListenedTo_IsReplaced_ForAReconnect()
    {
        var first = new FakeBridge();
        var dead = LostBeforeAnyoneListens();
        var next = new FakeBridge();
        var built = 0;
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(
            Interlocked.Increment(ref built) switch { 1 => first, 2 => dead, _ => next }));
        Assert.True(await manager.TryInitializeAsync());
        var announced = new System.Collections.Concurrent.ConcurrentQueue<ISessionBridge>();
        manager.BridgeReconnected += (_, e) => announced.Enqueue(e.NewBridge);

        first.RaiseDisconnected();

        Assert.True(await WaitFor(() => announced.Contains(next)), "the window kept a dead bridge");
        Assert.Same(next, manager.CurrentBridge);
        Assert.Same(next, Assert.Single(announced)); // the dead one was never announced as the way back
        Assert.Equal(1, Volatile.Read(ref dead.Disposals));
    }

    [Fact]
    public async Task ServersThatAllGoAwayAsTheyAreConnected_AreGivenUpOn_AndNoDeadBridgeIsKept()
    {
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(LostBeforeAnyoneListens()));
        var failed = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        Assert.False(await manager.TryInitializeAsync());

        Assert.True(await WaitFor(() => Volatile.Read(ref failed) >= 1), "the window was never told");
        Assert.True(await WaitFor(() => !manager.IsAvailable), "a dead bridge was kept");
    }

    /// <summary>Loses the server <paramref name="times"/> times, waiting for its replacement in between (not after the last).</summary>
    private static async Task LoseAsync(LocalSessionBridgeManager manager, int times)
    {
        for (var i = 0; i < times; i++)
        {
            Assert.True(await WaitFor(() => manager.IsAvailable), $"no server to lose ({i})");
            ((FakeBridge)manager.CurrentBridge!).RaiseDisconnected();
        }
    }

    [Fact]
    public async Task AServerThatKeepsStopping_IsLeftStopped_SaidSo_AndNotStartedByARequestEither()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var built = 0;
        using var manager = NewManager(_ => { Interlocked.Increment(ref built); return Task.FromResult<ISessionBridge?>(new FakeBridge()); });
        manager.Clock = clock;
        var states = new System.Collections.Concurrent.ConcurrentQueue<ConnectionStateChangedEventArgs>();
        manager.ConnectionStateChanged += (_, e) => states.Enqueue(e);
        Assert.True(await manager.TryInitializeAsync());

        await LoseAsync(manager, LocalSessionBridgeManager.MaxRestarts);

        Assert.True(manager.KeepsStopping);
        Assert.Equal(LocalSessionBridgeManager.MaxRestarts, Volatile.Read(ref built)); // the first, and one for each loss but the last
        // The reconnect before the last loss may still be telling its "connected" on its own thread; the last word is this one.
        Assert.True(await WaitFor(() => states.Any(s => s.State == ConnectionStateKind.Failed)), "never told that it is left stopped");
        var last = states.Last();
        Assert.Equal(ConnectionStateKind.Failed, last.State);
        Assert.Contains("stopped 5 times", last.Error);
        var refused = await Assert.ThrowsAsync<LocalServerUnavailableException>(() => manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
        Assert.Contains("stopped 5 times", refused.Message);
        Assert.Equal(LocalSessionBridgeManager.MaxRestarts, Volatile.Read(ref built));

        // Not for ever: work that nobody is watching (an agent, an overnight build) gets its server back.
        clock.Advance(LocalSessionBridgeManager.RestartCoolDown);
        Assert.NotNull(await manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
    }

    /// <summary>
    /// A server that is lost while the window is being told that it is connected. That "connected" was told last, after
    /// "reconnecting" and "left stopped": the window showed a connection to a server that was gone, for good.
    /// Model: tests/Statewalk/models/checked/local-connection-said-in-order.kdl.
    /// </summary>
    [Fact]
    public async Task AServerLostWhileConnectedIsBeingTold_IsToldInThatOrder_AndLeftStoppedIsTheLastWord()
    {
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(new FakeBridge()));
        // Hears of a connection first, and the server goes away before the next listener has heard of it.
        manager.ConnectionStateChanged += (_, e) =>
        {
            if (e.State == ConnectionStateKind.Connected) ((FakeBridge)manager.CurrentBridge!).RaiseDisconnected();
        };
        var states = new System.Collections.Concurrent.ConcurrentQueue<ConnectionStateKind>();
        manager.ConnectionStateChanged += (_, e) => states.Enqueue(e.State);
        Assert.True(await manager.TryInitializeAsync());

        ((FakeBridge)manager.CurrentBridge!).RaiseDisconnected();

        // Each of the five losses, with the connection between two of them, and then that it is left stopped.
        var told = Enumerable.Repeat(new[] { ConnectionStateKind.Reconnecting, ConnectionStateKind.Connected }, LocalSessionBridgeManager.MaxRestarts)
            .SelectMany(s => s).SkipLast(1).Append(ConnectionStateKind.Failed).ToArray();
        Assert.True(await WaitFor(() => states.Count >= told.Length), "not everything was told");
        Assert.Equal(told, states);
    }

    /// <summary>
    /// Only a server the window was CONNECTED to and lost counts. One that was slow to start, or that the window stopped
    /// waiting for, is not a crash: a single crash on a slow machine must not end with BeagleTerm stopped.
    /// </summary>
    [Fact]
    public async Task ServersThatAreSlowToStart_DoNotCountAsStopping()
    {
        var attempts = 0;
        var answers = false;
        var bridge = new FakeBridge();
        using var manager = NewManager(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Volatile.Read(ref answers) ? Task.FromResult<ISessionBridge?>(bridge)
                : Task.FromException<ISessionBridge?>(LocalServerUnavailableException.StillStarting());
        });
        var first = new FakeBridge();
        Volatile.Write(ref answers, true);
        bridge = first;
        Assert.True(await manager.TryInitializeAsync());
        Volatile.Write(ref answers, false);
        first.RaiseDisconnected();
        for (var i = 0; i < 2 * LocalSessionBridgeManager.MaxRestarts; i++) Assert.False(await manager.TryInitializeAsync());

        Assert.False(manager.KeepsStopping);
        var said = await Assert.ThrowsAsync<LocalServerUnavailableException>(() => manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
        Assert.Contains("still starting", said.Message);
        Assert.Contains("left running", said.Message);

        bridge = new FakeBridge();
        Volatile.Write(ref answers, true);
        Assert.True(await manager.TryInitializeAsync(), "and it connects when the server answers");
    }

    [Fact]
    public async Task LossesFarApart_AreNotALoop()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(new FakeBridge()));
        manager.Clock = clock;
        Assert.True(await manager.TryInitializeAsync());
        for (var i = 0; i < LocalSessionBridgeManager.MaxRestarts * 2; i++)
        {
            await LoseAsync(manager, 1);
            clock.Advance(LocalSessionBridgeManager.RestartWindow / 2);
        }
        Assert.True(await WaitFor(() => manager.IsAvailable));
        Assert.False(manager.KeepsStopping);
    }

    [Fact]
    public async Task StartItAgain_ClearsTheBound_AndAnnouncesTheNewServer()
    {
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(new FakeBridge()));
        Assert.True(await manager.TryInitializeAsync());
        await LoseAsync(manager, LocalSessionBridgeManager.MaxRestarts);
        Assert.True(manager.KeepsStopping);
        var reconnected = 0;
        manager.BridgeReconnected += (_, _) => Interlocked.Increment(ref reconnected);

        Assert.False(manager.TriggerReconnect("user@host:22")); // not its key
        Assert.True(manager.TriggerReconnect(LocalSessionBridgeManager.LocalKey));

        Assert.True(await WaitFor(() => Volatile.Read(ref reconnected) == 1));
        Assert.True(manager.IsAvailable);
        Assert.False(manager.KeepsStopping);
        // Pressed again with a server there: answered, and nothing is started beside it.
        var current = manager.CurrentBridge;
        Assert.True(manager.TriggerReconnect(LocalSessionBridgeManager.LocalKey));
        Assert.Same(current, manager.CurrentBridge);
    }

    /// <summary>Runs the clock until <paramref name="done"/>, a second at a time; returns how far it ran.</summary>
    private static async Task<TimeSpan> RunClock(Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, Func<bool> done, TimeSpan limit)
    {
        var ran = TimeSpan.Zero;
        while (!done() && ran < limit)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            ran += TimeSpan.FromSeconds(1);
            await Task.Delay(5); // the watch runs on the pool
        }
        return ran;
    }

    [Fact]
    public async Task AServerThatStopsAnswering_IsSaidAfterHalfAMinute_NeverRestartedByItself_AndTakenBackWhenItAnswers()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var bridge = new FakeBridge();
        var ended = 0;
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(bridge));
        manager.Clock = clock;
        manager.EndServer = _ => { Interlocked.Increment(ref ended); return null; };
        Assert.True(await manager.TryInitializeAsync());
        await RunClock(clock, () => manager.NotAnswering is not null, TimeSpan.FromSeconds(60));
        Assert.Null(manager.NotAnswering); // it answers

        bridge.Hung = true;
        var ran = await RunClock(clock, () => manager.NotAnswering is not null, TimeSpan.FromMinutes(5));
        Assert.NotNull(manager.NotAnswering);
        Assert.True(ran >= TimeSpan.FromSeconds(20), $"said after {ran.TotalSeconds:0} s: a busy moment is not a hang");
        await RunClock(clock, () => false, TimeSpan.FromMinutes(2));
        Assert.Equal(0, Volatile.Read(ref ended));
        Assert.Same(bridge, manager.CurrentBridge);

        bridge.Hung = false;
        await RunClock(clock, () => manager.NotAnswering is null, TimeSpan.FromMinutes(1));
        Assert.Null(manager.NotAnswering);
        Assert.False((await manager.RestartNotAnsweringAsync(CancellationToken.None)).Restarted);
        Assert.Equal(0, Volatile.Read(ref ended));
    }

    [Fact]
    public async Task RestartIt_EndsTheServer_AndTheNextOneIsConnected_WithoutCountingAsACrash()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var hung = new FakeBridge();
        var built = 0;
        using var manager = NewManager(_ => Task.FromResult<ISessionBridge?>(Interlocked.Increment(ref built) == 1 ? hung : new FakeBridge()));
        manager.BackoffMs = [0, 0, 0];
        manager.Clock = clock;
        manager.EndServer = _ => { hung.RaiseDisconnected(); return null; };
        Assert.True(await manager.TryInitializeAsync());
        hung.Hung = true;
        await RunClock(clock, () => manager.NotAnswering is not null, TimeSpan.FromMinutes(5));

        var restart = manager.RestartNotAnsweringAsync(CancellationToken.None);
        await RunClock(clock, () => restart.IsCompleted, TimeSpan.FromMinutes(1)); // it is asked once more first
        Assert.True((await restart).Restarted);
        Assert.True(await WaitFor(() => manager.IsAvailable && !ReferenceEquals(manager.CurrentBridge, hung)));
        Assert.Null(manager.NotAnswering);
        Assert.False(manager.KeepsStopping);
    }

    [Fact]
    public async Task Dispose_CancelsAnInFlightReconnect()
    {
        var first = new FakeBridge();
        var built = 0;

        var manager = NewManager(async ct =>
        {
            var n = Interlocked.Increment(ref built);
            if (n == 1) return first;
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });

        Assert.True(await manager.TryInitializeAsync());

        var failed = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        first.RaiseDisconnected();
        Assert.True(await WaitFor(() => Volatile.Read(ref built) == 2));

        manager.Dispose();

        // The loop unwinds through cancellation; it must not spin on forever.
        Assert.True(await WaitFor(() => Volatile.Read(ref built) == 2));
    }
}
