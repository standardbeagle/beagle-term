using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>pty:resolveLaunch</c> for a session that has ended: refused with the code the page reconnects on and
/// the request's own ids, whether its host said so or this backend does not know it (a backend restart).
/// </summary>
public sealed class PtyResolveLaunchSessionEndedTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly MessageDispatcher _dispatcher;
    private readonly FakeBridgeManager _bridges = new();
    private readonly SessionContextManager _contexts;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public PtyResolveLaunchSessionEndedTests()
    {
        _dispatcher = new MessageDispatcher(_transport);
        _contexts = new SessionContextManager(_bridges, _bridges);
        _contexts.RegisterBridgeSession("sm-known", new WslTransportConfig { Distro = "Ubuntu" });
        new PtyMessageHandler(_dispatcher.Sender, null!, _contexts, new ConcurrentDictionary<string, bool>())
            .Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _contexts.Dispose();
        _dispatcher.Dispose();
    }

    private async Task<JsonElement> Ask(string sessionManagerId)
    {
        await _routes["pty:resolveLaunch"](JsonSerializer.SerializeToElement(
            new { command = "cdsp", sessionManagerId, correlationId = "c1" })).WaitAsync(TestTimeouts.Hang);
        var message = JsonDocument.Parse(Assert.Single(_transport.Messages)).RootElement;
        Assert.Equal("pty:resolveLaunch:error", message.GetProperty("type").GetString());
        return message.GetProperty("payload");
    }

    [Theory]
    [InlineData("sm-known", 1)]
    [InlineData("sm-this-backend-never-saw", 0)]
    public async Task AnEndedSession_IsRefusedWithItsCodeAndTheRequestsIds(string sessionManagerId, int asked)
    {
        _bridges.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.InvalidParams,
            "Session manager not found",
            JsonDocument.Parse("""{"sessionManagerId":"sm-known","daemonInstanceId":"d2"}""").RootElement)));

        var payload = await Ask(sessionManagerId);

        Assert.Equal(BridgeRefusals.SessionManagerGoneCode, payload.GetProperty("code").GetString());
        Assert.Equal(SessionEndedException.Text, payload.GetProperty("error").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(sessionManagerId, payload.GetProperty("sessionManagerId").GetString());
        // An id this backend does not know is asked of no host at all, this computer's included.
        Assert.Equal(asked, _bridges.Bridge.SentRequests.Count);
    }

    // Another refusal is not proof that the session ended: no code, so the page does not reconnect a live tab.
    [Fact]
    public async Task AnotherRefusal_CarriesNoCode()
    {
        _bridges.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null,
            new JsonRpcError(JsonRpcProtocol.InternalError, "Session manager not found")));

        Assert.False((await Ask("sm-known")).TryGetProperty("code", out _));
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = [];
#pragma warning disable CS0067 // Required by the interface; nothing is received here
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
