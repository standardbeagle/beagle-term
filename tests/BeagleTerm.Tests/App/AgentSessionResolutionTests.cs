using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Copilot;
using BeagleTerm.PowerShell;
using BeagleTerm.Terminal;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A request that NAMES a session manager the GUI does not hold must fail, not fall through to
/// the in-process agent.
///
/// <para>
/// Both agent handlers used to answer an unknown <c>sessionManagerId</c> with the local channel:
/// <c>ResolveChannel</c> and <c>ResolveRemoteContext</c> treated "no context for this id" the
/// same as "no id given". After a daemon restart, or from a stale desktop record, that is "named
/// a session, got a different one" — the substitution
/// <c>SessionContextManager.GetContextForSession</c> was changed to forbid — and the agent it
/// spawns inherits the GUI's lifetime instead of the daemon's, so it dies on the next reload
/// while every PTY beside it survives.
/// </para>
///
/// <para>
/// A request that names NO session still takes the local path; that is what the local path is
/// for, and it is not exercised here because doing so would start a real agent process.
/// </para>
/// </summary>
public sealed class AgentSessionResolutionTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly MessageDispatcher _dispatcher;
    private readonly SessionManager _sessionManager = new();
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly SessionContextManager _contextManager;
    private readonly AcpService _acpService = new();
    private readonly CopilotService _copilotService = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly AcpMessageHandler _acpHandler;
    private readonly AiChatMessageHandler _aiChatHandler;

    public AgentSessionResolutionTests()
    {
        _dispatcher = new MessageDispatcher(_transport);
        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
        // One session manager exists, so "unknown" below means genuinely unknown rather than
        // "nothing is registered at all".
        _contextManager.RegisterBridgeSession("wsl-1", new WslTransportConfig { Distro = "Ubuntu" });

        _acpHandler = new AcpMessageHandler(
            _dispatcher.Sender, _sessionManager, _acpService, _contextManager);
        _acpHandler.Register((type, h) => _routes[type] = h);

        _aiChatHandler = new AiChatMessageHandler(
            _dispatcher.Sender, _copilotService, _contextManager);
        _aiChatHandler.Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        // _acpService / _copilotService are not disposed: every case here fails before a session
        // is created, so neither ever starts a client and there is nothing to tear down. Both are
        // constructed only to satisfy the handlers' constructors.
        _acpHandler.Dispose();
        _aiChatHandler.Dispose();
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _dispatcher.Dispose();
    }

    private async Task<(string Type, JsonElement Payload)> SingleReplyFor(string method, string payloadJson)
    {
        await _routes[method](JsonDocument.Parse(payloadJson).RootElement);
        var raw = Assert.Single(_transport.Messages);
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload").Clone());
    }

    [Theory]
    [InlineData("acp:create")]
    [InlineData("acp:attach")]
    public async Task Acp_UnknownSessionManager_FailsOnAcpErrorInsteadOfSpawningLocally(string method)
    {
        var (type, payload) = await SingleReplyFor(method, """
        { "sessionManagerId": "sm-gone", "sessionId": "acp-1", "correlationId": "corr-a1", "agent": "opencode" }
        """);

        // acp:error, keyed by the request's own correlation id — the channel AcpChat listens on.
        Assert.Equal("acp:error", type);
        Assert.Equal("corr-a1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AcpMessageHandler.UnknownSessionManagerError,
            payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// <c>acp:list</c> asks a host what it is holding. A host the GUI is not connected to cannot
    /// be asked, so the honest answer is "could not verify" — an error, never a local list (which
    /// would report the GUI's own sessions as that host's) and never an EMPTY list. An empty list
    /// tells restore the recorded chats are gone and it deletes their rows; on a reload the local
    /// context is registered by <c>createSession</c>, dispatched concurrently with this list, and
    /// the empty answer erased agents that were still running whenever the list won the race.
    /// </summary>
    [Fact]
    public async Task AcpList_UnknownSessionManager_ReportsCouldNotVerifyWithoutConsultingTheLocalChannel()
    {
        // No waiting for a context that will never arrive — the wait exists for the race above.
        _acpHandler.ContextWait = TimeSpan.Zero;

        var (type, payload) = await SingleReplyFor("acp:list",
            """{ "sessionManagerId": "sm-gone", "correlationId": "corr-gone" }""");

        Assert.Equal("acp:error", type);
        Assert.Equal("corr-gone", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AcpMessageHandler.UnknownSessionManagerError, payload.GetProperty("error").GetString());
    }

    // -- A failed list is not an empty list ------------------------------------
    //
    // The caller is a restore path. An empty successful answer says "these chats are gone", and
    // restore then deletes the layout rows of agents still running in the daemon — the erosion
    // daemon_instance_id exists to stop, bypassed because the failure was laundered into a
    // success before it reached the code that knows the rule.

    /// <summary>Fails the next RPC this host answers, as a transient transport blip would.</summary>
    private void FailNextRpc()
        => _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "channel closed")));

    /// <summary>Answers the next RPC with a raw daemon result.</summary>
    private void AnswerNextRpc(string resultJson)
        => _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null));

    [Fact]
    public async Task AcpList_RpcFailure_RepliesAcpErrorRatherThanAnEmptyList()
    {
        FailNextRpc();

        var (type, payload) = await SingleReplyFor("acp:list", """
        { "sessionManagerId": "wsl-1", "correlationId": "corr-l1" }
        """);

        Assert.Equal("acp:error", type);
        Assert.Equal("corr-l1", payload.GetProperty("correlationId").GetString());
        // Allowlisted text: the daemon's own message must not reach the client.
        Assert.Equal(AcpMessageHandler.ListFailedError, payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task CopilotList_RpcFailure_RepliesCopilotErrorRatherThanAnEmptyList()
    {
        FailNextRpc();

        var (type, payload) = await SingleReplyFor("copilot:list", """
        { "sessionManagerId": "wsl-1", "correlationId": "corr-l2" }
        """);

        Assert.Equal("copilot:error", type);
        Assert.Equal("corr-l2", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AiChatMessageHandler.ListFailedError, payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// F007: a Copilot list for a session manager the GUI does not hold used to answer an EMPTY
    /// successful list, which restore reads as "these chats exited" and forgets their rows.
    /// </summary>
    [Fact]
    public async Task CopilotList_UnknownSessionManager_RepliesErrorRatherThanAnEmptyList()
    {
        _aiChatHandler.ContextWait = TimeSpan.Zero;

        var (type, payload) = await SingleReplyFor("copilot:list",
            """{ "sessionManagerId": "sm-gone", "correlationId": "corr-l3" }""");

        Assert.Equal("copilot:error", type);
        Assert.Equal("corr-l3", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AiChatMessageHandler.UnknownSessionManagerError, payload.GetProperty("error").GetString());
    }

    // -- F006: only a typed "gone" may be read as gone -------------------------

    private void FailNextRpcWith(int code, string message)
        => _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(code, message)));

    [Theory]
    [InlineData("acp:attach", "acp:error")]
    [InlineData("copilot:attach", "copilot:error")]
    public async Task Attach_TypedSessionGone_CarriesTheGoneCode(string method, string errorType)
    {
        FailNextRpcWith(JsonRpcProtocol.SessionGone, "session 'x-1' not found on this session server");

        var (type, payload) = await SingleReplyFor(method, """
        { "sessionManagerId": "wsl-1", "sessionId": "x-1", "correlationId": "corr-g1" }
        """);

        Assert.Equal(errorType, type);
        Assert.Equal("session-gone", payload.GetProperty("code").GetString());
        Assert.Equal("corr-g1", payload.GetProperty("correlationId").GetString());
    }

    [Theory]
    [InlineData("acp:attach", "acp:error")]
    [InlineData("copilot:attach", "copilot:error")]
    public async Task Attach_TransientFailure_CarriesNoGoneCode(string method, string errorType)
    {
        FailNextRpcWith(JsonRpcProtocol.InternalError, "channel closed");

        var (type, payload) = await SingleReplyFor(method, """
        { "sessionManagerId": "wsl-1", "sessionId": "x-1", "correlationId": "corr-g2" }
        """);

        Assert.Equal(errorType, type);
        Assert.NotEqual("session-gone",
            payload.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString() : null);
    }

    [Fact]
    public async Task CopilotAttach_UnknownSessionManager_CarriesNoGoneCode()
    {
        _aiChatHandler.ContextWait = TimeSpan.Zero;

        var (type, payload) = await SingleReplyFor("copilot:attach", """
        { "sessionManagerId": "sm-gone", "sessionId": "x-1", "correlationId": "corr-g3" }
        """);

        Assert.Equal("copilot:error", type);
        Assert.False(payload.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String);
    }

    // -- F008: a shared bridge must not fan one notification out per context ----

    [Fact]
    public async Task Copilot_TwoContextsOnOneBridge_ForwardEachNotificationOnce()
    {
        _contextManager.RegisterBridgeSession("wsl-2", new WslTransportConfig { Distro = "Ubuntu" });

        await _routes["copilot:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-1", "sessionId": "c-1", "correlationId": "a" }""").RootElement);
        await _routes["copilot:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-2", "sessionId": "c-2", "correlationId": "b" }""").RootElement);
        _transport.Messages.Clear();

        _bridgeManager.Bridge.SimulateNotification("copilot.delta", new { sessionId = "c-1", content = "tok" });

        var forwarded = _transport.Messages
            .Select(m => JsonDocument.Parse(m).RootElement)
            .Where(r => r.GetProperty("type").GetString() == "copilot:delta")
            .ToList();
        Assert.Single(forwarded);
        Assert.Equal("c-1", forwarded[0].GetProperty("payload").GetProperty("sessionId").GetString());
    }

    // -- daemonInstanceId travels verbatim, or not at all ----------------------

    [Theory]
    [InlineData("acp:list", "acp:sessions")]
    [InlineData("copilot:list", "copilot:sessions")]
    public async Task List_ForwardsTheDaemonInstanceIdVerbatim(string method, string reply)
    {
        AnswerNextRpc("""{ "sessions": [], "daemonInstanceId": "daemon-abc" }""");

        var (type, payload) = await SingleReplyFor(method, """{ "sessionManagerId": "wsl-1" }""");

        Assert.Equal(reply, type);
        Assert.Equal("daemon-abc", payload.GetProperty("daemonInstanceId").GetString());
    }

    /// <summary>
    /// A daemon older than the field omits it, and the reply must omit it too. An absent id means
    /// "cannot prove a restart", which keeps the pre-migration behaviour; a null one would compare
    /// equal to another null and read as proof of the same daemon.
    /// </summary>
    [Theory]
    [InlineData("acp:list", "acp:sessions")]
    [InlineData("copilot:list", "copilot:sessions")]
    public async Task List_OmitsTheDaemonInstanceIdWhenTheHostReportedNone(string method, string reply)
    {
        AnswerNextRpc("""{ "sessions": [] }""");

        var (type, payload) = await SingleReplyFor(method, """{ "sessionManagerId": "wsl-1" }""");

        Assert.Equal(reply, type);
        Assert.False(payload.TryGetProperty("daemonInstanceId", out _));
    }

    [Fact]
    public async Task CopilotCreate_UnknownSessionManager_FailsOnCopilotErrorInsteadOfRunningInTheGui()
    {
        var (type, payload) = await SingleReplyFor("copilot:create", """
        { "sessionManagerId": "sm-gone", "correlationId": "corr-c1" }
        """);

        Assert.Equal("copilot:error", type);
        Assert.Equal("corr-c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AiChatMessageHandler.UnknownSessionManagerError,
            payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// The two handlers answer the same question, so they must answer it with the same words —
    /// the frontend shows this string, and two spellings of one condition is how a shared shell
    /// ends up with per-provider status text again.
    /// </summary>
    [Fact]
    public void BothHandlers_UseTheSameAllowlistedText()
        => Assert.Equal(AcpMessageHandler.UnknownSessionManagerError,
            AiChatMessageHandler.UnknownSessionManagerError);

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
