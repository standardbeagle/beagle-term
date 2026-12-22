using System.Text;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The GUI's bridge reader is bounded the way the daemon's is. It used
/// <c>StreamReader.ReadLineAsync</c>, which grows one string for as long as the peer withholds a
/// newline — a garbage-spewing relay could run the GUI out of memory with every desktop in it.
/// </summary>
public sealed class BoundedLineReaderTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private static BoundedLineReader Over(string text, int max = BoundedLineReader.MaxFrameChars) =>
        new(new StringReader(text), max);

    [Fact]
    public async Task Frames_OnNewline_StrippingACarriageReturn_AndKeepsATrailingFragment()
    {
        var lines = Over("one\r\ntwo\n\nthree");

        Assert.Equal("one", await lines.ReadLineAsync(default));
        Assert.Equal("two", await lines.ReadLineAsync(default));
        Assert.Equal("", await lines.ReadLineAsync(default));
        Assert.Equal("three", await lines.ReadLineAsync(default));
        Assert.Null(await lines.ReadLineAsync(default));
    }

    [Fact]
    public async Task ALineLongerThanTheReadBuffer_IsReassembled()
    {
        var big = new string('a', 50_000);
        var lines = Over(big + "\nnext\n");

        Assert.Equal(big, await lines.ReadLineAsync(default));
        Assert.Equal("next", await lines.ReadLineAsync(default));
    }

    [Fact]
    public async Task AFrameAtTheCeiling_IsAccepted_AndOneCharacterMoreIsABrokenChannel()
    {
        Assert.Equal("abcd", await Over("abcd\n", max: 4).ReadLineAsync(default));
        await Assert.ThrowsAsync<IOException>(() => Over("abcde\n", max: 4).ReadLineAsync(default));
    }

    /// <summary>
    /// A reply that fills the reader's byte buffer exactly, on a connection that then stays quiet. StreamReader takes a
    /// full buffer to mean more is on its way and reads again, so the reply sat unread until its request timed out
    /// (<c>ThePanelAnswersWhileACommandIsRunning</c>: 30 s on an idle machine). The daemon's side of the same fault is
    /// <c>ServerClientFramingTests.ReadLine_AFrameThatFillsTheBufferExactly</c>.
    /// </summary>
    [Theory]
    [InlineData(1024, false)]
    [InlineData(1024, true)]
    [InlineData(65536, false)]
    [InlineData(65536, true)]
    public async Task AFrameThatFillsTheByteBufferExactly_IsReadWithoutWaitingForMore(int bytes, bool utf8)
    {
        var frame = new string('x', bytes - 1);
        var lines = new BoundedLineReader(FrameStream.Reader(new OneChunkThenQuiet(Encoding.UTF8.GetBytes(frame + "\n")), bytes));

        var read = utf8
            ? Encoding.UTF8.GetString((await lines.ReadLineUtf8Async(default).AsTask().WaitAsync(Bound))!.Value.Span)
            : await lines.ReadLineAsync(default).WaitAsync(Bound);

        Assert.Equal(frame, read);
    }

    /// <summary>Gives what it holds as fast as it is asked, then nothing, without ending.</summary>
    private sealed class OneChunkThenQuiet(byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = Read(buffer.Span);
            if (n == 0) await Task.Delay(Timeout.Infinite, ct);
            return n;
        }
    }

    /// <summary>A peer that writes forever and never a newline.</summary>
    private sealed class EndlessStream : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ABridgeWhosePeerNeverSendsANewline_Disconnects_AndFailsWhatWasPending()
    {
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bridge = new SessionBridge(
            new StreamReader(new EndlessStream(), Encoding.UTF8),
            new StreamWriter(Stream.Null) { AutoFlush = true },
            "endless", maxFrameChars: 64 * 1024);
        bridge.Disconnected += (_, _) => disconnected.TrySetResult();

        var pending = bridge.SendRequestAsync("health");
        bridge.StartReading();

        await disconnected.Task.WaitAsync(Bound);
        await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(Bound));
        Assert.True(bridge.IsClosed);
    }
}
