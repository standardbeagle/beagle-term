using System.Runtime.CompilerServices;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The timer that looks for finished threads runs only while there are thread slots. It holds its handler, and with it every
/// terminal and screen the handler knows, so a handler without slots must have none.
/// </summary>
public sealed class ThreadRestTimerTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly CountedSlots _slots = new();

    private ProcessRpcHandler Handler() => new(new(), new()) { ThreadRestClock = _time };

    /// <summary>How often a handler looked at its threads in one period of the timer.</summary>
    private int LooksInOnePeriod()
    {
        var before = _slots.Looks;
        _time.Advance(ProcessRpcHandler.ThreadRestTick);
        return _slots.Looks - before;
    }

    // Not inlined: a local of the test itself would keep the handler alive in a Debug build.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference HandlerNobodyHolds() => new(new ProcessRpcHandler(new(), new()));

    [Fact]
    public void AHandlerWithoutSlots_CanBeCollected()
    {
        var handler = HandlerNobodyHolds();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(handler.IsAlive, "something still holds a handler that nobody uses");
    }

    [Fact]
    public void TheTimerStartsWithTheSlots_Once()
    {
        var handler = Handler();
        handler.ThreadSlots = _slots;
        Assert.Equal(1, LooksInOnePeriod());
        handler.ThreadSlots = _slots;
        Assert.Equal(1, LooksInOnePeriod());
        handler.DisposeChatQueue();
    }

    [Fact]
    public void WithoutSlotsTheTimerStops_AndNewSlotsStartItAgain()
    {
        var timers = new CountedTimers();
        var handler = new ProcessRpcHandler(new(), new()) { ThreadRestClock = timers };
        Assert.Equal(0, timers.Running);
        handler.ThreadSlots = _slots;
        Assert.Equal(1, timers.Running);
        handler.ThreadSlots = null;
        Assert.Equal(0, timers.Running);
        handler.ThreadSlots = _slots;
        Assert.Equal(1, timers.Running);
        handler.DisposeChatQueue();
        Assert.Equal(0, timers.Running);
    }

    [Fact]
    public void AfterTheDispose_NothingStartsTheTimer()
    {
        var handler = Handler();
        handler.ThreadSlots = _slots;
        handler.DisposeChatQueue();
        Assert.Equal(0, LooksInOnePeriod());
        handler.ThreadSlots = null;
        handler.ThreadSlots = _slots;
        Assert.Equal(0, LooksInOnePeriod());
    }

    private sealed class CountedTimers : FakeTimeProvider
    {
        public int Running { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Running++;
            return new Counted(base.CreateTimer(callback, state, dueTime, period), () => Running--);
        }

        private sealed class Counted(ITimer timer, Action stopped) : ITimer
        {
            private Action? _stopped = stopped;
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public void Dispose()
            {
                Interlocked.Exchange(ref _stopped, null)?.Invoke();
                timer.Dispose();
            }
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Slots for everyone. Every look at the threads begins by asking whether the slots can be read.</summary>
    private sealed class CountedSlots : IThreadSlots
    {
        public int Looks { get; private set; }

        public Task ServingAsync(CancellationToken ct)
        {
            Looks++;
            return Task.CompletedTask;
        }

        public string? TryTake(string key) => null;
        public void Hold(string processId) { }
        public void HandOver(string key, string processId) { }
        public void Free(string key) { }
        public void KeepLive(Func<string, bool> lives) { }
        public BacklogSlot? RestOf(string processId) => null;
        public void KeepRest(string processId, BacklogSlot? slot) { }
        public bool KeepsRest(string processId) => false;
        public Task<IBacklogGrant?> BookAsync(CancellationToken ct) => Task.FromResult<IBacklogGrant?>(null);
    }
}
