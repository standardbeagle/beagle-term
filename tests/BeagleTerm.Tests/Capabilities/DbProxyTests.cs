using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Tests.PowerShell;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class DbProxyTests
{
    /// <summary>
    /// DbConnectRequest rejects anything not fully qualified, and "C:\data\app.db" is only fully
    /// qualified on Windows — hardcoding it made these tests pass locally and throw on Linux CI.
    /// Same idiom as DbContractTests.
    /// </summary>
    private static readonly string DbPath = Path.GetFullPath(Path.Combine("data", "app.db"));

    [Fact]
    public async Task ConnectAsync_ForwardsFrozenRequestAndPreservesOpaqueHandle()
    {
        using var response = JsonDocument.Parse("""{"connectionId":"opaque-7"}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        var outcome = await new DbProxy(bridge).ConnectAsync(new DbConnectRequest(DbPath));

        Assert.Equal("opaque-7", outcome.Result?.ConnectionId);
        Assert.Null(outcome.Error);
        var sent = Assert.Single(bridge.SentRequests);
        Assert.Equal(DbCapabilityMethods.Connect, sent.Method);
        Assert.Equal(DbPath, Assert.IsType<DbConnectRequest>(sent.Params).Path);
    }

    [Fact]
    public async Task QueryAsync_PreservesTypedCells()
    {
        using var response = JsonDocument.Parse("""{"columns":[{"name":"n","declaredType":"INTEGER"}],"rows":[{"values":[{"kind":"Integer","integerValue":"9007199254740993"}]}],"truncated":false}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        var outcome = await new DbProxy(bridge).QueryAsync(new DbQueryRequest("opaque", "select n from t"));

        Assert.Equal(DbScalarKind.Integer, outcome.Result?.Rows[0].Values[0].Kind);
        Assert.Equal("9007199254740993", outcome.Result?.Rows[0].Values[0].IntegerValue);
        Assert.Equal("select n from t", Assert.IsType<DbQueryRequest>(bridge.SentRequests[0].Params).Sql);
    }

    /// <summary>
    /// The GUI replies to the frontend with a camelCase enum converter in its options
    /// (MessageDispatcher), and an options converter outranks the enum's type-level attribute.
    /// Every live reply said "null"/"integer" against the declared "Null"/"Integer" contract. The
    /// renderer's scalarKind() lowercases, so the UI hid it; the cross-channel E2E caught it.
    /// </summary>
    [Fact]
    public void ScalarKind_StaysPascalCase_UnderTheGuiDispatchersCamelCaseEnumConverter()
    {
        var guiOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        var json = JsonSerializer.Serialize(new[] { DbScalar.Null(), DbScalar.Integer("2") }, guiOptions);

        Assert.Contains("\"kind\":\"Null\"", json);
        Assert.Contains("\"kind\":\"Integer\"", json);
        Assert.Equal(DbScalarKind.Integer,
            JsonSerializer.Deserialize<DbScalar[]>(json, guiOptions)![1].Kind);
    }

    [Fact]
    public async Task SchemaAsync_RejectsMalformedSuccessfulResponse()
    {
        using var response = JsonDocument.Parse("""{"tables":"wrong","truncated":false}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        var outcome = await new DbProxy(bridge).SchemaAsync(new DbSchemaRequest("opaque"));

        Assert.Null(outcome.Result);
        Assert.Equal(DbProxyErrorKinds.MalformedResponse, outcome.Error?.Kind);
    }

    [Fact]
    public async Task InvokeAsync_MapsCapabilityUnavailableDistinctly()
    {
        const string sensitiveMessage = "Native library missing at C:\\secret\\sqlite.dll";
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(CapabilityErrors.CapabilityUnavailable, sensitiveMessage)));

        var outcome = await new DbProxy(bridge).ConnectAsync(new DbConnectRequest(DbPath));

        Assert.Equal(DbProxyErrorKinds.CapabilityUnavailable, outcome.Error?.Kind);
        Assert.Equal(CapabilityIds.Database, outcome.Error?.Details?.CapabilityId);
        Assert.Equal(CapabilityUnavailableReasons.PreconditionsNotMet, outcome.Error?.Details?.Reason);
        Assert.Equal(CapabilityErrors.UnavailableMessage(CapabilityIds.Database), outcome.Error?.Message);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(outcome), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CloseAsync_ForwardsTheConnectionIdAndReadsTheOutcome()
    {
        using var response = JsonDocument.Parse("""{"closed":true}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, response.RootElement.Clone(), null));

        var outcome = await new DbProxy(bridge).CloseAsync(new DbCloseRequest("opaque-3"));

        Assert.True(outcome.Result?.Closed);
        var sent = Assert.Single(bridge.SentRequests);
        Assert.Equal(DbCapabilityMethods.Close, sent.Method);
        Assert.Equal("opaque-3", Assert.IsType<DbCloseRequest>(sent.Params).ConnectionId);
    }

    [Fact]
    public async Task InvokeAsync_MapsALostConnectionToItsOwnKindSoTheCallerCanReconnect()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(DbErrorCodes.ConnectionUnavailable, DbErrorMessages.ConnectionUnavailable)));

        var outcome = await new DbProxy(bridge).QueryAsync(new DbQueryRequest("gone", "select 1"));

        Assert.Equal(DbProxyErrorKinds.ConnectionUnavailable, outcome.Error?.Kind);
        Assert.Equal(DbErrorCodes.ConnectionUnavailable, outcome.Error?.RpcCode);
    }

    [Theory]
    [InlineData(DbErrorMessages.NotSingleSelect)]
    [InlineData(DbErrorMessages.ConnectionLimit)]
    [InlineData(DbErrorMessages.QueryRejected)]
    [InlineData(DbErrorMessages.QueryTimedOut)]
    [InlineData(DbErrorMessages.TooManyColumns)]
    [InlineData(DbErrorMessages.ValueTooLarge)]
    [InlineData(DbErrorMessages.RowTooLarge)]
    public async Task InvokeAsync_PassesTheDaemonsFixedMessagesThrough(string message)
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(JsonRpcProtocol.InvalidParams, message)));

        var outcome = await new DbProxy(bridge).QueryAsync(new DbQueryRequest("opaque", "delete from t"));

        Assert.Equal(DbProxyErrorKinds.RequestFailed, outcome.Error?.Kind);
        Assert.Equal(message, outcome.Error?.Message);
    }

    [Fact]
    public async Task InvokeAsync_PreservesValidationErrorAsNonCapabilityError()
    {
        const string sensitiveMessage = "Invalid query near C:\\secret\\customer.db";
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(JsonRpcProtocol.InvalidParams, sensitiveMessage)));

        var outcome = await new DbProxy(bridge).QueryAsync(new DbQueryRequest("opaque", "select 1"));

        Assert.Equal(DbProxyErrorKinds.RequestFailed, outcome.Error?.Kind);
        Assert.Equal(JsonRpcProtocol.InvalidParams, outcome.Error?.RpcCode);
        Assert.Null(outcome.Error?.Details);
        Assert.Equal("Database request failed", outcome.Error?.Message);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(outcome), StringComparison.OrdinalIgnoreCase);
    }
}
