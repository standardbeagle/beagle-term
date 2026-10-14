using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>getHistory</c> resolves the session the request named, or the local one when it named
/// none. Both failure modes are the request's own problem and are answered on its correlation
/// id with an allowlisted message — never with the exception text, and never by escaping into
/// the dispatcher's generic <c>handler_error</c>.
/// </summary>
public sealed class HistoryHandlerTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly MessageDispatcher _dispatcher;
    private readonly SessionManager _sessionManager = new();
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly SessionContextManager _contextManager;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public HistoryHandlerTests()
    {
        _dispatcher = new MessageDispatcher(_transport);
        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
        // A WSL session exists, so the manager is not empty — but nothing is registered as local.
        _contextManager.RegisterBridgeSession("wsl-1", new WslTransportConfig { Distro = "Ubuntu" });

        var handler = new HistoryHandler(_dispatcher.Sender, _contextManager);
        handler.Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _dispatcher.Dispose();
    }

    private async Task<JsonElement> ErrorReplyFor(string payloadJson)
    {
        await _routes["getHistory"](JsonDocument.Parse(payloadJson).RootElement);
        var raw = Assert.Single(_transport.Messages);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("getHistory:error", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("payload").Clone();
    }

    [Fact]
    public async Task NoSessionNamed_NoLocalSessionYet_RepliesAllowlistedErrorOnCorrelationId()
    {
        var payload = await ErrorReplyFor("""{ "correlationId": "corr-h1" }""");

        Assert.Equal("corr-h1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(HandlerErrors.NoLocalSessionYet, payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task UnknownSessionNamed_RepliesWithTheIdItWasGiven()
    {
        var payload = await ErrorReplyFor("""{ "correlationId": "corr-h2", "sessionId": "no-such" }""");

        Assert.Equal("corr-h2", payload.GetProperty("correlationId").GetString());
        Assert.Contains("no-such", payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// A request that names its session as <c>sessionManagerId</c> means that session. Only
    /// <c>sessionId</c> was read, so it was answered for the LOCAL session instead.
    /// </summary>
    [Fact]
    public async Task SessionNamedAsSessionManagerId_IsTheSessionResolved()
    {
        var payload = await ErrorReplyFor("""{ "correlationId": "corr-h3", "sessionManagerId": "no-such-sm" }""");

        Assert.Contains("no-such-sm", payload.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("env:list", """{ "correlationId": "corr-e1", "sessionManagerId": "no-such-sm" }""")]
    [InlineData("env:set", """{ "correlationId": "corr-e1", "sessionManagerId": "no-such-sm", "name": "A", "value": "1" }""")]
    [InlineData("env:delete", """{ "correlationId": "corr-e1", "sessionManagerId": "no-such-sm", "name": "A" }""")]
    public async Task Environment_SessionNamedAsSessionManagerId_IsTheSessionResolved(string type, string payloadJson)
    {
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new EnvironmentHandler(_dispatcher.Sender, _contextManager, new JsonSerializerOptions())
            .Register((t, h) => routes[t] = h);

        await routes[type](JsonDocument.Parse(payloadJson).RootElement);

        var raw = Assert.Single(_transport.Messages);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal($"{type}:error", doc.RootElement.GetProperty("type").GetString());
        Assert.Contains("no-such-sm", doc.RootElement.GetProperty("payload").GetProperty("error").GetString());
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }
}
