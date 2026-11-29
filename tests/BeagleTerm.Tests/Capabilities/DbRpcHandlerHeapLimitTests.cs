using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Xunit;
using static BeagleTerm.Tests.Capabilities.DbRpcHandlerReviewTests;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// SQLite's heap limit is process-wide, and these tests drive it to its ceiling on purpose, so
/// any other SQLite user in the test host running beside them (a TempStore, another db.* test)
/// could see a spurious SQLITE_NOMEM. xunit runs a collection marked
/// <c>DisableParallelization</c> on its own.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqliteHeapLimitCollection
{
    public const string Name = "SqliteHeapLimit";
}

[Collection(SqliteHeapLimitCollection.Name)]
public sealed class DbRpcHandlerHeapLimitTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("beagle-db-heap-").FullName;

    [Fact]
    public async Task Connect_AppliesTheProcessWideSqliteHeapLimit()
    {
        using var handler = new DbRpcHandler(queryTimeout: DbRpcHandlerReviewTests.SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        await Connect(handler, client, output, CreateDatabase());

        var limit = raw.sqlite3_hard_heap_limit64(-1);
        Assert.InRange(limit, 1, DbRpcHandler.SqliteHeapLimitBytes);
        // The limit only bites if SQLite is tracking its allocations at all.
        Assert.True(raw.sqlite3_memory_used() > 0, "SQLite memory statistics are disabled; the heap limit is inert");
    }

    /// <summary>
    /// The review's trigger verbatim: 256 x zeroblob(16e6) asked SQLite for ~4 GiB for one row.
    /// Each value is now past the per-value limit, so it is refused before any is built.
    /// </summary>
    [Fact]
    public async Task Query_RefusesARowOf256SixteenMegabyteBlobs()
    {
        using var handler = new DbRpcHandler(queryTimeout: DbRpcHandlerReviewTests.SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, CreateDatabase());
        var before = GC.GetTotalMemory(forceFullCollection: true);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT " + Columns("zeroblob(16000000)") });

        AssertRefused(response, DbErrorMessages.ValueTooLarge);
        Assert.True(GC.GetTotalMemory(forceFullCollection: true) - before < 64L * 1024 * 1024);
        await AssertStillUsable(handler, client, output, id);
    }

    /// <summary>
    /// Each value UNDER the per-value limit, 256 of them together over the heap limit. zeroblob is
    /// lazy — its bytes are built when the cell is read — so this is the column-read path, where
    /// the serialized budget stops reading cells long before the heap fills (~50 cells).
    /// </summary>
    [Fact]
    public async Task Query_RefusesARowWhoseLazyValuesTogetherPassTheHeapLimit()
    {
        using var handler = new DbRpcHandler(queryTimeout: DbRpcHandlerReviewTests.SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, CreateDatabase());

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT " + Columns("zeroblob(1000000)") });

        AssertRefused(response, DbErrorMessages.RowTooLarge);
        Assert.True(raw.sqlite3_memory_used() < DbRpcHandler.SqliteHeapLimitBytes / 2,
            "SQLite kept the row's memory after refusing it");
        await AssertStillUsable(handler, client, output, id);
    }

    /// <summary>
    /// randomblob is built during the step itself, before any cell is read or measured, so the
    /// reply budget cannot help: 256 x 1 MB is asked of SQLite in one step. That is the largest
    /// row the per-value and column limits allow, and it stays under the heap ceiling — whose
    /// floor is sized for exactly this row — so the row is built, refused by the reply budget,
    /// and SQLite's own high-water mark never passes the ceiling.
    /// </summary>
    [Fact]
    public async Task Query_RefusesARowWhoseEagerValuesTogetherPassTheHeapLimit()
    {
        using var handler = new DbRpcHandler(queryTimeout: DbRpcHandlerReviewTests.SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, CreateDatabase());
        raw.sqlite3_memory_highwater(1);   // reset

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT " + Columns("randomblob(1000000)") });

        AssertRefused(response, DbErrorMessages.RowTooLarge);
        Assert.InRange(raw.sqlite3_memory_highwater(0), 0, DbRpcHandler.SqliteHeapLimitBytes);
        await AssertStillUsable(handler, client, output, id);
    }

    [Theory]
    [InlineData(0L, DbRpcHandler.MinSqliteHeapLimitBytes)]                  // unknown
    [InlineData(1L << 30, DbRpcHandler.MinSqliteHeapLimitBytes)]            // 1 GiB host: the floor
    [InlineData(4L << 30, 512L << 20)]                                       // 4 GiB: an eighth
    [InlineData(16L << 30, 2L << 30)]                                        // 16 GiB: an eighth
    [InlineData(64L << 30, DbRpcHandler.MaxSqliteHeapLimitBytes)]           // 64 GiB: the cap
    public void HeapLimit_IsAnEighthOfAvailableMemory_Clamped(long available, long expected) =>
        Assert.Equal(expected, DbRpcHandler.HeapLimitFor(available));

    [Fact]
    public void HeapLimitFloor_HoldsTheLargestRowTheOtherLimitsAllow()
    {
        long largestRow = (long)DbContractLimits.MaxColumns * DbContractLimits.MaxValueBytes;
        Assert.True(DbRpcHandler.MinSqliteHeapLimitBytes > largestRow);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private static string Columns(string expression) =>
        string.Join(", ", Enumerable.Range(0, DbContractLimits.MaxColumns).Select(i => $"{expression} AS c{i}"));

    private static void AssertRefused(System.Text.Json.JsonElement response, string message)
    {
        var error = response.GetProperty("error");
        Assert.Equal(BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Equal(message, error.GetProperty("message").GetString());
    }

    private static async Task AssertStillUsable(DbRpcHandler handler, BeagleTerm.SessionServer.ServerClient client,
        MemoryStream output, string id)
    {
        var after = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT 41 + 1" });
        Assert.Equal("42", after.GetProperty("result").GetProperty("rows")[0].GetProperty("values")[0]
            .GetProperty("integerValue").GetString());
    }

    private string CreateDatabase()
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE sample(id INTEGER PRIMARY KEY)";
        command.ExecuteNonQuery();
        return path;
    }
}
