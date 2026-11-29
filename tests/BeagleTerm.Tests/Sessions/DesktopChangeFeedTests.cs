using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.DesktopRpc;

/// <summary>
/// The desktop.changed feed and the forwarding table, without a socket: revision order, the
/// bounded per-subscriber queue (a slow client gets a gap, never a stalled chain), window-only
/// requests, and who may settle a forward.
/// </summary>
public class DesktopChangeFeedTests
{
    private static Dictionary<string, object?> Fields(string desktopId) => new() { ["desktopId"] = desktopId };

    private static long RevOf(string line) =>
        JsonDocument.Parse(line).RootElement.GetProperty("params").GetProperty("rev").GetInt64();

    [Fact]
    public async Task EverySubscriber_GetsEveryChange_InRevisionOrder()
    {
        var feed = new DesktopChangeFeed();
        var a = new List<string>();
        var b = new List<string>();
        var aDone = new TaskCompletionSource();
        feed.Subscribe("a", window: false, line => { lock (a) { a.Add(line); if (a.Count == 50) aDone.TrySetResult(); } return Task.CompletedTask; });
        feed.Subscribe("b", window: true, line => { lock (b) b.Add(line); return Task.CompletedTask; });

        for (var i = 0; i < 50; i++) feed.Publish("rename", "c1", null, Fields("d1"));
        await aDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var revs = a.Select(RevOf).ToList();
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), revs);
        Assert.Equal(50, feed.Rev);
    }

    [Fact]
    public async Task ASlowSubscriber_IsDroppedFrom_AndSeesAGap_WhileOthersAreNotHeldUp()
    {
        var feed = new DesktopChangeFeed();
        var gate = new TaskCompletionSource();
        var slow = new List<string>();
        var fastCount = 0;
        var fastDone = new TaskCompletionSource();
        var total = DesktopChangeFeed.QueuePerSubscriber + 50;
        feed.Subscribe("slow", false, async line => { await gate.Task.WaitAsync(TimeSpan.FromSeconds(30)); lock (slow) slow.Add(line); });
        feed.Subscribe("fast", false, _ => { if (Interlocked.Increment(ref fastCount) == total) fastDone.TrySetResult(); return Task.CompletedTask; });

        for (var i = 0; i < total; i++) feed.Publish("rename", null, null, Fields("d1"));
        await fastDone.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // One more after the slow one catches up: its revision is not last+1 — the gap a client re-lists on.
        gate.SetResult();
        // Let it drain what it queued, so the next publish has room.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            int n;
            lock (slow) n = slow.Count;
            if (n >= DesktopChangeFeed.QueuePerSubscriber) break;
            await Task.Delay(20);
        }
        await Task.Delay(100);
        var last = feed.Publish("rename", null, null, Fields("d1"));
        deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (slow) if (slow.Count > 0 && RevOf(slow[^1]) == last) break;
            await Task.Delay(20);
        }
        List<long> revs;
        lock (slow) revs = slow.Select(RevOf).ToList();
        Assert.Equal(last, revs[^1]);
        Assert.True(revs.Count < total + 1, "the slow subscriber's queue was bounded");
        Assert.NotEqual(revs[^2] + 1, revs[^1]);
    }

    [Fact]
    public void WindowRequests_GoOnlyToWindows()
    {
        var feed = new DesktopChangeFeed();
        Assert.False(feed.HasWindow);
        Assert.Equal(0, feed.NotifyWindows("desktop.focusRequested", new { desktop = "x" }));

        feed.Subscribe("cli", false, _ => Task.CompletedTask);
        Assert.False(feed.HasWindow);
        Assert.Equal(0, feed.NotifyWindows("desktop.focusRequested", new { desktop = "x" }));

        feed.Subscribe("gui", true, _ => Task.CompletedTask);
        Assert.True(feed.HasWindow);
        Assert.Equal(1, feed.NotifyWindows("desktop.focusRequested", new { desktop = "x" }));

        feed.Unsubscribe("gui");
        Assert.False(feed.HasWindow);
    }

    [Fact]
    public void Subscribers_AreCapped()
    {
        var feed = new DesktopChangeFeed();
        for (var i = 0; i < DesktopChangeFeed.MaxSubscribers; i++)
            Assert.True(feed.Subscribe($"c{i}", false, _ => Task.CompletedTask));
        Assert.False(feed.Subscribe("one-too-many", false, _ => Task.CompletedTask));
        // A re-subscribe of an existing client is not a new subscriber.
        Assert.True(feed.Subscribe("c0", true, _ => Task.CompletedTask));
    }

    [Fact]
    public async Task AForward_IsSettledOnlyByTheWindowItWasHandedTo_AndAGoneWindowAnswersIt()
    {
        var feed = new DesktopChangeFeed();
        string? sent = null;
        var got = new TaskCompletionSource();
        feed.Subscribe("gui", true, line => { sent = line; got.TrySetResult(); return Task.CompletedTask; });
        var fwd = new DesktopForwarding(feed);

        var pending = fwd.ForwardAsync(id => new { forwardId = id }, TimeSpan.FromSeconds(10), CancellationToken.None);
        await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var forwardId = JsonDocument.Parse(sent!).RootElement.GetProperty("params").GetProperty("forwardId").GetString()!;

        Assert.False(fwd.Complete("someone-else", forwardId, new DesktopForwarding.Answer(true, null, null, null)));
        fwd.ForgetWindow("gui");
        var answer = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(answer);
        Assert.False(answer!.Ok);
        Assert.Equal("window-gone", answer.Reason);
    }

    [Fact]
    public async Task AForward_WithNoWindow_IsNull()
    {
        var fwd = new DesktopForwarding(new DesktopChangeFeed());
        Assert.Null(await fwd.ForwardAsync(id => new { forwardId = id }, TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Fact]
    public void TheDirectory_NamesAnOwner_OnlyWhenTheReferenceIsUnique()
    {
        var fwd = new DesktopForwarding(new DesktopChangeFeed());
        fwd.SetDirectory("window-1", [
            new("aaaa1111", "fleet", "WINBOX", false, [new("p1", "proc-1", "claude")]),
            new("bbbb2222", "work", "buildhost3", false, [new("p2", "proc-2", "claude")]),
        ]);
        Assert.Equal("WINBOX", fwd.OwnerOf("fleet", null));
        Assert.Equal("WINBOX", fwd.OwnerOf("FLEET", null));
        Assert.Equal("buildhost3", fwd.OwnerOf("bbbb", null));
        Assert.Equal("buildhost3", fwd.OwnerOf(null, "proc-2"));
        Assert.Null(fwd.OwnerOf(null, "claude")); // two processes are named claude
        Assert.Null(fwd.OwnerOf("nope", null));
    }

    [Fact]
    public void TheDirectory_IsEveryWindowsReport_AndALeavingWindowTakesItsOwn_ButTheLastStays()
    {
        var fwd = new DesktopForwarding(new DesktopChangeFeed());
        fwd.SetDirectory("w1", [new("aaaa1111", "fleet", "WINBOX", false, [])]);
        fwd.SetDirectory("w2", [new("bbbb2222", "work", "buildhost3", false, [])]);
        // A later report from the same window replaces only that window's list.
        fwd.SetDirectory("w2", [new("cccc3333", "buildhost2", "buildhost3", false, [])]);
        Assert.Equal(new[] { "aaaa1111", "cccc3333" }, fwd.Directory.Select(e => e.Id).Order());

        fwd.ForgetWindow("w2");
        Assert.Equal(new[] { "aaaa1111" }, fwd.Directory.Select(e => e.Id));
        fwd.ForgetWindow("w1");
        Assert.Equal("WINBOX", fwd.OwnerOf("fleet", null));
    }
}
