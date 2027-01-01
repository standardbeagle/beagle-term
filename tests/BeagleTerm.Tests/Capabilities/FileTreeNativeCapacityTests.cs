using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

public class FileTreeNativeCapacityTests
{
    /**
     * The deadline, not the wedged syscall's end, is what hands its slot back. Eight syscalls
     * stuck on a dead mount used to hold the whole pool forever — every later list/stat answered
     * "capacity reached" for the daemon's life. Now the slot is counted lost and reclaimed at
     * the deadline, so a healthy path answers while the stuck thread is still parked; and when
     * the stuck thread does finish, its own release must not double-return the slot.
     */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutReleasesDispatchAndTheDeadlineReclaimsTheWedgedSlot(bool fault)
    {
        using var nativeSlots = new SemaphoreSlim(1, 1);
        // Long enough that the dedicated thread is certain to START before it: the work's first
        // act is to honour the deadline, so with 50ms a loaded gate (thread creation is slow then)
        // cancelled the work before it began, `started` never fired, and the test timed out at
        // line 48. The work still parks on release.Wait(), so the deadline must still reclaim it.
        using var handler = new FileTreeRpcHandler(nativeSlots, TimeSpan.FromSeconds(1));
        using var reconnectedHandler = new FileTreeRpcHandler(nativeSlots, TimeSpan.FromSeconds(30));
        using var output = new MemoryStream();
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new ClientDispatchScheduler(_ => { });

        await scheduler.RunAsync(null, () => handler.OffloadAndRespond(client, 1, CancellationToken.None, _ =>
        {
            started.SetResult();
            release.Wait();
            if (fault) throw new IOException("native failure after timeout");
            return new { found = false };
        }), CancellationToken.None, () =>
        {
            dispatchFinished.SetResult();
            return ValueTask.CompletedTask;
        });

        try
        {
            await started.Task.WaitAsync(TestTimeouts.Hang);
            await dispatchFinished.Task.WaitAsync(TestTimeouts.Hang);
            // Reclaimed at the deadline even though the work is still parked on release.Wait().
            Assert.Equal(1, nativeSlots.CurrentCount);
            Assert.Equal(1, handler.LostNativeSlots);
            Assert.False(handler.WaitForInFlightAsync().IsCompleted);
            using (var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())))
            {
                Assert.Equal(1, reply.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("Filesystem operation timed out",
                    reply.RootElement.GetProperty("error").GetProperty("message").GetString());
            }

            // The pool has room again: a healthy call on the same pool RUNS instead of being
            // refused at capacity.
            output.SetLength(0);
            var nativeRan = false;
            await reconnectedHandler.OffloadAndRespond(client, 2, CancellationToken.None, _ =>
            {
                nativeRan = true;
                return new { found = false };
            }).WaitAsync(TestTimeouts.Hang);
            Assert.True(nativeRan);
            using (var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())))
            {
                Assert.Equal(2, reply.RootElement.GetProperty("id").GetInt32());
                Assert.False(reply.RootElement.TryGetProperty("error", out _));
            }

            // All general slots are reusable even though the native call is still stuck.
            var controlRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                for (var i = 0; i < ClientDispatchScheduler.MaxOutstanding; i++)
                    await scheduler.RunAsync(null, () => controlRelease.Task, CancellationToken.None);
            }
            finally { controlRelease.TrySetResult(); }
            await scheduler.DrainAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await handler.WaitForInFlightAsync().WaitAsync(TestTimeouts.Hang);
        }

        // The finished work's own release was a no-op — the slot was already reclaimed once.
        Assert.Equal(1, nativeSlots.CurrentCount);
        output.SetLength(0);
        await reconnectedHandler.OffloadAndRespond(client, 3, CancellationToken.None,
            _ => new { found = true }).WaitAsync(TestTimeouts.Hang);
        using var recoveredReply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()));
        Assert.True(recoveredReply.RootElement.GetProperty("result").GetProperty("found").GetBoolean());
        Assert.Equal(1, nativeSlots.CurrentCount);
    }

    /// <summary>
    /// Reclaiming a wedged call's slot leaves its thread parked, so it is rationed. Once the
    /// ration is used a timed-out call KEEPS its slot: the next request is refused at capacity
    /// instead of being given a fresh thread to wedge on the same dead mount, which is what let
    /// repeated requests exceed the nominal operation bound without limit.
    /// </summary>
    [Fact]
    public async Task AbandonedSyscallsAreBounded_PastTheBoundATimedOutCallKeepsItsSlot()
    {
        using var nativeSlots = new SemaphoreSlim(2, 2);
        // A deadline long enough that the dedicated thread has certainly started under suite load:
        // work cancelled BEFORE it starts returns its slot at once, which is a different path.
        using var handler = new FileTreeRpcHandler(nativeSlots, TimeSpan.FromMilliseconds(750), maxAbandoned: 1);
        using var release = new ManualResetEventSlim();
        var bound = TestTimeouts.Hang;

        Task Wedge(TaskCompletionSource started) => handler.RunNativeAsync<object>(CancellationToken.None, _ =>
        {
            started.SetResult();
            release.Wait();
            return new { };
        });

        try
        {
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wedge(firstStarted).WaitAsync(bound));
            await firstStarted.Task.WaitAsync(bound);
            // Within the ration: abandoned, slot handed back.
            Assert.Equal(1, handler.AbandonedNativeOperations);
            Assert.Equal(2, nativeSlots.CurrentCount);

            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wedge(secondStarted).WaitAsync(bound));
            await secondStarted.Task.WaitAsync(bound);
            // Past it: still only one abandoned, and this call's slot stays with its thread.
            Assert.Equal(1, handler.AbandonedNativeOperations);
            Assert.Equal(1, nativeSlots.CurrentCount);
            Assert.Equal(1, handler.LostNativeSlots);
        }
        finally
        {
            release.Set();
            await handler.WaitForInFlightAsync().WaitAsync(bound);
        }

        // Both syscalls ended: every slot is back and nothing is counted as parked. The count is
        // returned by the work's continuation, which can trail the task's completion by a beat.
        var deadline = DateTime.UtcNow + bound;
        while (handler.AbandonedNativeOperations != 0 || nativeSlots.CurrentCount != 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "abandoned work was never accounted as finished");
            await Task.Delay(5);
        }
    }

    /// <summary>A burst larger than the pool is answered: what finds no free slot waits for one.</summary>
    [Fact]
    public async Task MoreListsThanSlots_AreAllAnswered()
    {
        // The clock stands still, so a slow machine refuses nobody.
        using var nativeSlots = new SemaphoreSlim(FileTreeRpcHandler.MaxNativeOperations, FileTreeRpcHandler.MaxNativeOperations);
        using var handler = new FileTreeRpcHandler(nativeSlots, FileTreeRpcHandler.ListStatTimeout, time: new FakeTimeProvider());
        await using var client = new Connection();
        using var release = new ManualResetEventSlim();
        try
        {
            var burst = await HoldEverySlotAsync(handler, nativeSlots, client, release);
            for (var i = 0; i < FileTreeRpcHandler.MaxWaitingOperations; i++)
            {
                var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(101 + i, "filetree.list",
                    new { path = AppContext.BaseDirectory, depth = 1 }))!;
                burst.Add(handler.HandleAsync("filetree.list", client.Client, request, CancellationToken.None));
            }
            Assert.Equal(FileTreeRpcHandler.MaxWaitingOperations, handler.WaitingOperations);

            release.Set();
            await Task.WhenAll(burst).WaitAsync(TestTimeouts.Hang);
        }
        finally { release.Set(); }

        var replies = client.Replies();
        Assert.Equal(FileTreeRpcHandler.MaxNativeOperations + FileTreeRpcHandler.MaxWaitingOperations, replies.Count);
        Assert.All(replies, reply => Assert.False(reply.TryGetProperty("error", out _), reply.GetRawText()));
        Assert.Equal(0, handler.WaitingOperations);
        Assert.Equal(FileTreeRpcHandler.MaxNativeOperations, nativeSlots.CurrentCount);
    }

    /// <summary>With every slot wedged the line has a limit in length and in time, and neither leaves anything behind.</summary>
    [Fact]
    public async Task EverySlotWedged_RefusesPastTheLineAndPastTheWait()
    {
        var time = new FakeTimeProvider();
        using var nativeSlots = new SemaphoreSlim(1, 1);
        using var handler = new FileTreeRpcHandler(nativeSlots, FileTreeRpcHandler.ListStatTimeout, maxWaiting: 1, time: time);
        await using var client = new Connection();
        using var release = new ManualResetEventSlim();
        try
        {
            var held = await HoldEverySlotAsync(handler, nativeSlots, client, release);
            var waits = handler.OffloadAndRespond(client.Client, 101, CancellationToken.None, _ => new { });
            await handler.OffloadAndRespond(client.Client, 102, CancellationToken.None, _ => new { }).WaitAsync(TestTimeouts.Hang);
            Assert.Equal(FileTreeRpcHandler.BusyMessage, client.Error(102));

            time.Advance(FileTreeRpcHandler.SlotWait - TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, handler.WaitingOperations);
            time.Advance(TimeSpan.FromMilliseconds(1));
            await waits.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(FileTreeRpcHandler.BusyMessage, client.Error(101));
            Assert.Equal(0, handler.WaitingOperations);

            release.Set();
            await Task.WhenAll(held).WaitAsync(TestTimeouts.Hang);
        }
        finally { release.Set(); }
        Assert.Equal(1, nativeSlots.CurrentCount);
    }

    /// <summary>
    /// A connection that ends gives up its place, and the next in line gets the slot. The daemon says so by ending the
    /// read loop: the token it gives a handler is its own lifetime, and is not cancelled.
    /// </summary>
    [Fact]
    public async Task ACallerThatDisconnectsWhileItWaits_LeavesTheLine()
    {
        using var nativeSlots = new SemaphoreSlim(1, 1);
        using var handler = new FileTreeRpcHandler(nativeSlots, FileTreeRpcHandler.ListStatTimeout, time: new FakeTimeProvider());
        await using var stays = new Connection();
        await using var leaves = new Connection();
        using var release = new ManualResetEventSlim();
        var ranForNobody = false;
        try
        {
            var all = await HoldEverySlotAsync(handler, nativeSlots, stays, release);
            var left = handler.OffloadAndRespond(leaves.Client, 101, CancellationToken.None, _ =>
            {
                ranForNobody = true;
                return new { };
            });
            all.Add(handler.OffloadAndRespond(stays.Client, 102, CancellationToken.None, _ => new { }));
            Assert.Equal(2, handler.WaitingOperations);

            leaves.Client.MarkReadLoopEnded();
            await left.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(1, handler.WaitingOperations);

            release.Set();
            await Task.WhenAll(all).WaitAsync(TestTimeouts.Hang);
        }
        finally { release.Set(); }
        Assert.False(ranForNobody);
        Assert.Empty(leaves.Replies());
        Assert.Null(stays.Error(102));
        Assert.Equal(1, nativeSlots.CurrentCount);
    }

    /// <summary>Operations that hold every slot until <paramref name="release"/>; returns when all of them run.</summary>
    private static async Task<List<Task>> HoldEverySlotAsync(FileTreeRpcHandler handler, SemaphoreSlim slots,
        Connection client, ManualResetEventSlim release)
    {
        var answers = new List<Task>();
        for (var id = 1; slots.CurrentCount > 0; id++)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            answers.Add(handler.OffloadAndRespond(client.Client, id, CancellationToken.None, _ =>
            {
                started.SetResult();
                release.Wait(TestTimeouts.Hang);
                return new { };
            }));
            await started.Task.WaitAsync(TestTimeouts.Hang);
        }
        return answers;
    }

    /// <summary>A client whose replies are kept in memory. Read them when its requests are answered.</summary>
    private sealed class Connection : IAsyncDisposable
    {
        private readonly MemoryStream _output = new();
        public ServerClient Client { get; }

        public Connection() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });

        public List<JsonElement> Replies() => Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToList();

        /// <summary>The error the request was answered with; null when it has a result.</summary>
        public string? Error(int id) =>
            Assert.Single(Replies(), r => r.GetProperty("id").GetInt32() == id).TryGetProperty("error", out var e)
                ? e.GetProperty("message").GetString() : null;

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            _output.Dispose();
        }
    }

    /// <summary>The pool lives on the handler instance, never static: two default-constructed
    /// handlers (two in-process daemons, or a daemon and its test twin) must not share it.</summary>
    [Fact]
    public void DefaultHandlersDoNotShareTheNativePool()
    {
        using var a = new FileTreeRpcHandler();
        using var b = new FileTreeRpcHandler();
        var field = typeof(FileTreeRpcHandler).GetField("_nativeSlots",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.NotSame(field.GetValue(a), field.GetValue(b));
    }
}
