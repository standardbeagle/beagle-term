using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="WindowAttention"/> is called from the inbound message pump. Nothing it does there may
/// wait on the window's UI thread: a busy UI thread held every message behind an
/// <c>attention:request</c> for 31.8s when it read Photino's marshalling <c>WindowHandle</c> getter.
/// </summary>
public sealed class WindowAttentionTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task Request_DoesNotWaitForANotificationTheUiThreadCannotRun()
    {
        using var release = new ManualResetEventSlim();
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attention = new WindowAttention(() => 0, (_, _) =>
        {
            notified.TrySetResult();
            release.Wait(Bound); // a UI thread that is not answering
        })
        { WindowFocused = false };

        // Returns although the notification is stuck: it ran on another thread.
        attention.Request("agent", "needs you");
        await notified.Task.WaitAsync(Bound);
        release.Set();
    }

    [Fact]
    public async Task Request_KeepsAtMostOneNotificationInFlight()
    {
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attention = new WindowAttention(() => 0, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            first.TrySetResult();
            release.Wait(Bound);
        })
        { WindowFocused = false };

        attention.Request("a", "1");
        await first.Task.WaitAsync(Bound);
        // A wedged UI thread must not collect one parked pool thread per request.
        for (var i = 0; i < 20; i++) attention.Request("a", "again");
        Assert.Equal(1, Volatile.Read(ref calls));

        release.Set();
    }

    [Fact]
    public void Request_IsSilentWhileTheWindowHasFocus()
    {
        var calls = 0;
        var handleReads = 0;
        var attention = new WindowAttention(() => { handleReads++; return 0; }, (_, _) => calls++);

        attention.Request("a", "b");

        Assert.Equal(0, calls);
        Assert.Equal(0, handleReads);
    }
}
