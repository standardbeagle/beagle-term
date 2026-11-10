using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Timestamps are written with <c>ToString("o")</c> and must read back unchanged, Kind included.
/// The attachment reader parsed <c>created_at</c> with a plain <c>DateTime.Parse</c>, which uses the
/// current culture and turns a UTC value into local time; every other reader kept it UTC.
/// </summary>
public sealed class SessionStoreTimestampTests
{
    private static readonly DateTime Created = new(2026, 11, 10, 20, 15, 30, 123, DateTimeKind.Utc);

    [Fact]
    public void AttachmentCreatedAt_ReadsBackAsTheSameUtcInstant()
    {
        using var store = TempStore.Create();
        store.UpsertDesktop(new Desktop { Id = "d1", Name = "D", CreatedAt = Created, UpdatedAt = Created });
        store.UpsertDesktopAttachment(new DesktopAttachment
        {
            AttachmentId = "a1", DesktopId = "d1", Command = "htop", CreatedAt = Created,
        });

        var read = Assert.Single(store.GetDesktopAttachments("d1")).CreatedAt;

        Assert.Equal(DateTimeKind.Utc, read.Kind);
        Assert.Equal(Created, read);
    }

    [Fact]
    public void DesktopTimestamps_ReadBackAsTheSameUtcInstants()
    {
        using var store = TempStore.Create();
        store.UpsertDesktop(new Desktop
        {
            Id = "d1", Name = "D", CreatedAt = Created, UpdatedAt = Created, DetachedAt = Created,
        });

        var read = store.GetDesktop("d1")!;

        Assert.Equal(Created, read.CreatedAt);
        Assert.Equal(DateTimeKind.Utc, read.CreatedAt.Kind);
        Assert.Equal(Created, read.DetachedAt);
    }
}
