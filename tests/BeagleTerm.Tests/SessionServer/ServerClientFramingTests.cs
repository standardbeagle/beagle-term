using System.IO.Pipes;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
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

    /// <summary>
    /// A frame that fills the reader's byte buffer exactly, arriving in one write on a stream that then stays open
    /// (the client is waiting for the answer). StreamReader takes a full buffer to mean more is on its way and reads
    /// again, so the frame sat unread until the client gave up: bctl's "New agent here" form was 1023 bytes + LF.
    /// </summary>
    [Theory]
    [InlineData(1024)]
    [InlineData(2048)]
    [InlineData(4096)]
    public async Task ReadLine_AFrameThatFillsTheBufferExactly_IsReadWithoutWaitingForMore(int bytesWithNewline)
    {
        using var server = new AnonymousPipeServerStream(PipeDirection.In);
        using var write = new AnonymousPipeClientStream(PipeDirection.Out, server.ClientSafePipeHandle);
        var client = new ServerClient(new StreamReader(server), StreamWriter.Null);
        var frame = new string('x', bytesWithNewline - 1);

        await write.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n"));
        await write.FlushAsync();

        Assert.Equal(frame, await client.ReadLineAsync().WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ReadLine_ACharacterSplitAcrossTwoWrites_IsDecodedWhole()
    {
        using var server = new AnonymousPipeServerStream(PipeDirection.In);
        using var write = new AnonymousPipeClientStream(PipeDirection.Out, server.ClientSafePipeHandle);
        var client = new ServerClient(new StreamReader(server), StreamWriter.Null);
        var bytes = Encoding.UTF8.GetBytes("caf\u00e9 \u2026\n");

        var read = client.ReadLineAsync();
        await write.WriteAsync(bytes.AsMemory(0, 4)); // "caf" and the first byte of the é
        await write.FlushAsync();
        await Task.Delay(50);
        await write.WriteAsync(bytes.AsMemory(4));
        await write.FlushAsync();

        Assert.Equal("caf\u00e9 \u2026", await read.WaitAsync(TestTimeouts.Hang));
    }

    private static ServerClient ClientOver(string content)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return new ServerClient(new StreamReader(input), StreamWriter.Null);
    }
}
