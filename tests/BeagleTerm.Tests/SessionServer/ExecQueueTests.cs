using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The per-manager command queue behind sm.exec: bounded, strictly FIFO, one at a time. No
/// PowerShell involved, so these run in the fast gate. Every wait is bounded and every ordering
/// is driven by a gate the test owns, never by a sleep.
/// </summary>
public class ExecQueueTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private static TaskCompletionSource NewGate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Items_RunInEnqueueOrder_OneAtATime_BehindABlockedHead()
    {
        var queue = new ExecQueue();
        var headStarted = NewGate();
        var headRelease = NewGate();
        var order = new List<int>();
        var concurrent = 0;
        var maxConcurrent = 0;
        var done = NewGate();
        const int count = 50;

        Func<int, Func<Task>> item = n => async () =>
        {
            var now = Interlocked.Increment(ref concurrent);
            maxConcurrent = Math.Max(maxConcurrent, now);
            lock (order) order.Add(n);
            if (n == 0)
            {
                headStarted.SetResult();
                await headRelease.Task.WaitAsync(Bound);
            }
            else await Task.Yield();
            Interlocked.Decrement(ref concurrent);
            if (n == count - 1) done.SetResult();
        };

        Assert.Equal(ExecQueue.EnqueueResult.Accepted, queue.Enqueue(item(0)));
        await headStarted.Task.WaitAsync(Bound);
        for (var i = 1; i < count; i++)
            Assert.Equal(ExecQueue.EnqueueResult.Accepted, queue.Enqueue(item(i)));
        Assert.Equal(count - 1, queue.Waiting);

        headRelease.SetResult();
        await done.Task.WaitAsync(Bound);

        Assert.Equal(Enumerable.Range(0, count), order);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public async Task WaitingItems_AreBounded_AndFullIsReportedNotQueued()
    {
        var queue = new ExecQueue(capacity: 3);
        var headStarted = NewGate();
        var headRelease = NewGate();
        var ran = 0;

        queue.Enqueue(async () => { headStarted.SetResult(); await headRelease.Task.WaitAsync(Bound); });
        await headStarted.Task.WaitAsync(Bound);

        var last = NewGate();
        for (var i = 0; i < 3; i++)
        {
            var isLast = i == 2;
            Assert.Equal(ExecQueue.EnqueueResult.Accepted, queue.Enqueue(() =>
            {
                Interlocked.Increment(ref ran);
                if (isLast) last.SetResult();
                return Task.CompletedTask;
            }));
        }

        // The fourth waiter is refused, and refusing it must not have retained the work.
        Assert.Equal(ExecQueue.EnqueueResult.Full, queue.Enqueue(() =>
        {
            Interlocked.Increment(ref ran);
            return Task.CompletedTask;
        }));
        Assert.Equal(3, queue.Waiting);

        headRelease.SetResult();
        await last.Task.WaitAsync(Bound);
        Assert.Equal(3, ran);
    }

    [Fact]
    public async Task AFaultingItem_DoesNotStopTheItemsBehindIt()
    {
        var queue = new ExecQueue();
        var gate = NewGate();
        var after = NewGate();
        queue.Enqueue(async () => { await gate.Task.WaitAsync(Bound); throw new InvalidOperationException("boom"); });
        queue.Enqueue(() => { after.SetResult(); return Task.CompletedTask; });
        gate.SetResult();
        await after.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task RetireOnlySucceedsWhenIdle_AndARetiredQueueRefusesWork()
    {
        var queue = new ExecQueue();
        var started = NewGate();
        var release = NewGate();
        var finished = NewGate();
        queue.Enqueue(async () => { started.SetResult(); await release.Task.WaitAsync(Bound); finished.SetResult(); });
        await started.Task.WaitAsync(Bound);

        Assert.False(queue.TryRetire());   // running
        release.SetResult();
        await finished.Task.WaitAsync(Bound);

        // The drain loop clears its flag just after the item returns; poll with a bound.
        var deadline = DateTime.UtcNow + Bound;
        while (!queue.TryRetire())
        {
            Assert.True(DateTime.UtcNow < deadline, "queue never went idle");
            await Task.Delay(5);
        }

        Assert.Equal(ExecQueue.EnqueueResult.Retired, queue.Enqueue(() => Task.CompletedTask));
    }
}
