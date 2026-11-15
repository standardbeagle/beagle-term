using System.Text;
using XTerm;
using XTermTerminal = XTerm.Terminal;
using XTerm.Buffer;
using XTerm.Options;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The vendored emulator prints runs of printable ASCII in bulk (<c>InputHandler.PrintAsciiRun</c>)
/// instead of one string, event and width calculation per character. That path sits in the PTY read
/// loop for every terminal, so it must be indistinguishable from the per-character one it bypasses.
///
/// <para>
/// Two kinds of evidence. The edge cases named in the change — autowrap at the last column, insert
/// mode, a translating charset, attributes changing mid-run, ASCII beside wide and combining
/// characters — are asserted on their own terms. And a seeded differential fuzz feeds the same
/// bytes to a terminal with the bulk path and one without it (<c>Terminal.AsciiFastPath = false</c>,
/// the reference) under different chunkings, and requires every cell, the cursor, and the
/// serialized snapshot to match.
/// </para>
/// </summary>
public class TerminalAsciiFastPathTests
{
    private static XTermTerminal NewTerminal(int cols, int rows, int scrollback = 50, bool fastPath = true)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = scrollback });
        t.Resize(cols, rows);
        t.AsciiFastPath = fastPath;
        return t;
    }

    private static void Feed(XTermTerminal t, string s) => new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(s));

    private static string Row(XTermTerminal t, int y) =>
        t.Buffer.Lines[t.Buffer.YBase + y]!.TranslateToString(trimRight: true);

    private static BufferCell Cell(XTermTerminal t, int x, int y) => t.Buffer.Lines[t.Buffer.YBase + y]![x];

    private static string? Link(XTermTerminal t, int x, int y) => t.Buffer.Lines[t.Buffer.YBase + y]!.GetHyperlink(x);

    [Fact]
    public void FastPath_IsOnByDefault()
    {
        Assert.True(new XTermTerminal().AsciiFastPath);
    }

    [Fact]
    public void Autowrap_FillingTheLastColumn_LeavesTheWrapPending_UntilTheNextCharacter()
    {
        var t = NewTerminal(cols: 10, rows: 4);

        Feed(t, "0123456789");
        Assert.Equal(10, t.Buffer.X); // one past the last column: pending, not yet wrapped
        Assert.Equal(0, t.Buffer.Y);
        Assert.False(t.Buffer.Lines[t.Buffer.YBase + 1]!.IsWrapped);

        Feed(t, "AB");
        Assert.Equal("0123456789", Row(t, 0));
        Assert.Equal("AB", Row(t, 1));
        Assert.True(t.Buffer.Lines[t.Buffer.YBase + 1]!.IsWrapped);
        Assert.Equal((2, 1), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void Autowrap_ARunLongerThanSeveralRows_WrapsEachRowAndScrollsAtTheBottom()
    {
        var t = NewTerminal(cols: 4, rows: 2);

        Feed(t, "abcdefghijkl"); // three rows' worth on a two-row screen

        Assert.Equal("efgh", Row(t, 0));
        Assert.Equal("ijkl", Row(t, 1));
        Assert.Equal(1, t.Buffer.YBase); // "abcd" went to scrollback
        Assert.Equal("abcd", t.Buffer.Lines[0]!.TranslateToString(trimRight: true));
        Assert.Equal((4, 1), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void WraparoundOff_DropsEverythingPastTheEdge()
    {
        var t = NewTerminal(cols: 10, rows: 3);

        Feed(t, "\x1b[?7l0123456789XYZ");

        Assert.Equal("0123456789", Row(t, 0));
        Assert.Equal("", Row(t, 1));
        Assert.Equal(0, t.Buffer.Y);
    }

    [Fact]
    public void AttributesChangingMidRun_ApplyFromExactlyTheCharacterAfterTheSequence()
    {
        var t = NewTerminal(cols: 20, rows: 2);

        Feed(t, "ab\x1b[31mcd\x1b[0mef");

        var plain = Cell(t, 0, 0).Attributes;
        Assert.Equal(plain, Cell(t, 1, 0).Attributes);
        var red = Cell(t, 2, 0).Attributes;
        Assert.NotEqual(plain, red);
        Assert.Equal(red, Cell(t, 3, 0).Attributes);
        Assert.Equal(plain, Cell(t, 4, 0).Attributes);
        Assert.Equal(plain, Cell(t, 5, 0).Attributes);
        Assert.Equal("abcdef", Row(t, 0));
    }

    [Fact]
    public void DecLineDrawingInG0_TranslatesEveryCharacterOfTheRun()
    {
        var t = NewTerminal(cols: 20, rows: 2);

        Feed(t, "\x1b(0lqqk\x1b(Blqqk");

        Assert.Equal("┌──┐lqqk", Row(t, 0));
    }

    [Fact]
    public void DecLineDrawingInG1_AppliesOnlyBetweenShiftOutAndShiftIn()
    {
        var t = NewTerminal(cols: 20, rows: 2);

        Feed(t, "\x1b)0x\x0exqx\x0fx");

        Assert.Equal("x│─│x", Row(t, 0));
    }

    [Fact]
    public void InsertMode_StillShiftsTheLine()
    {
        var t = NewTerminal(cols: 10, rows: 2);

        Feed(t, "abcdef\r\x1b[4hXY\x1b[4lZ");

        // IRM inserts X and Y, then replace mode overwrites the 'a' that was pushed to column 2.
        Assert.Equal(Row(Reference("abcdef\r\x1b[4hXY\x1b[4lZ", 10, 2), 0), Row(t, 0));
    }

    [Fact]
    public void AsciiBesideWideCharacters_KeepsColumnsAndCursorInStep()
    {
        var t = NewTerminal(cols: 10, rows: 2);

        Feed(t, "a中b\U0001F600c");

        Assert.Equal("a", Cell(t, 0, 0).Content);
        Assert.Equal("中", Cell(t, 1, 0).Content);
        Assert.Equal(2, Cell(t, 1, 0).Width);
        Assert.Equal("b", Cell(t, 3, 0).Content);
        Assert.Equal(2, Cell(t, 4, 0).Width);
        Assert.Equal("c", Cell(t, 6, 0).Content);
        Assert.Equal(7, t.Buffer.X);
    }

    [Fact]
    public void ACombiningMarkAfterARun_JoinsTheRunsLastCell()
    {
        var t = NewTerminal(cols: 10, rows: 2);

        Feed(t, "café!");

        Assert.Equal("é", Cell(t, 3, 0).Content);
        Assert.Equal("!", Cell(t, 4, 0).Content);
        Assert.Equal(5, t.Buffer.X);
    }

    [Fact]
    public void AHyperlinkCoversExactlyTheCharactersInsideIt()
    {
        var t = NewTerminal(cols: 20, rows: 2);

        Feed(t, "ab\x1b]8;;https://example.test\x1b\\cd\x1b]8;;\x1b\\ef");

        Assert.Null(Link(t, 1, 0));
        Assert.Equal("https://example.test", Link(t, 2, 0));
        Assert.Equal("https://example.test", Link(t, 3, 0));
        Assert.Null(Link(t, 4, 0));
    }

    [Fact]
    public void DelIsNotPartOfARun()
    {
        // 0x7F reaches Print in this emulator; it must still go the per-character way.
        AssertMatchesReference("ab\x7f" + "cd", cols: 10, rows: 2);
    }

    [Theory]
    [InlineData("0123456789abc", 10, 3)]
    [InlineData("\x1b[2;3r\x1b[3;1Hxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", 10, 5)] // wrap inside a scroll region
    [InlineData("\x1b[?1049hfull screen text that wraps\x1b[?1049lback", 8, 3)]
    [InlineData("\x1b[1;10Hab\x1b[4h\x1b[1;1Hzz", 10, 2)]
    [InlineData("tab\there\bX", 20, 2)]
    public void NamedSequences_MatchThePerCharacterPath(string input, int cols, int rows) =>
        AssertMatchesReference(input, cols, rows);

    /// <summary>
    /// The differential: random mixes of every kind of input that touches printing, fed in random
    /// chunkings to the bulk path and in one piece to the per-character path. Seeded, so a failure
    /// names an input that reproduces.
    /// </summary>
    [Fact]
    public void RandomInput_MatchesThePerCharacterPath_CellForCell()
    {
        for (var seed = 0; seed < 300; seed++)
        {
            var rng = new Random(seed);
            var cols = rng.Next(1, 30);
            var rows = rng.Next(1, 8);
            var bytes = RandomTerminalBytes(rng, rng.Next(50, 3000));

            var reference = NewTerminal(cols, rows, fastPath: false);
            new TerminalByteFeed(reference).Write(bytes);

            var fast = NewTerminal(cols, rows);
            var feed = new TerminalByteFeed(fast);
            for (var off = 0; off < bytes.Length;)
            {
                var n = Math.Min(rng.Next(1, 64), bytes.Length - off);
                feed.Write(bytes.AsSpan(off, n));
                off += n;
            }

            AssertSameTerminal(reference, fast, $"seed {seed} ({cols}x{rows})");
        }
    }

    private static readonly string[] Tokens =
    {
        "\r\n", "\n", "\r", "\t", "\b", "\x7f", "\x1b[31m", "\x1b[1;44m", "\x1b[38;5;200m",
        "\x1b[38;2;1;2;3m", "\x1b[0m", "\x1b[7m", "\x1b[4h", "\x1b[4l", "\x1b[?7l", "\x1b[?7h",
        "\x1b(0", "\x1b(B", "\x1b)0", "\x1b(A", "\x0e", "\x0f", "中", "\U0001F600", "́",
        "️", "‍", "é", "\x1b]8;;http://x.test\x1b\\", "\x1b]8;;\x1b\\", "\x1b[K",
        "\x1b[2J", "\x1b[3@", "\x1b[2P", "\x1b[2;3r", "\x1b[r", "\x1b[?1049h", "\x1b[?1049l",
        "\x1b[H", "\u001b7", "\u001b8", "\x1b[3X", "\x1b[L", "\x1b[M", "\x1bM", "\u001bD", "\x1b[",
        "\x1b]0;title\x07",
    };

    private static byte[] RandomTerminalBytes(Random rng, int approxLength)
    {
        var bytes = new List<byte>(approxLength + 64);
        while (bytes.Count < approxLength)
        {
            switch (rng.Next(10))
            {
                case < 5: // a run of printable ASCII, often longer than a row
                    var len = rng.Next(1, 80);
                    for (var i = 0; i < len; i++) bytes.Add((byte)rng.Next(0x20, 0x7F));
                    break;
                case < 9:
                    bytes.AddRange(Encoding.UTF8.GetBytes(Tokens[rng.Next(Tokens.Length)]));
                    break;
                default: // cursor positioning and invalid UTF-8
                    bytes.AddRange(rng.Next(2) == 0
                        ? Encoding.ASCII.GetBytes($"\x1b[{rng.Next(0, 10)};{rng.Next(0, 35)}H")
                        : new[] { (byte)0xff, (byte)0xc3 });
                    break;
            }
        }
        return bytes.ToArray();
    }

    private static XTermTerminal Reference(string input, int cols, int rows)
    {
        var reference = NewTerminal(cols, rows, fastPath: false);
        Feed(reference, input);
        return reference;
    }

    private static void AssertMatchesReference(string input, int cols, int rows)
    {
        var fast = NewTerminal(cols, rows);
        Feed(fast, input);
        AssertSameTerminal(Reference(input, cols, rows), fast, input);
    }

    private static void AssertSameTerminal(XTermTerminal expected, XTermTerminal actual, string context)
    {
        Assert.True(expected.ActiveBuffer == actual.ActiveBuffer, $"{context}: active buffer");
        var e = expected.Buffer;
        var a = actual.Buffer;
        Assert.True((e.X, e.Y, e.YBase) == (a.X, a.Y, a.YBase),
            $"{context}: cursor/base expected {(e.X, e.Y, e.YBase)} was {(a.X, a.Y, a.YBase)}");
        Assert.True(e.Lines.Length == a.Lines.Length, $"{context}: line count");
        for (var y = 0; y < e.Lines.Length; y++)
        {
            var el = e.Lines[y]!;
            var al = a.Lines[y]!;
            Assert.True(el.IsWrapped == al.IsWrapped, $"{context}: line {y} IsWrapped");
            Assert.True(el.Length == al.Length, $"{context}: line {y} length");
            for (var x = 0; x < el.Length; x++)
            {
                // The link is the line's, not the cell's (BufferCell's remarks), so compare it too.
                if (el[x] != al[x] || el.GetHyperlink(x) != al.GetHyperlink(x))
                {
                    Assert.Fail($"{context}: cell ({x},{y}) expected '{el[x].Content}' w{el[x].Width} " +
                                $"cp{el[x].CodePoint} link={el.GetHyperlink(x)} attr={el[x].Attributes.Fg}/{el[x].Attributes.Bg}, " +
                                $"was '{al[x].Content}' w{al[x].Width} cp{al[x].CodePoint} link={al.GetHyperlink(x)} " +
                                $"attr={al[x].Attributes.Fg}/{al[x].Attributes.Bg}");
                }
            }
        }
        Assert.Equal(TerminalSerializer.Serialize(expected), TerminalSerializer.Serialize(actual));
    }
}
