using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.StartPage;

/// <summary><c>start:found</c>, the window's side of the start page: the session server's answer as it is, and each way there is none.</summary>
public sealed class StartMessageHandlerTests
{
    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Sent { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Sent.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>A session server that gives one answer, or knows no such method.</summary>
    private sealed class OneAnswer(string? result) : ISessionBridge
    {
        public string? Asked { get; private set; }
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Assert.Equal(StartCapabilityMethods.Found, method);
            Asked = JsonSerializer.Serialize(@params);
            return Task.FromResult(result is null
                ? new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"))
                : new JsonRpcResponse(1L, JsonDocument.Parse(result).RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private readonly RecordingTransport _transport = new();

    private async Task<(string Type, JsonElement Payload)> Ask(OneAnswer? bridge, string payload = """{ "correlationId": "c1" }""")
    {
        var handler = new StartMessageHandler(
            new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            _ => bridge is null ? Task.FromException<ISessionBridge>(new IOException("/secret/path refused")) : Task.FromResult<ISessionBridge>(bridge));
        await handler.HandleAsync(JsonDocument.Parse(payload).RootElement.Clone()).WaitAsync(TestTimeouts.Hang);
        using var reply = JsonDocument.Parse(Assert.Single(_transport.Sent));
        Assert.Equal("c1", reply.RootElement.GetProperty("payload").GetProperty("correlationId").GetString());
        return (reply.RootElement.GetProperty("type").GetString()!, reply.RootElement.GetProperty("payload").Clone());
    }

    [Fact]
    public async Task TheAnswer_IsPassedOnAsItIs()
    {
        var bridge = new OneAnswer("""
            {"runId":"r","revision":4,"settled":true,"complete":false,"sources":[{"id":"wsl","state":"timedOut"}],
             "entries":[{"id":"ssh:web","source":"ssh","name":"web","uri":"workspace://web"}]}
            """);
        var (type, payload) = await Ask(bridge, """{ "correlationId": "c1", "runId": "r", "after": 3, "retry": "wsl" }""");
        Assert.Equal("start:found:result", type);
        Assert.Equal(4, payload.GetProperty("revision").GetInt64());
        Assert.Equal("timedOut", payload.GetProperty("sources")[0].GetProperty("state").GetString());
        Assert.Equal("workspace://web", payload.GetProperty("entries")[0].GetProperty("uri").GetString());
        using var sent = JsonDocument.Parse(bridge.Asked!);
        Assert.Equal(("r", 3L, "wsl"), (sent.RootElement.GetProperty("runId").GetString(), sent.RootElement.GetProperty("after").GetInt64(), sent.RootElement.GetProperty("retry").GetString()));
    }

    [Fact]
    public async Task WhenTheSessionServerCannotBeReached_ThePageIsTold_AndNothingInternalWithIt()
    {
        var (type, payload) = await Ask(null);
        Assert.Equal("start:found:error", type);
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("error").GetString()));
        Assert.DoesNotContain("secret", payload.GetRawText());
    }

    [Fact]
    public async Task AnOlderSessionServer_IsNamedAsTheReason()
    {
        var (type, payload) = await Ask(new OneAnswer(null));
        Assert.Equal("start:found:error", type);
        Assert.Contains("too old", payload.GetProperty("error").GetString());
    }
}
