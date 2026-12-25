using System.Text.Json;
using BeagleTerm.App.Updates;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>update:state</c> (page asks) / <c>update:state</c> (pushed), <c>update:check</c>,
/// <c>update:download</c>, <c>update:apply</c>. The page only renders; every decision is the
/// service's. The app-wide service outlives a page reload, so a new router re-subscribes.
/// </summary>
internal sealed class UpdateHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly UpdateService _service;
    private readonly EventSubscriptionTracker _subs = new(m => DiagnosticLog.Log(m));

    public UpdateHandler(MessageSender sender, UpdateService service)
    {
        _sender = sender;
        _service = service;
        _subs.Track(() => _service.StateChanged += Push, () => _service.StateChanged -= Push);
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("update:get", _ => { Push(_service.State); return Task.CompletedTask; });
        register("update:check", _ => _service.CheckAsync());
        register("update:download", _ => _service.DownloadAsync());
        register("update:apply", _ => { _service.Apply(); return Task.CompletedTask; });
    }

    private void Push(UpdateState s) => _sender.Send("update:state", new
    {
        phase = s.Phase.ToString().ToLowerInvariant(),
        currentVersion = s.CurrentVersion,
        availableVersion = s.AvailableVersion,
        notes = s.Notes,
        sizeBytes = s.SizeBytes,
        progress = s.Progress,
        error = s.Error,
        lastCheckedAt = s.LastCheckedAt,
        manualUpgradeCommand = s.ManualUpgradeCommand,
        endsSessions = s.EndsSessions,
    });

    public void Dispose() => _subs.Dispose();
}
