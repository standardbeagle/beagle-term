using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>serve:detect {sessionManagerId, path}</c> and <c>serve:waitListening {sessionManagerId, path, entryId, port?, timeoutMs?}</c>
/// (docs/features/serve.md): forwarded to the serve capability of the host the session runs on, through its bridge
/// (<see cref="ServeProxy"/>). Nothing is decided here; the reply is the host's answer, flattened, with the request's ids.
/// </summary>
internal sealed class ServeMessageHandler : IMessageHandler
{
    internal const string Detect = "serve:detect";
    internal const string WaitListening = "serve:waitListening";

    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveBridge;

    public ServeMessageHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, id => SessionContextResolution.ResolveBridgeAsync(sessionContextManager, id)) { }

    internal ServeMessageHandler(MessageSender sender, Func<string?, Task<ISessionBridge?>> resolveBridge)
    {
        _sender = sender;
        _resolveBridge = resolveBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register(Detect, HandleDetectAsync);
        register(WaitListening, HandleWaitAsync);
    }

    private Task HandleDetectAsync(JsonElement payload) => AnswerAsync(Detect, payload, async (proxy, path) =>
    {
        var outcome = await proxy.DetectAsync(path).ConfigureAwait(false);
        return (outcome.Result is null ? null : JsonSerializer.SerializeToElement(outcome.Result), outcome.Error);
    });

    private Task HandleWaitAsync(JsonElement payload) => AnswerAsync(WaitListening, payload, async (proxy, path) =>
    {
        var entryId = JsonPayload.String(payload, "entryId");
        if (string.IsNullOrEmpty(entryId)) return (null, "Missing 'entryId'");
        int? port = payload.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : null;
        int? timeoutMs = payload.TryGetProperty("timeoutMs", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var ms) ? ms : null;
        var outcome = await proxy.WaitListeningAsync(new ServeWaitListeningRequest(path, entryId, port, timeoutMs)).ConfigureAwait(false);
        return (outcome.Result is null ? null : JsonSerializer.SerializeToElement(outcome.Result), outcome.Error);
    });

    private async Task AnswerAsync(string method, JsonElement payload,
        Func<ServeProxy, string, Task<(JsonElement? Result, string? Error)>> ask)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        try
        {
            var path = JsonPayload.String(payload, "path");
            if (string.IsNullOrEmpty(path))
            {
                _sender.ReplyError(method, ids, "Missing 'path'");
                return;
            }
            var bridge = await _resolveBridge(ids.RoutingSessionId).ConfigureAwait(false);
            if (bridge is null)
            {
                _sender.ReplyError(method, ids, "No session bridge available");
                return;
            }
            var (result, error) = await ask(new ServeProxy(bridge), path).ConfigureAwait(false);
            if (result is null) _sender.ReplyError(method, ids, error ?? "The host could not say how to serve this");
            else _sender.Reply(method, ids, MessageSenderReplyExtensions.Flatten(result));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ServeMessageHandler] {method} failed: {ex.GetType().Name}");
            _sender.ReplyError(method, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
