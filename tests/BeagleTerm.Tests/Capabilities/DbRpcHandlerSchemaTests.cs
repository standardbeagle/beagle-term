using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Data.Sqlite;

using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class DbRpcHandlerSchemaTests : IDisposable
{
    private readonly TestTempDir _directoryTmp = TestTempDir.Create("schema");
    private string _directory => _directoryTmp.Path;

    [Fact]
    public async Task Schema_ReturnsTablesViewsAndColumnsInStableOrder()
    {
        var path = CreateDatabase("""
            CREATE TABLE zeta(optional TEXT DEFAULT 'x', second INTEGER DEFAULT (40 + 2), first TEXT, PRIMARY KEY(first, second));
            CREATE TABLE alpha(id INTEGER PRIMARY KEY NOT NULL);
            CREATE VIEW middle AS SELECT second AS viewed FROM zeta;
            """);
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var first = await Schema(handler, client, output, id);
        var second = await Schema(handler, client, output, id);

        Assert.Equal(first.GetRawText(), second.GetRawText());
        var tables = first.GetProperty("result").GetProperty("tables");
        Assert.Equal(["alpha", "middle", "zeta"], tables.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        var zeta = tables[2].GetProperty("columns");
        Assert.Equal(["optional", "second", "first"], zeta.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.True(zeta[0].GetProperty("nullable").GetBoolean());
        Assert.True(zeta[1].GetProperty("primaryKey").GetBoolean());
        Assert.True(zeta[2].GetProperty("primaryKey").GetBoolean());
        Assert.Equal("TEXT", zeta[0].GetProperty("declaredType").GetString());
        Assert.Equal("'x'", zeta[0].GetProperty("defaultValue").GetString());
        Assert.Equal("40 + 2", zeta[1].GetProperty("defaultValue").GetString());
        Assert.Equal(JsonValueKind.Null, zeta[2].GetProperty("defaultValue").ValueKind);
    }

    [Fact]
    public async Task Schema_HandlesEmptyDatabaseAndQuotedIdentifiers()
    {
        var empty = CreateDatabase("");
        var unusual = CreateDatabase("CREATE TABLE \"odd ' table\"(\"a \"\"quoted\"\" column\" TEXT);");
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var emptyId = await Connect(handler, client, output, empty);
        Assert.Empty((await Schema(handler, client, output, emptyId)).GetProperty("result").GetProperty("tables").EnumerateArray());
        var unusualId = await Connect(handler, client, output, unusual);
        var table = Assert.Single((await Schema(handler, client, output, unusualId)).GetProperty("result").GetProperty("tables").EnumerateArray());
        Assert.Equal("odd ' table", table.GetProperty("name").GetString());
        Assert.Equal("a \"quoted\" column", table.GetProperty("columns")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Schema_ExcludesInternalObjectsAndBoundsObjectResults()
    {
        var statements = string.Join(';', Enumerable.Range(0, DbContractLimits.MaxSchemaObjects + 1).Select(i => $"CREATE TABLE t{i:D4}(id)"));
        var path = CreateDatabase(statements);
        // 1001 tables, each described by its own PRAGMA: a full parallel run on the Windows runner
        // took that past the production 2s deadline, and the timeout's error replaced the bounded
        // result this test asserts. The deadline is not its subject (it has its own tests).
        using var handler = new DbRpcHandler(queryTimeout: DbRpcHandlerReviewTests.SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var result = Result(await Schema(handler, client, output, id));
        Assert.Equal(DbContractLimits.MaxSchemaObjects, result.GetProperty("tables").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain(result.GetProperty("tables").EnumerateArray(), t => t.GetProperty("name").GetString()!.StartsWith("sqlite_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Schema_ReturnsOpaqueErrorForUnknownAndCrossClientHandles()
    {
        var path = CreateDatabase("");
        using var handler = new DbRpcHandler();
        await using var owner = CreateClient(out var ownerOutput);
        await using var other = CreateClient(out var otherOutput);
        var id = await Connect(handler, owner, ownerOutput, path);
        var cross = await Schema(handler, other, otherOutput, id);
        var unknown = await Schema(handler, other, otherOutput, "unknown");
        Assert.Equal(cross.GetProperty("error").GetRawText(), unknown.GetProperty("error").GetRawText());
        Assert.DoesNotContain(id, cross.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_ListsAWideTableTruncatedInsteadOfFailingTheWholeSchema()
    {
        // One table past MaxColumns used to fail the entire schema, hiding every other table.
        var columns = string.Join(',', Enumerable.Range(0, DbContractLimits.MaxColumns + 1).Select(i => $"c{i}"));
        var path = CreateDatabase($"CREATE TABLE wide({columns}); CREATE TABLE narrow(id INTEGER)");
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);
        var response = await Schema(handler, client, output, id);

        var tables = response.GetProperty("result").GetProperty("tables");
        Assert.Equal(["narrow", "wide"], tables.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.False(tables[0].TryGetProperty("columnsTruncated", out _));
        Assert.True(tables[1].GetProperty("columnsTruncated").GetBoolean());
        Assert.Equal(DbContractLimits.MaxColumns, tables[1].GetProperty("columns").GetArrayLength());
        Assert.Equal("c0", tables[1].GetProperty("columns")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Schema_StaysWithinTheSerializedReplyBudgetAndSaysSo()
    {
        // 1000 tables x 256 columns whose declared types are long: the schema is several times
        // the budget once serialized, so it must stop early and say truncated.
        var type = new string('T', 200);
        var columns = string.Join(',', Enumerable.Range(0, DbContractLimits.MaxColumns).Select(i => $"c{i} {type}"));
        var sql = string.Join(';', Enumerable.Range(0, 200).Select(i => $"CREATE TABLE t{i:D4}({columns})"));
        var path = CreateDatabase(sql);
        // A size-budget test: the deadline is not its subject, so a loaded run must not turn the
        // truncation it asserts into a timeout (DbRpcHandlerReviewTests.SizeBudgetDeadline).
        using var handler = new DbRpcHandler(queryTimeout: DbRpcHandlerReviewTests.SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Schema(handler, client, output, id);

        Assert.True(Result(response).GetProperty("truncated").GetBoolean());
        Assert.InRange(response.GetProperty("result").GetProperty("tables").GetArrayLength(), 1, 199);
        Assert.True(output.Length <= DbContractLimits.MaxResultBytes,
            $"schema reply was {output.Length} bytes against a {DbContractLimits.MaxResultBytes} budget");
    }

    [Fact]
    public async Task Schema_ListsAViewSQLiteCannotDescribeWithoutFailingTheRest()
    {
        var path = CreateDatabase("CREATE TABLE gone(id INTEGER); CREATE VIEW broken AS SELECT id FROM gone; " +
            "CREATE TABLE kept(id INTEGER); DROP TABLE gone");
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var tables = (await Schema(handler, client, output, id)).GetProperty("result").GetProperty("tables");

        Assert.Equal(["broken", "kept"], tables.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal(0, tables[0].GetProperty("columns").GetArrayLength());
        Assert.Equal(1, tables[1].GetProperty("columns").GetArrayLength());
    }

    public void Dispose() => _directoryTmp.Dispose();

    /// <summary>The reply's result, or a failure that names the error the handler sent instead.</summary>
    private static JsonElement Result(JsonElement response)
    {
        Assert.False(response.TryGetProperty("error", out var error), $"schema failed: {error}");
        return response.GetProperty("result");
    }

    private string CreateDatabase(string sql)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        if (sql.Length > 0)
        {
            // One explicit transaction for the whole batch: SQLite otherwise commits (and fsyncs)
            // per statement, which dominates the bound-checking fixtures that create MaxSchemaObjects
            // tables. Same resulting schema, a fraction of the wall time.
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        return path;
    }

    private static ServerClient CreateClient(out MemoryStream output)
    {
        output = new MemoryStream();
        return new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
    }

    private static async Task<string> Connect(DbRpcHandler handler, ServerClient client, MemoryStream output, string path) =>
        (await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path }))
        .GetProperty("result").GetProperty("connectionId").GetString()!;

    private static Task<JsonElement> Schema(DbRpcHandler handler, ServerClient client, MemoryStream output, string connectionId) =>
        Dispatch(handler, client, output, DbCapabilityMethods.Schema, new { connectionId });

    private static async Task<JsonElement> Dispatch(DbRpcHandler handler, ServerClient client, MemoryStream output, string method, object parameters)
    {
        output.SetLength(0);
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{JsonSerializer.Serialize(parameters)}}}";
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
