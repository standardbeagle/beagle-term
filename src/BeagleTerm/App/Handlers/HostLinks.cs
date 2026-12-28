using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// One host this window is connected to, as the page addresses it: <c>host:&lt;connection key&gt;</c> (this computer is
/// <c>host:local</c>). <paramref name="Epoch"/> tells two connections to one host apart.
/// </summary>
internal sealed record HostLink(string Id, TransportConfig Config, ISessionBridge Bridge, long Epoch);

/// <summary>
/// How the page hears what is the HOST's and no terminal's: posts and questions, surfaces, checks, projects, the backlog,
/// status items, a pending shutdown, the terminals' activity. There is a link as long as the window is connected to the host
/// (<see cref="DaemonDesktopBackend"/> makes and ends it), whether or not any tab is on it. Those lists used to be asked for
/// when a session manager connected, so a window with tabs on other hosts only never heard a question asked on this computer.
///
/// <list type="bullet">
/// <item><c>host:linked {sessionManagerId, connectionKey, hostLabel, connectionKind, uri, epoch}</c>: ask this host for its lists, which subscribes
/// the window to them. Sent again for the connection that replaces one, so what changed meanwhile is in the lists.</item>
/// <item><c>host:unlinked {sessionManagerId, connectionKey}</c>: the connection ended.</item>
/// <item><c>host:links</c> → <c>{links}</c>: for a page that loaded, or lost its own socket, after they were made.</item>
/// </list>
///
/// A link's id is a route like a session manager's (<see cref="SessionManagerBridgeResolver.RouteFor"/>) and no session
/// manager: nothing is made on the daemon for it, and a request on it uses the connection that is up or is refused. It never
/// starts a session server, and never connects a host.
/// </summary>
internal sealed class HostLinks : IMessageHandler
{
    private readonly SessionTransportRegistry _registry;
    private readonly MessageSender _sender;
    private readonly Action<ISessionBridge, string?> _wire;
    private readonly object _gate = new();
    private long _epoch;

    /// <summary>Hears of each link that is made and of each that ended, under the lock: it must not wait.</summary>
    public SavedScreensOnHosts? SavedScreens { get; init; }

    /// <param name="wire">Forwards a bridge's notifications to the page, the host's own under the link's id; null ends that.</param>
    public HostLinks(SessionTransportRegistry registry, MessageSender sender, Action<ISessionBridge, string?> wire)
    {
        _registry = registry;
        _sender = sender;
        _wire = wire;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register("host:links", p =>
    {
        // Under the lock: a link made meanwhile is announced after this answer, never before one that lacks it.
        lock (_gate)
            _sender.Reply("host:links", RequestIds.From(p), new Dictionary<string, object?> { ["links"] = _registry.HostLinks.Select(Describe).ToArray() });
        return Task.CompletedTask;
    });

    /// <summary>The window is connected to <paramref name="config"/>'s host by <paramref name="bridge"/>.</summary>
    public void Linked(TransportConfig config, ISessionBridge bridge)
    {
        if (config.ConnectionKey is not { Length: > 0 } key) return;
        lock (_gate)
        {
            var id = SessionTransportRegistry.HostLinkPrefix + key;
            if (_registry.TryGetHostLink(id, out var now))
            {
                if (ReferenceEquals(now.Bridge, bridge)) return;
                _wire(now.Bridge, null);
            }
            var link = new HostLink(id, config, bridge, ++_epoch);
            // Wired and routed before the page is told: it asks at once, and what changes from then on must reach it.
            _wire(bridge, id);
            _registry.SetHostLink(link);
            _sender.Send("host:linked", Describe(link));
            SavedScreens?.Linked(link);
        }
    }

    /// <summary>The connection ended. One that was replaced already says nothing.</summary>
    public void Unlinked(ISessionBridge bridge)
    {
        lock (_gate)
            foreach (var link in _registry.HostLinks.Where(l => ReferenceEquals(l.Bridge, bridge)))
            {
                _registry.RemoveHostLink(link);
                SavedScreens?.Unlinked(link);
                _wire(bridge, null);
                _sender.Send("host:unlinked", new Dictionary<string, object?> { ["sessionManagerId"] = link.Id, ["connectionKey"] = link.Config.ConnectionKey });
            }
    }

    private static Dictionary<string, object?> Describe(HostLink link) => new()
    {
        ["sessionManagerId"] = link.Id,
        ["connectionKey"] = link.Config.ConnectionKey,
        ["hostLabel"] = link.Config.HostLabel,
        ["connectionKind"] = link.Config.Kind,
        ["uri"] = link.Config.Uri,
        ["epoch"] = link.Epoch,
    };
}

/// <summary>The manager of a host link's route: the connection that is up, or a refusal. It connects nothing.</summary>
internal sealed class LinkedHostBridge(ISessionBridge? bridge) : ISessionBridgeManager
{
    internal const string NotConnected = "That host is not connected";

    public bool CanReportConnectedBridge => true;
    public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => bridge;
    public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) =>
        bridge is not null ? Task.FromResult(bridge) : Task.FromException<ISessionBridge>(new SessionRuntimeUnavailableException(NotConnected));
    public void RemoveBridge(TransportConfig config) { }
    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
}
