using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Api;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.Http;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary><c>http.*</c> over the wire: shapes, validation before use, and the secret rule end to end.</summary>
public sealed class HttpClientRpcHandlerTests : IDisposable
{
    private const string SecretValue = "wire-secret-987";
    private readonly string _root = Directory.CreateTempSubdirectory("beagle-http-rpc-").FullName;
    private readonly HttpClientRpcHandler _handler;

    public HttpClientRpcHandlerTests()
    {
        var api = new ApiService(new EchoHandler());
        _handler = new HttpClientRpcHandler(
            new HttpClientStore(_root, t => t.Contains(SecretValue, StringComparison.Ordinal)),
            new HttpRequestRunner(api, n => n == "TOKEN" ? SecretValue : null, t => t.Replace(SecretValue, "[held]")));
    }

    public void Dispose()
    {
        _handler.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Parse_AnswersTheDecision()
    {
        var yes = await Dispatch(HttpCapabilityMethods.Parse, new { commandLine = "curl -k https://x.test" });
        Assert.True(yes.GetProperty("result").GetProperty("widget").GetBoolean());
        Assert.True(yes.GetProperty("result").GetProperty("request").GetProperty("insecure").GetBoolean());

        var no = await Dispatch(HttpCapabilityMethods.Parse, new { commandLine = "curl -o f https://x.test" });
        Assert.False(no.GetProperty("result").GetProperty("widget").GetBoolean());
        Assert.False(string.IsNullOrEmpty(no.GetProperty("result").GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task Format_RedactsByDefault()
    {
        var request = new { url = "https://x.test", headers = new[] { new { name = "Authorization", value = "Bearer abc", enabled = true } } };
        var redacted = await Dispatch(HttpCapabilityMethods.Format, new { request });
        Assert.DoesNotContain("abc", redacted.GetProperty("result").GetProperty("commandLine").GetString());
        var full = await Dispatch(HttpCapabilityMethods.Format, new { request, includeCredentials = true });
        Assert.Contains("Bearer abc", full.GetProperty("result").GetProperty("commandLine").GetString());
    }

    [Fact]
    public async Task Send_WithAnEnvironment_NeverPutsTheSecretOnTheWire()
    {
        var saved = await Dispatch(HttpCapabilityMethods.EnvironmentsSave, new
        {
            environment = new { name = "dev", variables = new[] { new { name = "tok", value = "{{secret:TOKEN}}", enabled = true } } },
        });
        Assert.True(saved.GetProperty("result").GetProperty("saved").GetBoolean());

        var reply = await Dispatch(HttpCapabilityMethods.Send, new
        {
            request = new { url = "https://echo.test", headers = new[] { new { name = "Authorization", value = "Bearer {{tok}}", enabled = true } } },
            environment = "dev",
        });

        var text = reply.GetRawText();
        Assert.DoesNotContain(SecretValue, text);
        Assert.Equal(200, reply.GetProperty("result").GetProperty("response").GetProperty("status").GetInt32());
        Assert.Equal("Bearer {{tok}}", reply.GetProperty("result").GetProperty("request").GetProperty("headers")[0].GetProperty("value").GetString());
        Assert.DoesNotContain(SecretValue, File.ReadAllText(Path.Combine(_root, HttpClientStore.EnvironmentsFile)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"request\":{\"url\":\"\"}}")]
    [InlineData("{\"request\":{\"url\":\"https://x\",\"body\":{\"mode\":\"weird\"}}}")]
    [InlineData("{\"request\":{\"url\":\"https://x\",\"timeoutSeconds\":-1}}")]
    [InlineData("{\"request\":\"not an object\"}")]
    public async Task Send_RefusesABadRequest_BeforeSending(string parameters)
    {
        var reply = await DispatchRaw(HttpCapabilityMethods.Send, parameters);
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Send_RefusesTooManyRows()
    {
        var rows = Enumerable.Range(0, HttpClientRpcHandler.MaxRows + 1).Select(i => new { name = "h" + i, value = "v", enabled = true });
        var reply = await Dispatch(HttpCapabilityMethods.Send, new { request = new { url = "https://x.test", headers = rows } });
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UnknownEnvironment_IsAnError()
    {
        var reply = await Dispatch(HttpCapabilityMethods.Send, new { request = new { url = "https://x.test" }, environment = "missing" });
        Assert.Equal("No such environment on this host", reply.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Collections_ListSaveDelete()
    {
        var empty = await Dispatch(HttpCapabilityMethods.CollectionsList, new { });
        Assert.Equal(0, empty.GetProperty("result").GetProperty("items").GetArrayLength());

        await Dispatch(HttpCapabilityMethods.CollectionsSave, new
        {
            collection = new { name = "api", items = new[] { new { name = "me", folder = "", request = new { url = "https://x.test/me" } } } },
        });
        var listed = await Dispatch(HttpCapabilityMethods.CollectionsList, new { });
        Assert.Equal("api", listed.GetProperty("result").GetProperty("items")[0].GetProperty("name").GetString());

        var deleted = await Dispatch(HttpCapabilityMethods.CollectionsDelete, new { name = "api" });
        Assert.True(deleted.GetProperty("result").GetProperty("deleted").GetBoolean());
    }

    private Task<JsonElement> Dispatch(string method, object parameters) => DispatchRaw(method, JsonSerializer.Serialize(parameters));

    private async Task<JsonElement> DispatchRaw(string method, string parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{parameters}}}";
        await _handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }

    private sealed class EchoHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("auth=" + request.Headers.Authorization, Encoding.UTF8, "text/plain"),
            });
    }
}
