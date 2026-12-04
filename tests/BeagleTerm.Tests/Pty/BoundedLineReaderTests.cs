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
