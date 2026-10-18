using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>workspace:openTab</c>'s SUCCESS reply is a broadcast, and a second window restoring the
/// same layout sends openTab for the same process ids — the request's correlation id is the only
/// thing that says which window asked. The error paths were tested; the success path was not.
/// </summary>
public sealed class WorkspaceOpenTabReplyTests
{
    [Fact]
    public async Task OpenTab_Success_EchoesTheRequestsIds_OnSessionCreated()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var wsl = new AnsweringBridgeManager();
        var unused = new AnsweringBridgeManager();
        using var sessions = new SessionManager();
        using var contexts = new SessionContextManager(sessions, unused, wsl);
        using var handler = new WorkspaceMessageHandler(sender, null!, contexts,
            new TransportResolver(unused, wsl),
            new ConcurrentDictionary<string, int?>(), new ConcurrentDictionary<string, long>(),
            new ConcurrentDictionary<string, byte>());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["workspace:openTab"](JsonDocument.Parse("""
            { "host": "wsl://Ubuntu", "sessionManagerId": "sm-7", "processId": "proc-7", "correlationId": "corr-open" }
            """).RootElement).WaitAsync(TimeSpan.FromSeconds(30));

        var created = transport.Payloads("session:created").Single();
        Assert.Equal("corr-open", created.GetProperty("correlationId").GetString());
        Assert.Equal("proc-7", created.GetProperty("processId").GetString());
        Assert.Equal("sm-7", created.GetProperty("sessionId").GetString());
        Assert.Equal("wsl://Ubuntu", created.GetProperty("host").GetString());
        Assert.True(contexts.IsRegistered("sm-7"));
    }

    private sealed class AnsweringBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult<ISessionBridge>(new OkBridge());
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class OkBridge : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1L, JsonDocument.Parse("""{ "sessions": [] }""").RootElement.Clone(), null));
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => _messages.Enqueue(message);
        public IEnumerable<JsonElement> Payloads(string type) => _messages
            .Select(m => JsonDocument.Parse(m).RootElement)
            .Where(m => m.GetProperty("type").GetString() == type)
            .Select(m => m.GetProperty("payload").Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
