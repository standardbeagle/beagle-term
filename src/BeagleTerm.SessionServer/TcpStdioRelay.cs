using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>--tcp-relay &lt;port&gt;</c>: relays stdin/stdout to a port on this host's loopback. The GUI
/// runs it over an SSH exec channel when the host's sshd refuses a <c>direct-tcpip</c> channel
/// (<c>AllowTcpForwarding no</c>), which left every forwarded port on that host — a dev server,
/// a CLI's sign-in callback — unreachable with no word of why. Loopback only, exactly what the
/// channel it stands in for reached; it is a byte pump and loads nothing else.
/// </summary>
internal static class TcpStdioRelay
{
    public static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        var stdout = Console.OpenStandardOutput();
        if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            await stdout.WriteAsync(TcpRelayHandshake.LineFor(TcpRelayHandshake.FailedPrefix + "a port between 1 and 65535 is required"), ct);
            return 1;
        }
        return await RelayAsync(Console.OpenStandardInput(), stdout, port, ct);
    }

    /// <summary>The relay over any pair of streams (tests hand it pipes).</summary>
    internal static async Task<int> RelayAsync(Stream input, Stream output, int port, CancellationToken ct)
    {
        using var socket = await ConnectLoopbackAsync(port, ct);
        if (socket is null)
        {
            await output.WriteAsync(TcpRelayHandshake.LineFor($"{TcpRelayHandshake.FailedPrefix}nothing is listening on localhost:{port}"), ct);
            await output.FlushAsync(ct);
            return 2;
        }

        await output.WriteAsync(TcpRelayHandshake.LineFor(TcpRelayHandshake.Connected), ct);
        await output.FlushAsync(ct);

        await using var net = new NetworkStream(socket, ownsSocket: false);
        await using var stdio = DuplexStream.Of(input, output);
        try
        {
            await TunnelRelay.RunAsync(stdio, net,
                shutdownLocalWrite: stdio.ShutdownWrite,
                shutdownRemoteWrite: () => { try { socket.Shutdown(SocketShutdown.Send); } catch (Exception) { } },
                ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Either side went away; the channel closing says so to the GUI.
        }
        return 0;
    }

    /// <summary>
    /// Both loopbacks, IPv4 first, as <c>localhost</c> resolves: a callback server bound to only one
    /// of them is still found.
    /// </summary>
    internal static async Task<Socket?> ConnectLoopbackAsync(int port, CancellationToken ct)
    {
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                return socket;
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
        }
        return null;
    }
}
