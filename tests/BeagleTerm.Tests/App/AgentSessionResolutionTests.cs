using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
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
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly AcpMessageHandler _acpHandler;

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
    }

    public void Dispose()
    {
        // _acpService is not disposed: every case here fails before a session is created, so it never
        // starts an agent and there is nothing to tear down. It is constructed only for the handler.
        _acpHandler.Dispose();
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

    /// <summary>
    /// The host's word that it kept an ended chat's conversation reaches the page. Lost on the way, restore took the chat for
    /// one with nothing left and forgot it at the next reload.
    /// </summary>
    [Fact]
    public async Task AcpList_SaysWhichEndedChatsKeptTheirConversation()
    {
        AnswerNextRpc("""
            {"sessions":[{"sessionId":"kept","exited":true,"transcriptKept":true},{"sessionId":"nothing","exited":true,"transcriptKept":false}]}
            """);

        var (type, payload) = await SingleReplyFor("acp:list", """{ "sessionManagerId": "wsl-1", "correlationId": "c1" }""");

        Assert.Equal("acp:sessions", type);
        Assert.Equal([("kept", true), ("nothing", false)], payload.GetProperty("sessions").EnumerateArray()
            .Select(x => (x.GetProperty("sessionId").GetString()!, x.GetProperty("transcriptKept").GetBoolean())));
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

    // -- F006: only a typed "gone" may be read as gone -------------------------

    private void FailNextRpcWith(int code, string message)
        => _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(code, message)));

    [Theory]
    [InlineData("acp:attach", "acp:error")]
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

    // -- F008: a shared bridge must not fan one notification out per context ----

    // -- daemonInstanceId travels verbatim, or not at all ----------------------

    [Theory]
    [InlineData("acp:list", "acp:sessions")]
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
    public async Task List_OmitsTheDaemonInstanceIdWhenTheHostReportedNone(string method, string reply)
    {
        AnswerNextRpc("""{ "sessions": [] }""");

        var (type, payload) = await SingleReplyFor(method, """{ "sessionManagerId": "wsl-1" }""");

        Assert.Equal(reply, type);
        Assert.False(payload.TryGetProperty("daemonInstanceId", out _));
    }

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

    /// <summary>
    /// A replaced session server took the chat's route with it. The chat it cut off could not be closed then: the page said
    /// that its agent may still run, and the chat came back at the next reload.
    /// </summary>
    [Fact]
    public async Task AcpClose_AfterItsSessionManagerWasReplaced_GoesToTheOneInItsPlace()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-replaced", new WslTransportConfig { Distro = "Ubuntu" });
        using var retirement = SessionManagerRetirement.FollowRegistry(registry, _contextManager,
            _acpHandler.OnSessionManagerRetired, _acpHandler.OnSessionManagerReplaced);
        _acpHandler.RecordSessionHostForTest("cut-off", "sm-replaced");

        registry.RetireWithDaemon("sm-replaced", successor: "wsl-1");
        var (type, payload) = await SingleReplyFor("acp:close", """{ "sessionId": "cut-off", "correlationId": "corr-r" }""");

        Assert.Equal("acp:close:result", type);
        Assert.Equal("corr-r", payload.GetProperty("correlationId").GetString());
        Assert.Equal("acp.close", Assert.Single(_bridgeManager.Bridge.SentRequests).Method);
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

    [Theory]
    [InlineData("acp:attach", "acp:error")]
    public async Task Operation_WithoutASessionId_IsAnsweredWithTheRequestIds(string method, string errorType)
    {
        // A missing sessionId used to return without a word, and the caller waited out its whole silence budget for nothing.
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
