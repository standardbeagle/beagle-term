using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// The phone service's part in carrying messages between the user's hosts (docs/features/process-messaging.md, "The phone service"):
/// a <see cref="DeliveryCourier"/> over the bridges it holds anyway, to this computer and to each host
/// <see cref="RemoteHostWatch"/> is attached to. It opens none. Each daemon lets it carry only to and from a host no BeagleTerm window carries to, and
/// tells it when a window that did no longer does. It is this process that carries: no message type of a paired device reaches it.
/// </summary>
internal sealed class PhoneCourier(string machineName, Func<string?> key, TimeProvider? time = null) : IDisposable, IAsyncDisposable
{
    private readonly DeliveryCourier _courier = new(WindowDeclaration.Remote, machineName, time, key);
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));
    private readonly object _gate = new();
    private readonly Dictionary<string, (ISessionBridge Bridge, List<IDisposable> Subscriptions)> _on = new(StringComparer.Ordinal);

    /// <summary>A bridge is connected: to <paramref name="host"/>, or to this computer (null).</summary>
    public void Attach(string? host, ISessionBridge bridge)
    {
        lock (_gate)
        {
            if (_on.TryGetValue(host ?? "", out var was))
            {
                if (ReferenceEquals(was.Bridge, bridge)) return;
                foreach (var s in was.Subscriptions) s.Dispose();
            }
            EventHandler<WorkspaceNotificationEventArgs> onNotification = (_, e) => OnNotification(host, e);
            EventHandler<TransportDisconnectedEventArgs> onDisconnected = (_, _) => Detach(host, bridge);
            EventHandler onClosed = (_, _) => Detach(host, bridge);
            _on[host ?? ""] = (bridge,
            [
                _tracker.Track(() => bridge.NotificationReceived += onNotification, () => bridge.NotificationReceived -= onNotification),
                _tracker.Track(() => bridge.Disconnected += onDisconnected, () => bridge.Disconnected -= onDisconnected),
                _tracker.Track(() => bridge.Closed += onClosed, () => bridge.Closed -= onClosed),
            ]);
        }
        _courier.Attach(host, bridge);
    }

    private void Detach(string? host, ISessionBridge bridge)
    {
        lock (_gate)
        {
            if (!_on.TryGetValue(host ?? "", out var on) || !ReferenceEquals(on.Bridge, bridge)) return;
            _on.Remove(host ?? "");
            foreach (var s in on.Subscriptions) s.Dispose();
        }
        _courier.Detach(host, bridge);
    }

    private void OnNotification(string? host, WorkspaceNotificationEventArgs e)
    {
        switch (e.Method)
        {
            case "delivery.changed" when e.Params is { ValueKind: JsonValueKind.Object } p: _courier.Changed(host, p); break;
            case "delivery.windowGone": _courier.WindowGone(host); break;
            case "delivery.hostChanged": _courier.HostChanged(host); break;
        }
    }

    public void Dispose()
    {
        _tracker.Dispose();
        _courier.Dispose();
    }

    /// <summary><see cref="Dispose"/>, and returns once nothing is being carried (<see cref="DeliveryCourier.DisposeAsync"/>).</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return _courier.DisposeAsync();
    }
}
