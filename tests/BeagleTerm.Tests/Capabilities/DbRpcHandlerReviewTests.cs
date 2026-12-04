using System.Text;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Microsoft.Data.Sqlite;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// The adversarial review of db.* (worktrack 01M38TWJXXAQZBZ986XAB3098H): a reply budget in
/// serialized bytes, the connection cap and disconnect races, TEXT that is not UTF-8, non-finite
/// REALs, timeouts with their own message, and a tokenizer that no longer refuses harmless words.
/// The heap-limit cases live in <see cref="DbRpcHandlerHeapLimitTests"/> (non-parallel).
/// </summary>
public sealed class DbRpcHandlerReviewTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("beagle-db-review-").FullName;

    /// <summary>
    /// The query deadline for tests whose subject is the size budget. They build rows of tens of
    /// MB on purpose; under a loaded test run that took longer than the production 2s, and the
    /// timeout's own message replaced the refusal being asserted. The deadline is not their
    /// subject — it has its own tests, which keep the production value.
    /// </summary>
    internal static readonly TimeSpan SizeBudgetDeadline = TimeSpan.FromSeconds(60);

    // ── serialized reply budget ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Query_BudgetsTheEscapedLine_ForTextFullOfCharactersTheEncoderEscapes()
    {
        // '<' '>' '&' a control char and an emoji: 6-byte \uXXXX escapes (12 for the emoji) for
        // 1-4 raw bytes each. 40 rows of ~60 KiB raw is ~2.4 MiB raw but several times that on
        // the wire, which the old raw-byte budget let through whole.
        var nasty = string.Concat(Enumerable.Repeat("<>&\u0001\U0001F600'\"+`é", 4_000));
        var path = CreateDatabase(connection =>
        {
            Exec(connection, "CREATE TABLE t(body TEXT)");
            for (var i = 0; i < 40; i++)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO t VALUES ($v)";
                insert.Parameters.AddWithValue("$v", nasty);
                insert.ExecuteNonQuery();
            }
        });
        using var handler = new DbRpcHandler(queryTimeout: SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT body FROM t" });

        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.InRange(result.GetProperty("rows").GetArrayLength(), 1, 39);
        Assert.True(output.Length <= DbContractLimits.MaxResultBytes,
            $"reply was {output.Length} bytes against a {DbContractLimits.MaxResultBytes} budget");
    }

    [Fact]
    public async Task Query_BudgetsSmallCellsByTheirEnvelope_NotAsFree()
    {
        // 1000 rows x 256 NULL/INTEGER cells: "0 bytes per NULL" let ~8 MB of {"kind":"Null"}
        // envelopes through as if they were nothing.
        var columns = string.Join(',', Enumerable.Range(0, DbContractLimits.MaxColumns)
            .Select(i => i % 2 == 0 ? $"NULL AS c{i}" : $"x * {i} AS c{i}"));
        var path = CreateDatabase();
        using var handler = new DbRpcHandler(queryTimeout: SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query, new
        {
            connectionId = id,
            sql = $"WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<1000) SELECT {columns} FROM n",
            maxRows = DbContractLimits.MaxRows
        });

        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.InRange(result.GetProperty("rows").GetArrayLength(), 1, 999);
        Assert.True(output.Length <= DbContractLimits.MaxResultBytes,
            $"reply was {output.Length} bytes against a {DbContractLimits.MaxResultBytes} budget");
    }

    [Fact]
    public async Task Query_RefusesAFirstRowThatAloneCrossesTheBudget()
    {
        // 256 cells x 60 KiB of '<' (6 bytes each on the wire) is ~90 MB of JSON for one row.
        var columns = string.Join(',', Enumerable.Range(0, DbContractLimits.MaxColumns)
            .Select(i => $"replace(hex(zeroblob(30000)), '0', '<') AS c{i}"));
        var path = CreateDatabase();
        using var handler = new DbRpcHandler(queryTimeout: SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = $"SELECT {columns}" });

        Assert.Equal(DbErrorMessages.RowTooLarge, response.GetProperty("error").GetProperty("message").GetString());
        Assert.True(output.Length < 1024);
    }

    [Fact]
    public async Task Query_CountsLongColumnNamesInTheBudget()
    {
        // A column named by a long expression is echoed in full as its name.
        var literal = new string('<', 20_000);
        var columns = string.Join(',', Enumerable.Range(0, DbContractLimits.MaxColumns).Select(_ => $"'{literal}'"));
        var path = CreateDatabase();
        using var handler = new DbRpcHandler(queryTimeout: SizeBudgetDeadline);
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = $"SELECT {columns}" });

        Assert.Equal(DbErrorMessages.RowTooLarge, response.GetProperty("error").GetProperty("message").GetString());
    }

    // ── connection cap and disconnect races ─────────────────────────────────────────────────

    [Fact]
    public async Task Connect_ParallelConnectsWithStrayConnectionIdsNeverExceedTheCap()
    {
        var path = CreateDatabase();
        var opened = 0;
        using var handler = new DbRpcHandler(p =>
        {
            Interlocked.Increment(ref opened);
            Thread.Sleep(30);   // the slow open the old check-then-add raced across
            return OpenReadOnly(p);
        });
        await using var client = CreateClient(out _);

        var connects = Enumerable.Range(0, DbContractLimits.MaxConnectionsPerClient * 3).Select(_ => Task.Run(() =>
            handler.HandleAsync(DbCapabilityMethods.Connect, client, Request(DbCapabilityMethods.Connect,
                new { path, connectionId = Guid.NewGuid().ToString("N") }), CancellationToken.None)));
        await Task.WhenAll(connects);

        Assert.Equal(DbContractLimits.MaxConnectionsPerClient, handler.ConnectionCount(client.Id));
        Assert.Equal(DbContractLimits.MaxConnectionsPerClient, Volatile.Read(ref opened));
    }

    [Fact]
    public async Task Connect_WhoseClientIsCleanedUpMidOpenLeavesNothingOpen()
    {
        var path = CreateDatabase();
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        SqliteConnection? opened = null;
        using var handler = new DbRpcHandler(p =>
        {
            entered.Release();
            release.Wait(TestTimeouts.Hang);
            return opened = OpenReadOnly(p);
        });
        await using var client = CreateClient(out var output);

        var connect = Task.Run(() => Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path }));
        Assert.True(await entered.WaitAsync(TestTimeouts.Hang));
        handler.CleanupClient(client.Id);           // the client disconnects while the file opens
        release.Release();
        var response = await connect;

        Assert.Equal(DbErrorCodes.ConnectionUnavailable, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, handler.ConnectionCount(client.Id));
        Assert.NotNull(opened);
        Assert.Equal(System.Data.ConnectionState.Closed, opened!.State);
        File.Delete(path);                           // nothing holds the file (or its Windows lock)
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// Disconnect cleanup ran while the connect was still in its synchronous classify/sniff (it
    /// can outlast the 5s drain), so the connect's GetOrAdd made a brand-new container under the
    /// dead client's id after cleanup had removed the old one. Nothing removes a container but
    /// cleanup, so it stayed — and with it whatever the connect then opened, until idle.
    /// </summary>
    [Fact]
    public async Task Connect_LandingAfterItsClientsCleanup_LeavesNoContainerBehind()
    {
        var path = CreateDatabase();
        var opened = 0;
        using var handler = new DbRpcHandler(p =>
        {
            Interlocked.Increment(ref opened);
            return OpenReadOnly(p);
        });
        await using var client = CreateClient(out var output);
        client.MarkDisconnectCleanupStarted();
        handler.CleanupClient(client.Id);   // cleanup walked before the connect got there

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });

        Assert.Equal(DbErrorCodes.ConnectionUnavailable, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, handler.ClientContainerCount);
        Assert.Equal(0, Volatile.Read(ref opened));
    }

    [Fact]
    public async Task Connect_ThatFailsToOpenGivesItsReservedSlotBack()
    {
        var path = CreateDatabase();
        var fail = true;
        using var handler = new DbRpcHandler(p => fail ? throw new SqliteException("boom", 14) : OpenReadOnly(p));
        await using var client = CreateClient(out var output);
        for (var i = 0; i < DbContractLimits.MaxConnectionsPerClient + 2; i++)
            await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });

        fail = false;
        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });

        Assert.True(response.TryGetProperty("result", out _));
    }

    // ── TEXT that is not UTF-8 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Query_TruncatesInvalidUtf8TextByItsSourceLength_AndTheProxyAcceptsIt()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT CAST(randomblob(70000) AS TEXT)" });

        var cell = response.GetProperty("result").GetProperty("rows")[0].GetProperty("values")[0];
        Assert.Equal("Text", cell.GetProperty("kind").GetString());
        Assert.True(cell.GetProperty("textTruncated").GetBoolean());
        Assert.Equal(70_000, cell.GetProperty("textByteLength").GetInt32());

        // The GUI proxy deserializes through the same constructor and must agree.
        var proxied = await ThroughProxy(response);
        Assert.Null(proxied.Error);
        Assert.Equal(70_000, proxied.Result!.Rows[0].Values[0].TextByteLength);
    }

    // ── non-finite REAL ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Query_CarriesInfinityAndNaNAsNamedLiterals_ThroughTheDaemonAndTheProxy()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT 1e999, -1e999, 1.5" });

        var values = response.GetProperty("result").GetProperty("rows")[0].GetProperty("values");
        Assert.Equal("Infinity", values[0].GetProperty("realValue").GetString());
        Assert.Equal("-Infinity", values[1].GetProperty("realValue").GetString());
        Assert.Equal(1.5, values[2].GetProperty("realValue").GetDouble());

        var proxied = await ThroughProxy(response);
        Assert.Null(proxied.Error);
        Assert.Equal(double.PositiveInfinity, proxied.Result!.Rows[0].Values[0].RealValue);
        Assert.Equal(double.NegativeInfinity, proxied.Result!.Rows[0].Values[1].RealValue);
    }

    [Fact]
    public void RealScalar_RoundTripsNaNUnderTheGuiOptionsToo()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(DbScalar.Real(double.NaN), web);

        Assert.Contains("\"NaN\"", json, StringComparison.Ordinal);
        Assert.True(double.IsNaN(JsonSerializer.Deserialize<DbScalar>(json, web)!.RealValue!.Value));
    }

    // ── the tokenizer: fewer false positives, no new way to write ────────────────────────────

    [Theory]
    [InlineData("SELECT replace(name, 'a', 'b') FROM t")]
    [InlineData("SELECT REPLACE (name, 'a', 'b') FROM t")]
    [InlineData("SELECT begin, release, analyze, commit, rollback, savepoint FROM t")]
    public void Tokenizer_AcceptsFunctionCallsAndIdentifiersThatOnlyLookLikeStatements(string sql) =>
        Assert.True(DbRpcHandler.IsSingleReadOnlySelect(sql));

    [Theory]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO t(name) SELECT 'w' FROM x")]
    [InlineData("WITH x AS (SELECT 1) REPLACE INTO t(name) SELECT 'w' FROM x")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM t")]
    [InlineData("WITH x AS (SELECT 1) UPDATE t SET name = 'w'")]
    [InlineData("SELECT 1; ATTACH 'x' AS x")]
    [InlineData("SELECT * FROM pragma_table_info('t'); PRAGMA query_only = 0")]
    public void Tokenizer_StillRefusesWritesAndConnectionChanges(string sql) =>
        Assert.False(DbRpcHandler.IsSingleReadOnlySelect(sql));

    [Fact]
    public async Task Query_RunsOverColumnsNamedLikeKeywords_AndStillCannotWrite()
    {
        var path = CreateDatabase(connection => Exec(connection,
            "CREATE TABLE t(name TEXT, \"begin\" INTEGER, \"release\" INTEGER, \"analyze\" INTEGER);" +
            "INSERT INTO t VALUES ('ab', 1, 2, 3);"));
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var read = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT replace(name, 'a', 'x'), begin, release, analyze FROM t" });
        var write = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "WITH x AS (SELECT 1) INSERT INTO t(name) SELECT replace('w', 'w', 'v') FROM x" });
        var count = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT count(*) FROM t" });

        var row = read.GetProperty("result").GetProperty("rows")[0].GetProperty("values");
        Assert.Equal("xb", row[0].GetProperty("textValue").GetString());
        Assert.Equal("3", row[3].GetProperty("integerValue").GetString());
        Assert.True(write.TryGetProperty("error", out _));
        Assert.Equal("1", count.GetProperty("result").GetProperty("rows")[0].GetProperty("values")[0]
            .GetProperty("integerValue").GetString());
    }

    // ── errors are allowlisted, one by one ──────────────────────────────────────────────────

    [Theory]
    [InlineData(DbErrorMessages.QueryTimedOut)]
    [InlineData(DbErrorMessages.SchemaTimedOut)]
    [InlineData(DbErrorMessages.TooManyColumns)]
    [InlineData(DbErrorMessages.ValueTooLarge)]
    [InlineData(DbErrorMessages.RowTooLarge)]
    public void NewMessages_AreAllowlisted(string message) =>
        Assert.True(DbErrorMessages.IsAllowlisted(message));

    [Fact]
    public void ValueTooLarge_NamesTheActualLimit()
    {
        Assert.Equal(1024 * 1024, DbContractLimits.MaxValueBytes);
        Assert.Contains("1 MiB", DbErrorMessages.ValueTooLarge, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private static async Task<DbProxyResult<DbQueryResult>> ThroughProxy(JsonElement daemonResponse)
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, daemonResponse.GetProperty("result").Clone(), null));
        return await new DbProxy(bridge).QueryAsync(new DbQueryRequest("opaque", "select 1"));
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        return connection;
    }

    private string CreateDatabase(Action<SqliteConnection>? seed = null)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.sqlite");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        Exec(connection, "CREATE TABLE IF NOT EXISTS sample(id INTEGER PRIMARY KEY);");
        seed?.Invoke(connection);
        return path;
    }

    internal static ServerClient CreateClient(out MemoryStream output)
    {
        output = new MemoryStream();
        return new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
    }

    private static JsonRpcRequest Request(string method, object parameters) =>
        JsonRpcProtocol.TryParseRequest(
            $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{JsonSerializer.Serialize(parameters)}}}")!;

    internal static async Task<string> Connect(DbRpcHandler handler, ServerClient client, MemoryStream output, string path) =>
        (await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path }))
        .GetProperty("result").GetProperty("connectionId").GetString()!;

    internal static async Task<JsonElement> Dispatch(DbRpcHandler handler, ServerClient client, MemoryStream output,
        string method, object parameters)
    {
        output.SetLength(0);
        await handler.HandleAsync(method, client, Request(method, parameters), CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }
}
