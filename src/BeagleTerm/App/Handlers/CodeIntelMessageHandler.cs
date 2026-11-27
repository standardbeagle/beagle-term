using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>code:*</c>: code-intelligence requests from the frontend, forwarded to the <c>code.*</c>
/// capability on the host of the session they name and answered as <c>code:&lt;x&gt;:result</c> /
/// <c>code:&lt;x&gt;:error</c> with the request's ids echoed, so <c>rpc.ts</c>'s
/// <c>request('code:search', { sessionManagerId, root, query })</c> settles on it.
///
/// <para>
/// The answer's fields arrive flattened (<c>hits</c>, not <c>result.hits</c>). A host that has no
/// provider, or one still indexing, answers <c>:result</c> with <c>available: false</c>,
/// <c>reason</c> and <c>hint</c> — that is not an error, and the UI shows the hint. <c>:error</c>
/// is for a bad request, a disconnected host, or a provider that failed.
/// </para>
/// </summary>
internal sealed class CodeIntelMessageHandler : IMessageHandler
{
    /// <summary>Frontend message → daemon method.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Methods = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["code:status"] = CodeIntelCapabilityMethods.Status,
        ["code:search"] = CodeIntelCapabilityMethods.Search,
        ["code:symbols"] = CodeIntelCapabilityMethods.Symbols,
        ["code:outline"] = CodeIntelCapabilityMethods.Outline,
        ["code:definition"] = CodeIntelCapabilityMethods.Definition,
        ["code:references"] = CodeIntelCapabilityMethods.References,
        ["code:summary"] = CodeIntelCapabilityMethods.Summary,
        ["code:modules"] = CodeIntelCapabilityMethods.Modules,
    };

    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveBridge;

    public CodeIntelMessageHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, id => SessionContextResolution.ResolveBridgeAsync(sessionContextManager, id)) { }

    internal CodeIntelMessageHandler(MessageSender sender, Func<string?, Task<ISessionBridge?>> resolveBridge)
    {
        _sender = sender;
        _resolveBridge = resolveBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        foreach (var (message, method) in Methods)
            register(message, payload => HandleAsync(message, method, payload));
    }

    internal async Task HandleAsync(string message, string method, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (string.IsNullOrWhiteSpace(JsonPayload.String(payload, "root")))
        {
            _sender.ReplyError(message, ids, "'root' is required");
            return;
        }

        try
        {
            if (await _resolveBridge(ids.RoutingSessionId).ConfigureAwait(false) is not { } bridge)
            {
                _sender.ReplyError(message, ids, "The session's host is not connected");
                return;
            }

            var outcome = await new CodeIntelProxy(bridge)
                .SendAsync(method, payload, GuiRequestCancellation.Token).ConfigureAwait(false);
            if (outcome.Error is { } error)
            {
                _sender.ReplyError(message, ids, error);
                return;
            }
            _sender.Reply(message, ids, MessageSenderReplyExtensions.Flatten(outcome.Result));
        }
        catch (OperationCanceledException)
        {
            _sender.ReplyError(message, ids, "Request cancelled");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[CodeIntelMessageHandler] {message} failed: {ex}");
            _sender.ReplyError(message, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
