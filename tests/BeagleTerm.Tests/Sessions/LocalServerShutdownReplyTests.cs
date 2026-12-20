using System.Net.Sockets;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The stopper's <c>server.shutdown</c> reads the REPLY, not the first line. A daemon with terminals starts a shutdown
/// plan before it answers, and the plan's notices go to every client, the stopper included. Taking the first line as
/// the reply read <c>server.shutdownPending</c> as "no answer", and every <c>--stop-local</c> of a daemon with terminals
/// killed it mid-shutdown ("killed - it did not answer server.shutdown"), found by the live-upgrade install test on a
/// Windows box, where the killed daemon's terminals then stayed up in the PTY host.
/// </summary>
public sealed class LocalServerShutdownReplyTests
{
    [Fact]
    public async Task NoticesWrittenBeforeTheReply_AreSkipped()
    {
        var ack = await AskFakeDaemonAsync(
            """{"jsonrpc":"2.0","method":"server.shutdownPending","params":{"id":"sd-1","state":"pending"}}""",
            """{"jsonrpc":"2.0","method":"server.shutdownProceeding","params":{"id":"sd-1","trigger":"idle"}}""",
            """{"jsonrpc":"2.0","id":1,"result":{"stopping":true,"pending":true,"remainingMs":4000,"working":2}}""");

        Assert.True(ack.Stopping);
        Assert.True(ack.Pending);
        Assert.Equal(TimeSpan.FromSeconds(4), ack.Remaining);
        Assert.Equal(2, ack.Working);
    }

    [Fact]
    public async Task AStreamThatEndsWithoutTheReply_IsNoAnswer()
    {
        var ack = await AskFakeDaemonAsync(
            """{"jsonrpc":"2.0","method":"server.shutdownPending","params":{"id":"sd-1"}}""");

        Assert.False(ack.Stopping);
    }

    /// <summary>A one-shot daemon: reads the request, writes <paramref name="lines"/>, closes.</summary>
    private static async Task<LocalServerDiscovery.ShutdownAck> AskFakeDaemonAsync(params string[] lines)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bt-sd-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var socketPath = Path.Combine(dir, "s.sock");
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(1);
            using var cts = TestTimeouts.HangToken();

            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptAsync(cts.Token);
                await using var stream = new NetworkStream(client, ownsSocket: false);
                using var reader = new StreamReader(stream);
                await using var writer = new StreamWriter(stream) { AutoFlush = true };
                var request = await reader.ReadLineAsync(cts.Token);
                Assert.Contains("server.shutdown", request);
                foreach (var line in lines) await writer.WriteLineAsync(line.AsMemory(), cts.Token);
            }, cts.Token);

            // Which line is the reply is the subject, not how soon the fake daemon gets a thread: under the full suite that
            // took longer than the product's 2 seconds.
            var ack = await LocalServerDiscovery.RequestShutdownAsync(socketPath, "test", immediately: false, grace: null, budget: TestTimeouts.Hang)
                .WaitAsync(TestTimeouts.Hang);
            await server.WaitAsync(TestTimeouts.Hang);
            return ack;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
