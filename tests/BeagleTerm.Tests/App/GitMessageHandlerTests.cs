using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// GitMessageHandler must route on <see cref="RequestIds.RoutingSessionId"/>
/// (sessionManagerId ?? sessionId), per AGENTS.md and the correlation-ids rule: git:*
/// historically called a session-manager id "sessionId" on the wire, and a handler that only
/// read that one field silently ran against the local default when only sessionManagerId was
/// sent.
/// </summary>
public sealed class GitMessageHandlerTests
{
    [Fact]
    public async Task ForwardAsync_PrefersSessionManagerIdOverSessionId()
    {
        string? seen = null;
        var transport = new RecordingTransport();
        var handler = new GitMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            sessionId =>
            {
                seen = sessionId;
                return Task.FromResult<(ISessionBridge Bridge, string? Cwd)?>(null);
            });
        var routes = Register(handler);
        using var payload = JsonDocument.Parse(
            """{"sessionManagerId":"sm-1","sessionId":"legacy-2","correlationId":"c1"}""");

        await routes["git:statusRefresh"](payload.RootElement);

        Assert.Equal("sm-1", seen);
        var result = Payload(transport.Messages[0]);
        Assert.Equal("sm-1", result.GetProperty("sessionId").GetString());
        // Every id the request carried comes back, under both correlation spellings.
        Assert.Equal("c1", result.GetProperty("correlationId").GetString());
        Assert.Equal("c1", result.GetProperty("requestId").GetString());
        Assert.Equal("sm-1", result.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task PtyResolveCommand_EchoesTheRequestIds_AndNeverABlankOne()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // `ls` resolves on the static fast path, which touches neither manager.
        var handler = new PtyMessageHandler(sender, null!, null!,
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);

        using (var withId = JsonDocument.Parse("""{"command":"ls","correlationId":"r-1","sessionManagerId":"sm-3"}"""))
            await routes["pty:resolveCommand"](withId.RootElement);
        using (var withoutId = JsonDocument.Parse("""{"command":"ls"}"""))
            await routes["pty:resolveCommand"](withoutId.RootElement);

        var first = Payload(transport.Messages[0]);
        Assert.Equal("r-1", first.GetProperty("correlationId").GetString());
        Assert.Equal("r-1", first.GetProperty("requestId").GetString());
        Assert.Equal("sm-3", first.GetProperty("sessionManagerId").GetString());
        Assert.Equal("ls", first.GetProperty("command").GetString());

        // No id in, no id out: a blank requestId matched every other id-less caller.
        var second = Payload(transport.Messages[1]);
        Assert.False(second.TryGetProperty("requestId", out _));
        Assert.False(second.TryGetProperty("correlationId", out _));
    }

    [Fact]
    public async Task ForwardAsync_FallsBackToSessionIdWhenNoSessionManagerId()
    {
        string? seen = null;
        var transport = new RecordingTransport();
        var handler = new GitMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            sessionId =>
            {
                seen = sessionId;
                return Task.FromResult<(ISessionBridge Bridge, string? Cwd)?>(null);
            });
        var routes = Register(handler);
        using var payload = JsonDocument.Parse("""{"sessionId":"sess-9"}""");

        await routes["git:statusRefresh"](payload.RootElement);

        Assert.Equal("sess-9", seen);
    }

    [Fact]
    public async Task ForwardAsync_MalformedSessionId_FailsClosedWithoutResolving()
    {
        var calls = 0;
        var transport = new RecordingTransport();
        var handler = new GitMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            _ =>
            {
                calls++;
                return Task.FromResult<(ISessionBridge Bridge, string? Cwd)?>(null);
            });
        var routes = Register(handler);
        using var payload = JsonDocument.Parse("""{"sessionId":42}""");

        await routes["git:statusRefresh"](payload.RootElement);

        Assert.Equal(0, calls);
        var result = Payload(transport.Messages[0]);
        Assert.Equal("Invalid sessionId", result.GetProperty("error").GetString());
    }

    private static Dictionary<string, Func<JsonElement, Task>> Register(GitMessageHandler handler)
    {
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((name, route) => routes[name] = route);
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
