using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// One request from the frontend to a session server, end to end: route the session manager it
/// names, acquire (and wire) that host's bridge, send the RPC, and answer every way it can fail on
/// the request's own <see cref="ReplyScope"/>.
///
/// <para>
/// <c>SmHandler</c> and <c>ProcessHandler</c> each carried their own copy of this —
/// <c>GetLocalBridgeAsync</c>, <c>GetBridgeForSessionAsync</c>, <c>TryBridgeCallAsync</c> — and the
/// copies differed in which ids their failures echoed and which channel they used. A bridge that
/// throws (a daemon killed under it, a timeout) rather than replying used to escape to the
/// dispatcher's catch-all, whose generic <c>error</c> only an <c>rpc.ts</c> request can match: an
/// <c>sm:exec</c> or a <c>process:spawn</c> then waited out its whole silence deadline. Here a
/// fault is always answered on the request's channel, and the caller sees a
/// <see cref="BridgeReply"/> that says whether anything is left for it to answer.
/// </para>
/// </summary>
internal sealed class BridgeRequestPipeline
{
    /// <summary>The error code of a request its host never answered: it may or may not have arrived there.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>
    /// Whether such a request is refused with <see cref="Unreachable"/>. Set by the handlers of what the user answers and sets, whose page then
    /// keeps it or says that it was not sent. Not by default: a fault of <c>process:attach</c> carries no code, which the page could take for
    /// word of the process.
    /// </summary>
    public bool NamesUnreachable { get; set; }

    private readonly SessionManagerBridgeResolver _routes;
    private readonly Action<ISessionBridge, string?> _wire;
    private readonly string _logPrefix;

    /// <param name="wire">
    /// Wires the handler's notification forwarding onto an acquired bridge. Called with the
    /// session manager id for a remote route (DESIGN-1a correlation-tuple injection) and with null
    /// for the local one.
    /// </param>
    public BridgeRequestPipeline(SessionManagerBridgeResolver routes, Action<ISessionBridge, string?> wire,
        string logPrefix)
    {
        _routes = routes;
        _wire = wire;
        _logPrefix = logPrefix;
    }

    public SessionRoute RouteFor(string? sessionManagerId) => _routes.RouteFor(sessionManagerId);

    /// <summary>
    /// The bridge for <paramref name="sessionManagerId"/>, along the route
    /// <see cref="SessionManagerBridgeResolver.RouteFor"/> gives it — the local one for an id
    /// this backend never registered, on purpose: the local daemon is the judge of whether it
    /// holds that manager. Null after answering the failure on <paramref name="scope"/>.
    /// </summary>
    public async Task<ISessionBridge?> AcquireAsync(string? sessionManagerId, ReplyScope scope)
    {
        var route = _routes.RouteFor(sessionManagerId);
        try
        {
            var bridge = await route.Manager.GetOrCreateBridgeAsync(route.Config);
            _wire(bridge, route.WireId(sessionManagerId));
            return bridge;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[{_logPrefix}] {(route.IsLocal ? "Local" : "Remote")} bridge unavailable: {ex}");
            if (route.IsLocal)
                // The local route speaks for no particular manager: an unregistered id lands here.
                scope.WithoutErrorContext("sessionManagerId")
                    .Error($"Session bridge not available: {ErrorSanitizer.ForClient(ex)}", NamesUnreachable ? Unreachable : null);
            else
                scope.Error($"Remote session bridge not available: {ErrorSanitizer.ForClient(ex)}", NamesUnreachable ? Unreachable : null);
            return null;
        }
    }

