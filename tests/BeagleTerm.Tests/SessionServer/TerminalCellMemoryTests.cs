using System.Runtime.CompilerServices;
using System.Text;
using XTerm;
using XTerm.Buffer;
using XTerm.Events.Parser;
using XTerm.Options;
using XTerm.Parser;
using Xunit;
using BeagleTerm.Tests.Helpers;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The vendored emulator's cell layout and print path, after the memory work: a 24-byte
/// <see cref="BufferCell"/> with the OSC 8 hyperlink moved out of the cell into a per-line table
/// keyed by column, shared content strings for the ranges terminals print most, allocation-free
/// parser events, and an alternate buffer that exists only while a full-screen program uses it.
///
/// <para>
/// Every daemon PTY holds one of these screens for its whole life, scrollback included, so the
/// cell is paid per column per line per terminal. Most of what is here pins that the link — no
/// longer travelling inside the cell value — still goes everywhere its cell goes: into scrollback,
/// through reflow, along an insert or delete shift, and nowhere once the cell is erased or its line
/// is recycled.
/// </para>
/// </summary>
public class TerminalCellMemoryTests
{
    private const string Esc = "\x1b";
    private const string Url = "https://example.test/doc";

    private static XTermTerminal NewTerminal(int cols, int rows, int scrollback = 50)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = scrollback });
        t.Resize(cols, rows);
        return t;
    }

    private static void Feed(XTermTerminal t, string s) => new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(s));

    private static string Linked(string text) => Esc + "]8;;" + Url + Esc + "\\" + text + Esc + "]8;;" + Esc + "\\";

    private static BufferLine Line(XTermTerminal t, int y) => t.Buffer.Lines[t.Buffer.YBase + y]!;

    /// <summary>
    /// Every cell of every line (scrollback and screen) in order, split by whether it carries
    /// <see cref="Url"/>: the linked text and the unlinked text, blanks dropped. Independent of
    /// where wrapping put the cells, so it holds across a reflow.
    /// </summary>
    private static (string Linked, string Unlinked) SplitByLink(XTermTerminal t)
    {
        var linked = new StringBuilder();
        var unlinked = new StringBuilder();
        var lines = t.Buffer.Lines;
        for (var y = 0; y < lines.Length; y++)
        {
            var line = lines[y]!;
            for (var x = 0; x < line.Length; x++)
            {
                var content = line[x].Content;
                var link = line.GetHyperlink(x);
                if (link is not null)
                {
                    Assert.Equal(Url, link);
                    linked.Append(content);
                }
                else if (!string.IsNullOrWhiteSpace(content))
                {
                    unlinked.Append(content);
                }
            }
        }
        return (linked.ToString(), unlinked.ToString());
    }

    private static void AssertNoLinkAnywhere(XTermTerminal t)
    {
        var lines = t.Buffer.Lines;
        for (var y = 0; y < lines.Length; y++)
            for (var x = 0; x < lines[y]!.Length; x++)
                Assert.True(lines[y]!.GetHyperlink(x) is null, $"stale link at ({x},{y})");
    }

    // ---- the cell --------------------------------------------------------------------------------

    [Fact]
    public void BufferCell_Is24Bytes()
    {
        // Was 40: content ref, 12-byte attributes, width int, code point int, and a hyperlink ref
        // that held null on nearly every cell.
        Assert.True(Unsafe.SizeOf<BufferCell>() <= 24, $"BufferCell is {Unsafe.SizeOf<BufferCell>()} bytes");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0x20, 1)]
    [InlineData(0x4E2D, 2)]
    [InlineData(0x10FFFF, 2)] // the largest scalar value fits the 24-bit code point
    [InlineData(0x1F600, 255)]
    public void PackedWidthAndCodePoint_AreIndependent(int codePoint, int width)
    {
        var cell = new BufferCell { CodePoint = codePoint, Width = width };
        Assert.Equal(codePoint, cell.CodePoint);
        Assert.Equal(width, cell.Width);

        cell.Width = 1;
        Assert.Equal(codePoint, cell.CodePoint);
        cell.CodePoint = 0x41;
        Assert.Equal(1, cell.Width);
    }

    [Fact]
    public void CellEquality_IgnoresTheLink_AndTheLineComparesItSeparately()
    {
        var a = new BufferLine(4);
        var cell = new BufferCell("x", 1, AttributeData.Default);
        a.SetCell(0, ref cell, Url);
        a.SetCell(1, ref cell);

        Assert.Equal(a[0], a[1]);
        Assert.Equal(Url, a.GetHyperlink(0));
        Assert.Null(a.GetHyperlink(1));
    }

    // ---- hyperlinks live on the line, and follow their cells -------------------------------------

    [Fact]
    public void ALineWithoutLinks_KeepsNoLinkTable()
    {
        var t = NewTerminal(20, 3);
        Feed(t, "plain text");
        Assert.False(Line(t, 0).HasHyperlinks);

        Feed(t, " " + Linked("x"));
        Assert.True(Line(t, 0).HasHyperlinks);
    }

    [Fact]
    public void Link_SurvivesScrollingIntoScrollback()
    {
        var t = NewTerminal(20, 3, scrollback: 10);
        Feed(t, "ab" + Linked("cd") + "ef\r\n");
        for (var i = 0; i < 6; i++)
            Feed(t, $"row {i}\r\n");

        Assert.True(t.Buffer.YBase > 0, "the first line should have scrolled off the screen");
        var first = t.Buffer.Lines[0]!;
        Assert.Equal("abcdef", first.TranslateToString(trimRight: true));
        Assert.Null(first.GetHyperlink(1));
        Assert.Equal(Url, first.GetHyperlink(2));
        Assert.Equal(Url, first.GetHyperlink(3));
        Assert.Null(first.GetHyperlink(4));
        Assert.Contains("]8;;" + Url, TerminalSerializer.Serialize(t, new TerminalSerializeOptions { ScrollbackLines = 10 }));
    }

    [Fact]
    public void RecycledScrollbackLine_CarriesNoStaleLink()
    {
        // Scrollback full: each new line reuses the evicted oldest one (ResetToBlank). A link
        // table left on it would put the old URL under whatever is printed there next.
        var t = NewTerminal(10, 2, scrollback: 2);
        Feed(t, Linked("linkedline") + "\r\n");
        for (var i = 0; i < 12; i++)
            Feed(t, $"plain{i}\r\n");

        AssertNoLinkAnywhere(t);
        var lines = t.Buffer.Lines;
        for (var y = 0; y < lines.Length; y++)
            Assert.False(lines[y]!.HasHyperlinks, $"line {y} kept a link table");
    }

    [Theory]
    [InlineData(20)] // widen: the wrapped link joins back onto one row
    [InlineData(5)]  // narrow: it splits across more rows
    [InlineData(7)]
    public void Link_SurvivesReflow(int newCols)
    {
        var t = NewTerminal(10, 6);
        Feed(t, "xx " + Linked("abcdefghij") + " yy");

        Assert.Equal(("abcdefghij", "xxyy"), SplitByLink(t));
        t.Resize(newCols, 6);
        Assert.Equal(("abcdefghij", "xxyy"), SplitByLink(t));
        t.Resize(10, 6);
        Assert.Equal(("abcdefghij", "xxyy"), SplitByLink(t));
    }

    [Fact]
    public void Link_SurvivesAResizeWithoutReflow_AndIsCutWithItsColumns()
    {
        // The alternate buffer resizes by truncating/padding each line rather than reflowing.
        var t = NewTerminal(10, 3);
        Feed(t, Esc + "[?1049h" + "ab" + Linked("cdef"));
        t.Resize(4, 3);
        Assert.Equal(Url, Line(t, 0).GetHyperlink(2));
        Assert.Equal(Url, Line(t, 0).GetHyperlink(3));
        t.Resize(10, 3);
        Assert.Null(Line(t, 0).GetHyperlink(4)); // the cut columns' links are gone
        Assert.Equal(Url, Line(t, 0).GetHyperlink(3));
    }

    [Fact]
    public void Link_MovesWithInsertedChars()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("abc") + Esc + "[1;1H" + Esc + "[2@"); // ICH 2

        var line = Line(t, 0);
        Assert.Equal("  abc", line.TranslateToString(trimRight: true));
        Assert.Null(line.GetHyperlink(0));
        Assert.Null(line.GetHyperlink(1));
        Assert.Equal(Url, line.GetHyperlink(2));
        Assert.Equal(Url, line.GetHyperlink(4));
        Assert.Null(line.GetHyperlink(5));
    }

    [Fact]
    public void Link_MovesWithDeletedChars()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("abc") + "d" + Esc + "[1;1H" + Esc + "[1P"); // DCH 1

        var line = Line(t, 0);
        Assert.Equal("bcd", line.TranslateToString(trimRight: true));
        Assert.Equal(Url, line.GetHyperlink(0));
        Assert.Equal(Url, line.GetHyperlink(1));
        Assert.Null(line.GetHyperlink(2));
        Assert.Null(line.GetHyperlink(9)); // the blank shifted in from the right margin
    }

    [Fact]
    public void Link_MovesWithInsertMode()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("abc") + Esc + "[4h" + Esc + "[1;1H" + "z" + Esc + "[4l"); // IRM

        var line = Line(t, 0);
        Assert.Equal("zabc", line.TranslateToString(trimRight: true));
        Assert.Null(line.GetHyperlink(0));
        Assert.Equal(Url, line.GetHyperlink(1));
        Assert.Equal(Url, line.GetHyperlink(3));
    }

    [Fact]
    public void EraseChars_DropsTheErasedColumnsLinks()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("abc") + Esc + "[1;2H" + Esc + "[1X"); // ECH 1 at column 1

        var line = Line(t, 0);
        Assert.Equal(Url, line.GetHyperlink(0));
        Assert.Null(line.GetHyperlink(1));
        Assert.Equal(Url, line.GetHyperlink(2));
    }

    [Fact]
    public void EraseInLine_DropsTheErasedColumnsLinks()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("abcd") + Esc + "[1;3H" + Esc + "[K"); // EL 0 from column 2

        var line = Line(t, 0);
        Assert.Equal(Url, line.GetHyperlink(1));
        Assert.Null(line.GetHyperlink(2));
        Assert.Null(line.GetHyperlink(3));

        Feed(t, Esc + "[2K");
        Assert.False(line.HasHyperlinks); // a whole-line erase drops the table
    }

    [Fact]
    public void EraseInDisplay_DropsEveryLink()
    {
        var t = NewTerminal(10, 3);
        Feed(t, Linked("abc") + "\r\n" + Linked("def") + Esc + "[2J");
        AssertNoLinkAnywhere(t);
    }

    [Fact]
    public void Overprinting_ALinkedCell_ClearsItsLink()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("abc") + Esc + "[1;2H" + "Z");          // ASCII run path
        Feed(t, Esc + "[1;3H" + "─");                       // per-code-point path

        var line = Line(t, 0);
        Assert.Equal(Url, line.GetHyperlink(0));
        Assert.Null(line.GetHyperlink(1));
        Assert.Null(line.GetHyperlink(2));
    }

    [Fact]
    public void WideCharacterInALink_LinksItsFirstHalfOnly()
    {
        // The spacer half never carried a link (it had a null one in the cell); unchanged.
        var t = NewTerminal(10, 2);
        Feed(t, Linked("中"));
        var line = Line(t, 0);
        Assert.Equal(Url, line.GetHyperlink(0));
        Assert.Null(line.GetHyperlink(1));
    }

    [Fact]
    public void ClonedAndCopiedLines_CarryTheirLinks_Independently()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Linked("ab"));
        var source = Line(t, 0);

        var clone = source.Clone();
        var copy = new BufferLine(3);
        copy.CopyFrom(source);
        Assert.Equal(Url, clone.GetHyperlink(1));
        Assert.Equal(Url, copy.GetHyperlink(1));

        clone.SetHyperlink(1, null);
        Assert.Equal(Url, source.GetHyperlink(1)); // not shared storage
    }

    // ---- shared content strings ------------------------------------------------------------------

    [Theory]
    [InlineData("──")] // Box Drawing
    [InlineData("██")] // Block Elements
    [InlineData("■■")] // Geometric Shapes
    [InlineData("⠋⠋")] // Braille
    [InlineData("——")] // General Punctuation
    [InlineData("éé")] // Latin-1 Supplement
    [InlineData("aa")]
    public void CellsWithTheSameCommonCharacter_ShareOneString(string text)
    {
        var t = NewTerminal(10, 2);
        var other = NewTerminal(10, 2);
        Feed(t, text);
        Feed(other, text);

        Assert.Same(Line(t, 0)[0].Content, Line(t, 0)[1].Content);
        Assert.Same(Line(t, 0)[0].Content, Line(other, 0)[0].Content); // across terminals too
    }

    [Fact]
    public void DecSpecialGraphics_StillTranslates()
    {
        var t = NewTerminal(10, 2);
        Feed(t, Esc + "(0" + "qx" + Esc + "(B" + "qx");
        Assert.Equal("─│qx", Line(t, 0).TranslateToString(trimRight: true));
    }

    [Fact]
    public void CellStrings_AgreeOnOneInstance_UnderConcurrentFirstUse()
    {
        // Every terminal in the daemon shares the tables, each fed on its own PTY thread.
        const int threads = 8;
        var seen = new string[threads][];
        var start = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(n => new Thread(() =>
        {
            start.SignalAndWait();
            var mine = new string[0x900];
            for (var i = 0; i < mine.Length; i++)
                mine[i] = CellStrings.Get(0x2000 + i);
            seen[n] = mine;
        })).ToList();
        workers.ForEach(w => w.Start());
        workers.ForEach(w => Assert.True(w.Join(TestTimeouts.Hang), "worker did not finish"));

        for (var i = 0; i < 0x900; i++)
        {
            Assert.Equal(char.ConvertFromUtf32(0x2000 + i), seen[0][i]);
            for (var n = 1; n < threads; n++)
                Assert.Same(seen[0][i], seen[n][i]);
        }
    }

    [Theory]
    [InlineData(0x4E2D)]   // CJK: not covered, allocated as before
    [InlineData(0x1F600)]  // astral: a surrogate pair
    public void CellStrings_OutsideTheCoveredRanges_StillProduceTheCharacter(int codePoint)
    {
        Assert.Null(CellStrings.TryGetShared(codePoint));
        Assert.Equal(char.ConvertFromUtf32(codePoint), CellStrings.Get(codePoint));
    }

    // ---- the parser's allocation-free events -----------------------------------------------------

    [Fact]
    public void ClassicAndAllocationFreeEvents_ReportTheSameThings()
    {
        var p = new EscapeSequenceParser();
        var classic = new List<string>();
        var direct = new List<string>();
        p.Print += (_, e) => classic.Add("print:" + e.Data);
        p.PrintCodePoint += cp => direct.Add("print:" + char.ConvertFromUtf32(cp));
        p.Execute += (_, e) => classic.Add("exec:" + e.Code);
        p.ExecuteCode += c => direct.Add("exec:" + c);
        p.Csi += (_, e) => classic.Add("csi:" + e.Identifier + ":" + e.Parameters.GetParam(0, -1));
        p.CsiSequence += (id, ps) => direct.Add("csi:" + id + ":" + ps.GetParam(0, -1));
        p.Esc += (_, e) => classic.Add("esc:" + e.Collected + e.FinalChar);
        p.EscSequence += (f, c) => direct.Add("esc:" + c + f);

        p.Parse("é中\U0001F600\r\n\u001B[31m\u001B[?25l\u001B[>c\u001B7\u001B(0\u001B#8".AsSpan());

        Assert.Equal(classic, direct);
        Assert.Contains("print:\U0001F600", direct);
        Assert.Contains("csi:?l:25", direct);
        Assert.Contains(direct, e => e.StartsWith("csi:>c:", StringComparison.Ordinal));
        Assert.Contains("esc:(0", direct);
        Assert.Contains("esc:#8", direct);
    }

    [Fact]
    public void FeedingATuiRedraw_AllocatesAlmostNothing()
    {
        // Before: ~10 bytes allocated per input byte (a string and an event-args object per
        // printed character, an event-args object and a params array per sequence). Bound
        // generously: this is the mechanism's signature, not a tuned figure.
        var t = NewTerminal(200, 50, scrollback: 500);
        // The stream enters the alternate screen at its start, so each pass enters it again. With an
        // owner source (as the daemon has) that is the SAME program re-entering, which must not
        // stack a layer (Terminal.AltScreenStack.cs) — a stacked layer would be a fresh screen
        // allocated per pass, and a stale one under the program's exit.
        t.ScreenOwners = new OneProgram();
        var feed = new TerminalByteFeed(t);
        var stream = BeagleTerm.Tests.Perf.PtyScreenMemoryProbe.TuiRedrawStream(256 * 1024);
        var chunks = new List<byte[]>();
        for (var off = 0; off < stream.Length; off += 4096)
            chunks.Add(stream.AsSpan(off, Math.Min(4096, stream.Length - off)).ToArray());
        foreach (var c in chunks) feed.Write(c); // warm-up

        var before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var c in chunks) feed.Write(c);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < stream.Length / 16,
            $"allocated {allocated:N0} bytes feeding {stream.Length:N0} bytes of TUI redraw");
        Assert.Equal(1, t.AltScreenDepth);
    }

    private sealed class OneProgram : IScreenOwnerSource
    {
        private static readonly ScreenOwner Program = new(4242, 1);
        public ScreenOwner? Current() => Program;
        public bool IsAlive(ScreenOwner owner) => true;
    }

    // ---- the alternate buffer exists only while it is in use -------------------------------------

    [Fact]
    public void AltBuffer_IsCreatedOnEntry_AndReleasedOn1049Exit()
    {
        var t = NewTerminal(20, 4);
        Assert.False(t.HasAltBuffer);

        Feed(t, "shell$ " + Esc + "[?1049h" + "full screen");
        Assert.True(t.HasAltBuffer);
        Assert.True(t.IsAlternateBufferActive);
        Assert.Equal("full screen", Line(t, 0).TranslateToString(trimRight: true));

        Feed(t, Esc + "[?1049l");
        Assert.False(t.HasAltBuffer);
        Assert.Equal("shell$", Line(t, 0).TranslateToString(trimRight: true));

        // Entered again: a fresh, cleared screen (1049 clears on entry regardless).
        Feed(t, Esc + "[?1049h");
        Assert.Equal("", Line(t, 0).TranslateToString(trimRight: true));
    }

    [Fact]
    public void AltBuffer_IsCreatedAtTheCurrentSize_AfterAResizeWhileAbsent()
    {
        var t = NewTerminal(20, 4);
        t.Resize(30, 6);
        Feed(t, Esc + "[?1049h");
        Assert.Equal(30, Line(t, 0).Length);
        Assert.Equal(6, t.Buffer.Lines.Length);
    }

    [Fact]
    public void AltBuffer_Mode47_KeepsItsContentsAcrossSwitches()
    {
        // 47 does not clear on entry, so what the program left there is still owed to it.
        var t = NewTerminal(20, 4);
        Feed(t, Esc + "[?47h" + "kept" + Esc + "[?47l");
        Assert.True(t.HasAltBuffer);
        Feed(t, Esc + "[?47h");
        Assert.Equal("kept", Line(t, 0).TranslateToString(trimRight: true));
    }

    [Fact]
    public void AltBuffer_IsReleasedByAFullReset()
    {
        var t = NewTerminal(20, 4);
        Feed(t, Esc + "[?47h" + "x");
        Feed(t, Esc + "c"); // RIS
        Assert.False(t.IsAlternateBufferActive);
        Assert.False(t.HasAltBuffer);
    }
}
