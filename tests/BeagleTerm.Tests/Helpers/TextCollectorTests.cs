using System.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

public sealed class TextCollectorTests
{
    /// <summary>
    /// Every text read while another thread appends is what had been appended by then: whole pieces, in order. With a bare
    /// StringBuilder in the collector's place a read throws or returns torn text. The writer goes on until enough reads have found
    /// more text than the one before, so they did run beside it; one that stopped after a fixed count was done before the second.
    /// </summary>
    [Fact]
    public async Task ATextReadWhileAnotherThreadAppends_IsWhatWasAppendedSoFar()
    {
        const string piece = "0123456789";
        const int overlappingReads = 500;
        var collector = new TextCollector();
        var enough = false;
        var writer = Task.Run(() =>
        {
            var pieces = 0;
            for (; !Volatile.Read(ref enough); pieces++)
            {
                collector.Append(piece);
                Thread.SpinWait(20); // keeps the text short
            }
            return pieces;
        });

        var seen = 0;
        try
        {
            var running = Stopwatch.StartNew();
            for (var grew = 0; grew < overlappingReads;)
            {
                Assert.True(running.Elapsed < TestTimeouts.Hang, $"the text grew only {grew} times");
                var before = seen;
                Read();
                if (seen > before) grew++;
            }
        }
        finally { Volatile.Write(ref enough, true); }

        var written = await writer.WaitAsync(TestTimeouts.Hang);
        Read();
        Assert.Equal(written * piece.Length, seen);
        Assert.Equal(seen, collector.Length);

        void Read()
        {
            var text = collector.ToString();
            Assert.True(text.Length >= seen && text.Length % piece.Length == 0, $"{text.Length} characters after {seen}");
            for (var at = seen; at < text.Length; at += piece.Length)
                Assert.True(text.AsSpan(at, piece.Length).SequenceEqual(piece), $"torn at {at} of {text.Length}");
            seen = text.Length;
        }
    }
}
