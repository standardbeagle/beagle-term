using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Forwarding;

/// <summary>
/// <c>workspace-server --tcp-relay</c>: the forward used where a host's sshd refuses a
/// direct-tcpip channel (<c>AllowTcpForwarding no</c> — the basebox2 sign-in callback).
/// </summary>
public class TcpStdioRelayTests
{
    // A hang bound, not a speed limit: on Windows a refused loopback SYN is retried for ~2s, and a
    // loaded runner stretches that well past any tight number.
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task Relay_GreetsThenCarriesBothDirections_AndAHalfCloseKeepsTheAnswer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // A callback server: reads the whole request (to EOF), then answers.
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            var stream = peer.GetStream();
            var request = await new StreamReader(stream, leaveOpen: true).ReadToEndAsync();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("answer to " + request));
            peer.Client.Shutdown(SocketShutdown.Send);
            return request;
        });

        var stdin = new Pipe();
        var stdout = new Pipe();
        var relay = TcpStdioRelay.RelayAsync(stdin.Reader.AsStream(), stdout.Writer.AsStream(), port, CancellationToken.None);

        var output = stdout.Reader.AsStream();
        Assert.Equal(TcpRelayHandshake.Connected, await TcpRelayHandshake.ReadLineAsync(output, CancellationToken.None).WaitAsync(Bound));

        await stdin.Writer.WriteAsync("GET /callback"u8.ToArray());
        await stdin.Writer.CompleteAsync(); // the GUI's WriteEof

        Assert.Equal("GET /callback", await server.WaitAsync(Bound));
        Assert.Equal("answer to GET /callback", await new StreamReader(output).ReadToEndAsync().WaitAsync(Bound));
        Assert.Equal(0, await relay.WaitAsync(Bound));
    }

    [Fact]
    public async Task Relay_ToAPortNothingListensOn_SaysSo()
    {
        // Bound and never listening: a port that was only closed can be another test's listener by the time of the connect.
        // On both loopback addresses, since the relay tries both.
        using var taken = Socket.OSSupportsIPv6
            ? new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true }
            : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        var port = ((IPEndPoint)taken.LocalEndPoint!).Port;

        var stdout = new Pipe();
        var exit = await TcpStdioRelay.RelayAsync(new MemoryStream(), stdout.Writer.AsStream(), port, CancellationToken.None).WaitAsync(Bound);
        await stdout.Writer.CompleteAsync();

        var line = await TcpRelayHandshake.ReadLineAsync(stdout.Reader.AsStream(), CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(2, exit);
        Assert.StartsWith(TcpRelayHandshake.FailedPrefix, line);
        Assert.Contains(port.ToString(), line);
    }

    [Fact]
    public async Task Greeting_IsReadWithoutConsumingTheRelayedBytes()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(TcpRelayHandshake.Connected + "\nHTTP/1.1 200"));
        Assert.Equal(TcpRelayHandshake.Connected, await TcpRelayHandshake.ReadLineAsync(stream, CancellationToken.None));
        Assert.Equal("HTTP/1.1 200", await new StreamReader(stream).ReadToEndAsync());
    }

    [Fact]
    public async Task Greeting_FromAServerWithoutTheMode_IsNone()
    {
        // An older server prints usage to stderr and closes stdout empty; or something unrelated floods it.
        Assert.Null(await TcpRelayHandshake.ReadLineAsync(new MemoryStream(), CancellationToken.None));
        var flood = new MemoryStream(new byte[TcpRelayHandshake.MaxLineBytes + 10]);
        Assert.Null(await TcpRelayHandshake.ReadLineAsync(flood, CancellationToken.None));
    }

    [Fact]
    public async Task DuplexStream_ShutdownWrite_SendsEofOnce_AndRefusesLaterWrites()
    {
        var eofs = 0;
        var written = new MemoryStream();
        var stream = new DuplexStream(new MemoryStream(), (b, ct) => written.WriteAsync(b, ct), () => eofs++);

        await stream.WriteAsync("x"u8.ToArray());
        stream.ShutdownWrite();
        stream.ShutdownWrite();

        Assert.Equal(1, eofs);
        Assert.False(stream.CanWrite);
        await Assert.ThrowsAsync<IOException>(async () => await stream.WriteAsync("y"u8.ToArray()));
        Assert.Equal("x", Encoding.UTF8.GetString(written.ToArray()));
    }
}
