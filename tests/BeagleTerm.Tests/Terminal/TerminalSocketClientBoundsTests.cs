using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
        return (await accept.WaitAsync(TestTimeouts.Hang), peer);
    }

    [Fact]
    public async Task ReadRequest_NewlineLessFlood_EndsConnectionInsteadOfGrowing()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server);

        var junk = Encoding.UTF8.GetBytes(new string('x', TerminalSocketClient.MaxUnauthenticatedLineChars + 100));
        await peer.SendAsync(junk);

        var request = await client.ReadRequestAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Null(request);
    }

    [Fact]
    public async Task ReadRequest_SilentUnauthenticatedClient_IsDroppedAfterDeadline()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server, unauthenticatedSilence: TimeSpan.FromMilliseconds(50));

        var request = await client.ReadRequestAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Null(request);
    }

    [Fact]
    public async Task ReadRequest_ParsesNormalLine()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server);

        await peer.SendAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"auth\",\"id\":1}\r\n"));

        var request = await client.ReadRequestAsync().WaitAsync(TestTimeouts.Hang);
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
            await client.WriteNotificationAsync("n", new { i }).WaitAsync(TestTimeouts.Hang);
            await Task.Delay(10);
        }

        await client.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => server.Send([1]));
    }

    /// <summary>
    /// An over-long line is answered with a specific too-large error before the connection ends: it used to end
    /// with nothing said, which a client reads as the terminal going away.
    /// </summary>
    [Fact]
    public async Task ReadRequest_OverLongLine_IsAnsweredTooLarge_ThenEnds()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        await using var client = new TerminalSocketClient(server);

        await peer.SendAsync(Encoding.UTF8.GetBytes(new string('x', TerminalSocketClient.MaxUnauthenticatedLineChars + 100)));
        Assert.Null(await client.ReadRequestAsync().WaitAsync(TestTimeouts.Hang));

        var said = await ReadAvailableAsync(peer);
        Assert.Contains("too-large", said);
        Assert.Contains(TerminalSocketClient.MaxUnauthenticatedLineChars.ToString(), said);
    }

    /// <summary>
    /// A client that stops reading is dropped when a write outlasts the deadline: an event fan-out waited on its
    /// write for as long as it stalled, and every subscriber's delivery waited with it.
    /// </summary>
    [Fact]
    public async Task Write_ToAClientThatStoppedReading_IsDroppedAtTheDeadline()
    {
        var (server, peer) = await PairAsync();
        using var _ = peer;
        peer.ReceiveBufferSize = 4096;
        server.SendBufferSize = 4096;
        await using var client = new TerminalSocketClient(server, writeTimeout: TimeSpan.FromMilliseconds(200));

        var big = new string('y', 256 * 1024);
        var writes = Task.Run(async () =>
        {
            for (var i = 0; i < 1000 && !client.IsFaulted; i++)
                await client.WriteNotificationAsync("n", new { big });
        });

        await writes.WaitAsync(TestTimeouts.Hang);
        Assert.True(client.IsFaulted, "a client that stopped reading is dropped");
    }

    private static async Task<string> ReadAvailableAsync(Socket peer)
    {
        var buffer = new byte[64 * 1024];
        var sb = new StringBuilder();
        using var cts = TestTimeouts.HangToken();
        try
        {
            while (true)
            {
                var n = await peer.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
                if (sb.ToString().Contains('\n')) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        return sb.ToString();
    }

    private static bool IsDisposedOrDead(Socket s)
    {
        try { return !s.Connected; } catch (ObjectDisposedException) { return true; }
    }
}
