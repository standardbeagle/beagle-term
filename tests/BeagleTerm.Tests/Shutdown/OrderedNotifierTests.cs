using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// A plan's notices reach the window in the order the planner raised them. Pending and proceeding went out as two
/// unawaited writes and raced: "proceeding" then "pending" left a replaced host's alert at "will be replaced now" for good.
/// </summary>
public sealed class OrderedNotifierTests
{
    [Fact]
    public async Task ASlowFirstNotice_IsStillWrittenBeforeTheNext()
    {
        var notifier = new OrderedNotifier();
        var written = new List<string>();
        var firstMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = notifier.Enqueue(async () =>
        {
            await firstMayFinish.Task.WaitAsync(TestTimeouts.Hang);
            lock (written) written.Add("pending");
        });
        var second = notifier.Enqueue(() =>
        {
            lock (written) written.Add("proceeding");
            return Task.CompletedTask;
        });

        await Task.Delay(50);
        lock (written) Assert.Empty(written);
        firstMayFinish.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(["pending", "proceeding"], written);
    }

    [Fact]
    public async Task ANoticeThatThrows_DoesNotStopTheOnesAfterIt()
    {
        var notifier = new OrderedNotifier();
        var sent = false;

        _ = notifier.Enqueue(() => throw new IOException("client gone"));
        await notifier.Enqueue(() => { sent = true; return Task.CompletedTask; }).WaitAsync(TestTimeouts.Hang);

        Assert.True(sent);
    }

    [Fact]
    public void Enqueue_DoesNotWaitForTheSend()
    {
        var notifier = new OrderedNotifier();
        var never = new TaskCompletionSource();

        var queued = notifier.Enqueue(() => never.Task);

        Assert.False(queued.IsCompleted);
        never.SetResult();
    }
}
