using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Unit tests for <see cref="DetachOutputRing"/> — the byte-capped ring buffer that replaced the
/// old unbounded <c>List&lt;string&gt;</c> detach buffer (epic: harden session detach/reattach
/// output buffering), and that now holds raw bytes in pooled pages instead of base64 strings.
/// Deterministic and cross-platform (no PTY/shell), so they run on Windows CI.
///
/// Acceptance coverage:
///  - overflow keeps memory bounded and drops OLDEST data first, measured in raw bytes;
///  - replay after overflow surfaces a truncation marker whose byte count is exact;
///  - storage is pages + a slot array that both give memory back when the ring empties.
/// </summary>
public class DetachOutputRingTests(ITestOutputHelper output)
{
    private static byte[] Raw(string s) => Encoding.UTF8.GetBytes(s);

    private static string Text(ReadOnlySpan<byte> data) => Encoding.UTF8.GetString(data);

    [Fact]
    public void Append_UnderBudget_KeepsEverythingInFifoOrder()
    {
        var ring = new DetachOutputRing(maxBytes: 1024, slotCapacity: 16);

        for (int i = 0; i < 5; i++)
            ring.Append(Raw($"line-{i}"));

        Assert.Equal(5, ring.Count);
        Assert.Equal(0, ring.DroppedBytes);

        // Drains oldest-first.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(ring.TryPeek(out var data, out var seq));
            Assert.Equal($"line-{i}", Text(data));
            Assert.True(ring.RemoveOldest(seq));
        }
        Assert.True(ring.IsEmpty);
    }

    [Fact]
    public void Append_OverByteBudget_DropsOldestFirst_AndBoundsMemory()
    {
        // Budget holds ~3 chunks of 100 raw bytes.
        var ring = new DetachOutputRing(maxBytes: 300, slotCapacity: 1000);

        int total = 50;
        for (int i = 0; i < total; i++)
        {
            ring.Append(Raw(new string((char)('a' + (i % 26)), 100))); // 100 raw bytes each

            // Invariant after every append: never exceed the byte budget.
            Assert.True(ring.BufferedBytes <= 300,
                $"buffered {ring.BufferedBytes} exceeded budget after append {i}");
        }

        // Bounded: only the last 3 fit; the older 47*100 bytes were dropped.
        Assert.Equal(300, ring.BufferedBytes);
        Assert.Equal(3, ring.Count);
        Assert.Equal(47 * 100, ring.DroppedBytes);

        // The survivors are the NEWEST chunks (oldest dropped first).
        foreach (var i in new[] { total - 3, total - 2, total - 1 })
        {
            Assert.True(ring.TryPeek(out var data, out var seq));
            Assert.Equal(new string((char)('a' + (i % 26)), 100), Text(data));
            ring.RemoveOldest(seq);
        }
    }

    /// <summary>
    /// The budget counts RAW bytes. It always meant decoded bytes; with base64 storage the ring
    /// really held 8/3 of the budget in memory, now it holds the budget (plus page slack).
    /// </summary>
    [Fact]
    public void Budget_IsRawBytes_WhateverTheContent()
    {
        var ring = new DetachOutputRing(maxBytes: 4096, slotCapacity: 1000);
        var allBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(); // base64 grows it 4/3

        for (int i = 0; i < 16; i++) ring.Append(allBytes); // exactly the budget
        Assert.Equal(4096, ring.BufferedBytes);
        Assert.Equal(0, ring.DroppedBytes);

        ring.Append(allBytes); // one over: exactly one chunk goes
        Assert.Equal(4096, ring.BufferedBytes);
        Assert.Equal(256, ring.DroppedBytes);
        Assert.True(ring.TryPeek(out var head, out _));
        Assert.True(head.SequenceEqual(allBytes));
    }

    [Fact]
    public void Append_OverSlotCapacity_DropsOldest_EvenUnderByteBudget()
    {
        // Tiny chunks that never approach the byte budget still can't grow past the slot ceiling.
        var ring = new DetachOutputRing(maxBytes: 10_000_000, slotCapacity: 4);

        for (int i = 0; i < 20; i++)
        {
            ring.Append(Raw(i.ToString()));
            Assert.True(ring.Count <= 4);
        }

        Assert.Equal(4, ring.Count);
        // Newest four survive: 16,17,18,19.
        for (int i = 16; i < 20; i++)
        {
            Assert.True(ring.TryPeek(out var data, out var seq));
            Assert.Equal(i.ToString(), Text(data));
            ring.RemoveOldest(seq);
        }
    }

    [Fact]
    public void DropMarker_PeekThenCommit_ReportsExactIncrementalBytes_OncePerEpisode()
    {
        var ring = new DetachOutputRing(maxBytes: 200, slotCapacity: 1000);

        // No drops yet.
        Assert.Equal(0, ring.PendingDropBytes);

        // Fill to budget (2 x 100), then overflow by one -> drops 100.
        for (int i = 0; i < 3; i++)
            ring.Append(Raw(new string('x', 100)));
        Assert.Equal(100, ring.DroppedBytes);

        // Peek does NOT consume — modelling a marker whose send might fail.
        Assert.Equal(100, ring.PendingDropBytes);
        Assert.Equal(100, ring.PendingDropBytes);

        // Commit only after a confirmed send.
        ring.CommitDropMarker(100);
        Assert.Equal(0, ring.PendingDropBytes);

        // Two more overflows -> another 200 pending since last commit.
        for (int i = 0; i < 2; i++)
            ring.Append(Raw(new string('y', 100)));
        Assert.Equal(200, ring.PendingDropBytes);
        ring.CommitDropMarker(200);
        Assert.Equal(0, ring.PendingDropBytes);
    }

    [Fact]
    public void DropMarker_RawBytesAreTheOldBase64Payload()
    {
        Assert.Equal(DetachOutputRing.BuildDropMarkerData(12345),
            Convert.ToBase64String(DetachOutputRing.BuildDropMarker(12345)));
        Assert.Equal("\r\n[beagleterm: 12345 bytes of detached output dropped]\r\n",
            Text(DetachOutputRing.BuildDropMarker(12345)));
    }

    [Fact]
    public void RemoveOldest_WithStaleSeq_DoesNotDropTheWrongChunk()
    {
        // Models the deliver race: a chunk is peeked, then evicted by a concurrent append before
        // RemoveOldest runs. RemoveOldest(seq) must be a no-op rather than dropping a newer chunk.
        var ring = new DetachOutputRing(maxBytes: 300, slotCapacity: 1000);

        ring.Append(Raw(new string('a', 100))); // seq 0 (oldest)

        Assert.True(ring.TryPeek(out _, out var staleSeq));
        Assert.Equal(0, staleSeq);

        // Overflow evicts seq 0 and adds newer chunks.
        for (int i = 0; i < 5; i++)
            ring.Append(Raw(new string('b', 100)));

        int countBefore = ring.Count;
        Assert.False(ring.RemoveOldest(staleSeq)); // seq 0 already gone -> no-op
        Assert.Equal(countBefore, ring.Count);     // newer chunk NOT dropped
    }

    // ── runs (a backlog drained as fewer notifications) ─────────────────────────

    [Fact]
    public void TryPeekRun_JoinsAdjacentChunks_UpToTheCap_AndNamesTheLastSeq()
    {
        var ring = new DetachOutputRing(maxBytes: 1_000_000, slotCapacity: 1000);
        for (int i = 0; i < 10; i++) ring.Append(Raw(new string((char)('0' + i), 100)));

        Assert.True(ring.TryPeekRun(-1, maxBytes: 350, out var run, out var lastSeq));
        Assert.Equal(300, run.Length); // 3 whole chunks; a 4th would pass the cap
        Assert.Equal(2, lastSeq);
        Assert.Equal(new string('0', 100) + new string('1', 100) + new string('2', 100), Text(run));

        // RemoveThrough takes exactly the run.
        Assert.Equal(3, ring.RemoveThrough(lastSeq));
        Assert.True(ring.TryPeek(out var head, out var headSeq));
        Assert.Equal(3, headSeq);
        Assert.Equal(new string('3', 100), Text(head));

        // A watermark read (pipes) starts after it and leaves everything in place.
        Assert.True(ring.TryPeekRun(5, maxBytes: 10_000, out run, out lastSeq));
        Assert.Equal(9, lastSeq);
        Assert.Equal(400, run.Length);
        Assert.Equal(7, ring.Count);
    }

    [Fact]
    public void TryPeekRun_AFirstChunkOverTheCap_IsStillReturned_Alone()
    {
        var ring = new DetachOutputRing(maxBytes: 1_000_000, slotCapacity: 1000);
        ring.Append(new byte[500]);
        ring.Append(new byte[10]);

        Assert.True(ring.TryPeekRun(-1, maxBytes: 100, out var run, out var lastSeq));
        Assert.Equal(500, run.Length);
        Assert.Equal(0, lastSeq);
    }

    [Fact]
    public void TryPeekRun_NeverCrossesAPage()
    {
        var ring = new DetachOutputRing(maxBytes: 10_000_000, slotCapacity: 10_000);
        var chunk = new byte[4096];
        var perPage = DetachOutputRing.PageSize / chunk.Length;
        for (int i = 0; i < perPage * 3; i++) ring.Append(chunk);

        long after = -1;
        var runs = 0;
        while (ring.TryPeekRun(after, int.MaxValue, out var run, out var lastSeq))
        {
            Assert.True(run.Length <= DetachOutputRing.PageSize);
            after = lastSeq;
            runs++;
        }
        Assert.Equal(3, runs);
    }

    [Fact]
    public void RemoveThrough_LeavesAPendingMarker_DropThroughSettlesIt()
    {
        var ring = new DetachOutputRing(maxBytes: 200, slotCapacity: 1000);
        for (int i = 0; i < 3; i++) ring.Append(new byte[100]);
        Assert.Equal(100, ring.PendingDropBytes);

        ring.RemoveThrough(1);
        Assert.Equal(100, ring.PendingDropBytes); // delivered chunks are not a covered gap

        ring.DropThrough(2);
        Assert.Equal(0, ring.PendingDropBytes);
        Assert.True(ring.IsEmpty);
    }

    // ── storage: pages and slots give memory back ───────────────────────────────

    [Fact]
    public void AnEmptyRing_HoldsNoPage_AndShrinksItsSlots()
    {
        var ring = new DetachOutputRing(maxBytes: 10_000_000, slotCapacity: 8192);
        var idle = ring.RetainedBytes;
        Assert.True(idle < 1024, $"a never-used ring retained {idle} bytes");

        for (int i = 0; i < 2000; i++) ring.Append(new byte[100]);
        Assert.True(ring.SlotArrayLength >= 2000);
        Assert.True(ring.RetainedBytes >= 200_000);

        ring.RemoveThrough(ring.NewestSeq);
        Assert.True(ring.IsEmpty);
        Assert.True(ring.SlotArrayLength <= 64, $"slots stayed at {ring.SlotArrayLength}");
        Assert.True(ring.RetainedBytes < 1024, $"an emptied ring retained {ring.RetainedBytes} bytes");

        // And it still works afterwards.
        ring.Append(Raw("again"));
        Assert.True(ring.TryPeek(out var data, out _));
        Assert.Equal("again", Text(data));
    }

    [Fact]
    public void Clear_ReturnsEverything()
    {
        var ring = new DetachOutputRing(maxBytes: 10_000_000, slotCapacity: 8192);
        for (int i = 0; i < 1000; i++) ring.Append(new byte[4096]);
        ring.Clear();
        Assert.True(ring.IsEmpty);
        Assert.Equal(0, ring.BufferedBytes);
        Assert.True(ring.RetainedBytes < 1024);
    }

    /// <summary>
    /// The audit's number, measured: a <c>/claude</c> pipes ring at its 2 MB budget used to hold
    /// ~5.3 MB of base64 strings plus a 196 KB preallocated slot array, for as long as the
    /// process lived. Allocation is generous on purpose — pages are pooled and a chunk never
    /// straddles one, so the slack depends on read sizes.
    /// </summary>
    [Fact]
    public void AFullPipesRing_RetainsAboutItsBudget()
    {
        var budget = DetachBufferLimits.MaxBytes;
        var ring = new DetachOutputRing(budget, DetachBufferLimits.MaxChunks, lineProtocol: true);
        var line = Raw(new string('x', 4095) + "\n");
        for (long b = 0; b < budget * 2; b += line.Length) ring.Append(line);

        var oldEstimate = ring.BufferedBytes * 4 / 3 * 2 /* base64 chars, UTF-16 */
            + (long)DetachBufferLimits.MaxChunks * 24;
        output.WriteLine($"budget {budget}: buffered {ring.BufferedBytes}, retained {ring.RetainedBytes} " +
            $"(slots {ring.SlotArrayLength}); base64-string storage held ~{oldEstimate}");
        Assert.True(ring.RetainedBytes <= budget * 1.2, $"retained {ring.RetainedBytes} for a {budget} budget");
    }

    // ── line-protocol mode (a pipes process's retained JSONL) ───────────────────

    private static string Drain(DetachOutputRing ring)
    {
        var sb = new StringBuilder();
        while (ring.TryPeek(out var data, out var seq))
        {
            sb.Append(Text(data));
            Assert.True(ring.RemoveOldest(seq));
        }
        return sb.ToString();
    }

    private static DetachOutputRing Fill(bool lineProtocol, long maxBytes, params string[] chunks)
    {
        var ring = new DetachOutputRing(maxBytes, slotCapacity: 64, lineProtocol);
        foreach (var c in chunks) ring.Append(Raw(c));
        return ring;
    }

    /// <summary>
    /// Eviction is per chunk and a chunk ends wherever a read did, so the oldest retained chunk
    /// could begin in the middle of a JSON line — and the replay opened with a line no parser
    /// could read.
    /// </summary>
    [Fact]
    public void LineProtocol_EvictionMidLine_DropsTheRestOfTheCutLine()
    {
        // 12 + 12 fit a 30-byte budget; the 8-byte third chunk evicts the first, which ends mid-line.
        var ring = Fill(lineProtocol: true, 30,
            "{\"n\":1}\n{\"n\"", ":2}\n{\"n\":3}\n", "{\"n\":4}\n");

        Assert.Equal(16, ring.BufferedBytes);
        Assert.Equal(16, ring.DroppedBytes); // the evicted chunk and the tail of line 2
        Assert.Equal("{\"n\":3}\n{\"n\":4}\n", Drain(ring));
    }

    [Fact]
    public void LineProtocol_TrimmedHead_KeepsItsSequence()
    {
        var ring = Fill(lineProtocol: true, 30,
            "{\"n\":1}\n{\"n\"", ":2}\n{\"n\":3}\n", "{\"n\":4}\n");

        // A delivery watermark naming chunk 1 must still mean "through chunk 1".
        Assert.True(ring.TryPeek(out var head, out var headSeq));
        Assert.Equal(1, headSeq);
        Assert.Equal("{\"n\":3}\n", Text(head));
        Assert.True(ring.TryPeekAfter(1, out var next, out var nextSeq));
        Assert.Equal(2, nextSeq);
        Assert.Equal("{\"n\":4}\n", Text(next));
    }

    /// <summary>A trimmed head is still contiguous with what follows, so a run replays from it.</summary>
    [Fact]
    public void LineProtocol_ReplayFromTheTop_IsTheWholeRetainedStream()
    {
        var ring = Fill(lineProtocol: true, 30,
            "{\"n\":1}\n{\"n\"", ":2}\n{\"n\":3}\n", "{\"n\":4}\n");

        Assert.True(ring.TryPeekRun(-1, DetachOutputRing.PageSize, out var run, out var lastSeq));
        Assert.Equal("{\"n\":3}\n{\"n\":4}\n", Text(run));
        Assert.Equal(2, lastSeq);
        Assert.False(ring.TryPeekRun(lastSeq, DetachOutputRing.PageSize, out _, out _));
        Assert.Equal(2, ring.Count); // watermark reads keep everything
    }

    [Fact]
    public void LineProtocol_EvictionOnALineBoundary_DropsNothingMore()
    {
        var ring = Fill(lineProtocol: true, 18, "{\"n\":1}\r\n", "{\"n\":2}\r\n", "{\"n\":3}\r\n");

        Assert.Equal("{\"n\":2}\r\n{\"n\":3}\r\n", Drain(ring));
    }

    [Fact]
    public void LineProtocol_ALineLongerThanTheRing_IsDroppedWhole_AndTheNextLineSurvives()
    {
        // No newline anywhere in what survives the first eviction: all of it is the cut line.
        var ring = Fill(lineProtocol: true, 16, "{\"long\":\"aaaa", "bbbbbbbb", "cccccccc");
        Assert.True(ring.IsEmpty);

        foreach (var c in new[] { "dd\"}\n{\"n\"", ":5}\n" })
            ring.Append(Raw(c));

        Assert.Equal("{\"n\":5}\n", Drain(ring));
    }

    /// <summary>A terminal's ring has no lines to respect and must behave exactly as before.</summary>
    [Fact]
    public void ScreenRing_EvictionMidLine_IsLeftAlone()
    {
        var ring = Fill(lineProtocol: false, 30,
            "{\"n\":1}\n{\"n\"", ":2}\n{\"n\":3}\n", "{\"n\":4}\n");

        Assert.Equal(12, ring.DroppedBytes);
        Assert.Equal(":2}\n{\"n\":3}\n{\"n\":4}\n", Drain(ring));
    }

    /// <summary>The span forms agree with the base64 forms the transcript file still uses.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("abc\n")]
    [InlineData("\n")]
    [InlineData("ab\ncd")]
    public void LineChunks_RawAndBase64_Agree(string text)
    {
        var raw = Raw(text);
        Assert.Equal(LineChunks.EndsWithNewline(Convert.ToBase64String(raw)), LineChunks.EndsWithNewline(raw));
    }

    [Fact]
    public void Constructor_RejectsNonPositiveCaps()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DetachOutputRing(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DetachOutputRing(10, 0));
    }
}
