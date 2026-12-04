using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

public sealed class SerialMessagePumpTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task DeliversEverythingInOrder_OffThePostingThread()
    {
        var delivered = new List<string>();
        var threads = new HashSet<int>();
        var pump = new SerialMessagePump("test", batch =>
        {
            threads.Add(Environment.CurrentManagedThreadId);
            delivered.AddRange(batch);
        }, maxBatch: 7);

        var expected = Enumerable.Range(0, 500).Select(i => i.ToString()).ToList();
        foreach (var m in expected) Assert.True(pump.Post(m));
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);

        Assert.Equal(expected, delivered);
        Assert.DoesNotContain(Environment.CurrentManagedThreadId, threads);
    }

    [Fact]
    public async Task PostDoesNotWaitForADeliveryThatIsBlocked()
    {
        // The UI thread busy: the delivery cannot run. Senders must not park behind it.
        using var release = new ManualResetEventSlim();
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            release.Wait(Bound);
            delivered.AddRange(batch);
        });

        for (var i = 0; i < 100; i++) Assert.True(pump.Post(i.ToString()));
        Assert.Empty(delivered);

        release.Set();
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);
        Assert.Equal(100, delivered.Count);
    }

    [Fact]
    public async Task AFailedDelivery_DoesNotStopTheMessagesAfterIt()
    {
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            if (batch.Contains("boom")) throw new InvalidOperationException("delivery failed");
            delivered.AddRange(batch);
        }, maxBatch: 1);

        pump.Post("a");
        pump.Post("boom");
        pump.Post("b");
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);

        Assert.Equal(["a", "b"], delivered);
    }

    /// <summary>
    /// A UI thread that stops draining must not let the queue grow without bound: past the cap a
    /// post is refused and counted, and what was accepted is still delivered, in order.
    /// </summary>
    [Fact]
    public async Task AFullQueue_RefusesAndCounts_AndKeepsWhatItAccepted()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            entered.Set();
            release.Wait(Bound);
            delivered.AddRange(batch);
        }, maxBatch: 1, maxQueued: 10);

        Assert.True(pump.Post("first"));
        Assert.True(entered.Wait(Bound), "the first delivery never started");

        var accepted = Enumerable.Range(0, 15).Select(i => (i, ok: pump.Post($"m{i}"))).ToList();

        Assert.Equal(10, accepted.Count(a => a.ok));
        Assert.Equal(5, pump.Dropped);
        Assert.Equal(10, pump.Pending);

        release.Set();
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);
        var expected = new List<string> { "first" };
        expected.AddRange(accepted.Where(a => a.ok).Select(a => $"m{a.i}"));
        Assert.Equal(expected, delivered);
    }

    /// <summary>
    /// The count cap alone let a wedged UI thread hold 65,536 PTY-chunk frames (~730 MB). The
    /// character budget refuses once the BACKLOG reaches it — counted like the count cap — while a
    /// single frame bigger than the budget behind a short backlog is still taken.
    /// </summary>
    [Fact]
    public async Task ACharacterBudget_RefusesOnceTheBacklogReachesIt_ButTakesOneLargeFrame()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            entered.Set();
            release.Wait(Bound);
            delivered.AddRange(batch);
        }, maxBatch: 1, maxQueuedChars: 100);

        Assert.True(pump.Post("first"));
        Assert.True(entered.Wait(Bound), "the first delivery never started");

        Assert.True(pump.Post(new string('a', 40)));
        Assert.True(pump.Post(new string('b', 500)));   // backlog 40 < 100: a large frame goes through
        Assert.Equal(540, pump.PendingChars);
        Assert.False(pump.Post("c"));                    // backlog 540 >= 100: refused
        Assert.False(pump.Post("d"));
        Assert.Equal(2, pump.Dropped);
        Assert.Equal(540, pump.PendingChars);

        release.Set();
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);
        Assert.Equal(["first", new string('a', 40), new string('b', 500)], delivered);
        Assert.Equal(0, pump.PendingChars);
    }

    /// <summary>
    /// A refused message is gone, and the receiver cannot see the gap (a reply it waits for, a
    /// completion, a slice of a PTY stream). After a refusal the pump delivers its loss notice
    /// once, behind everything it accepted, so the page rebuilds its state; a pump that never
    /// refused never sends it.
    /// </summary>
    [Fact]
    public async Task ARefusal_IsAnnouncedOnce_AfterTheBacklogDrains()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var delivered = new List<string>();
        var pump = new SerialMessagePump("test", batch =>
        {
            entered.Set();
            release.Wait(Bound);
            lock (delivered) delivered.AddRange(batch);
        }, maxBatch: 1, maxQueued: 2, lossNotice: "LOST");

        Assert.True(pump.Post("first"));
        Assert.True(entered.Wait(Bound), "the first delivery never started");
        Assert.True(pump.Post("a"));
        Assert.True(pump.Post("b"));
        Assert.False(pump.Post("refused-1"));
        Assert.False(pump.Post("refused-2"));

        release.Set();
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);
        Assert.Equal(["first", "a", "b", "LOST"], delivered);

        var quiet = new List<string>();
        var calm = new SerialMessagePump("test", batch => { lock (quiet) quiet.AddRange(batch); }, lossNotice: "LOST");
        Assert.True(calm.Post("x"));
        calm.Dispose();
        await calm.Completion.WaitAsync(Bound);
        Assert.Equal(["x"], quiet);
    }

    /// <summary>
    /// The outbound delivery runs on the window's UI thread. A batch bounded only by count let a
    /// transcript replay hand it megabytes in one turn; the character cap stops a batch once it
    /// reaches the budget, so each turn is at most the budget plus one message, and one message
    /// larger than the budget still goes through.
    /// </summary>
    [Fact]
    public async Task ABatchStopsGrowingOnceItReachesTheCharacterCap()
    {
        using var release = new ManualResetEventSlim();
        var batches = new List<List<string>>();
        var pump = new SerialMessagePump("test", batch =>
        {
            release.Wait(Bound); // hold the first delivery so the rest queue up behind it
            lock (batches) batches.Add([.. batch]);
        }, maxBatchChars: 250);

        var posted = new List<string> { "hold" };
        Assert.True(pump.Post("hold"));
        for (var i = 0; i < 10; i++)
        {
            var m = new string((char)('a' + i), 100);
            posted.Add(m);
            Assert.True(pump.Post(m));
        }
        var huge = new string('z', 1000);
        posted.Add(huge);
        Assert.True(pump.Post(huge));

        release.Set();
        pump.Dispose();
        await pump.Completion.WaitAsync(Bound);

        Assert.Equal(posted, batches.SelectMany(b => b));
        foreach (var batch in batches)
        {
            // Below the cap until its last message: at most the budget plus one message.
            Assert.True(batch.Take(batch.Count - 1).Sum(m => m.Length) < 250,
                $"batch of {batch.Count} messages / {batch.Sum(m => m.Length)} chars overran the cap");
        }
        // Uncapped, everything queued behind "hold" would have been one batch.
        Assert.True(batches.Count >= 4, $"10 x 100 chars under a 250 cap came in {batches.Count} batches");
    }

    [Fact]
    public async Task PostAfterDispose_IsRefused()
    {
        var pump = new SerialMessagePump("test", _ => { });
        pump.Dispose();
        Assert.False(pump.Post("late"));
        await pump.Completion.WaitAsync(Bound);
    }
}
