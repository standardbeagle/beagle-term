using BeagleTerm.Store;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// An older binary opening a database a newer build has migrated must refuse clearly, not
/// proceed and die later with "no such table" from whichever query runs first. The dev tree and
/// an installed app share one <c>sessions.db</c> by default, so this is a routine situation,
/// not a corruption case.
/// </summary>
public sealed class SessionStoreForwardVersionTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"beagle-fwd-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private void StampSchemaVersion(int version)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO schema_version (version, applied_at) VALUES (@v, @t)";
        cmd.Parameters.AddWithValue("@v", version);
        cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void OpeningANewerSchema_ThrowsNamingBothVersions()
    {
        // Build a current-schema database, then pretend a newer build migrated it further.
        using (var current = new SessionStore(_dbPath))
            Assert.Equal(SessionStore.LatestSchemaVersion, current.GetSchemaVersion());

        var newer = SessionStore.LatestSchemaVersion + 3;
        StampSchemaVersion(newer);

        var ex = Assert.Throws<SessionStoreSchemaTooNewException>(() => new SessionStore(_dbPath));

        Assert.Equal(newer, ex.StoredVersion);
        Assert.Equal(SessionStore.LatestSchemaVersion, ex.SupportedVersion);
        Assert.Contains(newer.ToString(), ex.Message, StringComparison.Ordinal);
        Assert.Contains(SessionStore.LatestSchemaVersion.ToString(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OpeningANewerSchema_DoesNotLeaveTheFileLocked()
    {
        using (new SessionStore(_dbPath)) { }
        StampSchemaVersion(SessionStore.LatestSchemaVersion + 1);

        Assert.Throws<SessionStoreSchemaTooNewException>(() => new SessionStore(_dbPath));

        // The failed open must have released its connection: the file is deletable (Windows
        // refuses to delete an open SQLite file, so this is the observable half of Dispose).
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        Assert.False(File.Exists(_dbPath));
    }

    [Fact]
    public void OpeningTheCurrentSchema_IsNotRejected()
    {
        using (new SessionStore(_dbPath)) { }

        using var reopened = new SessionStore(_dbPath);

        Assert.Equal(SessionStore.LatestSchemaVersion, reopened.GetSchemaVersion());
    }
}
