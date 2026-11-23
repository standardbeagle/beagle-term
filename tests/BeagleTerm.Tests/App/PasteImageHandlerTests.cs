using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>terminal:pasteImage</c>: a pasted image goes to the host of the terminal it was pasted into —
/// the one its session manager names — and the reply carries the path that host stored it under.
/// </summary>
public sealed class PasteImageHandlerTests
{
    private readonly RecordingTransport _transport = new();
    private readonly ConcurrentDictionary<string, FakeHost> _hosts = new();
    private readonly PasteImageHandler _handler;

    public PasteImageHandlerTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new PasteImageHandler(sender, id => Task.FromResult<ISessionBridge?>(
            id is not null && _hosts.TryGetValue(id, out var host) ? host : null));
    }

    private Task Send(string json) => _handler.HandleAsync(JsonDocument.Parse(json).RootElement);

    [Fact]
    public async Task StoresTheImageOnTheTerminalsOwnHost_AndRepliesWithThatHostsPath()
    {
        var local = _hosts["sm-local"] = new FakeHost("C:\\Users\\me\\pasted-images\\paste-1.png");
        var wsl = _hosts["sm-wsl"] = new FakeHost("/home/me/.config/beagleterm/pasted-images/paste-1.png");

        await Send("""{ "correlationId": "c1", "sessionManagerId": "sm-wsl", "data": "AQID", "mimeType": "image/png" }""");

        var reply = _transport.Single("terminal:pasteImage:result");
        Assert.Equal("/home/me/.config/beagleterm/pasted-images/paste-1.png", reply.GetProperty("path").GetString());
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal([PasteCapabilityMethods.SaveImage], wsl.Requests);
        Assert.Empty(local.Requests);
        Assert.Equal(new SaveImageRequest("AQID", "image/png"), wsl.LastRequest);
    }

    [Fact]
    public async Task WithoutASessionManager_RefusesRatherThanStoringOnTheLocalDefault()
    {
        var local = _hosts["local"] = new FakeHost("x");

        await Send("""{ "correlationId": "c2", "data": "AQID", "mimeType": "image/png" }""");

        var error = _transport.Single("terminal:pasteImage:error");
        Assert.Equal("c2", error.GetProperty("correlationId").GetString());
        Assert.Empty(local.Requests);
    }

    [Fact]
    public async Task AnUnknownHost_IsAnErrorWithTheRequestsIds()
    {
        await Send("""{ "correlationId": "c3", "sessionManagerId": "gone", "data": "AQID", "mimeType": "image/png" }""");

        var error = _transport.Single("terminal:pasteImage:error");
        Assert.Equal("c3", error.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task AnOlderDaemon_IsReportedAsNeedingAnUpdate_NotAsMethodNotFound()
    {
        _hosts["sm-ssh"] = new FakeHost("x") { Error = new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found") };

        await Send("""{ "correlationId": "c4", "sessionManagerId": "sm-ssh", "data": "AQID", "mimeType": "image/png" }""");

        var message = _transport.Single("terminal:pasteImage:error").GetProperty("error").GetString();
        Assert.Contains("too old", message);
    }

    private sealed class FakeHost(string path) : ISessionBridge
    {
        private readonly ConcurrentQueue<string> _requests = new();
        public string[] Requests => _requests.ToArray();
        public SaveImageRequest? LastRequest { get; private set; }
        public JsonRpcError? Error { get; init; }
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _requests.Enqueue(method);
            LastRequest = (SaveImageRequest)@params!;
            return Task.FromResult(Error is not null
                ? new JsonRpcResponse(1, null, Error)
                : new JsonRpcResponse(1, JsonSerializer.SerializeToElement(new SaveImageResponse(path, 3)), null));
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
