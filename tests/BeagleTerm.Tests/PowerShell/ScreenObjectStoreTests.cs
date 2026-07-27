using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Bound on the <c>$__Screen</c> object store.
///
/// Widget-bearing objects were accumulated in a dictionary cleared only by the <c>clear</c>
/// command, so a session that never cleared retained every widget object it ever rendered. Worse,
/// the whole dictionary is copied into the <c>$__Screen</c> runspace variable after EVERY command,
/// so the per-command cost grew linearly with the number of objects the session had produced —
/// a leak that also degrades throughput the longer the session runs.
///
/// Acceptance coverage: insertion-ordered eviction at the cap, re-adding a known id refreshes in
/// place without disturbing order, and clear resets both the map and the order.
/// </summary>
public class ScreenObjectStoreTests
{
    private static ObjectData Widget(string id) => new()
    {
        Id = id,
        TypeName = "Test",
        DisplayName = id,
        Kind = ObjectKind.Generic,
        Widget = "CodeGrid"
    };

    [Fact]
    public void Add_BeyondCap_EvictsOldestFirst()
    {
        var store = new ScreenObjectStore(capacity: 3);

        store.Add(Widget("a"));
        store.Add(Widget("b"));
        store.Add(Widget("c"));
        store.Add(Widget("d"));

        var snapshot = store.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.False(snapshot.ContainsKey("a"));
        Assert.True(snapshot.ContainsKey("b"));
        Assert.True(snapshot.ContainsKey("c"));
        Assert.True(snapshot.ContainsKey("d"));
    }

    [Fact]
    public void Add_ExistingId_RefreshesInPlace_WithoutGrowingOrDuplicating()
    {
        var store = new ScreenObjectStore(capacity: 3);

        store.Add(Widget("a"));
        store.Add(Widget("b"));
        store.Add(Widget("a")); // same id again

        Assert.Equal(2, store.Count);

        // 'a' held one slot, not two: adding two more evicts 'a' then 'b', never a phantom entry.
        store.Add(Widget("c"));
        store.Add(Widget("d"));

        var snapshot = store.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.False(snapshot.ContainsKey("a"));
        Assert.True(snapshot.ContainsKey("b"));
    }

    [Fact]
    public void Clear_ResetsMapAndOrder()
    {
        var store = new ScreenObjectStore(capacity: 3);
        store.Add(Widget("a"));
        store.Add(Widget("b"));

        store.Clear();
        Assert.Equal(0, store.Count);
        Assert.Empty(store.Snapshot());

        // Order state was reset too — the cap still applies cleanly afterwards.
        store.Add(Widget("c"));
        store.Add(Widget("d"));
        store.Add(Widget("e"));
        store.Add(Widget("f"));

        var snapshot = store.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.False(snapshot.ContainsKey("c"));
    }

    [Fact]
    public void Snapshot_IsAnIndependentCopy()
    {
        var store = new ScreenObjectStore(capacity: 3);
        store.Add(Widget("a"));

        var snapshot = store.Snapshot();
        store.Add(Widget("b"));

        Assert.Single(snapshot);
    }
}
