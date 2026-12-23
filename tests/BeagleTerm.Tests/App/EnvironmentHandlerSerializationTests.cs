using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Regression guard for the <c>environment:info</c> message contract — exercised
/// through <see cref="EnvironmentHandler"/> itself, not by re-serializing the DTO.
///
/// The status bar reads camelCase fields (<c>cwd</c>, <c>powerShellVersion</c>,
/// <c>gitBranch</c>, …). EnvironmentHandler builds the payload by serializing the
/// <see cref="EnvironmentInfo"/> DTO with the dispatcher's shared camelCase options
/// and merging the <c>sessionId</c>. A previous bug serialized with default options
/// (PascalCase: <c>Cwd</c>, <c>PowerShellVersion</c>), so every field read as
/// <c>undefined</c> on the frontend and the status bar stuck on "Loading...".
///
/// These tests drive the real <c>getEnvironment</c> route end to end: a registered
/// <see cref="SessionContextManager"/> backed by a fake bridge returns the env, the
/// handler emits <c>environment:info</c>, and we assert on the JSON the transport
/// actually recorded. If the handler regresses to PascalCase, the keys move and the
/// camelCase assertions fail — which is the whole point of guarding the handler
/// instead of re-implementing its serialization.
/// </summary>
public sealed class EnvironmentHandlerSerializationTests : IDisposable
{
    private const string SessionId = "sess-env-123";

    private readonly RecordingTransport _transport;
    private readonly MessageDispatcher _dispatcher;
    private readonly SessionManager _sessionManager;
    private readonly FakeBridgeManager _bridgeManager;
    private readonly SessionContextManager _contextManager;
    private readonly EnvironmentHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public EnvironmentHandlerSerializationTests()
    {
        _transport = new RecordingTransport();

        // Mirror production wiring (MessageRouter.cs): the handler is constructed with
        // the dispatcher's Sender and its shared camelCase JsonOptions. Using the real
        // dispatcher options (not a hand-rolled camelCase instance) keeps the guard
        // faithful to what ships.
        _dispatcher = new MessageDispatcher(_transport);

        _sessionManager = new SessionManager();
        _bridgeManager = new FakeBridgeManager();
        // WSL config routes through the wsl bridge manager argument (the FakeBridgeManager).
        _contextManager = new SessionContextManager(_bridgeManager, _bridgeManager);

        _contextManager.RegisterBridgeSession(SessionId, new WslTransportConfig { Distro = "Ubuntu" });

        _handler = new EnvironmentHandler(_dispatcher.Sender, _contextManager, _dispatcher.JsonOptions);
        _handler.Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _dispatcher.Dispose();
    }

