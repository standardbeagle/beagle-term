using System.Text.Json;
using BeagleTerm.Notifications;

namespace BeagleTerm.App.Handlers;

internal sealed class WatchRuleHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly NotificationService _notificationService;

    public WatchRuleHandler(MessageSender sender, NotificationService notificationService)
    {
        _sender = sender;
        _notificationService = notificationService;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("watchRule:list", _ => { HandleWatchRuleList(); return Task.CompletedTask; });
        register("watchRule:toggle", p => { HandleWatchRuleToggle(p); return Task.CompletedTask; });
    }

    private void HandleWatchRuleList()
    {
        var rules = _notificationService.WatchRuleEngine.Rules.Values
            .Select(r => new
            {
                id = r.Id,
                name = r.Name,
                toolMatcher = r.ToolMatcher,
                isBuiltIn = r.IsBuiltIn,
                enabled = r.Enabled,
                patternCount = r.Patterns.Count
            })
            .ToList();
        _sender.Send("watchRule:list", new { rules });
    }

    private void HandleWatchRuleToggle(JsonElement payload)
    {
        var ruleId = payload.TryGetProperty("ruleId", out var ridEl) ? ridEl.GetString() : null;
        var enabled = payload.TryGetProperty("enabled", out var enEl) && enEl.GetBoolean();
        if (ruleId is null)
        {
            _sender.SendError("watchRule:toggle requires 'ruleId'");
            return;
        }
        _notificationService.WatchRuleEngine.SetRuleEnabled(ruleId, enabled);
        _sender.Send("watchRule:toggled", new { ruleId, enabled });
    }
}
