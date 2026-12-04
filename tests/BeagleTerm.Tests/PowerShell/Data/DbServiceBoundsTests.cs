using Xunit;
using BeagleTerm.PowerShell.Data;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell.Data;

/// <summary>
/// Query timeout and buffered-result caps.
/// </summary>
[Trait("Category", "Data")]
public class DbServiceBoundsTests
{
    private static readonly TimeSpan TestBound = TestTimeouts.Hang;

    private const string EndlessRows =
        "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT x FROM c";

    // A write that never ends AND never grows: the CTE runs forever but the filter (not a
    // constant, so the planner cannot drop the loop) passes no row, so nothing is inserted.
    // `INSERT INTO n {EndlessRows}` used to stand here and filled an in-memory table instead —
    // which counts against SQLite's heap, and that heap is process-wide: every DbRpcHandler
    // connect in the same test host sets sqlite3_hard_heap_limit64 (128 MB then; RAM-scaled now) and never lifts
    // it. Under the full gate the insert reached that limit in under a second and failed with
    // "out of memory" before its 1s deadline could fire; alone, nothing had set the limit.
    private const string EndlessWriteOfNothing =
        "INSERT INTO n WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT x FROM c WHERE x < 0";

    private static async Task<DbService> OpenAsync(DbService sut)
    {
        await sut.CreateConnectionAsync("t", new DbConnectionConfig
        {
            Provider = DbProvider.SQLite,
            ConnectionString = "Data Source=:memory:",
        });
        return sut;
    }

    [Fact]
    public async Task Query_ExceedingTimeout_ReturnsTimeoutError()
    {
        using var sut = new DbService { MaxResultRows = int.MaxValue, MaxResultBytes = long.MaxValue };
        await OpenAsync(sut);

        var result = await sut.ExecuteQueryAsync("t", EndlessRows, null, default, timeoutSeconds: 1)
            .WaitAsync(TestBound);

        Assert.NotNull(result.Error);
        Assert.Contains("timed out", result.Error);
    }

    [Fact]
    public async Task Query_CallerCancellation_StillPropagates()
    {
        using var sut = new DbService { MaxResultRows = int.MaxValue, MaxResultBytes = long.MaxValue };
        await OpenAsync(sut);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.ExecuteQueryAsync("t", EndlessRows, null, cts.Token, timeoutSeconds: 0).WaitAsync(TestBound));
    }

    [Fact]
    public async Task Query_OverRowCap_IsTruncatedAndReported()
    {
        using var sut = new DbService { MaxResultRows = 100 };
        await OpenAsync(sut);

        var result = await sut.ExecuteQueryAsync("t", EndlessRows).WaitAsync(TestBound);

        Assert.Null(result.Error);
        Assert.True(result.Truncated);
        Assert.Equal(100, result.RowCount);
        Assert.Equal(100, result.Rows.Count);
        Assert.Contains("100", result.TruncationReason);
    }

    [Fact]
    public async Task Query_OverByteCap_IsTruncatedAndReported()
    {
        using var sut = new DbService { MaxResultBytes = 10_000 };
        await OpenAsync(sut);

        var result = await sut.ExecuteQueryAsync("t",
            "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c LIMIT 1000) SELECT hex(zeroblob(500)) AS s FROM c")
            .WaitAsync(TestBound);

        Assert.Null(result.Error);
        Assert.True(result.Truncated);
        Assert.InRange(result.RowCount, 1, 999);
    }

    [Fact]
    public async Task Query_FirstRowAloneOverByteCap_IsRefusedAndReported()
    {
        using var sut = new DbService { MaxResultBytes = 10_000 };
        await OpenAsync(sut);

        var result = await sut.ExecuteQueryAsync("t", "SELECT zeroblob(50000) AS b").WaitAsync(TestBound);

        Assert.Null(result.Error);
        Assert.True(result.Truncated);
        Assert.Empty(result.Rows);
        Assert.Contains("first row", result.TruncationReason);
    }

    [Fact]
    public async Task Query_OversizedValueInLaterRow_KeepsTheRowsBeforeIt()
    {
        using var sut = new DbService { MaxResultBytes = 10_000 };
        await OpenAsync(sut);

        var result = await sut.ExecuteQueryAsync("t",
            "SELECT 'small' AS v UNION ALL SELECT hex(zeroblob(50000))").WaitAsync(TestBound);

        Assert.True(result.Truncated);
        Assert.Equal("small", Assert.Single(result.Rows)["v"]);
    }

    [Fact]
    public async Task Query_SingleStatementThatYieldsNoRow_StillTimesOut()
    {
        using var sut = new DbService { MaxResultRows = int.MaxValue, MaxResultBytes = long.MaxValue };
        await OpenAsync(sut);

        // One step that never returns a row: nothing but an interrupt can end it.
        var result = await sut.ExecuteQueryAsync("t", $"SELECT count(*) FROM ({EndlessRows})", null, default, timeoutSeconds: 1)
            .WaitAsync(TestBound);

        Assert.Contains("timed out", result.Error);
    }

    [Fact]
    public async Task NonQuery_ExceedingTimeout_ReturnsTimeoutError()
    {
        using var sut = new DbService();
        await OpenAsync(sut);
        await sut.ExecuteNonQueryAsync("t", "CREATE TABLE n (x INTEGER)").WaitAsync(TestBound);

        var result = await sut.ExecuteNonQueryAsync("t", EndlessWriteOfNothing, null, default, timeoutSeconds: 1)
            .WaitAsync(TestBound);

        Assert.True(result.IsNonQuery);
        Assert.Contains("timed out", result.Error);
        // Nothing but the deadline can end that statement, and the deadline cannot fire early.
        Assert.True(result.ExecutionTime >= TimeSpan.FromMilliseconds(950), $"ended after {result.ExecutionTime}");
        // The connection is usable afterwards: the interrupt ended one statement, not the session.
        var after = await sut.ExecuteQueryAsync("t", "SELECT 1 AS a").WaitAsync(TestBound);
        Assert.Null(after.Error);
    }

    [Fact]
    public async Task NonQuery_CallerCancellation_StillPropagates()
    {
        using var sut = new DbService();
        await OpenAsync(sut);
        await sut.ExecuteNonQueryAsync("t", "CREATE TABLE n (x INTEGER)").WaitAsync(TestBound);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.ExecuteNonQueryAsync("t", EndlessWriteOfNothing, null, cts.Token, timeoutSeconds: 0)
                .WaitAsync(TestBound));
    }

    [Fact]
    public async Task Query_WithinCaps_IsNotTruncated()
    {
        using var sut = new DbService();
        await OpenAsync(sut);

        var result = await sut.ExecuteQueryAsync("t", "SELECT 1 AS a UNION ALL SELECT 2").WaitAsync(TestBound);

        Assert.Null(result.Error);
        Assert.False(result.Truncated);
        Assert.Equal(2, result.RowCount);
    }
}
