using BeagleTerm.Utilities;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Security requirement 2 ("validate bounds before allocating") applied to db.*: a per-query
/// result budget, text measured before it is copied, a native per-value ceiling, connection
/// caps / idle close / db.close, a hang-proof open, and a tokenizer that knows every SQLite
/// quote form.
/// </summary>
public sealed class DbRpcHandlerHardeningTests : IDisposable
{
    private readonly TestTempDir _directoryTmp = TestTempDir.Create("db-hard");
    private string _directory => _directoryTmp.Path;

    // ── (a) total result budget ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Query_StopsAtTheTotalResultByteBudgetAndReportsTruncated()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        // 300 computed rows of one full-size blob cell each: 300 x 64 KiB (x 4/3 as base64) is
        // past the budget, so the reply stops early, flagged truncated, and the LINE the daemon
        // wrote — not the raw payload — is within the budget.
        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query, new
        {
            connectionId = id,
            sql = $"WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<300) SELECT randomblob({DbContractLimits.MaxBlobBytes}) FROM n",
            maxRows = DbContractLimits.MaxRows
        });

        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.InRange(output.Length, DbContractLimits.MaxResultBytes - 100_000, DbContractLimits.MaxResultBytes);
        Assert.InRange(result.GetProperty("rows").GetArrayLength(), 1, 299);
    }

    // ── (b) text measured before it is copied ───────────────────────────────────────────────

    [Fact]
    public async Task Query_TruncatesOversizedTextWithAnExplicitFlagAndItsRealLength()
    {
        const int length = 200_000;
        var path = CreateDatabase(connection => Exec(connection,
            $"CREATE TABLE t(body TEXT); INSERT INTO t VALUES (substr(hex(zeroblob({length})), 1, {length}));"));
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT body FROM t" });

        var cell = response.GetProperty("result").GetProperty("rows")[0].GetProperty("values")[0];
        Assert.Equal("Text", cell.GetProperty("kind").GetString());
        Assert.True(cell.GetProperty("textTruncated").GetBoolean());
        Assert.Equal(length, cell.GetProperty("textByteLength").GetInt32());
        Assert.Equal(DbContractLimits.MaxTextBytes,
            Encoding.UTF8.GetByteCount(cell.GetProperty("textValue").GetString()!));
    }

    [Fact]
    public async Task Query_CutsTruncatedTextOnACharacterBoundary()
    {
        // 'é' is two UTF-8 bytes; an odd prefix would split one and decode to U+FFFD.
        var text = "a" + new string('é', DbContractLimits.MaxTextBytes);
        var path = CreateDatabase(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE t(body TEXT); INSERT INTO t VALUES ($v);";
            command.Parameters.AddWithValue("$v", text);
            command.ExecuteNonQuery();
        });
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT body FROM t" });

        var value = response.GetProperty("result").GetProperty("rows")[0].GetProperty("values")[0]
            .GetProperty("textValue").GetString()!;
        Assert.DoesNotContain('\uFFFD', value);
        Assert.StartsWith(value, text, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(value) <= DbContractLimits.MaxTextBytes);
    }

    [Fact]
    public async Task Query_ShortTextCarriesNoTruncationFields()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT 'short'" });

        var cell = response.GetProperty("result").GetProperty("rows")[0].GetProperty("values")[0];
        Assert.Equal("short", cell.GetProperty("textValue").GetString());
        Assert.False(cell.TryGetProperty("textTruncated", out _));
        Assert.False(cell.TryGetProperty("textByteLength", out _));
    }

    [Theory]
    [InlineData("SELECT zeroblob({0})")]
    [InlineData("SELECT substr(hex(zeroblob({0})), 1, {0})")]
    public async Task Query_RefusesAComputedValuePastTheNativeCeilingBeforeBuildingIt(string template)
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = string.Format(template, DbContractLimits.MaxValueBytes + 1) });

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Equal(DbErrorMessages.ValueTooLarge, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Query_RefusesAStoredValuePastTheNativeCeiling_ButStillAnswersItsLength()
    {
        var size = DbContractLimits.MaxValueBytes + 1;
        var path = CreateDatabase(connection => Exec(connection,
            $"CREATE TABLE t(payload BLOB); INSERT INTO t VALUES (zeroblob({size}));"));
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var whole = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT payload FROM t" });
        var length = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT length(payload) FROM t" });

        Assert.Equal(JsonRpcProtocol.InvalidParams, whole.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(DbErrorMessages.ValueTooLarge, whole.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(size.ToString(), length.GetProperty("result").GetProperty("rows")[0]
            .GetProperty("values")[0].GetProperty("integerValue").GetString());
    }

    // ── (c) connection cap, idle close, db.close ────────────────────────────────────────────

    [Fact]
    public async Task Connect_RejectsPastThePerClientCapWithoutOpening()
    {
        var path = CreateDatabase();
        var opened = 0;
        using var handler = new DbRpcHandler(p => { opened++; return OpenReadOnly(p); });
        await using var client = CreateClient(out var output);
        await using var other = CreateClient(out var otherOutput);
        for (var i = 0; i < DbContractLimits.MaxConnectionsPerClient; i++)
            await Connect(handler, client, output, path);

        var refused = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });
        var otherClient = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Connect, new { path });

        Assert.Equal(DbErrorCodes.ConnectionLimit, refused.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(DbErrorMessages.ConnectionLimit, refused.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(DbContractLimits.MaxConnectionsPerClient + 1, opened);
        Assert.True(otherClient.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Close_ReleasesTheConnectionTheFileLockAndASlot()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var closed = await Dispatch(handler, client, output, DbCapabilityMethods.Close, new { connectionId = id });
        var after = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT 1" });

        Assert.True(closed.GetProperty("result").GetProperty("closed").GetBoolean());
        Assert.False(handler.OwnsConnection(client.Id, id));
        Assert.Equal(DbErrorCodes.ConnectionUnavailable, after.GetProperty("error").GetProperty("code").GetInt32());
        // Pooling is off, so a released handle leaves nothing holding the file.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Close_IsOpaqueAndHarmlessForUnknownAndOtherClientsConnections()
    {
        var path = CreateDatabase();
        using var handler = new DbRpcHandler();
        await using var owner = CreateClient(out var ownerOutput);
        await using var other = CreateClient(out var otherOutput);
        var id = await Connect(handler, owner, ownerOutput, path);

        var cross = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Close, new { connectionId = id });
        var unknown = await Dispatch(handler, other, otherOutput, DbCapabilityMethods.Close, new { connectionId = "unknown" });

        Assert.Equal(cross.GetProperty("result").GetRawText(), unknown.GetProperty("result").GetRawText());
        Assert.False(cross.GetProperty("result").GetProperty("closed").GetBoolean());
        Assert.True(handler.OwnsConnection(owner.Id, id));
    }

    [Fact]
    public async Task Close_RejectsAMissingConnectionId()
    {
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Close, new { });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task IdleSweep_ClosesConnectionsUnusedForTheIdleWindowOnly()
    {
        var path = CreateDatabase();
        var clock = new ManualTime();
        using var handler = new DbRpcHandler(time: clock);
        await using var client = CreateClient(out var output);
        var idle = await Connect(handler, client, output, path);
        var busy = await Connect(handler, client, output, path);

        clock.Advance(DbContractLimits.ConnectionIdleTimeout - TimeSpan.FromMinutes(1));
        await Dispatch(handler, client, output, DbCapabilityMethods.Query, new { connectionId = busy, sql = "SELECT 1" });
        clock.Advance(TimeSpan.FromMinutes(2));
        handler.SweepIdleConnections();

        Assert.False(handler.OwnsConnection(client.Id, idle));
        Assert.True(handler.OwnsConnection(client.Id, busy));
        var swept = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = idle, sql = "SELECT 1" });
        Assert.Equal(DbErrorCodes.ConnectionUnavailable, swept.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Connect_SweepsIdleConnectionsBeforeApplyingTheCap()
    {
        var path = CreateDatabase();
        var clock = new ManualTime();
        using var handler = new DbRpcHandler(time: clock);
        await using var client = CreateClient(out var output);
        for (var i = 0; i < DbContractLimits.MaxConnectionsPerClient; i++)
            await Connect(handler, client, output, path);

        clock.Advance(DbContractLimits.ConnectionIdleTimeout + TimeSpan.FromSeconds(1));
        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });

        Assert.True(response.TryGetProperty("result", out _));
    }

    // ── (d) never open something that is not a regular file ─────────────────────────────────

    [Fact]
    public async Task Connect_RejectsADirectoryWithoutOpening()
    {
        var opened = false;
        using var handler = new DbRpcHandler(_ => { opened = true; throw new InvalidOperationException(); });
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path = _directory });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(opened);
    }

    [SkippableTheory]
    [InlineData(@"\\.\NUL")]
    [InlineData(@"\\.\pipe\beagle-db-probe")]
    public async Task Connect_RejectsWindowsDeviceNamespacePathsWithoutOpening(string path)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows device-namespace paths only exist on Windows");
        var opened = false;
        using var handler = new DbRpcHandler(_ => { opened = true; throw new InvalidOperationException(); });
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(opened);
    }

    /// <summary>
    /// The one that hung the handler: open(2) of a FIFO with O_RDONLY blocks until a writer
    /// appears, and both the header sniff and SQLite open that way. .NET's FileAttributes
    /// cannot see a FIFO on Unix (it reports Normal), so the classifier stats the path instead.
    /// Runs on the Linux tier; on Windows there are no filesystem FIFOs to make.
    /// </summary>
    [SkippableFact]
    public async Task Connect_RejectsAFifoWithoutBlocking()
    {
        Skip.If(OperatingSystem.IsWindows(), "Filesystem FIFOs are a Unix construct (mkfifo)");
        var fifo = Path.Combine(_directory, "trap.sqlite");
        using (var mkfifo = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("mkfifo"), [fifo]) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false })!)
            await mkfifo.WaitForExitAsync();
        Assert.True(File.Exists(fifo), "mkfifo did not create the FIFO");
        Assert.Equal(HostFileKind.Other, HostFileClassifier.Classify(fifo));

        var opened = false;
        using var handler = new DbRpcHandler(_ => { opened = true; throw new InvalidOperationException(); });
        await using var client = CreateClient(out var output);

        var dispatch = Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path = fifo });
        var finished = await Task.WhenAny(dispatch, Task.Delay(TestTimeouts.Hang));

        Assert.Same(dispatch, finished);
        Assert.Equal(JsonRpcProtocol.InvalidParams, (await dispatch).GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(opened);
    }

    [SkippableFact]
    public async Task Connect_RejectsACharacterDevice()
    {
        // /dev/null reports a zero length, which the header sniff treats as an empty database.
        Skip.If(OperatingSystem.IsWindows(), "/dev/null is a Unix character device");
        Assert.Equal(HostFileKind.Other, HostFileClassifier.Classify("/dev/null"));
        var opened = false;
        using var handler = new DbRpcHandler(_ => { opened = true; throw new InvalidOperationException(); });
        await using var client = CreateClient(out var output);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path = "/dev/null" });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(opened);
    }

    [Fact]
    public void Classifier_TellsRegularFilesFromDirectoriesAndMissingPaths()
    {
        var file = CreateDatabase();

        Assert.Equal(HostFileKind.Regular, HostFileClassifier.Classify(file));
        Assert.Equal(HostFileKind.Other, HostFileClassifier.Classify(_directory));
        Assert.Equal(HostFileKind.Missing, HostFileClassifier.Classify(Path.Combine(_directory, "absent.db")));
    }

    // ── (e) every SQLite quote form ─────────────────────────────────────────────────────────

    [Theory]
    // A quote inside a bracket or backtick identifier is part of the name, not a string opener.
    [InlineData("SELECT [a'] , 1; DELETE FROM t --'")]
    [InlineData("SELECT `a'` , 1; DELETE FROM t --'")]
    [InlineData("SELECT \"a'\" , 1; DELETE FROM t --'")]
    // Doubled quotes stay inside their literal/identifier.
    [InlineData("SELECT 'it''s'; DROP TABLE t")]
    [InlineData("SELECT `x``y`; DROP TABLE t")]
    [InlineData("SELECT \"x\"\"y\"; DROP TABLE t")]
    // Unterminated forms fail closed.
    [InlineData("SELECT [unterminated")]
    [InlineData("SELECT `unterminated")]
    public void Tokenizer_RejectsStatementsHiddenBehindAnyQuoteForm(string sql) =>
        Assert.False(DbRpcHandler.IsSingleReadOnlySelect(sql));

    [Theory]
    // Keywords spelled as quoted identifiers are names, not statements.
    [InlineData("SELECT [delete] FROM t")]
    [InlineData("SELECT `drop` FROM t")]
    [InlineData("SELECT \"insert\" FROM t")]
    [InlineData("SELECT 'update' AS v")]
    [InlineData("SELECT [it's] FROM t;")]
    [InlineData("SELECT `a``b`, [c], \"d\"\"e\", 'f''g' FROM t -- trailing")]
    public void Tokenizer_AcceptsKeywordsInsideQuotedNames(string sql) =>
        Assert.True(DbRpcHandler.IsSingleReadOnlySelect(sql));

    [Fact]
    public async Task Query_ReadsFromQuotedIdentifiersEndToEnd()
    {
        var path = CreateDatabase(connection => Exec(connection,
            "CREATE TABLE [it's] (`delete` INTEGER); INSERT INTO [it's] VALUES (7);"));
        using var handler = new DbRpcHandler();
        await using var client = CreateClient(out var output);
        var id = await Connect(handler, client, output, path);

        var response = await Dispatch(handler, client, output, DbCapabilityMethods.Query,
            new { connectionId = id, sql = "SELECT `delete` FROM [it's]" });

        Assert.Equal("7", response.GetProperty("result").GetProperty("rows")[0]
            .GetProperty("values")[0].GetProperty("integerValue").GetString());
    }

    public void Dispose()
    {
        _directoryTmp.Dispose();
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

    private static ServerClient CreateClient(out MemoryStream output)
    {
        output = new MemoryStream();
        return new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
    }

    private static async Task<string> Connect(DbRpcHandler handler, ServerClient client, MemoryStream output, string path) =>
        (await Dispatch(handler, client, output, DbCapabilityMethods.Connect, new { path }))
        .GetProperty("result").GetProperty("connectionId").GetString()!;

    private static async Task<JsonElement> Dispatch(DbRpcHandler handler, ServerClient client, MemoryStream output,
        string method, object parameters)
    {
        output.SetLength(0);
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":{JsonSerializer.Serialize(method)},\"params\":{JsonSerializer.Serialize(parameters)}}}";
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
