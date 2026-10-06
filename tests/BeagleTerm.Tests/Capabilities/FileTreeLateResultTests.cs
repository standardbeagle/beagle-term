using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public class FileTreeLateResultTests
{
    private sealed class Tracked : IDisposable
    {
        public int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    /// <summary>
    /// A watcher constructed after the caller's deadline was never registered by anyone, so the
    /// continuation that observes the late result has to dispose it (F027).
    /// </summary>
    [Fact]
    public async Task ResultProducedAfterTimeout_IsDisposed()
    {
        using var slots = new SemaphoreSlim(1, 1);
        using var handler = new FileTreeRpcHandler(slots, TimeSpan.FromMilliseconds(50));
        using var release = new ManualResetEventSlim();
        var late = new Tracked();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            handler.RunNativeAsync(CancellationToken.None, _ =>
            {
                release.Wait(TimeSpan.FromSeconds(30));
                return late;
            }).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, late.Disposals);
        release.Set();
        await handler.WaitForInFlightAsync().WaitAsync(TimeSpan.FromSeconds(10));

        // The continuation runs just after the work task completes; poll with a bound.
        for (var i = 0; i < 200 && Volatile.Read(ref late.Disposals) == 0; i++)
            await Task.Delay(25);
        Assert.Equal(1, late.Disposals);
    }

    [Fact]
    public async Task ResultProducedInTime_IsReturnedAndNotDisposed()
    {
        using var handler = new FileTreeRpcHandler();
        var value = new Tracked();

        var result = await handler.RunNativeAsync(CancellationToken.None, _ => value)
            .WaitAsync(TimeSpan.FromSeconds(10));
        await handler.WaitForInFlightAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Same(value, result);
        Assert.Equal(0, value.Disposals);
    }
}
