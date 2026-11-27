using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.CodeIntel;

/// <summary>
/// <c>code:*</c>: a request goes to the host of the session manager it names, the daemon's answer
/// arrives flattened under <c>code:&lt;x&gt;:result</c> with the request's ids, and every failure is a
/// <c>code:&lt;x&gt;:error</c> carrying those ids — never a silence the frontend times out on.
/// </summary>
public sealed class CodeIntelMessageHandlerTests
{
    private readonly RecordingTransport _transport = new();
    private readonly ConcurrentDictionary<string, FakeBridge> _hosts = new();
    private readonly CodeIntelMessageHandler _handler;

    public CodeIntelMessageHandlerTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new CodeIntelMessageHandler(sender, id => Task.FromResult<ISessionBridge?>(
            id is not null && _hosts.TryGetValue(id, out var host) ? host : null));
    }

    private Task Send(string message, string json)
        => _handler.HandleAsync(message, CodeIntelMessageHandler.Methods[message], JsonDocument.Parse(json).RootElement);

    [Fact]
    public void EveryDaemonMethod_HasAFrontendMessage()
    {
        Assert.Equal(CodeIntelCapabilityMethods.All.Order(), CodeIntelMessageHandler.Methods.Values.Order());
        Assert.All(CodeIntelMessageHandler.Methods.Keys, k => Assert.StartsWith("code:", k));
    }

    [Fact]
    public async Task RoutesToTheNamedHost_ForwardsTheQuestionWithoutIds_AndFlattensTheAnswer()
    {
        var local = _hosts["sm-local"] = new FakeBridge("""{ "available": true, "hits": [] }""");
        var wsl = _hosts["sm-wsl"] = new FakeBridge("""{ "available": true, "provider": "lci", "hits": [ { "path": "src/a.py", "line": 3 } ] }""");

        await Send("code:search", """{ "correlationId": "c1", "sessionManagerId": "sm-wsl", "root": "/home/me/p", "query": "helper" }""");

        var reply = _transport.Single("code:search:result");
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal("lci", reply.GetProperty("provider").GetString());
        Assert.Equal("src/a.py", reply.GetProperty("hits")[0].GetProperty("path").GetString());
        Assert.Empty(local.Requests);
        var (method, parameters) = Assert.Single(wsl.Requests);
        Assert.Equal(CodeIntelCapabilityMethods.Search, method);
        Assert.Equal("""{"root":"/home/me/p","query":"helper"}""", parameters);
    }

    [Fact]
    public async Task AnUnavailableAnswer_IsAResult_NotAnError()
    {
        _hosts["sm"] = new FakeBridge("""{ "available": false, "reason": "noProvider", "hint": "install lci" }""");

        await Send("code:summary", """{ "correlationId": "c2", "sessionManagerId": "sm", "root": "/p" }""");

        var reply = _transport.Single("code:summary:result");
        Assert.False(reply.GetProperty("available").GetBoolean());
        Assert.Equal("install lci", reply.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task WithoutARoot_IsAnErrorWithTheRequestsIds()
    {
        await Send("code:status", """{ "correlationId": "c3", "sessionManagerId": "sm" }""");

        Assert.Equal("c3", _transport.Single("code:status:error").GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task AnUnknownHost_IsAnErrorWithTheRequestsIds()
    {
        await Send("code:outline", """{ "correlationId": "c4", "sessionManagerId": "gone", "root": "/p", "path": "a.py" }""");

        Assert.Equal("c4", _transport.Single("code:outline:error").GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task ADaemonError_CarriesItsMessage_AndAnOlderDaemonSaysToUpdate()
    {
        _hosts["new"] = new FakeBridge(null) { Error = new JsonRpcError(CodeIntelErrors.ProviderFailed, "The code index could not answer") };
        _hosts["old"] = new FakeBridge(null) { Error = new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found") };

        await Send("code:symbols", """{ "correlationId": "c5", "sessionManagerId": "new", "root": "/p" }""");
        await Send("code:modules", """{ "correlationId": "c6", "sessionManagerId": "old", "root": "/p" }""");

        Assert.Equal("The code index could not answer", _transport.Single("code:symbols:error").GetProperty("error").GetString());
        Assert.Contains("too old", _transport.Single("code:modules:error").GetProperty("error").GetString());
    }

    private sealed class FakeBridge(string? result) : ISessionBridge
    {
        private readonly ConcurrentQueue<(string, string)> _requests = new();
        public (string Method, string Params)[] Requests => [.. _requests];
        public JsonRpcError? Error { get; init; }
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _requests.Enqueue((method, JsonSerializer.Serialize(@params)));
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
