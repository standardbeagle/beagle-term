using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>http:*</c>: the HTTP client panel's requests, forwarded to the <c>http.*</c> capability on the
/// host of the session they name and answered as <c>http:&lt;x&gt;:result</c> / <c>:error</c> with the
/// request's ids echoed. The session is required: a request sent from a WSL panel must go out from
/// WSL, never from the GUI's machine because the id was missing.
/// </summary>
internal sealed class HttpClientMessageHandler : IMessageHandler
{
    /// <summary>Frontend message → daemon method.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Methods = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["http:send"] = HttpCapabilityMethods.Send,
        ["http:history"] = HttpCapabilityMethods.History,
        ["http:parse"] = HttpCapabilityMethods.Parse,
        ["http:format"] = HttpCapabilityMethods.Format,
        ["http:listCollections"] = HttpCapabilityMethods.CollectionsList,
        ["http:saveCollection"] = HttpCapabilityMethods.CollectionsSave,
        ["http:deleteCollection"] = HttpCapabilityMethods.CollectionsDelete,
        ["http:listEnvironments"] = HttpCapabilityMethods.EnvironmentsList,
        ["http:saveEnvironment"] = HttpCapabilityMethods.EnvironmentsSave,
        ["http:deleteEnvironment"] = HttpCapabilityMethods.EnvironmentsDelete,
    };

    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveBridge;

    public HttpClientMessageHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, id => SessionContextResolution.ResolveBridgeAsync(sessionContextManager, id)) { }

    internal HttpClientMessageHandler(MessageSender sender, Func<string?, Task<ISessionBridge?>> resolveBridge)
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
        if (string.IsNullOrEmpty(ids.RoutingSessionId))
        {
            _sender.ReplyError(message, ids, "The panel's session is not known yet");
            return;
        }

        try
        {
            if (await _resolveBridge(ids.RoutingSessionId).ConfigureAwait(false) is not { } bridge)
            {
                _sender.ReplyError(message, ids, "The session's host is not connected");
                return;
            }

            var outcome = await new HttpClientProxy(bridge)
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
            // The exception, never the payload: a request may carry credentials.
            DiagnosticLog.Log($"[HttpClientMessageHandler] {message} failed: {ex.GetType().Name}: {ex.Message}");
            _sender.ReplyError(message, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
