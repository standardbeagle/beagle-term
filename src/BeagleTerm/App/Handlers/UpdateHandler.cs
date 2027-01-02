using System.Text.Json;
using BeagleTerm.App.Updates;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>update:state</c> (page asks) / <c>update:state</c> (pushed), <c>update:check</c>,
/// <c>update:download</c>, <c>update:apply</c>. The page only renders; every decision is the
/// service's. The app-wide service outlives a page reload, so a new router re-subscribes.
/// <c>update:notice</c> (page asks with <c>update:notice:get</c>) / <c>update:notice:answer</c>: a deploy push that is about to
/// close the window (<see cref="UpdateNotice"/>).
/// </summary>
internal sealed class UpdateHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly UpdateService _service;
    private readonly UpdateNotice _notice;
    private readonly EventSubscriptionTracker _subs = new(m => DiagnosticLog.Log(m));

    public UpdateHandler(MessageSender sender, UpdateService service, UpdateNotice notice)
    {
        _sender = sender;
        _service = service;
        _notice = notice;
        _subs.Track(() => _service.StateChanged += Push, () => _service.StateChanged -= Push);
        _subs.Track(() => _notice.Changed += PushNotice, () => _notice.Changed -= PushNotice);
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("update:get", _ => { Push(_service.State); return Task.CompletedTask; });
        register("update:check", _ => _service.CheckAsync());
        register("update:download", _ => _service.DownloadAsync());
        // Off the message path: it asks the session server, and may wait for it and the web host to stop.
        register("update:apply", p =>
        {
            var sessionsMayEnd = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("endsSessions", out var e) && e.ValueKind == JsonValueKind.True;
            return Task.Run(() => _service.Apply(sessionsMayEnd));
        });
        register("update:notice:get", _ => { _notice.PageAsks(); return Task.CompletedTask; });
        register("update:notice:answer", p =>
        {
            _notice.Answer(Text(p, "id"), Text(p, "choice"));
            return Task.CompletedTask;
        });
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
        notInstalled = s.NotInstalled,
    });

    private static string? Text(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private void PushNotice(UpdateNotice.Pending? n, bool notSaved) => _sender.Send("update:notice", new
    {
        id = n?.Id,
        goesAt = n?.GoesAt,
        limitAt = n?.LimitAt,
        choice = n?.Choice,
        notSaved,
    });

    public void Dispose() => _subs.Dispose();
}
