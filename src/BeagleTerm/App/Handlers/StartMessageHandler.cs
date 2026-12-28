using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>start:found {runId?, after?, retry?}</c> → the start page's list from this computer's session server
/// (<see cref="StartProxy"/>, docs/features/start-page.md), with the request's ids. A look the server no longer keeps is
/// answered <c>{gone: true}</c>, and the page starts a new one. Nothing is decided here.
/// </summary>
internal sealed class StartMessageHandler : IMessageHandler
{
    internal const string Found = "start:found";

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _localBridge;

    /// <param name="localBridge">This computer's session server itself, not a session's: the page is there before any session is.</param>
    public StartMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge)
    {
        _sender = sender;
        _localBridge = localBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register(Found, HandleAsync);

    internal async Task HandleAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var given = GuiRequestCancellation.Token;
        await HandlerYield.OffReadThread();
        try
        {
            var bridge = await _localBridge(given).ConfigureAwait(false);
            long? after = payload.TryGetProperty("after", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var n) ? n : null;
            var outcome = await new StartProxy(bridge).FoundAsync(
                new StartFoundRequest(JsonPayload.String(payload, "runId"), after, JsonPayload.String(payload, "retry")), given).ConfigureAwait(false);
            if (outcome.Result is { } result) _sender.Reply(Found, ids, MessageSenderReplyExtensions.Flatten(JsonSerializer.SerializeToElement(result)));
            else if (outcome.Gone) _sender.Reply(Found, ids, new Dictionary<string, object?> { ["gone"] = true });
            else _sender.ReplyError(Found, ids, outcome.Error!);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) DiagnosticLog.Log($"[StartMessageHandler] {Found} failed: {ex.GetType().Name}");
            _sender.ReplyError(Found, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
