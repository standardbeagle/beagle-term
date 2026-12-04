using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.BoundedLines;

public class BoundedLineReaderTests
{
    private static async Task<List<BoundedLine>> ReadAll(string input, int max, bool keep = true)
    {
        var r = new BoundedLineReader(new StringReader(input), max);
        var list = new List<BoundedLine>();
        while (await r.ReadLineAsync(keep).WaitAsync(TestTimeouts.Hang) is { } l) list.Add(l);
        return list;
    }

    [Fact]
    public async Task SplitsOnAllTerminators_LikeStreamReader()
    {
        var lines = await ReadAll("a\nb\r\nc\rd", 100);
        Assert.Equal(new[] { "a", "b", "c", "d" }, lines.Select(l => l.Text));
        Assert.All(lines, l => Assert.False(l.Overflowed));
    }

    [Fact]
    public async Task EmptyLinesAreKept_TrailingNewlineYieldsNoExtraLine()
    {
        var lines = await ReadAll("a\n\nb\n", 100);
        Assert.Equal(new[] { "a", "", "b" }, lines.Select(l => l.Text));
    }

    [Fact]
    public async Task OversizeLine_IsTruncated_FlaggedAndNextLineIntact()
    {
        var lines = await ReadAll(new string('x', 10_000) + "\nok\n", 16);
        Assert.Equal(2, lines.Count);
        Assert.True(lines[0].Overflowed);
        Assert.Equal(16, lines[0].Text.Length);
        Assert.Equal("ok", lines[1].Text);
    }

    [Fact]
    public async Task KeepFalse_StoresNothing()
    {
        var lines = await ReadAll(new string('x', 10_000) + "\nok\n", 16, keep: false);
        Assert.All(lines, l => Assert.Equal("", l.Text));
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public async Task NewlinelessInput_NeverRetainsMoreThanLimit()
    {
        var lines = await ReadAll(new string('y', 1_000_000), 100);
        Assert.Single(lines);
        Assert.True(lines[0].Overflowed);
        Assert.Equal(100, lines[0].Text.Length);
    }
}
