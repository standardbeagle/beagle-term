using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>One host the window is attached to: its connection key, the name a person reads, its daemon's bridge.</summary>
internal sealed record HostBridge(string ConnectionKey, string HostLabel, ISessionBridge Bridge);

/// <summary>
/// The session servers this window is attached to, by connection key — the newest bridge for each, as every
/// connect, reconnect and re-acquired bridge passes through <c>SmHandler.BridgeConnected</c>. Settings → Remote
/// access asks them for the web hosts that registered with them, and the new-device card listens to each of them
/// (docs/design/web-client/DESIGN.md, "Pairing from another computer").
/// </summary>
internal sealed class HostBridges
{
    private readonly ConcurrentDictionary<string, HostBridge> _byKey = new(StringComparer.Ordinal);

    /// <summary>
    /// Records <paramref name="bridge"/> as the connection to <paramref name="config"/>'s session server. Returns the
    /// entry, or null for a transport with no session server and for this computer's own session server: this
    /// computer's web host is the one Settings already drives over its owner-only web.sock, and its card arrives on
    /// the local bridge. A web host anywhere else — an SSH server, a WSL distro — is reached through the session
    /// server it registered with.
    /// </summary>
    public HostBridge? Add(TransportConfig config, ISessionBridge bridge)
    {
        if (config.ConnectionKey is not { } key || key == TransportConfig.LocalConnectionKey) return null;
        return _byKey.AddOrUpdate(key, new HostBridge(key, config.HostLabel, bridge),
            (_, old) => ReferenceEquals(old.Bridge, bridge) ? old : new HostBridge(key, config.HostLabel, bridge));
    }

    public HostBridge? Get(string connectionKey) => _byKey.TryGetValue(connectionKey, out var h) ? h : null;

    /// <summary>The hosts other than this computer's own session server, by name.</summary>
    public IReadOnlyList<HostBridge> OtherComputers() =>
        _byKey.Values.OrderBy(h => h.HostLabel, StringComparer.OrdinalIgnoreCase).ToArray();
}
