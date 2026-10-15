using System.Reflection;
using BeagleTerm.Store;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// A <see cref="SessionStore"/> must not put its native handle in Microsoft.Data.Sqlite's
/// process-wide pool. <c>SqliteConnectionFactory.GetConnection</c> activates a pooled connection in
/// two steps (<c>_active = true</c>, then <c>_outerConnection.SetTarget(owner)</c>); a concurrent
/// <c>SqliteConnectionPool.Clear()</c> — any <c>SqliteConnection.ClearAllPools()</c> in the
/// process — that lands between them reads it as <c>Leaked</c> (active, no live owner), "returns"
/// it and disposes its <c>sqlite3</c> handle. <c>Open()</c> has already succeeded, so the store's
/// first PRAGMA throws <c>ObjectDisposedException: 'SQLitePCL.sqlite3'</c>. That is how
/// <c>AttachmentTests</c> failed once in the fast gate, while eleven call sites in the suite ran
/// <c>ClearAllPools()</c> in parallel with it (hygiene rule R6 now forbids that); a loop of 240 store opens against a ClearAllPools
/// thread reproduced the identical stack. The store holds one connection for its whole life, so
/// pooling bought it nothing.
/// </summary>
public sealed class SessionStorePoolingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"beagle-pooling-{Guid.NewGuid():N}");

    public SessionStorePoolingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void TheStoresConnection_IsNotPooled()
    {
        using var store = new SessionStore(Path.Combine(_dir, "unpooled.db"));

        var connection = (SqliteConnection)typeof(SessionStore)
            .GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(store)!;

        Assert.False(new SqliteConnectionStringBuilder(connection.ConnectionString).Pooling);
    }

    [Fact]
    public void Dispose_ReleasesTheFile_WithoutAnyPoolClearing()
    {
        var path = Path.Combine(_dir, "released.db");
        using (var store = new SessionStore(path))
            store.SetUiPreference("k", "v");

        // Windows refuses to delete an open SQLite file: a handle parked in a pool would fail this.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }
}
