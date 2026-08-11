using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

internal sealed class HistoryHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionContextManager _sessionContextManager;
    private readonly SessionStore _sessionStore;

    public HistoryHandler(
        MessageSender sender,
        SessionContextManager sessionContextManager,
        SessionStore sessionStore)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _sessionStore = sessionStore;
    }

    /// <remarks>
    /// <c>getHistory</c> is offloaded to the pool for the same reason as the environment
    /// handlers: <c>context.GetHistory()</c> is a blocking bridge RPC behind a synchronous
    /// interface, and a handler returning <c>Task.CompletedTask</c> never yields — so
    /// running it inline held the transport read thread for the whole round trip (measured
    /// p95 41ms locally, and it scales with link latency on WSL/SSH). The recent-history
    /// handlers touch only the local store and stay inline.
    /// </remarks>
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("getHistory", p => Task.Run(() => HandleGetHistory(p)));
        register("history:recent:list", _ => { HandleHistoryRecentList(); return Task.CompletedTask; });
        register("history:recent:add", p => { HandleHistoryRecentAdd(p); return Task.CompletedTask; });
    }

    private void HandleGetHistory(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        var context = _sessionContextManager.GetContext(sessionId ?? "default");
        var history = context.GetHistory();
        _sender.Send("history:list", new { sessionId = context.Id, history });
    }

    private void HandleHistoryRecentList()
    {
        try
        {
            var entries = _sessionStore.GetRecentHistory();
            _sender.Send("history:recent:list:result", new { entries });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load reconnect history: {ex.Message}");
            _sender.Send("history:recent:list:result", new { entries = new List<ConnectionHistoryEntry>() });
        }
    }

    private void HandleHistoryRecentAdd(JsonElement payload)
    {
        try
        {
            var command = payload.GetProperty("command").GetString() ?? "";
            var sourceKind = payload.GetProperty("sourceKind").GetString() ?? "";
            var sourceUri = payload.TryGetProperty("sourceUri", out var uri) ? uri.GetString() : null;
            var cwd = payload.TryGetProperty("cwd", out var cwdEl) ? cwdEl.GetString() : null;

            if (!string.IsNullOrEmpty(command) && !string.IsNullOrEmpty(sourceKind))
            {
                _sessionStore.AddOrUpdateHistoryEntry(new ConnectionHistoryEntry
                {
                    SourceKind = sourceKind,
                    SourceUri = sourceUri,
                    Cwd = cwd,
                    Command = command,
                    UsedAt = DateTime.UtcNow
                });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to add reconnect history entry: {ex.Message}");
        }
    }
}
