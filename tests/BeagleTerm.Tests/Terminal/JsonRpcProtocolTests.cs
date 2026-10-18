using System.Text.Json;
using Xunit;
using BeagleTerm.Terminal;

namespace BeagleTerm.Tests.Terminal;

public class JsonRpcProtocolTests
{
    [Fact]
    public void SmObject_WritesItsEnumsByName_TheSpellingTheFrontendChecks()
    {
        // The daemon's own call shape (SmRpcHandler's sm.object). This wire has no enum converter
        // in its options, so `kind` went out as 1 and no remote row was ever a file to download.
        var obj = new BeagleTerm.PowerShell.Types.ObjectData
        {
            Id = "o1", TypeName = "System.IO.FileInfo", DisplayName = "a.txt",
            Kind = BeagleTerm.PowerShell.Types.ObjectKind.FileInfo,
            Columns = [new() { Name = "Length", Label = "Length", Align = BeagleTerm.PowerShell.Types.ColumnAlign.Right }]
        };
        var output = new BeagleTerm.PowerShell.Types.OutputBlock
        {
            Content = "x", Stream = BeagleTerm.PowerShell.Types.OutputStream.Stderr
        };

        using var objDoc = JsonDocument.Parse(JsonRpcProtocol.SerializeNotification("sm.object", new { data = obj }));
        var data = objDoc.RootElement.GetProperty("params").GetProperty("data");
        Assert.Equal("fileInfo", data.GetProperty("kind").GetString());
        Assert.Equal("right", data.GetProperty("columns")[0].GetProperty("align").GetString());

        using var outDoc = JsonDocument.Parse(JsonRpcProtocol.SerializeNotification("sm.output", new { output }));
        Assert.Equal("stderr", outDoc.RootElement.GetProperty("params").GetProperty("output").GetProperty("stream").GetString());
    }

    [Fact]
    public void ObjectData_StillReadsTheOrdinalAnOlderDaemonWrote()
    {
        var obj = JsonSerializer.Deserialize<BeagleTerm.PowerShell.Types.ObjectData>(
            """{"id":"o","typeName":"t","displayName":"d","kind":2}""",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal(BeagleTerm.PowerShell.Types.ObjectKind.DirectoryInfo, obj!.Kind);
    }

    [Fact]
    public void TryParseRequest_ValidRequest_ReturnsRequest()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"auth","params":{"key":"abc123"}}""";
        var request = JsonRpcProtocol.TryParseRequest(json);

        Assert.NotNull(request);
        Assert.Equal("auth", request.Method);
        Assert.Equal(1L, request.Id);
        Assert.False(request.IsNotification);
    }

    [Fact]
    public void TryParseRequest_Notification_ReturnsRequestWithNullId()
    {
        var json = """{"jsonrpc":"2.0","method":"event.publish","params":{"topic":"test"}}""";
        var request = JsonRpcProtocol.TryParseRequest(json);

        Assert.NotNull(request);
        Assert.Equal("event.publish", request.Method);
        Assert.Null(request.Id);
        Assert.True(request.IsNotification);
    }

    [Fact]
    public void TryParseRequest_StringId_ParsesCorrectly()
    {
        var json = """{"jsonrpc":"2.0","id":"req-1","method":"session.info"}""";
        var request = JsonRpcProtocol.TryParseRequest(json);

        Assert.NotNull(request);
        Assert.Equal("req-1", request.Id);
    }

    [Fact]
    public void TryParseRequest_MissingJsonrpc_ReturnsNull()
    {
        var json = """{"id":1,"method":"auth"}""";
        Assert.Null(JsonRpcProtocol.TryParseRequest(json));
    }

    [Fact]
    public void TryParseRequest_WrongJsonrpcVersion_ReturnsNull()
    {
        var json = """{"jsonrpc":"1.0","id":1,"method":"auth"}""";
        Assert.Null(JsonRpcProtocol.TryParseRequest(json));
    }

    [Fact]
    public void TryParseRequest_MissingMethod_ReturnsNull()
    {
        var json = """{"jsonrpc":"2.0","id":1}""";
        Assert.Null(JsonRpcProtocol.TryParseRequest(json));
    }

    [Fact]
    public void TryParseRequest_InvalidJson_ReturnsNull()
    {
        Assert.Null(JsonRpcProtocol.TryParseRequest("not json"));
    }

    [Fact]
    public void TryParseRequest_EmptyString_ReturnsNull()
    {
        Assert.Null(JsonRpcProtocol.TryParseRequest(""));
    }

    [Fact]
    public void TryParseRequest_NullString_ReturnsNull()
    {
        Assert.Null(JsonRpcProtocol.TryParseRequest(null!));
    }

    [Fact]
    public void GetStringParam_ExistingParam_ReturnsValue()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"auth","params":{"key":"secret123"}}""";
        var request = JsonRpcProtocol.TryParseRequest(json)!;

