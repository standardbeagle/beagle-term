using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// <c>tman watch</c> announces every queue change, its CPU budgets included, and those move with the host's load: a
/// line every second or two on a busy runner, and each line used to run <c>tman queue</c> + <c>tman ls</c> at once.
/// A line now wakes a poll no sooner than the plain interval after the last one started, and a line inside that
/// window is remembered so the loop polls for it when the window ends. Counted on a fake clock, never timed.
/// </summary>
public sealed class FleetWatchWakeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static FleetMachinePoller Poller(FakeTimeProvider time, Action? onQueue = null)
    {
        var poller = new FleetMachinePoller(new FakeTransport("box"), Interval, time);
        poller.Run = (_, args, _, _) =>
        {
            if (args[0] == "queue") onQueue?.Invoke();
            return Task.FromResult(new TmanResult(0, args[0] == "queue" ? "{\"schema\":2,\"queues\":[]}" : "{\"runs\":[],\"holds\":[]}", "", false, false));
        };
        return poller;
    }

    [Fact]
    public async Task ABurstOfWatchLines_InsideTheInterval_WakesNothing_ButIsRememberedForItsEnd()
    {
        var time = new FakeTimeProvider(T0);
        var poller = Poller(time);
        await poller.PollOnceAsync(CancellationToken.None);

        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(200));
            poller.WatchLine();
        }

        Assert.False(poller.WakePendingForTest);
        Assert.True(poller.WatchPendingForTest);
        Assert.Equal(TimeSpan.FromSeconds(1), poller.WatchSpacingLeft());
    }

    [Fact]
    public async Task AWatchLine_AfterTheInterval_WakesAPollAtOnce()
    {
        var time = new FakeTimeProvider(T0);
        var poller = Poller(time);
        await poller.PollOnceAsync(CancellationToken.None);

        time.Advance(Interval);
        poller.WatchLine();

        Assert.True(poller.WakePendingForTest);
    }

    [Fact]
    public async Task APoll_TakesWhatAWatchLineAnnounced_AndRestartsTheInterval()
    {
        var time = new FakeTimeProvider(T0);
        var polls = 0;
        var poller = Poller(time, () => polls++);
        await poller.PollOnceAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(1));
        poller.WatchLine();

        time.Advance(TimeSpan.FromSeconds(4));
        await poller.PollOnceAsync(CancellationToken.None);

        Assert.Equal(2, polls);
        Assert.False(poller.WatchPendingForTest);
        Assert.Equal(Interval, poller.WatchSpacingLeft());
    }

    [Fact]
    public void AnExplicitWake_IsNeverHeldBack()
    {
        var time = new FakeTimeProvider(T0);
        var poller = Poller(time);
        poller.Wake();
        Assert.True(poller.WakePendingForTest);
    }
}
