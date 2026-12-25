using Xunit;

namespace BeagleTerm.Tests.Helpers;

public sealed class TextCollectorTests
{
    /// <summary>
    /// Every text read while another thread appends is what had been appended by then: whole pieces, in order. With a bare
    /// StringBuilder in the collector's place a read throws or returns torn text.
    /// </summary>
    [Fact]
    public async Task ATextReadWhileAnotherThreadAppends_IsWhatWasAppendedSoFar()
    {
        const string piece = "0123456789";
        const int pieces = 20_000;
        var collector = new TextCollector();
        using var reading = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            Assert.True(reading.Wait(TestTimeouts.Hang), "the reader never began");
            for (var i = 0; i < pieces; i++) collector.Append(piece);
        });

        var seen = 0;
        bool last;
        do
        {
            last = writer.IsCompleted; // one more read after the last append
            var text = collector.ToString();
            reading.Set();
            Assert.Equal(0, text.Length % piece.Length);
            Assert.InRange(text.Length, seen, pieces * piece.Length);
            Assert.InRange(collector.Length, text.Length, pieces * piece.Length);
            for (var at = seen; at < text.Length; at += piece.Length)
                Assert.True(text.AsSpan(at, piece.Length).SequenceEqual(piece), $"torn at {at} of {text.Length}");
            seen = text.Length;
        } while (!last);

        await writer.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(pieces * piece.Length, seen);
    }
}
