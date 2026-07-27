using System.Text.Json;
using BeagleTerm.Notifications;

namespace BeagleTerm.App.Handlers;

internal sealed class PipeRouteHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly NotificationService _notificationService;

    public PipeRouteHandler(MessageSender sender, NotificationService notificationService)
    {
        _sender = sender;
        _notificationService = notificationService;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("pipeRoute:list", _ => { HandlePipeRouteList(); return Task.CompletedTask; });
        register("pipeRoute:create", p => { HandlePipeRouteCreate(p); return Task.CompletedTask; });
        register("pipeRoute:remove", p => { HandlePipeRouteRemove(p); return Task.CompletedTask; });
    }

    private void HandlePipeRouteList()
    {
        var routes = _notificationService.PipeRouter.Routes.Values
            .Select(r => new
            {
                id = r.Id,
                name = r.Name,
                minSeverity = r.MinSeverity?.ToString(),
                sourceFilter = r.SourceFilter?.ToString(),
                sourceIdFilter = r.SourceIdFilter,
                watchRuleIdFilter = r.WatchRuleIdFilter,
                targetType = r.Target switch
                {
                    PtyPipeTarget => "pty",
                    ClaudePipeTarget => "claude",
                    CommandPipeTarget => "command",
                    _ => "unknown"
                },
                messageTemplate = r.MessageTemplate,
                enabled = r.Enabled
            })
            .ToList();
        _sender.Send("pipeRoute:list", new { routes });
    }

    private void HandlePipeRouteCreate(JsonElement payload)
    {
        var name = payload.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "Untitled" : "Untitled";
        var targetType = payload.TryGetProperty("targetType", out var ttEl) ? ttEl.GetString() : null;
        var targetSessionId = payload.TryGetProperty("targetSessionId", out var tsEl) ? tsEl.GetString() ?? "active" : "active";

        if (targetType is null)
        {
            _sender.SendError("pipeRoute:create requires 'targetType'");
            return;
        }

        PipeTarget target = targetType switch
        {
            "pty" => new PtyPipeTarget(targetSessionId),
            "claude" => new ClaudePipeTarget(targetSessionId),
            "command" => new CommandPipeTarget(payload.TryGetProperty("commandTemplate", out var ctEl) ? ctEl.GetString() ?? "" : ""),
            _ => new PtyPipeTarget(targetSessionId)
        };

        NotificationSeverity? minSeverity = null;
        if (payload.TryGetProperty("minSeverity", out var msEl) && msEl.GetString() is string ms)
        {
            if (Enum.TryParse<NotificationSeverity>(ms, true, out var parsed))
                minSeverity = parsed;
        }

        var route = new PipeRoute
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            MinSeverity = minSeverity,
            Target = target,
            MessageTemplate = payload.TryGetProperty("messageTemplate", out var mtEl) ? mtEl.GetString() ?? "{title}: {message}" : "{title}: {message}"
        };

        _notificationService.PipeRouter.AddRoute(route);
        _sender.Send("pipeRoute:created", new { id = route.Id, name = route.Name });
    }

    private void HandlePipeRouteRemove(JsonElement payload)
    {
        var routeId = payload.TryGetProperty("routeId", out var ridEl) ? ridEl.GetString() : null;
        if (routeId is null)
        {
            _sender.SendError("pipeRoute:remove requires 'routeId'");
            return;
        }
        _notificationService.PipeRouter.RemoveRoute(routeId);
        _sender.Send("pipeRoute:removed", new { routeId });
    }
}