    /// <summary>
    /// Queue the env response the fake bridge returns for the next
    /// <c>ps.getEnvironment</c> RPC. Keys are the server-side shape
    /// (<c>psVersion</c>, …) that BridgeSessionContext maps onto EnvironmentInfo.
    /// </summary>
    private void QueueEnvironmentResponse()
    {
        var result = JsonSerializer.SerializeToElement(new
        {
            user = "jdoe",
            hostname = "BASEBOX2",
            cwd = @"C:\Users\dev",
            home = @"C:\Users\dev",
            platform = "Win32NT",
            psVersion = "7.5.7",
            gitBranch = "main",
            gitRepo = "beagle-term",
            repoSeq = 7,
            pythonVersion = "3.12",
        });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, result, null));
    }

    private async Task<JsonElement> DispatchGetEnvironmentAsync(object payload)
    {
        var element = JsonDocument.Parse(JsonSerializer.Serialize(payload)).RootElement;
        await _routes["getEnvironment"](element);

        var raw = Assert.Single(_transport.Messages);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("environment:info", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("payload").Clone();
    }

    [Fact]
    public void Handler_Registers_GetEnvironmentRoute()
    {
        Assert.Contains("getEnvironment", _routes.Keys);
    }

    [Fact]
    public async Task GetEnvironment_EmitsCamelCasePayload_MatchingFrontendContract()
    {
        QueueEnvironmentResponse();

        var payload = await DispatchGetEnvironmentAsync(new { sessionId = SessionId });
        var keys = payload.EnumerateObject().Select(p => p.Name).ToHashSet();

        // Frontend (EnvironmentInfo type + StatusBar.svelte) reads these exact names.
        Assert.Contains("user", keys);
        Assert.Contains("hostname", keys);
        Assert.Contains("cwd", keys);
        Assert.Contains("home", keys);
        Assert.Contains("platform", keys);
        Assert.Contains("powerShellVersion", keys);
        Assert.Contains("gitBranch", keys);

        // The PascalCase bug (default naming policy) must not return.
        Assert.DoesNotContain("Cwd", keys);
        Assert.DoesNotContain("PowerShellVersion", keys);
        Assert.DoesNotContain("Hostname", keys);
        Assert.DoesNotContain("GitBranch", keys);
    }

    [Fact]
    public async Task GetEnvironment_PreservesValuesAndMergesSessionId()
    {
        QueueEnvironmentResponse();

        var payload = await DispatchGetEnvironmentAsync(new { sessionId = SessionId });

        Assert.Equal(@"C:\Users\dev", payload.GetProperty("cwd").GetString());
        Assert.Equal("7.5.7", payload.GetProperty("powerShellVersion").GetString());
        Assert.Equal("main", payload.GetProperty("gitBranch").GetString());
        Assert.Equal("jdoe", payload.GetProperty("user").GetString());
        // The frontend drops the folder and branch of a reply older than the last completion by it.
        Assert.Equal(7, payload.GetProperty("repoSeq").GetInt64());

        // The handler merges the requesting sessionId into the payload so the frontend
        // can scope env state per session (environment.svelte.ts).
        Assert.True(payload.TryGetProperty("sessionId", out var sidEl),
            "environment:info must carry the merged sessionId");
        Assert.Equal(SessionId, sidEl.GetString());
    }

    [Fact]
    public async Task GetEnvironment_EchoesCorrelationId()
    {
        QueueEnvironmentResponse();

        var payload = await DispatchGetEnvironmentAsync(new { sessionId = SessionId, correlationId = "corr-env" });

        Assert.Equal("corr-env", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task GetEnvironment_UnknownSessionId_RepliesErrorOnRequestId()
    {
        // An unknown id used to resolve to the LOCAL context (or throw on "default", which
        // nothing registers). It is the caller's error, answered on the caller's own id — never
        // another session's environment.
        var element = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            sessionId = "no-such-session",
            correlationId = "corr-missing",
        })).RootElement;
        await _routes["getEnvironment"](element);

        var raw = Assert.Single(_transport.Messages);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("getEnvironment:error", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("corr-missing", payload.GetProperty("correlationId").GetString());
        Assert.Contains("no-such-session", payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// environment.svelte.ts sends <c>getEnvironment {}</c> at startup, before createSession has
    /// registered the local session. That used to escape as an InvalidOperationException into
    /// the dispatcher's catch-all — a generic <c>handler_error</c> on every launch. It is a
    /// routine race, answered on the request's own error type with an allowlisted message.
    /// </summary>
    [Theory]
    [InlineData("getEnvironment")]
    [InlineData("env:list")]
    public async Task NoSessionNamed_NoLocalSessionYet_RepliesOnTheRequestsOwnErrorType(string method)
    {
        // Only a WSL session is registered; nothing with ConnectionKey "local".
        var element = JsonDocument.Parse("""{ "correlationId": "corr-startup" }""").RootElement;
        await _routes[method](element);

        var raw = Assert.Single(_transport.Messages);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal($"{method}:error", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("corr-startup", payload.GetProperty("correlationId").GetString());
        Assert.Equal(HandlerErrors.NoLocalSessionYet, payload.GetProperty("error").GetString());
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
