using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// The store is shared with other processes (the dev backend and an installed app use one
/// sessions.db by default), and it is called from message handlers. With no busy timeout of its
/// own the driver retried a locked write for its 30s default; the store now sets a short one.
/// </summary>
public sealed class SessionStoreBusyTimeoutTests
{
    [Fact]
    public void Store_WaitsAShortBoundedTimeOnALockedDatabase()
    {
        using var store = TempStore.Create();
        Assert.Equal(SessionStore.BusyTimeoutSeconds * 1000L, store.BusyTimeoutMilliseconds);
        Assert.InRange(SessionStore.BusyTimeoutSeconds, 1, 10);
    }
}
