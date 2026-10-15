using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

internal sealed class HistoryHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionContextManager _sessionContextManager;

    public HistoryHandler(MessageSender sender, SessionContextManager sessionContextManager)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
    }

    /// <remarks>
    /// <c>getHistory</c> awaits its bridge RPC, and starts by leaving the read thread
    /// (<see cref="HandlerYield.OffReadThread"/>) for the same reason as the environment handlers.
    /// It used to call a synchronous <c>context.GetHistory()</c> that was sync-over-async: inline it
    /// held the transport read thread for the whole round trip (measured p95 41ms locally, and it
    /// scales with link latency on WSL/SSH); under <c>Task.Run</c> it parked a pool thread for it
    /// instead, which during a reconnect was the whole reconnect.
    ///
    /// <para>
    /// <c>history:recent:list</c> / <c>history:recent:add</c> are gone: nothing sent either
    /// (the connection picker asks <c>history:recent</c>, which ProfileMessageHandler answers),
    /// and <c>list</c> answered a failure with an empty list, indistinguishable from "no history".
    /// </para>
    /// </remarks>
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("getHistory", HandleGetHistoryAsync);
    }

    private async Task HandleGetHistoryAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);

        ISessionContext context;
        try
        {
            // Null id means the local session; an unknown id is the caller's error and is
            // answered on its own correlation id rather than with some other session's history.
            context = _sessionContextManager.GetContextForSession(ids.RoutingSessionId);
        }
        catch (UnknownSessionException ex)
        {
            DiagnosticLog.Log($"[HistoryHandler] getHistory: {ex.Message}");
            _sender.ReplyError("getHistory", ids, ErrorSanitizer.ForClient(ex));
            return;
        }
        catch (InvalidOperationException ex)
        {
            // Null id, and the local session is not registered yet (startup race, not a fault).
            DiagnosticLog.Log($"[HistoryHandler] getHistory: local session not available: {ex.Message}");
            _sender.ReplyError("getHistory", ids, HandlerErrors.NoLocalSessionYet);
            return;
        }

        var history = await context.GetHistoryAsync();
        // sessionId is the resolved context's id (the local session's when none was named),
        // which is why it is set explicitly rather than left to the id echo.
        _sender.ReplyAs("history:list", ids, new Dictionary<string, object?>
        {
            ["sessionId"] = context.Id, ["history"] = history,
        });
    }
}