    /// <summary>
    /// Sends one RPC on a bridge that may be dying. A throw is answered here
    /// (<see cref="BridgeReply.Answered"/>); a reply is handed back for the caller to read.
    /// </summary>
    /// <param name="unansweredCode">The code of a request that went out and got no answer; by default as <see cref="NamesUnreachable"/> says.</param>
    public async Task<BridgeReply> CallAsync(ISessionBridge bridge, string rpcMethod, object? rpcParams,
        ReplyScope scope, CancellationToken ct = default, string? unansweredCode = null)
    {
        try
        {
            return BridgeReply.From(await bridge.SendRequestAsync(rpcMethod, rpcParams, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller abandoned the request (rpc:cancel): nobody is waiting on an answer, so
            // there is nothing to send. The bridge has already told the daemon.
            return BridgeReply.AnsweredReply;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[{_logPrefix}] {rpcMethod} failed on the bridge: {ex}");
            scope.Error($"The session server did not answer {rpcMethod}: {ErrorSanitizer.ForClient(ex)}",
                unansweredCode ?? (NamesUnreachable ? Unreachable : null));
            return BridgeReply.AnsweredReply;
        }
    }

    /// <summary><see cref="AcquireAsync"/> then <see cref="CallAsync"/>.</summary>
    public async Task<BridgeReply> SendAsync(string? sessionManagerId, string rpcMethod, object? rpcParams,
        ReplyScope scope, CancellationToken ct = default)
    {
        var bridge = await AcquireAsync(sessionManagerId, scope);
        return bridge is null ? BridgeReply.AnsweredReply : await CallAsync(bridge, rpcMethod, rpcParams, scope, ct);
    }

    /// <summary>
    /// <see cref="SendAsync"/> for an RPC that opens something by path on the session's host. Answered with the host's
    /// refusal when its session server is on another computer (<see cref="TransportConfig.HostWorkRefusal"/>). The
    /// request also names the session it was made through: the route of an id this backend does not know is the local
    /// daemon, and only that daemon can then tell that the id is a session on another host.
    /// </summary>
    public Task<BridgeReply> SendHostWorkAsync(string? sessionManagerId, string rpcMethod,
        Dictionary<string, object?> rpcParams, ReplyScope scope, CancellationToken ct = default)
    {
        if (_routes.RouteFor(sessionManagerId).Config.HostWorkRefusal is { } refusal)
        {
            scope.Error(refusal, HostWorkUnavailableException.Code);
            return Task.FromResult(BridgeReply.AnsweredReply);
        }
        if (sessionManagerId is not null) rpcParams[ThroughParam] = sessionManagerId;
        return SendAsync(sessionManagerId, rpcMethod, rpcParams, scope, ct);
    }

    /// <summary>The daemon's name for the session a request was made through (its <c>HostWorkGuard.ThroughParam</c>).</summary>
    internal const string ThroughParam = "throughSessionManagerId";
}

/// <summary>
/// What a bridge RPC came back with. Exactly one of: already answered to the frontend (the bridge
/// could not be reached or threw), refused by the daemon, succeeded with a result, or succeeded
/// with none — which is NOT success to a caller waiting on an answer (<see cref="BridgeRefusals.NoResult"/>).
/// </summary>
internal readonly record struct BridgeReply(bool Answered, JsonRpcError? Refusal, JsonElement? Result)
{
    public static readonly BridgeReply AnsweredReply = new(true, null, null);

    public static BridgeReply From(JsonRpcResponse response)
        => response.IsError ? new(false, response.Error, null) : new(false, null, response.Result);

    public bool IsRefused => !Answered && Refusal is not null;

    /// <summary>The result, when the daemon answered with one.</summary>
    public bool TryGetResult(out JsonElement result)
    {
        if (!Answered && Refusal is null && Result is { } r && r.ValueKind != JsonValueKind.Undefined)
        {
            result = r;
            return true;
        }
        result = default;
        return false;
    }
}

/// <summary>
/// The daemon's STRUCTURED refusals, read in one place. Text is never matched: a refusal is one of
/// these only when it carries the data that says so, and the daemon's own instance id with it —
/// an older daemon, or another refusal worded alike, is not this case, and the caller treats it as
/// "could not verify", never as proof.
/// </summary>
internal static class BridgeRefusals
{
    /// <summary>The <c>code</c> a refusal carries when the daemon no longer knows the manager.</summary>
    public const string SessionManagerGoneCode = "session-manager-gone";

    /// <summary>The <c>code</c> a refusal carries when the owning daemon has no such process.</summary>
    public const string ProcessNotFoundCode = "not-found";

    /// <summary>The <c>code</c> of an attach refused because another client holds the process.</summary>
    public const string HeldElsewhereCode = "held-elsewhere";

    /// <summary>
    /// The session manager a request names was retired because its daemon was replaced
    /// (<see cref="SessionRoute.RetiredWithDaemon"/>): every process it ran is gone with that daemon.
    /// The same word the restore verdicts use for the same fact.
    /// </summary>
    public const string DaemonRestartedCode = "daemon-restarted";

    /// <summary>
    /// The allowlisted text for "the RPC succeeded and carried no result". A daemon of a slightly
    /// different build answers <c>result: null</c>, which is not an error: every route used to skip
    /// its success path and send NOTHING, which the caller cannot tell from a lost reply.
    /// </summary>
    public static string NoResult(string rpcMethod) => $"The host returned no result for {rpcMethod}";

    /// <summary>
    /// The daemon's "session manager not found": the manager it does not know, with its own
    /// instance id (<c>SmRpcHandler.HandleSmExec</c>, <c>ProcessRpcHandler.HandleProcessSpawn</c>).
    /// It is what separates "the daemon restarted under this page" from any other refusal, and the
    /// one case the frontend recovers from by itself: rebind and resend — nothing ran.
    /// </summary>
    public static bool IsSessionManagerGone(JsonRpcError? error)
        => DataOf(error) is { } data
            && data.TryGetProperty("daemonInstanceId", out _)
            && data.TryGetProperty("sessionManagerId", out _);

    /// <summary>
    /// The daemon's "process not found" for exactly <paramref name="processId"/>, with its instance
    /// id. Only proof when the daemon that said it is the one the request named
    /// (<see cref="SessionRoute.IsKnown"/>) — the caller's half of the rule.
    /// </summary>
    public static bool IsProcessNotFound(JsonRpcError? error, string processId)
        => DataOf(error) is { } data
            && data.TryGetProperty("daemonInstanceId", out _)
            && data.TryGetProperty("processId", out var p)
            && p.ValueKind == JsonValueKind.String
            && string.Equals(p.GetString(), processId, StringComparison.Ordinal);

    /// <summary>The <c>code</c> of an input refused because its write failed part-way (B11).</summary>
    public const string DeliveryUncertainCode = "delivery-uncertain";

    /// <summary>The program has the input, and the chat's record could not take it.</summary>
    public const string NotRecordedCode = "not-recorded";

    /// <summary>The <c>code</c> of an input refused because the program had exited.</summary>
    public const string ProcessExitedCode = "process-exited";

    /// <summary>The <c>code</c> of an input refused because the daemon is stopping a finished thread: nothing was written.</summary>
    public const string ChatRestingCode = "resting";

    /// <summary>
    /// The session server is handing over to a newer one and did nothing (its <c>UpgradingReason</c>): the same request can be made again.
    /// </summary>
    public static bool IsUpgrading(JsonRpcError? error)
        => DataOf(error) is { } data && data.TryGetProperty("reason", out var reason)
            && reason.ValueKind == JsonValueKind.String && reason.GetString() == UpgradingCode;

    /// <summary>The <c>code</c> of a key the session server did nothing with as it was handing over: the page sends it again.</summary>
    public const string UpgradingCode = "upgrading";

    /// <summary>The <c>code</c> where the session server said no and gave no reason the page knows.</summary>
    public const string RefusedCode = "refused";

    /// <summary>
    /// The <c>code</c>s of a numbered key that was not typed: one before it is missing, its run was given up, whether it was
    /// typed before is unknown, or the program it was meant for is no longer in front.
    /// </summary>
    public const string TypedGapCode = "typed-gap", TypedClosedCode = "typed-closed", TypedUnknownCode = "typed-unknown",
        TypedElsewhereCode = "typed-elsewhere";

    /// <summary>
    /// The daemon's own code on a refused <c>process.input</c> (<c>delivery-uncertain</c>,
    /// <c>process-exited</c>, <c>resting</c>, a numbered key's), passed on only when it is one of those: anything else is not a
    /// vocabulary the page knows.
    /// </summary>
    public static string? InputRefusalCode(JsonRpcError? error)
        => DataOf(error) is { } data
            && data.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.String
            && code.GetString() is DeliveryUncertainCode or ProcessExitedCode or ChatRestingCode
                or TypedGapCode or TypedClosedCode or TypedUnknownCode or TypedElsewhereCode
                ? code.GetString() : null;

    /// <summary>Why a command was not typed (<c>process.input {command}</c>); null for anything the page has no words for.</summary>
    public static string? CommandRefusalCode(JsonRpcError? error)
        => DataOf(error) is { } data && data.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
            && code.GetString() is "draft-present" or "question" or "not-at-prompt" or ProcessExitedCode ? code.GetString() : null;

    /// <summary>The last numbered key the session server has, as a refused one's answer says; null when it says nothing.</summary>
    public static long? TypedThrough(JsonRpcError? error)
        => DataOf(error) is { } data
            && data.TryGetProperty("typed", out var typed) && typed.ValueKind == JsonValueKind.Object
            && typed.TryGetProperty("through", out var through) && through.ValueKind == JsonValueKind.Number
            && through.TryGetInt64(out var seq) ? seq : null;

    /// <summary>
    /// The <c>code</c> of a spawn the user cancelled while it waited for an agent slot: the daemon
    /// answers <c>process.spawn</c> with reason <c>slot-cancelled</c> and nothing started
    /// (docs/features/fleet-allocation.md). The block says so instead of reading it as a failure.
    /// </summary>
    public const string SlotCancelledCode = "slot-cancelled";

    /// <summary>
    /// The <c>code</c> of a terminal on another computer that needs the user's yes first: its helper is compiled there. The
    /// refusal's words are the question. A window that waited for another's start of the same tile finds the refusal under <c>why</c>.
    /// </summary>
    public const string RemoteCompileCode = "remote-compile";

    /// <summary><see cref="SlotCancelledCode"/> or <see cref="RemoteCompileCode"/> when the daemon's refusal is that one, else null.</summary>
    public static string? SpawnRefusalCode(JsonRpcError? error)
        => DataOf(error) is { } data
            && data.TryGetProperty("reason", out var reason)
            && reason.ValueKind == JsonValueKind.String
                ? reason.GetString() switch
                {
                    SlotCancelledCode => SlotCancelledCode,
                    "remote-terminal-refused" when (DataString(error, "refusal") ?? DataString(error, "why")) == "CompileNotAgreed" => RemoteCompileCode,
                    _ => null,
                }
                : null;

    /// <summary>
    /// A short plain-word string field of a refusal's data (<c>respawnId</c>, <c>why</c>), or null —
    /// anything longer or stranger is not passed on.
    /// </summary>
    public static string? DataString(JsonRpcError? error, string name)
        => DataOf(error) is { } data
            && data.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 and <= 64 } s
            && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
                ? s : null;

    /// <summary>The client a refused attach names as the process's live holder, if any.</summary>
    public static string? HolderClientId(JsonRpcError? error)
        => DataOf(error) is { } data
            && data.TryGetProperty("holderClientId", out var holder)
            && holder.ValueKind == JsonValueKind.String
            && holder.GetString() is { Length: > 0 } id ? id : null;

    /// <summary>
    /// The daemon's per-process instance id off an RPC result, read defensively: absent, a
    /// non-string, or blank all mean "unknown", which callers must treat as "cannot prove a
    /// restart" rather than as a mismatch.
    /// </summary>
    public static string? DaemonInstanceId(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        if (!result.TryGetProperty("daemonInstanceId", out var el)) return null;
        if (el.ValueKind != JsonValueKind.String) return null;
        var value = el.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static JsonElement? DataOf(JsonRpcError? error)
        => error?.Data is { ValueKind: JsonValueKind.Object } data ? data : null;
}