        Assert.Equal("secret123", request.GetStringParam("key"));
    }

    [Fact]
    public void GetStringParam_MissingParam_ReturnsNull()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"auth","params":{"key":"secret"}}""";
        var request = JsonRpcProtocol.TryParseRequest(json)!;

        Assert.Null(request.GetStringParam("missing"));
    }

    [Fact]
    public void GetStringParam_NoParams_ReturnsNull()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"session.info"}""";
        var request = JsonRpcProtocol.TryParseRequest(json)!;

        Assert.Null(request.GetStringParam("anything"));
    }

    [Fact]
    public void SerializeResponse_ProducesValidJson()
    {
        var response = JsonRpcProtocol.SerializeResponse(1, new { ok = true });
        using var doc = JsonDocument.Parse(response);
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.True(root.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void SerializeErrorResponse_ProducesValidJson()
    {
        var response = JsonRpcProtocol.SerializeErrorResponse(1, -32601, "Method not found");
        using var doc = JsonDocument.Parse(response);
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, root.GetProperty("id").GetInt32());

        var error = root.GetProperty("error");
        Assert.Equal(-32601, error.GetProperty("code").GetInt32());
        Assert.Equal("Method not found", error.GetProperty("message").GetString());
    }

    [Fact]
    public void SerializeNotification_ProducesValidJson()
    {
        var notification = JsonRpcProtocol.SerializeNotification("event.delivery", new { topic = "test" });
        using var doc = JsonDocument.Parse(notification);
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal("event.delivery", root.GetProperty("method").GetString());
        Assert.Equal("test", root.GetProperty("params").GetProperty("topic").GetString());
        // Notifications should not have an id
        Assert.False(root.TryGetProperty("id", out _));
    }

    [Fact]
    public void SerializeNotification_NoParams_OmitsParams()
    {
        var notification = JsonRpcProtocol.SerializeNotification("ping");
        using var doc = JsonDocument.Parse(notification);
        var root = doc.RootElement;

        Assert.Equal("ping", root.GetProperty("method").GetString());
        Assert.False(root.TryGetProperty("params", out _));
    }

    [Fact]
    public void SerializeRequest_ProducesValidJsonRpc()
    {
        var request = JsonRpcProtocol.SerializeRequest(42, "session.create", new { cols = 80, rows = 24 });
        using var doc = JsonDocument.Parse(request);
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(42, root.GetProperty("id").GetInt32());
        Assert.Equal("session.create", root.GetProperty("method").GetString());
        Assert.Equal(80, root.GetProperty("params").GetProperty("cols").GetInt32());
        Assert.Equal(24, root.GetProperty("params").GetProperty("rows").GetInt32());
    }

    [Fact]
    public void SerializeRequest_NoParams_OmitsParams()
    {
        var request = JsonRpcProtocol.SerializeRequest(1, "session.list");
        using var doc = JsonDocument.Parse(request);
        var root = doc.RootElement;

        Assert.Equal("session.list", root.GetProperty("method").GetString());
        Assert.False(root.TryGetProperty("params", out _));
    }

    [Fact]
    public void SerializeRequest_StringId_SerializesCorrectly()
    {
        var request = JsonRpcProtocol.SerializeRequest("req-abc", "ping");
        using var doc = JsonDocument.Parse(request);
        var root = doc.RootElement;

        Assert.Equal("req-abc", root.GetProperty("id").GetString());
    }

    [Fact]
    public void TryParseResponse_ValidSuccessResponse_ReturnsResponse()
    {
        var json = """{"jsonrpc":"2.0","id":5,"result":{"status":"ok"}}""";
        var response = JsonRpcProtocol.TryParseResponse(json);

        Assert.NotNull(response);
        Assert.Equal(5L, response.Id);
        Assert.False(response.IsError);
        Assert.NotNull(response.Result);
        Assert.Equal("ok", response.Result.Value.GetProperty("status").GetString());
    }

    [Fact]
    public void TryParseResponse_ErrorResponse_ReturnsResponseWithError()
    {
        var json = """{"jsonrpc":"2.0","id":3,"error":{"code":-32601,"message":"Method not found"}}""";
        var response = JsonRpcProtocol.TryParseResponse(json);

        Assert.NotNull(response);
        Assert.Equal(3L, response.Id);
        Assert.True(response.IsError);
        Assert.Equal(-32601, response.Error!.Code);
        Assert.Equal("Method not found", response.Error.Message);
    }

    [Fact]
    public void TryParseResponse_Notification_ReturnsNull()
    {
        var json = """{"jsonrpc":"2.0","method":"event.notify","params":{}}""";
        Assert.Null(JsonRpcProtocol.TryParseResponse(json));
    }

    [Fact]
    public void TryParseResponse_MissingJsonrpc_ReturnsNull()
    {
        var json = """{"id":1,"result":"ok"}""";
        Assert.Null(JsonRpcProtocol.TryParseResponse(json));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    public void TryParseResponse_InvalidInput_ReturnsNull(string? input)
    {
        Assert.Null(JsonRpcProtocol.TryParseResponse(input!));
    }

    [Fact]
    public void TryParseResponse_StringId_ParsesCorrectly()
    {
        var json = """{"jsonrpc":"2.0","id":"resp-7","result":true}""";
        var response = JsonRpcProtocol.TryParseResponse(json);

        Assert.NotNull(response);
        Assert.Equal("resp-7", response.Id);
    }

    [Fact]
    public void RoundTrip_Request_SerializeThenParse()
    {
        var serialized = JsonRpcProtocol.SerializeRequest(99, "session.resize", new { cols = 120, rows = 40 });
        var parsed = JsonRpcProtocol.TryParseRequest(serialized);

        Assert.NotNull(parsed);
        Assert.Equal(99L, parsed.Id);
        Assert.Equal("session.resize", parsed.Method);
        Assert.False(parsed.IsNotification);
        Assert.Equal(120, parsed.GetParam("cols")!.Value.GetInt32());
        Assert.Equal(40, parsed.GetParam("rows")!.Value.GetInt32());
    }

    [Fact]
    public void RoundTrip_Response_SerializeThenParse()
    {
        var serialized = JsonRpcProtocol.SerializeResponse(7, new { sessionId = "s-123" });
        var parsed = JsonRpcProtocol.TryParseResponse(serialized);

        Assert.NotNull(parsed);
        Assert.Equal(7L, parsed.Id);
        Assert.False(parsed.IsError);
        Assert.Equal("s-123", parsed.Result!.Value.GetProperty("sessionId").GetString());
    }

    [Fact]
    public void RoundTrip_ErrorResponse_SerializeThenParse()
    {
        var serialized = JsonRpcProtocol.SerializeErrorResponse(10, JsonRpcProtocol.AuthRequired, "Auth needed");
        var parsed = JsonRpcProtocol.TryParseResponse(serialized);

        Assert.NotNull(parsed);
        Assert.Equal(10L, parsed.Id);
        Assert.True(parsed.IsError);
        Assert.Equal(JsonRpcProtocol.AuthRequired, parsed.Error!.Code);
        Assert.Equal("Auth needed", parsed.Error.Message);
    }

    [Fact]
    public void RoundTrip_Notification_SerializeThenParse()
    {
        var serialized = JsonRpcProtocol.SerializeNotification("output", new { data = "hello" });
        var parsed = JsonRpcProtocol.TryParseRequest(serialized);

        Assert.NotNull(parsed);
        Assert.True(parsed.IsNotification);
        Assert.Equal("output", parsed.Method);
        Assert.Equal("hello", parsed.GetStringParam("data"));
    }

    [Fact]
    public void GetParam_ExistingParam_ReturnsJsonElement()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"test","params":{"count":42,"active":true}}""";
        var request = JsonRpcProtocol.TryParseRequest(json)!;

        var count = request.GetParam("count");
        Assert.NotNull(count);
        Assert.Equal(42, count.Value.GetInt32());

        var active = request.GetParam("active");
        Assert.NotNull(active);
        Assert.True(active.Value.GetBoolean());
    }

    [Fact]
    public void GetParam_MissingParam_ReturnsNull()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"test","params":{"key":"val"}}""";
        var request = JsonRpcProtocol.TryParseRequest(json)!;

        Assert.Null(request.GetParam("nonexistent"));
    }

    [Fact]
    public void GetParam_NoParams_ReturnsNull()
    {
        var json = """{"jsonrpc":"2.0","id":1,"method":"test"}""";
        var request = JsonRpcProtocol.TryParseRequest(json)!;

        Assert.Null(request.GetParam("anything"));
    }

    [Fact]
    public void SerializeErrorResponse_WithData_IncludesData()
    {
        var response = JsonRpcProtocol.SerializeErrorResponse(
            1, JsonRpcProtocol.InvalidParams, "Bad params", new { field = "cols" });
        using var doc = JsonDocument.Parse(response);
        var error = doc.RootElement.GetProperty("error");

        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Equal("Bad params", error.GetProperty("message").GetString());
        Assert.Equal("cols", error.GetProperty("data").GetProperty("field").GetString());
    }

    [Fact]
    public void SerializeErrorResponse_WithoutData_OmitsData()
    {
        var response = JsonRpcProtocol.SerializeErrorResponse(1, JsonRpcProtocol.InternalError, "Oops");
        using var doc = JsonDocument.Parse(response);
        var error = doc.RootElement.GetProperty("error");

        Assert.False(error.TryGetProperty("data", out _));
    }

    [Fact]
    public void TryParseRequest_WhitespaceOnly_ReturnsNull()
    {
        Assert.Null(JsonRpcProtocol.TryParseRequest("   \t  "));
    }

    [Fact]
    public void TryParseResponse_ErrorWithMissingCode_DefaultsToInternalError()
    {
        var json = """{"jsonrpc":"2.0","id":1,"error":{"message":"something went wrong"}}""";
        var response = JsonRpcProtocol.TryParseResponse(json);

        Assert.NotNull(response);
        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InternalError, response.Error!.Code);
        Assert.Equal("something went wrong", response.Error.Message);
    }

    [Fact]
    public void TryParseResponse_ErrorWithMissingMessage_DefaultsToUnknownError()
    {
        var json = """{"jsonrpc":"2.0","id":1,"error":{"code":-32700}}""";
        var response = JsonRpcProtocol.TryParseResponse(json);

        Assert.NotNull(response);
        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.ParseError, response.Error!.Code);
        Assert.Equal("Unknown error", response.Error.Message);
    }

    [Fact]
    public void ErrorCodes_HaveCorrectValues()
    {
        Assert.Equal(-32700, JsonRpcProtocol.ParseError);
        Assert.Equal(-32600, JsonRpcProtocol.InvalidRequest);
        Assert.Equal(-32601, JsonRpcProtocol.MethodNotFound);
        Assert.Equal(-32602, JsonRpcProtocol.InvalidParams);
        Assert.Equal(-32603, JsonRpcProtocol.InternalError);
        Assert.Equal(-32000, JsonRpcProtocol.AuthRequired);
        Assert.Equal(-32001, JsonRpcProtocol.AuthFailed);
    }

    /// <summary>
    /// The reused meter the db.query budget runs on must count exactly what the protocol
    /// serializer writes — the budget tests depend on it to the byte. Values chosen to hit the
    /// encoder's escaping (quotes, control characters, HTML-sensitive characters, non-ASCII, a
    /// lone surrogate, an astral character) and values longer than the meter's scratch buffer,
    /// measured one after another on ONE meter so state carried between measurements shows.
    /// </summary>
    [Fact]
    public void Utf8LengthMeter_MatchesSerializedUtf8Length_ForEveryShape()
    {
        var long1 = new string('x', 10_000);
        var longEscaped = string.Concat(Enumerable.Repeat("\"<\né\U0001F600", 5_000));
        var values = new object[]
        {
            BeagleTerm.Capabilities.DbScalar.Null(),
            BeagleTerm.Capabilities.DbScalar.Text(""),
            BeagleTerm.Capabilities.DbScalar.Text("plain"),
            BeagleTerm.Capabilities.DbScalar.Text("q\"uote\\back\tTab\u0001ctl<html>&'amp"),
            BeagleTerm.Capabilities.DbScalar.Text("café 中文 \U0001F600 \ud800lone"),
            BeagleTerm.Capabilities.DbScalar.Text(long1),
            BeagleTerm.Capabilities.DbScalar.Text(longEscaped),
            BeagleTerm.Capabilities.DbScalar.TruncatedText("abc", 2_000_000),
            BeagleTerm.Capabilities.DbScalar.Real(3.141592653589793),
            BeagleTerm.Capabilities.DbScalar.Real(-0.0),
            BeagleTerm.Capabilities.DbScalar.Real(1e300),
            BeagleTerm.Capabilities.DbScalar.Integer("-9223372036854775808"),
            BeagleTerm.Capabilities.DbScalar.Blob(Convert.ToBase64String(new byte[] { 1, 2, 3, 250 }), 4, false),
            new BeagleTerm.Capabilities.DbColumn("col \"name\"", "TEXT"),
            new BeagleTerm.Capabilities.DbColumn("n", null),
            new BeagleTerm.Capabilities.DbRow([]),
            BeagleTerm.Capabilities.DbScalar.Text("short-after-long"),
        };

        var meter = new JsonRpcProtocol.Utf8LengthMeter();
        foreach (var value in values)
        {
            Assert.Equal(JsonRpcProtocol.SerializedUtf8Length(value), meter.Measure(value));
            // Generic T as the budget calls it (static type, not object) must agree too.
            if (value is BeagleTerm.Capabilities.DbScalar scalar)
                Assert.Equal(JsonRpcProtocol.SerializedUtf8Length(scalar), meter.Measure(scalar));
        }
    }
}
