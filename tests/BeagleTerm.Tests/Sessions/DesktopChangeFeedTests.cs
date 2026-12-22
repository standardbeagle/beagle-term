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
        // No step of this waits on the clock or on the thread pool keeping pace with a loop. The
        // "fast" subscriber has a bounded queue too, so a burst of more than QueuePerSubscriber
        // publishes drops for it as well whenever its drain task is not scheduled during the burst
        // (a pool stalled by the full suite) — that is the feed working, and it is what timed this
        // test out on CI. So the burst is paced by the fast subscriber: each publish waits until the
        // fast one has received it. The slow one is held on a gate the whole time, so every change
        // the fast one receives is one it received while the slow one was stuck.
        var feed = new DesktopChangeFeed();
        var total = DesktopChangeFeed.QueuePerSubscriber + 50;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new List<string>();
        var slowDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGotLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastRev = total + 1L; // a fresh feed mints 1, 2, ... — the publish after the burst is total + 1
        var fastCount = 0;
        var fastReceived = new SemaphoreSlim(0);

        feed.Subscribe("slow", false, async line =>
        {
            // Bounded only as a backstop: the gate is opened by the test, never by time.
            await gate.Task.WaitAsync(TimeSpan.FromMinutes(2));
            lock (slow)
            {
                slow.Add(line);
                if (slow.Count >= DesktopChangeFeed.QueuePerSubscriber) slowDrained.TrySetResult();
                if (RevOf(line) == lastRev) slowGotLast.TrySetResult();
            }
        });
        feed.Subscribe("fast", false, _ => { Interlocked.Increment(ref fastCount); fastReceived.Release(); return Task.CompletedTask; });

        for (var i = 0; i < total; i++)
        {
            feed.Publish("rename", null, null, Fields("d1"));
            Assert.True(await fastReceived.WaitAsync(TimeSpan.FromSeconds(30)),
                $"the fast subscriber never received change {i + 1} while the slow one was stuck");
        }

        // The fast subscriber got every change; the slow one, stuck on its first, got none of them.
        Assert.Equal(total, Volatile.Read(ref fastCount));
        lock (slow) Assert.Empty(slow);

        // Release the slow one. It holds at most its first change plus a full queue; once it has
        // taken QueuePerSubscriber of them, at most one is still queued, so the next publish fits.
        gate.SetResult();
        await slowDrained.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(lastRev, feed.Publish("rename", null, null, Fields("d1")));
        await slowGotLast.Task.WaitAsync(TimeSpan.FromSeconds(30));

        List<long> revs;
        lock (slow) revs = slow.Select(RevOf).ToList();
        Assert.Equal(lastRev, revs[^1]);
        // What it held, a full queue, the newest that did not fit, and the last.
        Assert.True(revs.Count <= DesktopChangeFeed.QueuePerSubscriber + 3, "the slow subscriber's queue was bounded");
        Assert.True(revs.Count < total + 1, "the slow subscriber was dropped from");
        // Its revisions are in order, with a gap where changes were dropped — what a client re-lists on.
        Assert.Equal(revs.Order(), revs);
        Assert.Contains(revs.Zip(revs.Skip(1)), p => p.Second != p.First + 1);
    }

    /// <summary>
    /// A subscriber that takes nothing until the test lets it, and what it was written. Its queue is full once
    /// <see cref="DesktopChangeFeed.QueuePerSubscriber"/> lines wait behind the one it is stuck on.
    /// </summary>
    private sealed class Stuck
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _taking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Threading.Channels.Channel<string> _got = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public async Task WriteAsync(string line)
        {
            _taking.TrySetResult();
            await _gate.Task.WaitAsync(Helpers.TestTimeouts.Hang);
            _got.Writer.TryWrite(line);
        }

        /// <summary>It holds one line, so what is queued from here on stays queued.</summary>
        public Task HoldsOneAsync() => _taking.Task.WaitAsync(Helpers.TestTimeouts.Hang);
        public void Release() => _gate.TrySetResult();
        public Task<string> NextAsync() => _got.Reader.ReadAsync().AsTask().WaitAsync(Helpers.TestTimeouts.Hang);
    }

    [Fact]
    public async Task WhenTheLastChangesDidNotFit_TheSubscriberIsStillToldOfTheLast()
    {
        // The gap used to show only on the NEXT change after the drop, so a window that fell behind on the last writes
        // of a burst went on showing what the desktops no longer were until somebody happened to write again.
        var feed = new DesktopChangeFeed();
        var slow = new Stuck();
        feed.Subscribe("slow", window: true, slow.WriteAsync);
        feed.Publish("rename", null, null, Fields("d1"));
        await slow.HoldsOneAsync();
        for (var i = 0; i < DesktopChangeFeed.QueuePerSubscriber + 20; i++) feed.Publish("rename", null, null, Fields("d1"));
        slow.Release();

        long last = 0, before = 0;
        while (last != feed.Rev)
        {
            before = last;
            last = RevOf(await slow.NextAsync());
            Assert.True(last > before, "revisions reach a subscriber in order");
        }
        Assert.NotEqual(before + 1, last); // the hole shows, so the window lists again
    }

    [Fact]
    public async Task ARequestAStuckWindowCannotTake_IsNotSaidToBeTaken_AndGoesToTheNextWindow()
    {
        var feed = new DesktopChangeFeed();
        feed.Subscribe("older", window: true, _ => Task.CompletedTask);
        var stuck = new Stuck();
        feed.Subscribe("newest", window: true, stuck.WriteAsync);
        Assert.True(feed.NotifyWindow("newest", "window.callRequested", new { id = "0" }));
        await stuck.HoldsOneAsync();
        for (var i = 0; i < DesktopChangeFeed.QueuePerSubscriber; i++)
            Assert.True(feed.NotifyWindow("newest", "window.callRequested", new { id = "fill" }));

        Assert.False(feed.NotifyWindow("newest", "window.callRequested", new { id = "1" }));
        Assert.Equal("older", feed.NotifyOneWindow("desktop.forwardRequested", new { id = "2" }));
        Assert.Equal(1, feed.NotifyWindows("desktop.focusRequested", new { desktop = "x" }));
        stuck.Release();
    }

    [Fact]
    public async Task APostFeed_TellsASubscriberOfTheLastChange_WhenItsQueueWasFull()
    {
        var feed = new BeagleTerm.SessionServer.Posts.PostFeed();
        var slow = new Stuck();
        feed.Subscribe("slow", slow.WriteAsync);
        feed.Publish("post.changed", Fields("d1"));
        await slow.HoldsOneAsync();
        for (var i = 0; i < BeagleTerm.SessionServer.Posts.PostFeed.QueuePerSubscriber + 20; i++) feed.Publish("post.changed", Fields("d1"));
        slow.Release();

        long last = 0;
        while (last != feed.Rev) last = RevOf(await slow.NextAsync());
        Assert.Equal(feed.Rev, last);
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

    /// <summary>
    /// A remote window (the user's phone) hears desktop.changed but takes no window request: not
    /// focus/split, not a once-only request (window.call, desktop.forward) even when it is the newest or the
    /// one preferred, and it does not count as "a window is attached". The feed asks the client each time, so
    /// a connection that turns remote after subscribing stops taking them too.
    /// </summary>
    [Fact]
    public async Task WindowRequests_NeverGoToARemoteWindow()
    {
        var feed = new DesktopChangeFeed();
        var phoneIsLocal = false;
        var phoneLines = new List<string>();
        feed.Subscribe("phone", true, line => { lock (phoneLines) phoneLines.Add(line); return Task.CompletedTask; }, () => phoneIsLocal);
        Assert.False(feed.HasWindow);
        Assert.False(feed.IsLocalWindow("phone"));
        Assert.Empty(feed.WindowsByPreference("phone"));
        Assert.Equal(0, feed.NotifyWindows("desktop.focusRequested", new { desktop = "x" }));
        Assert.Null(feed.NotifyOneWindow("window.callRequested", new { callId = "c" }));
        Assert.False(feed.NotifyWindow("phone", "window.callRequested", new { callId = "c" }));

        var guiIsLocal = true;
        feed.Subscribe("gui", true, _ => Task.CompletedTask, () => guiIsLocal);
        feed.Subscribe("phone", true, line => { lock (phoneLines) phoneLines.Add(line); return Task.CompletedTask; }, () => phoneIsLocal); // newest
        Assert.True(feed.HasWindow);
        Assert.Equal(["gui"], feed.WindowsByPreference(null));
        Assert.Equal(["gui"], feed.WindowsByPreference("phone"));
        Assert.Equal("gui", feed.NotifyOneWindow("window.callRequested", new { callId = "c" }));
        Assert.Equal(1, feed.NotifyWindows("desktop.focusRequested", new { desktop = "x" }));

        // Every subscriber still hears a change, the phone included.
        feed.Publish("create", null, null, new Dictionary<string, object?> { ["desktopId"] = "d1" });
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline) { lock (phoneLines) if (phoneLines.Count > 0) break; await Task.Delay(10); }
        lock (phoneLines)
        {
            Assert.Single(phoneLines);
            Assert.Contains("desktop.changed", phoneLines[0]);
        }

        // The desktop window's connection turning remote (or a terminal's) takes it out at once.
        guiIsLocal = false;
        Assert.False(feed.HasWindow);
        Assert.Empty(feed.WindowsByPreference("gui"));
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

        Assert.False(fwd.Complete("someone-else", forwardId, new WindowRequests.Answer(true, null, null, null)));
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
