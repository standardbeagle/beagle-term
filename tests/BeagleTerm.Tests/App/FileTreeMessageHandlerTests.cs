using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The file tree is answered for the session it names, under either spelling, and on its own
/// result events whatever goes wrong — it subscribes to nothing else, so a failure that reached
/// only the dispatcher's generic <c>error</c> left the tree waiting out its silence deadline.
/// </summary>
public sealed class FileTreeMessageHandlerTests
{
    private readonly RecordingTransport _transport = new();
    private readonly ConcurrentQueue<string?> _resolved = new();

    private Dictionary<string, Func<JsonElement, Task>> Routes(Func<string?, Task<ISessionBridge?>> resolve)
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new FileTreeMessageHandler(sender, id =>
        {
            _resolved.Enqueue(id);
            return resolve(id);
        }).Register((type, h) => routes[type] = h);
        return routes;
    }

    private (string Type, JsonElement Payload) Single()
    {
        using var doc = JsonDocument.Parse(Assert.Single(_transport.Snapshot()));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    [Theory]
    [InlineData("filetree:list", "filetree:listResult")]
    [InlineData("filetree:stat", "filetree:statResult")]
    [InlineData("filetree:watch", "filetree:watchResult")]
    [InlineData("filetree:unwatch", "filetree:unwatchResult")]
    public async Task ASessionNamedAsSessionId_IsTheSessionResolved(string type, string resultType)
    {
        var routes = Routes(_ => Task.FromResult<ISessionBridge?>(null));

        await routes[type](JsonDocument.Parse("""{ "sessionId": "sm-wsl", "path": "/", "correlationId": "c1" }""").RootElement);

        Assert.Equal(new[] { "sm-wsl" }, _resolved);
        var (replyType, payload) = Single();
        Assert.Equal(resultType, replyType);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task AResolveThatThrows_IsAnsweredOnTheRequestsOwnResultEvent()
    {
        var routes = Routes(_ => throw new InvalidOperationException("No local session (internal detail)"));

        await routes["filetree:list"](JsonDocument.Parse("""{ "path": "/", "correlationId": "c1" }""").RootElement);

        var (type, payload) = Single();
        Assert.Equal("filetree:listResult", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.False(string.IsNullOrEmpty(payload.GetProperty("error").GetString()));
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
