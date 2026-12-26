using System.Net.Sockets;

namespace BeagleTerm.Tests;

/// <summary>
/// Connects a client to the local SessionServer's Unix domain socket (the local daemon transport
/// after the loopback-TCP → owner-only-UDS security change). Replaces the tests' former
/// <c>TcpClient.ConnectAsync("127.0.0.1", server.LocalPort)</c> pattern.
/// </summary>
internal static class UdsTestClient
{
    public static async Task<NetworkStream> ConnectAsync(string socketPath, CancellationToken ct = default)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            return BeagleTerm.Utilities.LocalSocketStream.Over(socket, ownsSocket: true); // as the window connects
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
