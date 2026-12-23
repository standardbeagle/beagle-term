using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A session's host is built on a thread of its own, one at a time. On the thread pool the first
/// connect and the first health probe held every thread a 2-core machine has while they waited for
/// the prewarm, and timers and other terminals' output stood still.
/// </summary>
public class SessionBuildQueueTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private static SessionBuildQueue NewQueue() => new(maxWait: Bound);

    [Fact]
    public async Task ABuild_RunsOnABackgroundThread_ThatIsNotThePools()
    {
        var thread = await NewQueue().BuildAsync(() => Thread.CurrentThread, CancellationToken.None).WaitAsync(Bound);
        var (pool, background) = await DedicatedThread.Run("test",
            () => (Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.IsBackground)).WaitAsync(Bound);

        Assert.Equal("session-build", thread.Name);
        Assert.False(pool);
        Assert.True(background, "a build still running must not keep the daemon alive at shutdown");
    }

    [Fact]
    public async Task WhatTheBuildThrows_ReachesTheCallerItself_AndTheNextBuildGetsItsTurn()
    {
        var queue = NewQueue();
        var thrown = new InvalidOperationException("no runspace");

        var caught = await Assert.ThrowsAsync<InvalidOperationException>(
            () => queue.BuildAsync<int>(() => throw thrown, CancellationToken.None).WaitAsync(Bound));

        Assert.Same(thrown, caught);
        Assert.Equal(7, await queue.BuildAsync(() => 7, CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(0, queue.BuildingForTest);
    }

    /// <summary>The build sees what the request's own code saw: ambient values and culture.</summary>
    [Fact]
    public async Task TheCallersContext_FlowsIntoTheBuild()
    {
        var ambient = new AsyncLocal<string> { Value = "request" };
        Assert.Equal("request", await NewQueue().BuildAsync(() => ambient.Value, CancellationToken.None).WaitAsync(Bound));
    }

    [Fact]
    public async Task ManyWaitingBuilds_HoldOneThread_AndRunOneAfterTheOther()
    {
        using var release = new ManualResetEventSlim();
        var queue = NewQueue();
        int running = 0, most = 0;
        int Build(int i)
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            release.Wait(Bound);
            Interlocked.Decrement(ref running);
            return i;
        }

        var builds = Enumerable.Range(0, 50).Select(i => queue.BuildAsync(() => Build(i), CancellationToken.None)).ToArray();
        try
        {
            // BuildAsync runs to its first wait before it returns, so both counts are settled here.
            Assert.Equal(1, queue.BuildingForTest);
            Assert.Equal(49, queue.WaitingForTest);
        }
        finally { release.Set(); }

        Assert.Equal(Enumerable.Range(0, 50), await Task.WhenAll(builds).WaitAsync(Bound));
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task ACancelledWait_LeavesTheQueue_AndNeverBuilds()
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var queue = NewQueue();
        var built = false;
        var held = queue.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        try
        {
            var waiting = queue.BuildAsync(() => built = true, cancel.Token);
            Assert.Equal(1, queue.WaitingForTest);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
            Assert.Equal(0, queue.WaitingForTest);
        }
        finally { release.Set(); }

        Assert.True(await held.WaitAsync(Bound));
        Assert.True(await queue.BuildAsync(() => true, CancellationToken.None).WaitAsync(Bound));
        Assert.False(built);
    }

    /// <summary>A started build makes a live runspace: whoever asked gets it, cancelled or not.</summary>
    [Fact]
    public async Task ACancelDuringTheBuild_StillWaitsForIt()
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var build = NewQueue().BuildAsync(() => { release.Wait(Bound); return "built"; }, cancel.Token);
        try
        {
            cancel.Cancel();
            Assert.False(build.IsCompleted);
        }
        finally { release.Set(); }
        Assert.Equal("built", await build.WaitAsync(Bound));
    }

    /// <summary>
    /// The limit is on the build that has the turn, not on the wait: a long queue of healthy builds
    /// used to run out of patience all at once and start every build together.
    /// </summary>
    [Fact]
    public async Task ALongQueue_KeepsWaiting_WhileTheBuildInFrontIsYoung_AndGoesAheadOnceItIsOld()
    {
        using var release = new ManualResetEventSlim();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var maxWait = TimeSpan.FromMilliseconds(20);
        var queue = new SessionBuildQueue(maxWait, time);
        var held = queue.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        try
        {
            var waiting = Enumerable.Range(0, 20).Select(i => queue.BuildAsync(() => i, CancellationToken.None)).ToArray();
            await Task.Delay(maxWait * 10); // every wait has run out several times; the build is still young on its clock
            Assert.Equal(20, queue.WaitingForTest);
            Assert.DoesNotContain(waiting, w => w.IsCompleted);

            time.Advance(maxWait);
            await Task.WhenAll(waiting).WaitAsync(Bound);
            Assert.False(held.IsCompleted);
        }
        finally { release.Set(); }
        await held.WaitAsync(Bound);
    }

    /// <summary>
    /// A wait lasts what the build in front has left, not the whole limit over again. The limit here
    /// is an hour, so a wait that starts afresh never ends within the test.
    /// </summary>
    [Fact]
    public async Task BehindAnOldBuild_TheWaitIsOnlyWhatThatBuildHasLeft()
    {
        using var release = new ManualResetEventSlim();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var maxWait = TimeSpan.FromHours(1);
        var queue = new SessionBuildQueue(maxWait, time);
        var held = queue.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        try
        {
            time.Advance(maxWait - TimeSpan.FromMilliseconds(20));
            var early = queue.BuildAsync(() => 1, CancellationToken.None);
            Assert.Equal(1, queue.WaitingForTest);
            time.Advance(TimeSpan.FromMilliseconds(20));
            Assert.Equal(1, await early.WaitAsync(Bound));
            Assert.Equal(2, await queue.BuildAsync(() => 2, CancellationToken.None).WaitAsync(Bound));
            Assert.False(held.IsCompleted);
        }
        finally { release.Set(); }
        await held.WaitAsync(Bound);
    }

    /// <summary>Behind a build that hangs the next one goes ahead, as it did before.</summary>
    [Fact]
    public async Task BehindAHangingBuild_TheNextGoesAheadWhenTheWaitIsOver()
    {
        using var release = new ManualResetEventSlim();
        var queue = new SessionBuildQueue(maxWait: TimeSpan.Zero);
        var hanging = queue.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        try
        {
            Assert.Equal(2, await queue.BuildAsync(() => 2, CancellationToken.None).WaitAsync(Bound));
            Assert.False(hanging.IsCompleted);
        }
        finally { release.Set(); }
        await hanging.WaitAsync(Bound);
    }
}

