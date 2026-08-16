using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>ServerClient.ReadLineAsync</c> hand-rolls its line framing so a frame that never terminates
/// can be bounded (<c>StreamReader.ReadLineAsync</c> grows until the daemon OOMs). These tests pin
/// the framing behavior that replacement must preserve: LF and CRLF terminate identically, frames
/// straddling the internal read buffer reassemble, an unterminated tail at EOF is still delivered,
/// and EOF then reports null.
/// </summary>
public sealed class ServerClientFramingTests
{
    [Fact]
    public async Task ReadLine_SplitsOnLf()
    {
        var client = ClientOver("alpha\nbeta\n");

        Assert.Equal("alpha", await client.ReadLineAsync());
        Assert.Equal("beta", await client.ReadLineAsync());
        Assert.Null(await client.ReadLineAsync());
    }

    [Fact]
    public async Task ReadLine_StripsCarriageReturnFromCrLf()
    {
        // WriteLineAsync emits Environment.NewLine, so a Windows peer frames with CRLF.
        var client = ClientOver("alpha\r\nbeta\r\n");

        Assert.Equal("alpha", await client.ReadLineAsync());
        Assert.Equal("beta", await client.ReadLineAsync());
        Assert.Null(await client.ReadLineAsync());
    }

    [Fact]
    public async Task ReadLine_EmptyLine_IsAFrameNotEof()
    {
        var client = ClientOver("\nafter\n");

        Assert.Equal("", await client.ReadLineAsync());
        Assert.Equal("after", await client.ReadLineAsync());
    }

    [Fact]
    public async Task ReadLine_ReassemblesFrameLongerThanTheReadBuffer()
    {
        // Longer than the 8 KB internal buffer, so the frame arrives across several reads.
        var payload = new string('x', 40_000);
        var client = ClientOver($"{payload}\nnext\n");

        Assert.Equal(payload, await client.ReadLineAsync());
        Assert.Equal("next", await client.ReadLineAsync());
    }

    [Fact]
    public async Task ReadLine_MultipleFramesSpanningBufferBoundaries()
    {
        var frames = Enumerable.Range(0, 40).Select(i => $"{i}:{new string('f', 1000)}").ToArray();
        var client = ClientOver(string.Join("\n", frames) + "\n");

        foreach (var expected in frames)
            Assert.Equal(expected, await client.ReadLineAsync());

        Assert.Null(await client.ReadLineAsync());
    }

    [Fact]
    public async Task ReadLine_UnterminatedTailAtEof_IsStillDelivered()
    {
        var client = ClientOver("complete\npartial");

        Assert.Equal("complete", await client.ReadLineAsync());
        Assert.Equal("partial", await client.ReadLineAsync());
        Assert.Null(await client.ReadLineAsync());
    }

    [Fact]
    public async Task ReadLine_EmptyStream_ReportsEof()
    {
        Assert.Null(await ClientOver("").ReadLineAsync());
    }

    private static ServerClient ClientOver(string content)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return new ServerClient(new StreamReader(input), StreamWriter.Null);
    }
}
