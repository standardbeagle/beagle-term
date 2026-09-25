using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

public sealed class DbMessageHandlerTests
{
    [Fact]
    public async Task Register_ExposesRoutesOnceAndPreservesSessionAndCorrelation()
    {
        using var rpc = JsonDocument.Parse("""{"connectionId":"opaque-handle"}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, rpc.RootElement.Clone(), null));
        var transport = new RecordingTransport();
        var handler = CreateHandler(transport, _ => Task.FromResult<ISessionBridge?>(bridge));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();

        handler.Register((name, route) => routes.Add(name, route));

        Assert.Equal(new[] { "db:close", "db:connect", "db:query", "db:schema" }, routes.Keys.Order());
        // DbConnectRequest requires a fully-qualified path, and "C:\data\app.db" is only fully
        // qualified on Windows — hardcoding it made this pass locally and throw on Linux CI.
        var dbPath = Path.GetFullPath(Path.Combine("data", "app.db"));
        using var payload = JsonDocument.Parse(
            $$"""{"sessionId":"session-7","correlationId":"request-9","path":{{JsonSerializer.Serialize(dbPath)}}}""");
        await routes["db:connect"](payload.RootElement);
        using var message = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("db:connect:result", message.RootElement.GetProperty("type").GetString());
        var result = message.RootElement.GetProperty("payload");
        Assert.Equal("opaque-handle", result.GetProperty("result").GetProperty("connectionId").GetString());
        Assert.Equal("session-7", result.GetProperty("sessionId").GetString());
        Assert.Equal("request-9", result.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Close_RoutesToTheNamedSessionAndEchoesBothIds()
    {
        using var rpc = JsonDocument.Parse("""{"closed":true}""");
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, rpc.RootElement.Clone(), null));
        var transport = new RecordingTransport();
        string? resolved = null;
        var routes = Register(CreateHandler(transport, id => { resolved = id; return Task.FromResult<ISessionBridge?>(bridge); }));
        using var payload = JsonDocument.Parse(
            """{"sessionManagerId":"sm-4","correlationId":"request-5","connectionId":"opaque-1"}""");

        await routes["db:close"](payload.RootElement);

        Assert.Equal("sm-4", resolved);
        Assert.Equal(DbCapabilityMethods.Close, Assert.Single(bridge.SentRequests).Method);
        var result = Payload(Assert.Single(transport.Messages));
        Assert.True(result.GetProperty("result").GetProperty("closed").GetBoolean());
        Assert.Equal("request-5", result.GetProperty("correlationId").GetString());
        // Every id the request carried comes back (correlation-ids rule): the legacy requestId
        // spelling and the sessionManagerId it was routed by, not just the correlationId.
        Assert.Equal("request-5", result.GetProperty("requestId").GetString());
        Assert.Equal("sm-4", result.GetProperty("sessionManagerId").GetString());
    }

    [Theory]
    [InlineData("{\"sessionId\":42}", "invalidSession")]
    [InlineData("{\"sessionId\":\"missing\"}", "invalidSession")]
    public async Task Handler_InvalidSessionFailsClosed(string json, string expectedKind)
    {
        var transport = new RecordingTransport();
        var calls = 0;
        var handler = CreateHandler(transport, _ => { calls++; return Task.FromResult<ISessionBridge?>(null); });
        var routes = Register(handler);
        using var payload = JsonDocument.Parse(json);

        await routes["db:schema"](payload.RootElement);

        var error = Payload(transport.Messages[0]).GetProperty("error");
        Assert.Equal(expectedKind, error.GetProperty("kind").GetString());
        Assert.Equal(json.Contains("42"), calls == 0);
    }

    [Fact]
    public async Task Handler_BridgeFailureDoesNotLeakExceptionDetails()
    {
        var transport = new RecordingTransport();
        var handler = CreateHandler(transport, _ => Task.FromException<ISessionBridge?>(
            new IOException("C:\\secret\\customer.db")));
        var routes = Register(handler);
        using var payload = JsonDocument.Parse("""{"connectionId":"opaque","correlationId":"request-3"}""");

        await routes["db:schema"](payload.RootElement);

        var result = Payload(transport.Messages[0]);
        Assert.Equal("bridgeFailure", result.GetProperty("error").GetProperty("kind").GetString());
        Assert.Equal("request-3", result.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("secret", result.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static DbMessageHandler CreateHandler(RecordingTransport transport,
        Func<string?, Task<ISessionBridge?>> resolver) => new(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), resolver);

    private static Dictionary<string, Func<JsonElement, Task>> Register(DbMessageHandler handler)
    {
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes.Add(name, route));
        return routes;
    }

    private static JsonElement Payload(string message) =>
        JsonDocument.Parse(message).RootElement.GetProperty("payload").Clone();

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
