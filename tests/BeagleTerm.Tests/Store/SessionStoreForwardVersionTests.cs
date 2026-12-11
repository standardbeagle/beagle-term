using BeagleTerm.Store;
using Microsoft.Data.Sqlite;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private void StampSchemaVersion(int version)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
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
    public void TheMessage_ParsesBackToItsVersions()
    {
        // A remote daemon's startup log carries this message across SSH/wsl.exe; the GUI reads the
        // versions back with TryParse to say "update this app". Rewording the message without the
        // pattern would silently return the generic "did not start" — this pins them together.
        var ex = new SessionStoreSchemaTooNewException(storedVersion: 13, supportedVersion: 11);
        var log = "daemon starting pid=1\nUnhandled exception. " + ex.GetType().FullName + ": " + ex.Message;

        Assert.True(SessionStoreSchemaTooNewException.TryParse(log, out var stored, out var supported));
        Assert.Equal(13, stored);
        Assert.Equal(11, supported);

        Assert.False(SessionStoreSchemaTooNewException.TryParse("Socket did not appear within 10s", out _, out _));
        Assert.False(SessionStoreSchemaTooNewException.TryParse(null, out _, out _));
    }

    [Fact]
    public void OpeningANewerSchema_DoesNotLeaveTheFileLocked()
    {
        using (new SessionStore(_dbPath)) { }
        StampSchemaVersion(SessionStore.LatestSchemaVersion + 1);

        Assert.Throws<SessionStoreSchemaTooNewException>(() => new SessionStore(_dbPath));

        // The failed open must have released its connection: the file is deletable (Windows
        // refuses to delete an open SQLite file, so this is the observable half of Dispose). Every
        // connection here is unpooled, so no pool clearing stands between the failure and the file.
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

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Two processes starting together after an upgrade. Both read the old schema version; one
    /// migrates while the other waits for the write lock. The waiter must then see the committed
    /// version and skip — it used to run the same migration again and fail to start.
    ///
    /// <para>The "other process" is a second connection that holds the write lock with the newest
    /// migration's version row deleted-then-reinserted but not yet committed: a store opened now
    /// reads the older version, and blocks where a real loser would. If the open has not got that
    /// far when the commit lands it simply reads the current version, so the pause below can make
    /// this test vacuous but never make it fail.</para>
    /// </summary>
    [Fact]
    public async Task AMigrationCommittedByAnotherProcessWhileThisOneWaits_IsSkippedNotRepeated()
    {
        using (new SessionStore(_dbPath)) { }
        var latest = SessionStore.LatestSchemaVersion;

        using var other = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        other.Open();
        Exec(other, $"DELETE FROM schema_version WHERE version = {latest}");
        Exec(other, "BEGIN IMMEDIATE");
        Exec(other, $"INSERT INTO schema_version (version, applied_at) VALUES ({latest}, '{DateTime.UtcNow:o}')");

        var opening = Task.Run(() =>
        {
            using var store = new SessionStore(_dbPath);
            return store.GetSchemaVersion();
        });
        await Task.Delay(TimeSpan.FromMilliseconds(750));
        Exec(other, "COMMIT");

        Assert.Equal(latest, await opening.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>
    /// <see cref="SessionStore.InTransaction"/> is what makes the layout persist — a statement per
    /// desktop, per process and per removal — land whole or not at all.
    /// </summary>
    [Fact]
    public void InTransaction_AThrowPartway_LeavesNothingWritten_AndACleanRunCommitsAll()
    {
        using var store = new SessionStore(_dbPath);
        static Desktop NewDesktop(string id) => new()
        {
            Id = id,
            Name = id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        Assert.Throws<InvalidOperationException>(() => store.InTransaction(() =>
        {
            store.UpsertDesktop(NewDesktop("half"));
            throw new InvalidOperationException("partway");
        }));
        Assert.Null(store.GetDesktop("half"));

        store.InTransaction(() =>
        {
            store.UpsertDesktop(NewDesktop("a"));
            store.UpsertDesktop(NewDesktop("b"));
        });
        Assert.NotNull(store.GetDesktop("a"));
        Assert.NotNull(store.GetDesktop("b"));
    }
}
