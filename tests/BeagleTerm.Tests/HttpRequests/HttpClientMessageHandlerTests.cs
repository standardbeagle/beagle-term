using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// <c>http:*</c> in the GUI: relayed to the named session's host and answered with the request's ids;
/// a request that names no session is refused, never sent from the GUI's own machine.
/// </summary>
public sealed class HttpClientMessageHandlerTests
{
    private readonly RecordingTransport _transport = new();
    private readonly ConcurrentDictionary<string, FakeBridge> _hosts = new();
    private readonly HttpClientMessageHandler _handler;

    public HttpClientMessageHandlerTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new HttpClientMessageHandler(sender, id => Task.FromResult<ISessionBridge?>(
            id is not null && _hosts.TryGetValue(id, out var host) ? host : null));
    }

    private Task Send(string message, string json)
        => _handler.HandleAsync(message, HttpClientMessageHandler.Methods[message], JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Messages_AreDomainAction_AndMapToHttpMethods()
    {
        Assert.All(HttpClientMessageHandler.Methods, kv =>
        {
            Assert.StartsWith("http:", kv.Key);
            Assert.StartsWith("http.", kv.Value);
        });
        Assert.Contains(HttpCapabilityMethods.Send, HttpClientMessageHandler.Methods.Values);
    }

    [Fact]
    public async Task RoutesToTheNamedHost_WithoutIds_AndEchoesTheCorrelation()
    {
        var wsl = _hosts["sm-wsl"] = new FakeBridge("""{ "response": { "status": 201 } }""");

        await Send("http:send", """{ "correlationId": "c1", "sessionManagerId": "sm-wsl", "request": { "url": "https://x.test" } }""");

        var reply = _transport.Single("http:send:result");
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal(201, reply.GetProperty("response").GetProperty("status").GetInt32());
        var (method, parameters) = Assert.Single(wsl.Requests);
        Assert.Equal(HttpCapabilityMethods.Send, method);
        Assert.Equal("""{"request":{"url":"https://x.test"}}""", parameters);
    }

    [Fact]
    public async Task WithoutASession_IsRefused()
    {
        await Send("http:send", """{ "correlationId": "c2", "request": { "url": "https://x.test" } }""");
        Assert.Equal("c2", _transport.Single("http:send:error").GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task ADaemonError_IsRelayed()
    {
        _hosts["sm"] = new FakeBridge(null) { Error = new JsonRpcError(JsonRpcProtocol.InvalidParams, "A URL is required") };
        await Send("http:format", """{ "correlationId": "c3", "sessionManagerId": "sm", "request": {} }""");
        Assert.Equal("A URL is required", _transport.Single("http:format:error").GetProperty("error").GetString());
    }

    private static readonly JsonRpcResponse NoSuchMethod = new(1, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"));

    private static JsonRpcResponse Answered(string json) => new(1, JsonDocument.Parse(json).RootElement.Clone(), null);

    [Fact]
    public async Task SavingARequest_OnAHostFromBeforeTheMethod_PutsItIntoTheHostsOwnCollection()
    {
        var old = _hosts["sm"] = new FakeBridge(null)
        {
            Answers = method => method switch
            {
                HttpCapabilityMethods.CollectionsList => Answered(
                    """{ "items": [{ "name": "api", "items": [{ "id": "1", "name": "a", "folder": "f", "request": { "url": "https://x.test/a" } }, { "id": "2", "name": "b", "request": { "url": "https://x.test/b" }, "later": 7 }] }] }"""),
                HttpCapabilityMethods.CollectionsSave => Answered("""{ "saved": true }"""),
                _ => NoSuchMethod,
            },
        };

        await Send("http:saveRequest",
            """{ "correlationId": "c4", "sessionManagerId": "sm", "collection": "api", "item": { "id": "", "name": "a", "folder": "", "request": { "url": "https://x.test/new" } } }""");

        Assert.True(_transport.Single("http:saveRequest:result").GetProperty("saved").GetBoolean());
        var (_, saved) = Assert.Single(old.Requests, r => r.Method == HttpCapabilityMethods.CollectionsSave);
        Assert.Equal(
            """{"collection":{"name":"api","items":[{"id":"1","name":"a","folder":"f","request":{"url":"https://x.test/new"}},{"id":"2","name":"b","request":{"url":"https://x.test/b"},"later":7}]}}""",
            saved);
    }

    [Fact]
    public async Task SavingARequest_OnAHostFromBeforeTheMethod_SavesNothingOverAListItCouldNotRead()
    {
        var old = _hosts["sm"] = new FakeBridge(null)
        {
            Answers = method => method == HttpCapabilityMethods.CollectionsList
                ? Answered("""{ "items": [], "problem": "collections.json could not be read" }""")
                : NoSuchMethod,
        };
        await Send("http:saveRequest",
            """{ "correlationId": "c5", "sessionManagerId": "sm", "collection": "api", "item": { "name": "a", "request": { "url": "https://x.test" } } }""");
        Assert.Contains("could not be read", _transport.Single("http:saveRequest:error").GetProperty("error").GetString());
        Assert.DoesNotContain(old.Requests, r => r.Method == HttpCapabilityMethods.CollectionsSave);
    }

    private sealed class FakeBridge(string? result) : ISessionBridge
    {
        public Func<string, JsonRpcResponse>? Answers { get; init; }
        private readonly ConcurrentQueue<(string, string)> _requests = new();
        public (string Method, string Params)[] Requests => [.. _requests];
        public JsonRpcError? Error { get; init; }
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _requests.Enqueue((method, JsonSerializer.Serialize(@params)));
            if (Answers is not null) return Task.FromResult(Answers(method));
            return Task.FromResult(Error is not null
                ? new JsonRpcResponse(1, null, Error)
                : new JsonRpcResponse(1, JsonDocument.Parse(result!).RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public JsonElement Single(string type)
            => Assert.Single(_messages
                .Select(raw => JsonDocument.Parse(raw).RootElement)
                .Where(m => m.GetProperty("type").GetString() == type)
                .Select(m => m.GetProperty("payload").Clone()));
    }
}
