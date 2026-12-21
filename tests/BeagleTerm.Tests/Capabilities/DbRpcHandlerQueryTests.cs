using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Data.Sqlite;

using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class DbRpcHandlerQueryTests : IDisposable
{
    private readonly TestTempDir _directoryTmp = TestTempDir.Create("query");
    private string _directory => _directoryTmp.Path;

    [Fact]
    public async Task Query_ReturnsDeterministicTypedRowsAndLosslessBoundedValues()
    {
        var blob = Enumerable.Range(0, DbContractLimits.MaxBlobBytes + 10).Select(i => (byte)i).ToArray();
        var path = CreateDatabase(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE sample(id INTEGER, missing TEXT, payload BLOB); INSERT INTO sample VALUES ($id, NULL, $blob)";
            command.Parameters.AddWithValue("$id", long.MaxValue);
            command.Parameters.AddWithValue("$blob", blob);
            command.ExecuteNonQuery();
        });
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT id, missing, payload FROM sample", maxRows = 10 });

        var result = response.GetProperty("result");
        Assert.Equal(["id", "missing", "payload"], result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        var values = Assert.Single(result.GetProperty("rows").EnumerateArray()).GetProperty("values");
        Assert.Equal(long.MaxValue.ToString(), values[0].GetProperty("integerValue").GetString());
        Assert.Equal("Null", values[1].GetProperty("kind").GetString());
        Assert.Equal(blob.Length, values[2].GetProperty("blobValue").GetProperty("byteLength").GetInt32());
        Assert.True(values[2].GetProperty("blobValue").GetProperty("truncated").GetBoolean());
        Assert.Equal(DbContractLimits.MaxBlobBytes,
            Convert.FromBase64String(values[2].GetProperty("blobValue").GetProperty("base64").GetString()!).Length);
    }

    [Fact]
    public async Task Query_BindsTypedParametersWithoutSqlInterpolation()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await DispatchRaw(handler, client, output, DbCapabilityMethods.Query,
            $$"""{"connectionId":{{JsonSerializer.Serialize(id)}},"sql":"SELECT @value","parameters":{"value":{"kind":"Integer","integerValue":"9223372036854775807"} } }""");

        Assert.Equal("9223372036854775807", response.GetProperty("result").GetProperty("rows")[0]
            .GetProperty("values")[0].GetProperty("integerValue").GetString());
    }

    [Theory]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("PRAGMA user_version")]
    [InlineData("PRAGMA query_only = OFF")]
    [InlineData("ATTACH DATABASE 'x' AS x")]
    [InlineData("DETACH DATABASE x")]
    [InlineData("CREATE TABLE x(id)")]
    [InlineData("INSERT INTO sample VALUES (1)")]
    [InlineData("BEGIN TRANSACTION")]
    [InlineData("WITH x AS (DELETE FROM sample RETURNING id) SELECT * FROM x")]
    public async Task Query_RejectsNonSelectAndMultipleStatements(string sql)
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query, new { connectionId = id, sql });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Query_ReturnsSameOpaqueErrorForUnknownAndCrossClientHandles()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var owner = CreateClient(out var ownerOutput);
        await using var other = CreateClient(out var otherOutput);
        var id = await Connect(handler, owner, ownerOutput, path);

        var cross = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Query, new { connectionId = id, sql = "SELECT 1" });
        var unknown = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Query, new { connectionId = "unknown", sql = "SELECT 1" });

        Assert.Equal(cross.GetProperty("error").GetRawText(), unknown.GetProperty("error").GetRawText());
        Assert.DoesNotContain(id, cross.GetProperty("error").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_RejectsExpiredHandle()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);
        handler.CleanupClient(client.Id);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT 1" });

        // Its own code, so a client holding the path can tell "reconnect" from "bad request".
        Assert.Equal(DbErrorCodes.ConnectionUnavailable, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain(id, response.GetProperty("error").GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"p\":null}")]
    [InlineData("{\"p\":{\"kind\":\"Integer\",\"integerValue\":\"9223372036854775808\"}}")]
    [InlineData("{\"p\":{\"kind\":\"Blob\",\"blobValue\":{\"base64\":\"AQ==\",\"byteLength\":2,\"truncated\":true}}}")]
    public async Task Query_RejectsMalformedTypedParameters(string parameters)
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await DispatchRaw(handler, client, output, DbCapabilityMethods.Query,
            $"{{\"connectionId\":{JsonSerializer.Serialize(id)},\"sql\":\"SELECT @p\",\"parameters\":{parameters}}}");

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Query_EnforcesRowAndColumnBounds()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);
        var rows = await Dispatch(handler, client, output, DbCapabilityMethods.Query, new
        {
            connectionId = id,
            sql = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<4) SELECT x FROM n",
            maxRows = 2
        });
        var tooManyColumns = string.Join(",", Enumerable.Range(0, DbContractLimits.MaxColumns + 1).Select(i => $"{i} AS c{i}"));
        var columns = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT " + tooManyColumns });

        Assert.Equal(2, rows.GetProperty("result").GetProperty("rows").GetArrayLength());
        Assert.True(rows.GetProperty("result").GetProperty("truncated").GetBoolean());
        Assert.Equal(JsonRpcProtocol.InvalidParams, columns.GetProperty("error").GetProperty("code").GetInt32());
        // Refused clearly, naming the limit, rather than silently cut.
        Assert.Equal(DbErrorMessages.TooManyColumns, columns.GetProperty("error").GetProperty("message").GetString());
        Assert.Contains(DbContractLimits.MaxColumns.ToString(), DbErrorMessages.TooManyColumns);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(DbContractLimits.MaxRows + 1)]
    public async Task Query_RejectsInvalidRowLimits(int maxRows)
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT 1", maxRows });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Query_CancelsWorkThatExceedsExecutionTimeout()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query, new
        {
            connectionId = id,
            sql = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n) SELECT max(x) FROM n"
        });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        // Its own message, so "too slow" is not confused with a refusal of the SQL itself.
        Assert.Equal(DbErrorMessages.QueryTimedOut, response.GetProperty("error").GetProperty("message").GetString());
    }

    public void Dispose() => _directoryTmp.Dispose();

    private string CreateDatabase(Action<SqliteConnection>? seed = null)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        seed?.Invoke(connection);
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

    private static Task<JsonElement> Dispatch(DbRpcHandler handler, ServerClient client, MemoryStream output,
        string method, object parameters) => DispatchRaw(handler, client, output, method, JsonSerializer.Serialize(parameters));

    private static async Task<JsonElement> DispatchRaw(DbRpcHandler handler, ServerClient client, MemoryStream output,
        string method, string parameters)
    {
        output.SetLength(0);
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{parameters}}}";
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
