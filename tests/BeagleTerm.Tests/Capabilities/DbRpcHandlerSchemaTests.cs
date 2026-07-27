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
    private readonly string _directory = Directory.CreateTempSubdirectory("beagle-schema-").FullName;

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
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var result = (await Schema(handler, client, output, id)).GetProperty("result");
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
    public async Task Schema_RejectsObjectsExceedingColumnBound()
    {
        var columns = string.Join(',', Enumerable.Range(0, DbContractLimits.MaxColumns + 1).Select(i => $"c{i}"));
        var path = CreateDatabase($"CREATE TABLE wide({columns})");
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);
        var response = await Schema(handler, client, output, id);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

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
