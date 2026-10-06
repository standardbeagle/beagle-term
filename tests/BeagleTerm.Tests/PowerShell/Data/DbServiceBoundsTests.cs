using Xunit;
using BeagleTerm.PowerShell.Data;

namespace BeagleTerm.Tests.PowerShell.Data;

/// <summary>
/// Query timeout and buffered-result caps.
/// </summary>
[Trait("Category", "Data")]
public class DbServiceBoundsTests
{
    private static readonly TimeSpan TestBound = TimeSpan.FromSeconds(60);

    private const string EndlessRows =
        "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT x FROM c";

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
