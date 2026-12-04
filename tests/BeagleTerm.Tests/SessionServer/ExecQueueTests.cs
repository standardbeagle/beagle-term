using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The per-manager command queue behind sm.exec: bounded, strictly FIFO, one at a time. No
/// PowerShell involved, so these run in the fast gate. Every wait is bounded and every ordering
/// is driven by a gate the test owns, never by a sleep.
/// </summary>
public class ExecQueueTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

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
    public async Task RetainedBytes_StayChargedUntilTheItemFinishes_AndOverBudgetIsRefused()
    {
        var shared = new ExecByteBudget(capacity: 1000);
        var queue = new ExecQueue(capacity: 16, byteCapacity: 100, sharedBudget: shared);
        var headStarted = NewGate();
        var headRelease = NewGate();
        var tailDone = NewGate();

        // Far over the byte budget, but nothing is in front of it: an idle queue always runs.
        Assert.Equal(ExecQueue.EnqueueResult.Accepted, queue.Enqueue(
            async () => { headStarted.SetResult(); await headRelease.Task.WaitAsync(Bound); }, 500));
        await headStarted.Task.WaitAsync(Bound);

        // RUNNING, not waiting — and still charged, which is the whole point.
        Assert.Equal(0, queue.Waiting);
        Assert.Equal(500, queue.ChargedBytes);
        Assert.Equal(500, shared.Charged);
        Assert.Equal(ExecQueue.EnqueueResult.TooLarge, queue.Enqueue(() => Task.CompletedTask, 1));
        Assert.Equal(500, queue.ChargedBytes);

        headRelease.SetResult();
        var deadline = DateTime.UtcNow + Bound;
        while (queue.ChargedBytes != 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "charge was never released");
            await Task.Delay(5);
        }
        Assert.Equal(0, shared.Charged);

        Assert.Equal(ExecQueue.EnqueueResult.Accepted,
            queue.Enqueue(() => { tailDone.SetResult(); return Task.CompletedTask; }, 60));
        await tailDone.Task.WaitAsync(Bound);
    }

    /// <summary>
    /// A cancelled command behind one that will not stop used to stay queued as a no-op until its
    /// turn, holding its slot and its bytes. TryRemove takes it out: it never runs, its charge is
    /// released at once, and the order of the rest is kept.
    /// </summary>
    [Fact]
    public async Task TryRemove_TakesAWaitingItemOut_ReleasesItsCharge_AndKeepsTheRestInOrder()
    {
        var shared = new ExecByteBudget(capacity: 10_000);
        var queue = new ExecQueue(sharedBudget: shared);
        var headStarted = NewGate();
        var headRelease = NewGate();
        var done = NewGate();
        var ran = new List<string>();

        queue.Enqueue(async () => { headStarted.SetResult(); await headRelease.Task.WaitAsync(Bound); }, 10);
        await headStarted.Task.WaitAsync(Bound);
        foreach (var tag in new[] { "a", "b", "c" })
        {
            var t = tag;
            queue.Enqueue(() =>
            {
                lock (ran) ran.Add(t);
                if (t == "c") done.SetResult();
                return Task.CompletedTask;
            }, 100, tag);
        }

        Assert.True(queue.TryRemove("b"));
        Assert.False(queue.TryRemove("b"));
        Assert.False(queue.TryRemove("never-queued"));
        Assert.Equal(2, queue.Waiting);
        Assert.Equal(210, queue.ChargedBytes);
        Assert.Equal(210, shared.Charged);

        headRelease.SetResult();
        await done.Task.WaitAsync(Bound);
        Assert.Equal(["a", "c"], ran);
    }

    /// <summary>
    /// The manager's "is there command work left" answer (HasLiveWork). The exec gate is free in
    /// the instant between two queued commands; the queue is not idle then, and must say so.
    /// </summary>
    [Fact]
    public async Task IsIdle_IsFalseWhileAnythingRunsOrWaits()
    {
        var queue = new ExecQueue();
        Assert.True(queue.IsIdle);
        var headStarted = NewGate();
        var headRelease = NewGate();
        var tailDone = NewGate();

        queue.Enqueue(async () => { headStarted.SetResult(); await headRelease.Task.WaitAsync(Bound); });
        await headStarted.Task.WaitAsync(Bound);
        queue.Enqueue(() => { tailDone.SetResult(); return Task.CompletedTask; });
        Assert.False(queue.IsIdle);

        headRelease.SetResult();
        await tailDone.Task.WaitAsync(Bound);
        var deadline = DateTime.UtcNow + Bound;
        while (!queue.IsIdle)
        {
            Assert.True(DateTime.UtcNow < deadline, "the queue never went idle");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task TheSharedBudget_BoundsManagersTogether()
    {
        var shared = new ExecByteBudget(capacity: 100);
        var a = new ExecQueue(byteCapacity: 1000, sharedBudget: shared);
        var b = new ExecQueue(byteCapacity: 1000, sharedBudget: shared);
        var started = NewGate();
        var release = NewGate();

        a.Enqueue(async () => { started.SetResult(); await release.Task.WaitAsync(Bound); }, 80);
        await started.Task.WaitAsync(Bound);

        // b is idle and well inside its own budget; the daemon-wide one is what refuses it.
        Assert.Equal(ExecQueue.EnqueueResult.TooLarge, b.Enqueue(() => Task.CompletedTask, 30));
        Assert.Equal(ExecQueue.EnqueueResult.Accepted, b.Enqueue(() => Task.CompletedTask, 20));
        release.SetResult();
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
    public void ARetiredQueueIsReportedAsAStoppingSession_NotAFullQueue()
    {
        // A queue is retired only when its manager is stopping. "Command queue is full" told the
        // user to wait and retry a session that was going away; the answer is the allowlisted
        // stopping text every other path on a stopping manager gives.
        Assert.Equal(SessionManagerInstance.StoppingMessage,
            ExecQueue.RefusalMessage(ExecQueue.EnqueueResult.Retired));
        Assert.StartsWith("Command queue is full", ExecQueue.RefusalMessage(ExecQueue.EnqueueResult.Full));
        Assert.StartsWith("Command queue is full", ExecQueue.RefusalMessage(ExecQueue.EnqueueResult.TooLarge));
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
