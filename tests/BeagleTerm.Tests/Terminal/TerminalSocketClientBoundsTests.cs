using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

public class TerminalSocketClientBoundsTests
{
    private static async Task<(Socket server, Socket peer)> PairAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accept = listener.AcceptAsync();
        await peer.ConnectAsync(listener.LocalEndPoint!);
        return (await accept.WaitAsync(TimeSpan.FromSeconds(10)), peer);
    }

    [Fact]
    public async Task ReadRequest_NewlineLessFlood_EndsConnectionInsteadOfGrowing()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server);

        var junk = Encoding.UTF8.GetBytes(new string('x', TerminalSocketClient.MaxUnauthenticatedLineChars + 100));
        await peer.SendAsync(junk);

        var request = await client.ReadRequestAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(request);
    }

    [Fact]
    public async Task ReadRequest_SilentUnauthenticatedClient_IsDroppedAfterDeadline()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server, unauthenticatedSilence: TimeSpan.FromMilliseconds(50));

        var request = await client.ReadRequestAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(request);
    }

    [Fact]
    public async Task ReadRequest_ParsesNormalLine()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server);

        await peer.SendAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"auth\",\"id\":1}\r\n"));

        var request = await client.ReadRequestAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("auth", request?.Method);
    }

    [Fact]
    public async Task WriteFault_StillReleasesSocketOnDispose()
    {
        var (server, peer) = await PairAsync();
        var client = new TerminalSocketClient(server);
        peer.LingerState = new LingerOption(true, 0); // RST on close
        peer.Dispose();

        // Writes to a reset peer fault within a few attempts; bounded so a miss fails, not hangs.
        for (var i = 0; i < 100 && !IsDisposedOrDead(server); i++)
        {
            await client.WriteNotificationAsync("n", new { i }).WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(10);
        }

        await client.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => server.Send([1]));
    }

    private static bool IsDisposedOrDead(Socket s)
    {
        try { return !s.Connected; } catch (ObjectDisposedException) { return true; }
    }
}
