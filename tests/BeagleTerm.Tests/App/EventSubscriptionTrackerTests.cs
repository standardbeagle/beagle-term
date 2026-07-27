using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for EventSubscriptionTracker: subscribe runs eagerly,
/// Dispose runs all unsubscribes, one failing unsubscribe doesn't stop others.
/// </summary>
public class EventSubscriptionTrackerTests
{
    [Fact]
    public void Track_RunsSubscribeImmediately()
    {
        using var tracker = new EventSubscriptionTracker();
        var subscribed = false;

        tracker.Track(
            subscribe: () => subscribed = true,
            unsubscribe: () => { });

        Assert.True(subscribed);
    }

    [Fact]
    public void Track_DoesNotRunUnsubscribeEagerly()
    {
        using var tracker = new EventSubscriptionTracker();
        var unsubCalls = 0;

        tracker.Track(
            subscribe: () => { },
            unsubscribe: () => unsubCalls++);

        Assert.Equal(0, unsubCalls);
    }

    [Fact]
    public void Dispose_RunsAllUnsubscribesInReverseOrder()
    {
        var tracker = new EventSubscriptionTracker();
        var order = new List<int>();

        tracker.Track(() => { }, () => order.Add(1));
        tracker.Track(() => { }, () => order.Add(2));
        tracker.Track(() => { }, () => order.Add(3));

        tracker.Dispose();

        Assert.Equal(new[] { 3, 2, 1 }, order);
    }

    [Fact]
    public void Dispose_FailingUnsubscribe_DoesNotStopOthers()
    {
        var tracker = new EventSubscriptionTracker();
        var firstRan = false;
        var thirdRan = false;

        tracker.Track(() => { }, () => firstRan = true);
        tracker.Track(() => { }, () => throw new InvalidOperationException("boom"));
        tracker.Track(() => { }, () => thirdRan = true);

        // Must not throw; reverse order => third first, then throwing one, then first
        tracker.Dispose();

        Assert.True(firstRan, "first unsubscribe should run even after middle one throws");
        Assert.True(thirdRan, "third unsubscribe should run before the throwing one");
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var tracker = new EventSubscriptionTracker();
        var count = 0;
        tracker.Track(() => { }, () => count++);

        tracker.Dispose();
        tracker.Dispose();

        Assert.Equal(1, count);
    }

    [Fact]
    public void Track_AfterDispose_Throws()
    {
        var tracker = new EventSubscriptionTracker();
        tracker.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
            tracker.Track(() => { }, () => { }));
    }

    [Fact]
    public void Track_NullArgs_Throws()
    {
        using var tracker = new EventSubscriptionTracker();

        Assert.Throws<ArgumentNullException>(() => tracker.Track(null!, () => { }));
        Assert.Throws<ArgumentNullException>(() => tracker.Track(() => { }, null!));
    }

    [Fact]
    public void TrackTyped_BindsHandlerOnce_RemovesSameDelegateOnDispose()
    {
        var pub = new Publisher();
        var hits = 0;
        EventHandler<int> handler = (_, v) => hits += v;

        var tracker = new EventSubscriptionTracker();
        tracker.Track<int>(h => pub.Changed += h, h => pub.Changed -= h, handler);

        Assert.Equal(1, pub.ChangedSubscriberCount);
        pub.RaiseChanged(5);
        Assert.Equal(5, hits);

        tracker.Dispose();

        // The handler was bound once and used for both += and -=, so the subscriber is gone.
        // (If add/remove had captured different delegates, the count would not drop to zero.)
        Assert.Equal(0, pub.ChangedSubscriberCount);
        pub.RaiseChanged(7);
        Assert.Equal(5, hits);
    }

    [Fact]
    public void TrackTyped_NonGenericEventHandlerOverload_Works()
    {
        var pub = new Publisher();
        var hits = 0;
        EventHandler handler = (_, _) => hits++;

        using var tracker = new EventSubscriptionTracker();
        var sub = tracker.Track(h => pub.Ping += h, h => pub.Ping -= h, handler);

        pub.RaisePing();
        Assert.Equal(1, hits);
        Assert.Equal(1, pub.PingSubscriberCount);

        sub.Dispose();
        Assert.Equal(0, pub.PingSubscriberCount);
        pub.RaisePing();
        Assert.Equal(1, hits);
    }

    [Fact]
    public void Subscription_Dispose_RemovesOnlyThatOne_AndIsIdempotent()
    {
        var tracker = new EventSubscriptionTracker();
        var ran = new List<int>();

        var s1 = tracker.Track(() => { }, () => ran.Add(1));
        tracker.Track(() => { }, () => ran.Add(2));

        s1.Dispose();                       // runs unsubscribe #1 now
        Assert.Equal(new[] { 1 }, ran);
        s1.Dispose();                       // idempotent — does not run again
        Assert.Equal(new[] { 1 }, ran);

        tracker.Dispose();                  // runs only the remaining #2
        Assert.Equal(new[] { 1, 2 }, ran);
    }

    [Fact]
    public void Track_ConcurrentWithDispose_LeavesNoOrphanedSubscriptions()
    {
        var tracker = new EventSubscriptionTracker();
        var pub = new Publisher();

        const int threadCount = 64;
        using var startBarrier = new Barrier(threadCount + 1);
        var threads = new Thread[threadCount];
        for (var i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                // A real handler attached to a real event, so an orphan (subscribe without a
                // matching unsubscribe) shows up as a leftover subscriber.
                EventHandler handler = (_, _) => { };
                startBarrier.SignalAndWait();
                try
                {
                    tracker.Track(() => pub.Ping += handler, () => pub.Ping -= handler);
                }
                catch (ObjectDisposedException)
                {
                    // Lost the race with Dispose. Either the pre-check fired before subscribe
                    // (never attached) or Register compensated (attached then detached) — both balanced.
                }
            }) { IsBackground = true };
            threads[i].Start();
        }

        startBarrier.SignalAndWait();   // release all workers at once
        tracker.Dispose();              // race disposal against the registrations
        foreach (var t in threads) t.Join();

        // Every += has a matching -= regardless of who won the race: registered -> unsubscribed at
        // Dispose; raced-after-subscribe -> compensated; raced-before-subscribe -> never attached.
        Assert.Equal(0, pub.PingSubscriberCount);
    }

    private sealed class Publisher
    {
        public event EventHandler<int>? Changed;
        public event EventHandler? Ping;

        public void RaiseChanged(int value) => Changed?.Invoke(this, value);
        public void RaisePing() => Ping?.Invoke(this, EventArgs.Empty);

        public int ChangedSubscriberCount => Changed?.GetInvocationList().Length ?? 0;
        public int PingSubscriberCount => Ping?.GetInvocationList().Length ?? 0;
    }
}
