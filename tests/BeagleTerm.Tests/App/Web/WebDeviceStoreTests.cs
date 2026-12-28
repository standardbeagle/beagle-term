using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The paired-devices table (migration 16): bounded at <see cref="SessionStore.MaxActiveWebDevices"/> active rows,
/// an idle device expires, a revoked row is deleted after its retention, and a revocation is a record, not a delete.
/// </summary>
public sealed class WebDeviceStoreTests : IDisposable
{
    private readonly SessionStore _store = TempStore.Create();
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _store.Dispose();

    private static WebDevice Device(string id, DateTime? seen = null) =>
        new(id, "Phone " + id, """{"crv":"P-256","kty":"EC","x":"a","y":"b"}""", "ABCD-EFGH", ["observe", "respond"], T0, seen ?? T0, null, null);

    [Fact]
    public void ADevice_RoundTrips_WithItsScopes()
    {
        Assert.True(_store.AddWebDevice(Device("d1")));
        var d = _store.GetWebDevice("d1");
        Assert.NotNull(d);
        Assert.Equal("Phone d1", d!.Label);
        Assert.Equal(["observe", "respond"], d.Scopes);
        Assert.Equal(T0, d.CreatedAt);
        Assert.True(d.IsActive);
        Assert.Null(_store.GetWebDevice("missing"));
    }

    [Fact]
    public void AddingPastTheCap_IsRefused_ButARevokedRowFreesASlot()
    {
        for (var i = 0; i < SessionStore.MaxActiveWebDevices; i++) Assert.True(_store.AddWebDevice(Device("d" + i)));
        Assert.False(_store.AddWebDevice(Device("extra")));
        Assert.True(_store.RevokeWebDevice("d0", T0));
        Assert.True(_store.AddWebDevice(Device("extra")));
    }

    [Fact]
    public void Revoke_KeepsTheRow_MarkedWithWhenAndWhy_AndIsNotRepeated()
    {
        _store.AddWebDevice(Device("d1"));
        Assert.True(_store.RevokeWebDevice("d1", T0.AddHours(1)));
        var d = _store.GetWebDevice("d1")!;
        Assert.False(d.IsActive);
        Assert.Equal(T0.AddHours(1), d.RevokedAt);
        Assert.Equal("revoked", d.RevokedReason);
        Assert.False(_store.RevokeWebDevice("d1", T0.AddHours(2)));
        Assert.False(_store.TouchWebDevice("d1", T0.AddHours(3)));
    }

    [Fact]
    public void Prune_ExpiresAnIdleDevice_AndDeletesOldRevocations_Only()
    {
        _store.AddWebDevice(Device("idle", seen: T0));
        _store.AddWebDevice(Device("fresh", seen: T0));
        _store.AddWebDevice(Device("gone"));
        _store.RevokeWebDevice("gone", T0);
        var now = T0 + SessionStore.WebDeviceIdleExpiry + TimeSpan.FromDays(1);
        Assert.True(_store.TouchWebDevice("fresh", now.AddDays(-1)));

        var (expired, deleted) = _store.PruneWebDevices(now);

        Assert.Equal(["idle"], expired);
        Assert.Equal(1, deleted);
        Assert.Equal("expired", _store.GetWebDevice("idle")!.RevokedReason);
        Assert.True(_store.GetWebDevice("fresh")!.IsActive);
        Assert.Null(_store.GetWebDevice("gone"));

        // The expired row goes too, once its own retention has passed: nothing stays forever.
        var (_, laterDeleted) = _store.PruneWebDevices(now + SessionStore.WebDeviceRevokedRetention + TimeSpan.FromDays(1));
        Assert.Equal(1, laterDeleted);
        Assert.Null(_store.GetWebDevice("idle"));
    }

    /// <summary>
    /// A scope a phone turns on for itself is added to the row as it is at that moment: whether the phone still may, and
    /// which other scopes it has, are not what they were when it asked.
    /// </summary>
    [Fact]
    public void AddingAScope_NeedsTheOther_KeepsTheRest_AndAddsItOnce()
    {
        _store.AddWebDevice(Device("d1"));
        _store.SetWebDeviceScopes("d1", ["observe", "respond"]);
        Assert.False(_store.AddWebDeviceScope("d1", "chats", ifItHas: "approve"));
        Assert.Equal(["observe", "respond"], _store.GetWebDevice("d1")!.Scopes);

        // Part of another scope's name is not that scope.
        _store.SetWebDeviceScopes("d1", ["observe", "approved"]);
        Assert.False(_store.AddWebDeviceScope("d1", "chats", ifItHas: "approve"));

        _store.SetWebDeviceScopes("d1", ["observe", "approve", "files"]);
        Assert.True(_store.AddWebDeviceScope("d1", "chats", ifItHas: "approve"));
        Assert.True(_store.AddWebDeviceScope("d1", "chats", ifItHas: "approve"));
        Assert.Equal(["observe", "approve", "files", "chats"], _store.GetWebDevice("d1")!.Scopes);

        _store.RevokeWebDevice("d1", T0);
        Assert.False(_store.AddWebDeviceScope("d1", "terminal", ifItHas: "approve"));
        Assert.False(_store.AddWebDeviceScope("missing", "chats", ifItHas: "approve"));
    }
}
