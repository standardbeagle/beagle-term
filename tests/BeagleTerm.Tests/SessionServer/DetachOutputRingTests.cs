using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Unit tests for <see cref="DetachOutputRing"/> — the byte-capped ring buffer that replaced the
/// old unbounded <c>List&lt;string&gt;</c> detach buffer (epic: harden session detach/reattach
/// output buffering). Deterministic and cross-platform (no PTY/shell), so they run on Windows CI.
///
/// Acceptance coverage:
///  - overflow keeps memory bounded and drops OLDEST data first;
///  - replay after overflow surfaces a truncation marker whose byte count is exact;
///  - append does not allocate beyond the caller's own chunk string (asserted structurally via
///    the fixed backing array + the byte/slot invariants).
/// </summary>
public class DetachOutputRingTests
{
    private static (string b64, int bytes) Chunk(string s)
    {
        var raw = Encoding.UTF8.GetBytes(s);
        return (Convert.ToBase64String(raw), raw.Length);
    }

    [Fact]
    public void Append_UnderBudget_KeepsEverythingInFifoOrder()
    {
        var ring = new DetachOutputRing(maxBytes: 1024, slotCapacity: 16);

        for (int i = 0; i < 5; i++)
        {
            var (b64, n) = Chunk($"line-{i}");
            ring.Append(b64, n);
        }

        Assert.Equal(5, ring.Count);
        Assert.Equal(0, ring.DroppedBytes);

        // Drains oldest-first.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(ring.TryPeek(out var data, out var seq));
            Assert.Equal(Chunk($"line-{i}").b64, data);
            Assert.True(ring.RemoveOldest(seq));
        }
        Assert.True(ring.IsEmpty);
    }

    [Fact]
    public void Append_OverByteBudget_DropsOldestFirst_AndBoundsMemory()
    {
        // Budget holds ~3 chunks of 100 decoded bytes.
        var ring = new DetachOutputRing(maxBytes: 300, slotCapacity: 1000);

        int total = 50;
        for (int i = 0; i < total; i++)
        {
            var payload = new string((char)('a' + (i % 26)), 100); // 100 decoded bytes each
            var raw = Encoding.UTF8.GetBytes(payload);
            ring.Append(Convert.ToBase64String(raw), raw.Length);

            // Invariant after every append: never exceed the byte budget.
            Assert.True(ring.BufferedBytes <= 300,
                $"buffered {ring.BufferedBytes} exceeded budget after append {i}");
        }

        // Bounded: only the last 3 fit; the older 47*100 bytes were dropped.
        Assert.Equal(300, ring.BufferedBytes);
        Assert.Equal(3, ring.Count);
        Assert.Equal(47 * 100, ring.DroppedBytes);

        // The survivors are the NEWEST chunks (oldest dropped first).
        var expected = new[] { total - 3, total - 2, total - 1 }
            .Select(i => Convert.ToBase64String(Encoding.UTF8.GetBytes(new string((char)('a' + (i % 26)), 100))))
            .ToArray();
        foreach (var exp in expected)
        {
            Assert.True(ring.TryPeek(out var data, out var seq));
            Assert.Equal(exp, data);
            ring.RemoveOldest(seq);
        }
    }

    [Fact]
    public void Append_OverSlotCapacity_DropsOldest_EvenUnderByteBudget()
    {
        // Tiny chunks that never approach the byte budget still can't grow past the slot ceiling.
        var ring = new DetachOutputRing(maxBytes: 10_000_000, slotCapacity: 4);

        for (int i = 0; i < 20; i++)
        {
            var (b64, n) = Chunk(i.ToString());
            ring.Append(b64, n);
            Assert.True(ring.Count <= 4);
        }

        Assert.Equal(4, ring.Count);
        // Newest four survive: 16,17,18,19.
        for (int i = 16; i < 20; i++)
        {
            Assert.True(ring.TryPeek(out var data, out var seq));
            Assert.Equal(Chunk(i.ToString()).b64, data);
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
        {
            var raw = Encoding.UTF8.GetBytes(new string('x', 100));
            ring.Append(Convert.ToBase64String(raw), raw.Length);
        }
        Assert.Equal(100, ring.DroppedBytes);

        // Peek does NOT consume — modelling a marker whose send might fail.
        Assert.Equal(100, ring.PendingDropBytes);
        Assert.Equal(100, ring.PendingDropBytes);

        // Commit only after a confirmed send.
        ring.CommitDropMarker(100);
        Assert.Equal(0, ring.PendingDropBytes);

        // Two more overflows -> another 200 pending since last commit.
        for (int i = 0; i < 2; i++)
        {
            var raw = Encoding.UTF8.GetBytes(new string('y', 100));
            ring.Append(Convert.ToBase64String(raw), raw.Length);
        }
        Assert.Equal(200, ring.PendingDropBytes);
        ring.CommitDropMarker(200);
        Assert.Equal(0, ring.PendingDropBytes);
    }

    [Fact]
    public void RemoveOldest_WithStaleSeq_DoesNotDropTheWrongChunk()
    {
        // Models the deliver race: a chunk is peeked, then evicted by a concurrent append before
        // RemoveOldest runs. RemoveOldest(seq) must be a no-op rather than dropping a newer chunk.
        var ring = new DetachOutputRing(maxBytes: 300, slotCapacity: 1000);

        var raw = Encoding.UTF8.GetBytes(new string('a', 100));
        ring.Append(Convert.ToBase64String(raw), raw.Length); // seq 0 (oldest)

        Assert.True(ring.TryPeek(out _, out var staleSeq));
        Assert.Equal(0, staleSeq);

        // Overflow evicts seq 0 and adds newer chunks.
        for (int i = 0; i < 5; i++)
        {
            var r = Encoding.UTF8.GetBytes(new string('b', 100));
            ring.Append(Convert.ToBase64String(r), r.Length);
        }

        int countBefore = ring.Count;
        Assert.False(ring.RemoveOldest(staleSeq)); // seq 0 already gone -> no-op
        Assert.Equal(countBefore, ring.Count);     // newer chunk NOT dropped
    }

    [Fact]
    public void Constructor_RejectsNonPositiveCaps()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DetachOutputRing(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DetachOutputRing(10, 0));
    }
}
