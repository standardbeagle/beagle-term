using System.Text;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Once scrollback is full, scrolling reuses the evicted line object instead of allocating a new
/// one (<c>BufferLine.ResetToBlank</c>). A reused line must come back exactly blank: no leftover
/// characters, attributes, wrap flag or DEC double-width attribute from the line it used to be.
/// </summary>
public class TerminalScrollbackRecycleTests
{
    [Fact]
    public void ScrollingFarPastFullScrollback_KeepsTheNewestLinesExactlyAsWritten()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            // Every old line carries something a recycled line must NOT inherit: colour, a
            // double-width line attribute, and a soft wrap.
            sb.Append(i % 3 == 0 ? "\x1b#6" : "").Append("\x1b[41m").Append($"line{i:D3}");
            sb.Append(i % 4 == 0 ? "-wraps-here" : "").Append("\x1b[0m\r\n");
        }
        var input = Encoding.ASCII.GetBytes(sb.ToString());

        XTermTerminal Run(int scrollback)
        {
            var t = new XTermTerminal(new TerminalOptions { Scrollback = scrollback });
            t.Resize(12, 3);
            new TerminalByteFeed(t).Write(input);
            return t;
        }

        var recycled = Run(scrollback: 5);       // fills, then recycles ~260 times
        var fresh = Run(scrollback: 10_000);     // never fills: every line freshly allocated

        Assert.Equal(8, recycled.Buffer.Lines.Length); // rows + scrollback
        var offset = fresh.Buffer.Lines.Length - recycled.Buffer.Lines.Length;
        for (var y = 0; y < recycled.Buffer.Lines.Length; y++)
        {
            var r = recycled.Buffer.Lines[y]!;
            var f = fresh.Buffer.Lines[y + offset]!;
            Assert.True(f.IsWrapped == r.IsWrapped, $"line {y} IsWrapped");
            Assert.True(f.LineAttribute == r.LineAttribute, $"line {y} LineAttribute");
            for (var x = 0; x < f.Length; x++)
                Assert.True(f[x] == r[x], $"line {y} cell {x}: '{f[x].Content}' vs '{r[x].Content}'");
        }

        // The cursor row came from the final CRLF on a recycled line: it must be blank.
        var cursorRow = recycled.Buffer.Lines[recycled.Buffer.YBase + recycled.Buffer.Y]!;
        Assert.Equal("", cursorRow.TranslateToString(trimRight: true));
        Assert.False(cursorRow.IsWrapped);
        Assert.Equal(XTerm.Buffer.LineAttribute.Normal, cursorRow.LineAttribute);
        for (var x = 0; x < cursorRow.Length; x++)
            Assert.Equal(XTerm.Buffer.AttributeData.Default, cursorRow[x].Attributes);
    }

    [Fact]
    public void RecycledLines_MatchFreshlyAllocatedOnes_ThroughTheSerializer()
    {
        // Same output into a terminal whose scrollback never fills (no recycling) and one whose
        // scrollback fills many times over: the visible screen must serialize identically.
        static string VisibleAfter(int scrollback)
        {
            var t = new XTermTerminal(new TerminalOptions { Scrollback = scrollback });
            t.Resize(20, 4);
            var sb = new StringBuilder();
            for (var i = 0; i < 300; i++)
                sb.Append($"\x1b[3{i % 8}m{i}\x1b[0m {(i % 5 == 0 ? new string('w', 30) : "")}\r\n");
            new TerminalByteFeed(t).Write(Encoding.ASCII.GetBytes(sb.ToString()));
            return TerminalSerializer.Serialize(t, new TerminalSerializeOptions { ScrollbackLines = 0 });
        }

        Assert.Equal(VisibleAfter(scrollback: 10_000), VisibleAfter(scrollback: 3));
    }
}