/// <summary><c>sm.connect</c> on that queue: what waits, what a cancel leaves, and who owns a late session.</summary>
[Collection("IntegrationServer")]
public sealed class ConnectBuildQueueTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly ServerClient _client = new(new StreamReader(new MemoryStream()),
        new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });
    private readonly SmRpcHandler _handler;

    public ConnectBuildQueueTests() => _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }

    private Task Connect(string key, CancellationToken ct) =>
        _handler.HandleAsync("sm.connect", _client, new JsonRpcRequest(1L, "sm.connect",
            JsonSerializer.SerializeToElement(new { connectionKind = "local", sessionKey = key })), ct);

    [Fact]
    public async Task ManyDesktopsAndRepeatedReconnects_HoldOneThread_AndCancelledOnesLeaveNothing()
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var held = _handler.Builds.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        try
        {
            // 20 desktops, each asked for three times: one build waits per desktop, the repeats behind it.
            var connects = Enumerable.Range(0, 60).Select(i => Connect($"desktop-{i % 20}", cancel.Token)).ToArray();

            Assert.Equal(1, _handler.Builds.BuildingForTest);
            Assert.Equal(20, _handler.Builds.WaitingForTest);
            Assert.DoesNotContain(connects, c => c.IsCompleted); // a request ends with its build, never before

            cancel.Cancel();
            foreach (var connect in connects)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Bound));
            Assert.Equal(0, _handler.Builds.WaitingForTest);
            Assert.Equal(1, _handler.Builds.BuildingForTest);
        }
        finally { release.Set(); }
        await held.WaitAsync(Bound);

        Assert.Empty(_managers);
        Assert.Empty(_clients);
        Assert.Empty(_index);
    }

    /// <summary>A live upgrade's rebuild waits in the same queue, and a cancelled one leaves nothing either.</summary>
    [Fact]
    public async Task ARebuildAfterALiveUpgrade_WaitsInTheSameQueue()
    {
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var held = _handler.Builds.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        try
        {
            var rebuild = _handler.RebuildForHandoverAsync(
                new HandedManager("handed", "key:handed", nameof(ConnectionKind.Local), ConnectionUri: null, Cwd: null), [], cancel.Token);
            Assert.Equal(1, _handler.Builds.WaitingForTest);
            Assert.False(rebuild.IsCompleted);

            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rebuild.WaitAsync(Bound));
        }
        finally { release.Set(); }
        await held.WaitAsync(Bound);
        Assert.Empty(_managers);
        Assert.Empty(_index);
    }

    /// <summary>
    /// A client that goes away while its connect waits does not cancel it: the session is built and left
    /// detached under its key, where the next connect finds it and the sweep can end it.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AClientGoneWhileItsConnectWaits_LeavesTheSessionDetachedUnderItsKey()
    {
        using var release = new ManualResetEventSlim();
        var held = _handler.Builds.BuildAsync(() => release.Wait(Bound), CancellationToken.None);
        Task connect;
        try
        {
            connect = Connect("gone", CancellationToken.None);
            Assert.Equal(1, _handler.Builds.WaitingForTest);
            _client.MarkDisconnectCleanupStarted();
        }
        finally { release.Set(); }
        await held.WaitAsync(Bound);
        await connect.WaitAsync(Bound);

        var (id, manager) = Assert.Single(_managers);
        Assert.NotNull(manager.DisconnectedAt);
        Assert.Equal(id, _index["key:gone"]);
        Assert.DoesNotContain(_clients.Values, ids => ids.Contains(id));
        Assert.Equal(0, _handler.Builds.BuildingForTest);
    }
}
