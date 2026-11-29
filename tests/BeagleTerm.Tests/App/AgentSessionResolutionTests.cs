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
        _contextManager = new SessionContextManager(_bridgeManager, _bridgeManager);
        // One session manager exists, so "unknown" below means genuinely unknown rather than
        // "nothing is registered at all".
        _contextManager.RegisterBridgeSession("wsl-1", new WslTransportConfig { Distro = "Ubuntu" });

        _acpHandler = new AcpMessageHandler(
            _dispatcher.Sender, _acpService, _contextManager);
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
        // Short, not zero: the wait loop still runs (and still ends in an error rather than the
        // local channel), without spending the production 5s on an id that never registers.
        _acpHandler.ContextWait = TimeSpan.FromMilliseconds(150);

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

    /// <summary>
    /// Copilot forwarding is wired once per bridge context, and a context is replaced (disposed)
    /// every time its session manager reconnects. The wiring map never let go of the dead ones —
    /// one handler and one context kept alive per reconnect for the life of the window. ACP's
    /// channels have been pruned on the same event all along (<c>PruneDeadChannels</c>).
    /// </summary>
    [Fact]
    public async Task Copilot_ForwardingOfADisposedContextIsPruned()
    {
        _contextManager.RegisterBridgeSession("wsl-3", new WslTransportConfig { Distro = "Ubuntu" });
        await _routes["copilot:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-3", "sessionId": "p-1", "correlationId": "a" }""").RootElement);
        Assert.Equal(1, _aiChatHandler.WiredContextCountForTest);

        // The manager reconnects: its context is disposed and a new one registered under the id.
        _contextManager.UnregisterSession("wsl-3");
        _contextManager.RegisterBridgeSession("wsl-3", new WslTransportConfig { Distro = "Ubuntu" });
        await _routes["copilot:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-3", "sessionId": "p-1", "correlationId": "b" }""").RootElement);

        Assert.Equal(1, _aiChatHandler.WiredContextCountForTest);
    }

    /// <summary>
    /// A session's route is the context it was created or attached on, and a reconnect disposes
    /// that context and registers a new one under the same session-manager id. The route used to
    /// stay pinned to the disposed context: input still went out over its old bridge reference,
    /// but its notification handlers were gone and nothing wired the new one — the chat could ask
    /// and never hear the answer. The route now follows the session manager to its live context.
    /// </summary>
    [Fact]
    public async Task Copilot_SessionOfAReconnectedManager_IsRebound_AndItsEventsForwardAgain()
    {
        _contextManager.RegisterBridgeSession("wsl-4", new WslTransportConfig { Distro = "Ubuntu" });
        await _routes["copilot:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-4", "sessionId": "r-1", "correlationId": "a" }""").RootElement);

        _contextManager.UnregisterSession("wsl-4");
        _contextManager.RegisterBridgeSession("wsl-4", new WslTransportConfig { Distro = "Ubuntu" });
        _transport.Messages.Clear();

        await _routes["copilot:input"](JsonDocument.Parse(
            """{ "sessionId": "r-1", "content": "hi", "correlationId": "corr-i" }""").RootElement);
        _bridgeManager.Bridge.SimulateNotification("copilot.delta", new { sessionId = "r-1", content = "tok" });

        var types = _transport.Messages
            .Select(m => JsonDocument.Parse(m).RootElement.GetProperty("type").GetString()).ToList();
        Assert.DoesNotContain("copilot:error", types);
        Assert.Single(types, t => t == "copilot:delta");
        // The dead context's forwarding is gone; the live one's is the only one wired.
        Assert.Equal(1, _aiChatHandler.WiredContextCountForTest);
        Assert.Equal(1, _aiChatHandler.RemoteSessionCountForTest);
    }

    /// <summary>
    /// A session whose manager did NOT come back has no route: it is answered as unbound (the chat
    /// offers a reattach) instead of being sent through a disposed context, and the dead route is
    /// dropped rather than held for the life of the window.
    /// </summary>
    [Fact]
    public async Task Copilot_SessionOfAManagerThatIsGone_IsUnbound_AndItsRouteDropped()
    {
        _contextManager.RegisterBridgeSession("wsl-5", new WslTransportConfig { Distro = "Ubuntu" });
        await _routes["copilot:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-5", "sessionId": "r-2", "correlationId": "a" }""").RootElement);
        _contextManager.UnregisterSession("wsl-5");

        var (type, payload) = await ReplyAfterClearing("copilot:input",
            """{ "sessionId": "r-2", "content": "hi", "correlationId": "corr-i2" }""");

        Assert.Equal("copilot:error", type);
        Assert.Equal(AiChatMessageHandler.UnboundSessionError, payload.GetProperty("error").GetString());
        Assert.Equal(0, _aiChatHandler.RemoteSessionCountForTest);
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
    /// Restore's question about the agent chats it recorded — exited, lost to a daemon restart, or
    /// unproven — is answered by the backend's reconcile rule, per record, not re-decided by the
    /// frontend from the raw list (see <see cref="RestoreVerdictTests"/>).
    /// </summary>
    [Theory]
    [InlineData("acp:list", "acp:sessions")]
    [InlineData("copilot:list", "copilot:sessions")]
    public async Task List_WithRecords_CarriesTheBackendsVerdicts(string method, string reply)
    {
        AnswerNextRpc("""
            { "daemonInstanceId": "d2", "sessions": [
                { "sessionId": "p-live" },
                { "sessionId": "p-done", "exited": true } ] }
            """);

        var (type, payload) = await SingleReplyFor(method, """
            { "sessionManagerId": "wsl-1", "verify": [
                { "id": "p-live", "daemonInstanceId": "d2" },
                { "id": "p-done", "daemonInstanceId": "d2" },
                { "id": "p-gone", "daemonInstanceId": "d2" },
                { "id": "p-casualty", "daemonInstanceId": "d1" },
                { "id": "p-unknown" } ] }
            """);

        Assert.Equal(reply, type);
        RestoreVerdictTests.AssertVerdicts(payload, listsExitCodes: false);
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

    // -- The model catalogue and login belong to the host the chat runs on -----
    //
    // The chat is created in the session server on the session's host, but copilot:listModels and
    // copilot:authStatus used to ask the in-GUI SDK regardless: a WSL/SSH chat offered the Windows
    // machine's models under the Windows machine's login.

    [Fact]
    public async Task CopilotListModels_NamedSession_AsksThatHostAndEchoesTheIds()
    {
        AnswerNextRpc("""{ "models": [ { "id": "host-model", "name": "Host Model" } ] }""");

        var (type, payload) = await SingleReplyFor("copilot:listModels",
            """{ "sessionManagerId": "wsl-1", "correlationId": "corr-m1" }""");

        Assert.Equal("copilot.listModels", Assert.Single(_bridgeManager.Bridge.SentRequests).Method);
        Assert.Equal("copilot:models", type);
        var model = Assert.Single(payload.GetProperty("models").EnumerateArray());
        Assert.Equal("host-model", model.GetProperty("id").GetString());
        Assert.Equal("Host Model", model.GetProperty("name").GetString());
        Assert.Equal("wsl-1", payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("corr-m1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task CopilotAuthStatus_NamedSession_AsksThatHostAndEchoesTheIds()
    {
        AnswerNextRpc("""{ "status": "Signed in as host-user", "isAuthenticated": true }""");

        var (type, payload) = await SingleReplyFor("copilot:authStatus",
            """{ "sessionManagerId": "wsl-1", "correlationId": "corr-s1" }""");

        Assert.Equal("copilot.authStatus", Assert.Single(_bridgeManager.Bridge.SentRequests).Method);
        Assert.Equal("copilot:authStatus", type);
        Assert.Equal("Signed in as host-user", payload.GetProperty("status").GetString());
        Assert.True(payload.GetProperty("isAuthenticated").GetBoolean());
        Assert.Equal("wsl-1", payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("corr-s1", payload.GetProperty("correlationId").GetString());
    }

    /// <summary>
    /// A named session the GUI does not hold is an error, never the GUI machine's own catalogue —
    /// the substitution this whole file exists to forbid.
    /// </summary>
    [Theory]
    [InlineData("copilot:listModels")]
    [InlineData("copilot:authStatus")]
    public async Task CopilotHostQuery_UnknownSessionManager_FailsRatherThanAnsweringLocally(string method)
    {
        _aiChatHandler.ContextWait = TimeSpan.Zero;

        var (type, payload) = await SingleReplyFor(method,
            """{ "sessionManagerId": "sm-gone", "correlationId": "corr-h1" }""");

        Assert.Equal("copilot:error", type);
        Assert.Equal("corr-h1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AiChatMessageHandler.UnknownSessionManagerError, payload.GetProperty("error").GetString());
        Assert.Empty(_bridgeManager.Bridge.SentRequests);
    }

    /// <summary>A host that fails to answer is an error with the request's ids — not a fallback.</summary>
    [Theory]
    [InlineData("copilot:listModels")]
    [InlineData("copilot:authStatus")]
    public async Task CopilotHostQuery_RpcFailure_RepliesCopilotErrorWithTheIds(string method)
    {
        FailNextRpc();

        var (type, payload) = await SingleReplyFor(method,
            """{ "sessionManagerId": "wsl-1", "correlationId": "corr-h2" }""");

        Assert.Equal("copilot:error", type);
        Assert.Equal("corr-h2", payload.GetProperty("correlationId").GetString());
        // The daemon's own message must not reach the client.
        Assert.DoesNotContain("channel closed", payload.GetProperty("error").GetString());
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

    // -- A failed ACP control answers with the request's ids --------------------
    //
    // acp:abort, acp:setConfigOption and a failed acp:permissionResponse used to send acp:error
    // with the sessionId alone, so nothing that asked could match the answer to its request.

    [Fact]
    public async Task AcpSetConfigOption_Refused_EchoesTheRequestsIds()
    {
        var (type, payload) = await SingleReplyFor("acp:setConfigOption", """
        { "sessionId": "acp-1", "sessionManagerId": "wsl-1", "correlationId": "corr-cfg" }
        """);

        Assert.Equal("acp:error", type);
        Assert.Equal("corr-cfg", payload.GetProperty("correlationId").GetString());
        Assert.Equal("acp-1", payload.GetProperty("sessionId").GetString());
        Assert.Equal("wsl-1", payload.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task AcpPermissionResponse_Undelivered_EchoesTheCorrelation_AndTheQuestionIdAsItself()
    {
        var (type, payload) = await SingleReplyFor("acp:permissionResponse", """
        { "sessionId": "acp-unbound", "requestId": "perm-7", "optionId": "allow", "correlationId": "corr-p" }
        """);

        Assert.Equal("acp:error", type);
        Assert.Equal(AcpMessageHandler.UnboundSessionError, payload.GetProperty("error").GetString());
        Assert.Equal("corr-p", payload.GetProperty("correlationId").GetString());
        Assert.Equal("perm-7", payload.GetProperty("requestId").GetString());
        Assert.Equal("acp-unbound", payload.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task AcpPermissionResponse_TheQuestionId_IsNeverEchoedAsACorrelationId()
    {
        // On this message requestId is the agent's question id, not the legacy correlation
        // spelling; echoing it as a correlation id would let it match some other request.
        var (_, payload) = await SingleReplyFor("acp:permissionResponse", """
        { "sessionId": "acp-unbound", "requestId": "perm-8", "optionId": "allow" }
        """);

        Assert.False(payload.TryGetProperty("correlationId", out _));
        Assert.Equal("perm-8", payload.GetProperty("requestId").GetString());
    }

    // -- A close that did not happen is not a close ----------------------------
    //
    // The host keeps an agent whose close failed, for retry. The GUI used to drop its route to the
    // session BEFORE asking and swallow the failure, and the frontend forgot the desktop record
    // alongside: a running agent nothing listed and nothing could reach.

    private async Task<(string Type, JsonElement Payload)> ReplyAfterClearing(string method, string payloadJson)
    {
        _transport.Messages.Clear();
        return await SingleReplyFor(method, payloadJson);
    }

    [Theory]
    [InlineData("acp")]
    [InlineData("copilot")]
    public async Task Close_HostRefuses_AnswersTheCloserAndKeepsTheSessionReachable(string surface)
    {
        await _routes[$"{surface}:attach"](JsonDocument.Parse(
            """{ "sessionManagerId": "wsl-1", "sessionId": "agent-1", "correlationId": "corr-attach" }""").RootElement);

        FailNextRpc();
        var (failedType, failed) = await ReplyAfterClearing($"{surface}:close",
            """{ "sessionId": "agent-1", "correlationId": "corr-close-1" }""");

        Assert.Equal($"{surface}:close:error", failedType);
        Assert.Equal("corr-close-1", failed.GetProperty("correlationId").GetString());
        // Allowlisted text: the daemon's own message must not reach the client.
        Assert.Equal(AcpMessageHandler.CloseFailedError, failed.GetProperty("error").GetString());

        // The retry reaches the HOST again — the route survived the failure.
        var requestsBefore = _bridgeManager.Bridge.SentRequests.Count;
        var (closedType, closed) = await ReplyAfterClearing($"{surface}:close",
            """{ "sessionId": "agent-1", "correlationId": "corr-close-2" }""");

        Assert.Equal($"{surface}:close:result", closedType);
        Assert.Equal("corr-close-2", closed.GetProperty("correlationId").GetString());
        Assert.Equal(requestsBefore + 1, _bridgeManager.Bridge.SentRequests.Count);
    }

    /// <summary>A close for a session this window never bound is refused aloud, not ignored.</summary>
    [Fact]
    public async Task AcpClose_UnboundSession_IsAnsweredAsAnError()
    {
        var (type, payload) = await SingleReplyFor("acp:close",
            """{ "sessionId": "never-bound", "correlationId": "corr-x" }""");

        Assert.Equal("acp:close:error", type);
        Assert.Equal("corr-x", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AcpMessageHandler.UnboundSessionError, payload.GetProperty("error").GetString());
    }

    // -- A Copilot operation on a session this window does not route is refused aloud ----------
    //
    // An id with no remote route fell through to the in-GUI CopilotService. Its close of an unknown
    // id is a silent no-op, so `copilot:close` answered SUCCESS for a session that was never closed:
    // a remote chat whose route this backend had lost (a GUI backend restart under an open page)
    // was "closed", its desktop record forgotten, and its agent left running with nothing pointing
    // at it. Same rule as ACP's UnboundSessionError.

    [Fact]
    public async Task CopilotClose_UnboundSession_IsAnsweredAsAnErrorNotASuccess()
    {
        var (type, payload) = await SingleReplyFor("copilot:close",
            """{ "sessionId": "never-bound", "correlationId": "corr-c1" }""");

        Assert.Equal("copilot:close:error", type);
        Assert.Equal("corr-c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AiChatMessageHandler.UnboundSessionError, payload.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("copilot:input")]
    [InlineData("copilot:abort")]
    public async Task CopilotTurnOperation_UnboundSession_RepliesOnTheChatChannelWithItsIds(string method)
    {
        var (type, payload) = await SingleReplyFor(method,
            """{ "sessionId": "never-bound", "content": "hi", "correlationId": "corr-u1" }""");

        // copilot:error is the channel the chat listens on; sessionId is what binds it to the chat.
        Assert.Equal("copilot:error", type);
        Assert.Equal("never-bound", payload.GetProperty("sessionId").GetString());
        Assert.Equal("corr-u1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(AiChatMessageHandler.UnboundSessionError, payload.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("copilot:input", "copilot:error")]
    [InlineData("copilot:abort", "copilot:error")]
    [InlineData("copilot:close", "copilot:close:error")]
    [InlineData("copilot:attach", "copilot:error")]
    [InlineData("acp:attach", "acp:error")]
    public async Task Operation_WithoutASessionId_IsAnsweredWithTheRequestIds(string method, string errorType)
    {
        // A missing sessionId used to throw out of the handler (copilot) or return without a word
        // (both attaches), and the caller waited out its whole silence budget for nothing.
        var (type, payload) = await SingleReplyFor(method, """{ "correlationId": "corr-n1" }""");

        Assert.Equal(errorType, type);
        Assert.Equal("corr-n1", payload.GetProperty("correlationId").GetString());
    }

    /// <summary>
    /// A permission answer the GUI cannot route is reported WITH its requestId: the chat dismissed
    /// the prompt on the click, and the requestId is how it knows which question to put back.
    /// </summary>
    [Fact]
    public async Task AcpPermissionResponse_UnboundSession_CarriesTheRequestId()
    {
        var (type, payload) = await SingleReplyFor("acp:permissionResponse",
            """{ "sessionId": "never-bound", "requestId": "req-7", "optionId": "allow" }""");

        Assert.Equal("acp:error", type);
        Assert.Equal("req-7", payload.GetProperty("requestId").GetString());
        Assert.Equal("never-bound", payload.GetProperty("sessionId").GetString());
        Assert.Equal(AcpMessageHandler.UnboundSessionError, payload.GetProperty("error").GetString());
    }

    [Fact]
    public void BothHandlers_UseTheSameUnboundText()
        => Assert.Equal(AcpMessageHandler.UnboundSessionError, AiChatMessageHandler.UnboundSessionError);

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
