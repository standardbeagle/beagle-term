using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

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
        using var handler = new FileTreeRpcHandler(nativeSlots, TimeSpan.FromMilliseconds(50));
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
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispatchFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
            }).WaitAsync(TimeSpan.FromSeconds(5));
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
            await handler.WaitForInFlightAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        // The finished work's own release was a no-op — the slot was already reclaimed once.
        Assert.Equal(1, nativeSlots.CurrentCount);
        output.SetLength(0);
        await reconnectedHandler.OffloadAndRespond(client, 3, CancellationToken.None,
            _ => new { found = true }).WaitAsync(TimeSpan.FromSeconds(5));
        using var recoveredReply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()));
        Assert.True(recoveredReply.RootElement.GetProperty("result").GetProperty("found").GetBoolean());
        Assert.Equal(1, nativeSlots.CurrentCount);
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
