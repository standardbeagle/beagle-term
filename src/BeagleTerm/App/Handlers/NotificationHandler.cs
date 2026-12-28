using System.Text.Json;
using BeagleTerm.Notifications;

namespace BeagleTerm.App.Handlers;

internal sealed class NotificationHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly NotificationService _notificationService;

    public NotificationHandler(MessageSender sender, NotificationService notificationService)
    {
        _sender = sender;
        _notificationService = notificationService;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("notification:dismiss", p => { HandleNotificationDismiss(p); return Task.CompletedTask; });
        register("notification:dismissAll", _ => Task.CompletedTask);
        register("notification:list", _ => { HandleNotificationList(); return Task.CompletedTask; });
    }

    private void HandleNotificationDismiss(JsonElement payload)
    {
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (id is null)
        {
            _sender.ReplyError("notification:dismiss", RequestIds.From(payload), "notification:dismiss requires 'id'");
            return;
        }
        _sender.Send("notification:dismissed", new { id });
    }

    private void HandleNotificationList()
    {
        var notifications = _notificationService.GetRecentNotifications();
        _sender.Send("notification:list", new { notifications });
        while (_notificationService.TryTakeForFirstPage(out var news))
        {
            _notificationService.Announce(news.What);
            news.Told();
        }
    }
}
