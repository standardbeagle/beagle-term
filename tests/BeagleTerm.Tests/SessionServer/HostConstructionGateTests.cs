using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's prewarm builds a PowerShell host at <see cref="ThreadPriority.Lowest"/>, and the
/// first <c>sm.connect</c> waits for it behind the same gate — measured waiting 6.2s on a prewarm
/// that took 8.7s (21.7s under load). A waiter is not competing with the holder, so the holder must
/// run at the waiter's priority until it releases, and get its own back afterwards.
/// Pure thread bookkeeping on a private gate: no host is built, no wall-clock bound is asserted.
/// </summary>
public class HostConstructionGateTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class LowPriorityHolder : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _release = new();
        public Thread Thread { get; }
        public ThreadPriority? PriorityAfterRelease { get; private set; }

        public LowPriorityHolder(HostConstructionGate gate, bool throwFromBuild = false)
        {
            Thread = new Thread(() =>
            {
                try
                {
                    gate.Serialize<int>("prewarm", () =>
                    {
                        _entered.Set();
                        _release.Wait(Bound);
                        if (throwFromBuild) throw new InvalidOperationException("build failed");
                        return 0;
                    }, Bound);
                }
                catch (InvalidOperationException) when (throwFromBuild) { }
                PriorityAfterRelease = System.Threading.Thread.CurrentThread.Priority;
            })
            { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "test-prewarm" };
            Thread.Start();
            Assert.True(_entered.Wait(Bound), "the holder never entered the gate");
        }

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            Thread.Join(Bound);
            _entered.Dispose();
            _release.Dispose();
        }
    }

    private static Thread StartWaiter(HostConstructionGate gate, Action onTurn)
    {
        var waiter = new Thread(() => gate.Serialize("session", () => { onTurn(); return 0; }, Bound))
        {
            IsBackground = true,
            Priority = ThreadPriority.Normal,
            Name = "test-session",
        };
        waiter.Start();
        return waiter;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWaiter_RaisesTheHolderToItsPriority_AndTheHolderGetsItsOwnBack(bool buildThrows)
    {
        var gate = new HostConstructionGate();
        using var holder = new LowPriorityHolder(gate, buildThrows);
        Assert.Same(holder.Thread, gate.Holder);
        Assert.Equal(ThreadPriority.Lowest, holder.Thread.Priority);

        var waiterRan = 0;
        var waiter = StartWaiter(gate, () => Interlocked.Exchange(ref waiterRan, 1));

        Assert.True(SpinWait.SpinUntil(() => holder.Thread.Priority == ThreadPriority.Normal, Bound),
            "a Normal-priority waiter left the holder building at Lowest — the priority inversion");
        Assert.Equal(0, Volatile.Read(ref waiterRan)); // still serialized: it waits, it does not overlap

        holder.Release();
        Assert.True(holder.Thread.Join(Bound));
        Assert.True(waiter.Join(Bound));

        Assert.Equal(1, Volatile.Read(ref waiterRan));
        Assert.Equal(ThreadPriority.Lowest, holder.PriorityAfterRelease);
        Assert.Null(gate.Holder);
    }

    [Fact]
    public void WithNoWaiter_TheHolderKeepsItsLowPriority()
    {
        var gate = new HostConstructionGate();
        using var holder = new LowPriorityHolder(gate);

        Assert.Equal(ThreadPriority.Lowest, holder.Thread.Priority);
        holder.Release();
        Assert.True(holder.Thread.Join(Bound));
        Assert.Equal(ThreadPriority.Lowest, holder.PriorityAfterRelease);
    }
}
