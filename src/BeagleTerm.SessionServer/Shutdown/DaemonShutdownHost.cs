using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// <see cref="IShutdownHost"/> over the daemon's own parts: the process index (activity), the message
/// handler (the daemon's notes), the event bus, the attached clients, and the final stop
/// <c>server.shutdown</c> has always run.
/// </summary>
internal sealed class DaemonShutdownHost(
    ProcessRpcHandler processes,
    MessageRpcHandler messages,
    EventBus bus,
    Func<IReadOnlyCollection<ServerClient>> clients,
    Func<string, Task> finalStop) : IShutdownHost
{
    public IReadOnlyList<ShutdownTerminal> Terminals()
    {
        var now = DateTime.UtcNow;
        var rows = new List<ShutdownTerminal>();
        foreach (var managed in processes.LiveProcesses())
        {
            if (managed.IsReadOnly) continue;
            string state;
            try { state = managed.CurrentActivity(now)?.State ?? ActivityClassifier.Unknown; }
            catch (Exception) { state = ActivityClassifier.Unknown; }
            var id = managed.Model.Id;
            var pane = processes.Panes.TryGet(id, out var p) ? PaneRegistry.PaneId(p.Number) : null;
            rows.Add(new ShutdownTerminal(id, pane, processes.NameOf(id) ?? managed.Model.Name, state));
        }
        return rows;
    }

    public async Task<bool> MailAsync(string processId, string text, CancellationToken ct)
        => (await messages.SendFromDaemonAsync(processId, ShutdownPlanner.SenderName, text, typed: false, ct).ConfigureAwait(false)).Delivered;

    public void Emit(string type, object data) => bus.Emit(type, EventSubject.None, data);

    public void NotifyClients(string method, object payload)
    {
        var line = JsonRpcProtocol.SerializeNotification(method, payload);
        // Bounded and unawaited: one wedged client must neither delay the others nor the plan.
        _ = SessionServer.NotifyAllBoundedAsync(clients(), line, SessionServer.ShutdownNotifyBound);
    }

    public Task FinalStopAsync(string reason, CancellationToken ct) => finalStop(reason);
}
