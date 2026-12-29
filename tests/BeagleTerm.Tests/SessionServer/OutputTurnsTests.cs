using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>A terminal that waits for its turn (<see cref="OutputTurns"/>) holds up neither its own end nor the next window.</summary>
public class OutputTurnsTests
{
    private static async Task<(ServerClient Client, PtyOutputPump Pump, Task Waiting)> AWaitingTerminal(CancellationToken stop = default)
    {
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(new MemoryStream()) { AutoFlush = true });
        await client.OfferTurnsAsync(JsonRpcProtocol.TryParseRequest("""{"jsonrpc":"2.0","id":1,"method":"health","params":{"countReceived":true}}""")!);
        var pump = new PtyOutputPump("p", hasScreen: true, 80, 24, DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("process.output", "processId", "p")) { ReaderStops = stop };
        pump.BindInitial(client);
        var line = Encoding.UTF8.GetBytes(new string('x', 4000));
        // The window never says that it has any of it.
        for (var i = 0; i < 100; i++)
        {
            pump.Append(line, line.Length);
            var delivered = pump.DeliverAsync();
            if (client.Turns!.Waiting > 0) return (client, pump, delivered);
            await delivered.WaitAsync(TestTimeouts.Hang);
        }
        throw new InvalidOperationException("nothing waits");
    }

    [Fact]
    public async Task ItsWindowIsGone_TheNextOneCanHaveIt()
    {
        var (client, _, waiting) = await AWaitingTerminal();
        await using var _c = client;
        client.MarkReadLoopEnded();
        await waiting.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, client.Turns!.Waiting);
    }

    /// <summary>A live upgrade stops the reader; one that did not stop left its program without anyone to read it.</summary>
    [Fact]
    public async Task ItsReaderIsToEnd_WhatItReadIsWrittenAtOnce()
    {
        using var stop = new CancellationTokenSource();
        var (client, pump, waiting) = await AWaitingTerminal(stop.Token);
        await using var _c = client;
        Assert.False(waiting.IsCompleted);
        await stop.CancelAsync();
        await waiting.WaitAsync(TestTimeouts.Hang);
        Assert.False(client.IsFaulted);
        // Also what comes after it, until the next reader begins.
        pump.Append("y"u8.ToArray(), 1);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
    }
}
