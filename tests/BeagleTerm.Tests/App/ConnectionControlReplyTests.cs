using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The by-key connection controls are how a user gets out of a connect that will not finish, and
/// each one answers. They used to return silently on success, so a cancel could not be told from
/// a cancel that never arrived.
/// </summary>
public sealed class ConnectionControlReplyTests : IDisposable
{
    private readonly List<string> _messages = new();
    private readonly SessionManager _sessionManager = new();
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly SessionContextManager _contextManager;
    private readonly PtySessionManager _ptySessionManager = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ConnectionControlReplyTests()
    {
        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
        var sender = new MessageSender(new Transport(_messages),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        new ConnectionHandler(sender, _contextManager, _ptySessionManager, transportResolver: new Resolver())
            .Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _ptySessionManager.Dispose();
    }

    [Theory]
    [InlineData("workspace:cancel")]
    [InlineData("connection:cancelReconnect")]
    [InlineData("connection:reconnect")]
    [InlineData("connection:detach")]
    public async Task EachControl_AnswersOnItsResultChannel_WithTheRequestsIds(string type)
    {
        await _routes[type](JsonDocument.Parse("""{ "connectionKey": "user@host:22", "correlationId": "c1" }""").RootElement);

        using var doc = JsonDocument.Parse(Assert.Single(_messages));
        Assert.Equal($"{type}:result", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("user@host:22", payload.GetProperty("connectionKey").GetString());
    }

    private sealed class Resolver : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => null;
        public bool IsRemoteDaemon(TransportConfig? config) => false;
        public bool TriggerReconnect(string connectionKey) => true;
        public bool CancelConnect(string connectionKey) => true;
    }

    private sealed class Transport(List<string> messages) : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { lock (messages) messages.Add(message); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
