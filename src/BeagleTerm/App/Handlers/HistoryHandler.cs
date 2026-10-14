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
    /// <c>getHistory</c> is offloaded to the pool for the same reason as the environment
    /// handlers: <c>context.GetHistory()</c> is a blocking bridge RPC behind a synchronous
    /// interface, and a handler returning <c>Task.CompletedTask</c> never yields — so
    /// running it inline held the transport read thread for the whole round trip (measured
    /// p95 41ms locally, and it scales with link latency on WSL/SSH).
    ///
    /// <para>
    /// <c>history:recent:list</c> / <c>history:recent:add</c> are gone: nothing sent either
    /// (the connection picker asks <c>history:recent</c>, which ProfileMessageHandler answers),
    /// and <c>list</c> answered a failure with an empty list, indistinguishable from "no history".
    /// </para>
    /// </remarks>
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("getHistory", p => Task.Run(() => HandleGetHistory(p)));
    }

    private void HandleGetHistory(JsonElement payload)
    {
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

        var history = context.GetHistory();
        // sessionId is the resolved context's id (the local session's when none was named),
        // which is why it is set explicitly rather than left to the id echo.
        _sender.ReplyAs("history:list", ids, new Dictionary<string, object?>
        {
            ["sessionId"] = context.Id, ["history"] = history,
        });
    }
}
