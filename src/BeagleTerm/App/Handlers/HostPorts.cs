using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>A localhost port on the computer of one terminal.</summary>
/// <param name="Host">The computer's connection key; null is this one.</param>
/// <param name="Computer">Its name, as a person knows it.</param>
/// <param name="OpenAsync">One connection to the port. The caller owns the stream.</param>
internal sealed record HostPort(string? Host, string Computer, Func<CancellationToken, ValueTask<Stream>> OpenAsync);

/// <summary>
/// Connects to a localhost port as the computer of a terminal sees it, for the web host's pages of dev servers. Another computer is
/// reached through the SSH connection that is up, one channel per connection. Nothing listens on this computer for it, as it would for
/// a forward (<see cref="PortForwardService"/>): there is no port another program could use, and none to let go of.
/// </summary>
internal sealed class HostPorts(SessionManagerBridgeResolver routes, SessionTransportRegistry registry, WorkspaceConnectionManager connections)
{
    /// <summary>
    /// The port on the computer that <paramref name="sessionManagerId"/> names; no id is this computer. Null for an id that is not known
    /// (never this computer in its place: the same port here is another page) and for a computer whose ports cannot be reached.
    /// </summary>
    public HostPort? Find(string? sessionManagerId, int port)
    {
        var route = routes.RouteFor(sessionManagerId);
        if (!route.IsKnown || !route.HasBridgeManager || route.Config.HostWorkRefusal is not null) return null;
        var config = route.Config;
        var key = config.ConnectionKey;
        // WSL shares its localhost with the computer it runs on.
        if (config.RunsOnThisComputer) return new HostPort(null, NameOf(config, key), ct => HereAsync(port, ct));
        if (config is not WorkspaceTransportConfig || key is null) return null;
        return new HostPort(key, NameOf(config, key), async ct =>
            // Looked up for every connection: a link that dropped and came back is another object.
            connections.TryGetConnection(key, out var connection)
                ? await connection.OpenForwardedStreamAsync("localhost", port, ct).ConfigureAwait(false)
                : throw new IOException("The computer is not connected."));
    }

    private string NameOf(TransportConfig config, string? key) =>
        (key is null ? null : registry.ComputerNames.For(key)) ?? config.ComputerNameFor(null);

    private static async ValueTask<Stream> HereAsync(int port, CancellationToken ct)
    {
        try { return await DialAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false); }
        // Node listens for "localhost" on ::1 alone where that name means it first.
        catch (SocketException) { return await DialAsync(IPAddress.IPv6Loopback, port, ct).ConfigureAwait(false); }
    }

    private static async Task<Stream> DialAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
