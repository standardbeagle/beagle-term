using System.Text;
using XTerm;
using XTerm.Common;
using XTerm.Options;
using XTerm.Parser;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The emulator runs in the session daemon's PTY read loop for every terminal, for days. Nothing a
/// program prints — a hostile escape sequence, or <c>cat</c> of a binary — may make it hold memory
/// without bound, do work proportional to what it already holds, or stop rendering for good.
/// Each test here is an input that used to do one of those.
/// </summary>
public class TerminalHostileInputTests
{
    private const string Esc = "\u001b";
    private const string Bel = "\u0007";

    private static XTermTerminal NewTerminal(int cols = 20, int rows = 3)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 0 });
        t.Resize(cols, rows);
        return t;
    }

    private static void Feed(XTermTerminal t, string input) =>
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(input));

    private static string Row(XTermTerminal t, int row = 0) =>
        t.Buffer.Lines[t.Buffer.YBase + row]!.TranslateToString(trimRight: true);

    // ---- OSC ----------------------------------------------------------------------------------

    [Fact]
    public void UnterminatedOsc_StopsAccumulatingAtTheCap()
    {
        var p = new EscapeSequenceParser();
        var osc = new List<string>();
        p.Osc += (_, e) => osc.Add(e.Data);

        p.Parse(Esc + "]1337;");
        var chunk = new string('A', 64 * 1024);
        for (var i = 0; i < 64; i++) // 4 MB of payload, never terminated
            p.Parse(chunk);

        Assert.True(p.OscBufferCapacity <= EscapeSequenceParser.MaxOscPayloadChars,
            $"OSC buffer grew to {p.OscBufferCapacity} chars");

        // The over-long sequence is dropped when it finally terminates...
        p.Parse(Bel);
        Assert.Empty(osc);

        // ...and the next one is delivered whole, from a buffer that was let go.
        p.Parse(Esc + "]0;ok" + Bel);
        Assert.Equal(["0;ok"], osc);
        Assert.True(p.OscBufferCapacity <= 4096, $"OSC buffer kept {p.OscBufferCapacity} chars");
    }

    [Fact]
    public void HugeOsc_DoesNotAllocatePerByte_AndTextAfterItRenders()
    {
        var t = NewTerminal();
        var payload = Encoding.UTF8.GetBytes(Esc + "]52;c;" + new string('Q', 4 * 1024 * 1024));
        var feed = new TerminalByteFeed(t);

        var before = GC.GetAllocatedBytesForCurrentThread();
        feed.Write(payload);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // The decoded chunk itself is 8 MB of UTF-16; a string per byte was ~100 MB more.
        Assert.True(allocated < 32L * 1024 * 1024, $"allocated {allocated:N0} bytes for a 4 MB OSC");

        feed.Write(Encoding.UTF8.GetBytes(Bel + "hello"));
        Assert.Equal("hello", Row(t));
    }

    [Fact]
    public void Osc_TerminatedByC1St_IsDispatched()
    {
        var t = NewTerminal();
        string? title = null;
        t.TitleChanged += (_, e) => title = t.Title;
        Feed(t, Esc + "]0;title\u009cafter");
        Assert.Equal("title", title);
        Assert.Equal("after", Row(t));
    }

    [Fact]
    public void Osc_AbortedByCan_IsNotDispatched_AndTextAfterRenders()
    {
        var t = NewTerminal();
        var titles = 0;
        t.TitleChanged += (_, _) => titles++;
        Feed(t, Esc + "]0;title\u0018after");
        Assert.Equal(0, titles);
        Assert.Equal("after", Row(t));
    }

    // ---- CSI / ESC parameters and intermediates -----------------------------------------------

    [Fact]
    public void ThousandsOfParams_AreCappedAndStillDispatch()
    {
        var p = new EscapeSequenceParser();
        var lengths = new List<int>();
        p.Csi += (_, e) => lengths.Add(e.Parameters.Length);

        p.Parse(Esc + "[" + string.Concat(Enumerable.Repeat("1;", 100_000)));
        Assert.True(p.ParamCount <= Params.MaxLength, $"held {p.ParamCount} params");

        p.Parse("m");
        Assert.Equal([Params.MaxLength], lengths);
    }

    [Fact]
    public void HugeParamValue_Saturates_InsteadOfWrappingNegative()
    {
        var t = NewTerminal();
        // 99999999999 wrapped an int to a small or negative count; CUF must still go to the edge.
        Feed(t, "abc" + Esc + "[99999999999C");
        Assert.Equal(19, t.Buffer.X);

        Feed(t, "\r" + Esc + "[99999999999@");
        Assert.Equal("", Row(t));
    }

    [Fact]
    public void ThousandsOfCsiIntermediates_AreCapped_AndTheSequenceIsDropped()
    {
        var p = new EscapeSequenceParser();
        var ids = new List<string>();
        p.Csi += (_, e) => ids.Add(e.Identifier);

        p.Parse(Esc + "[" + new string('?', 1_000_000));
        Assert.True(p.CollectLength <= EscapeSequenceParser.MaxCollectChars, $"collected {p.CollectLength}");
        p.Parse("h");
        Assert.Empty(ids);

        p.Parse(Esc + "[" + new string(' ', 100_000) + "q");
        Assert.True(p.CollectLength <= EscapeSequenceParser.MaxCollectChars);
        Assert.Empty(ids);

        p.Parse(Esc + "[?25l");
        Assert.Equal(["?l"], ids);
    }

    [Fact]
    public void ThousandsOfEscIntermediates_AreCapped()
    {
        var p = new EscapeSequenceParser();
        var escs = new List<string>();
        p.Esc += (_, e) => escs.Add(e.Collected + e.FinalChar);

        p.Parse(Esc + new string('(', 1_000_000));
        Assert.True(p.CollectLength <= EscapeSequenceParser.MaxCollectChars, $"collected {p.CollectLength}");
        p.Parse("B");
        Assert.Empty(escs);

        p.Parse(Esc + "(B");
        Assert.Equal(["(B"], escs);
    }

    [Fact]
    public void EscIntermediates_DoNotLeakIntoTheNextEscSequence()
    {
        // ESC ( 0 selects line drawing. The "(" was never cleared, so the following ESC 7 (save
        // cursor) dispatched as "(7" and silently re-designated G0 as ASCII.
        var t = NewTerminal();
        Feed(t, Esc + "(0" + Esc + "7q");
        Assert.Equal("─", Row(t));
    }

    [Fact]
    public void RunOfEscSequences_DoesNotGrowCollect()
    {
        var p = new EscapeSequenceParser();
        for (var i = 0; i < 10_000; i++)
            p.Parse(Esc + "(B");
        Assert.True(p.CollectLength <= EscapeSequenceParser.MaxCollectChars, $"collected {p.CollectLength}");
    }

    // ---- Combining marks and hyperlinks -------------------------------------------------------

    [Fact]
    public void ThousandsOfCombiningMarks_StayInOneBoundedCell()
    {
        var t = NewTerminal();
        var input = Encoding.UTF8.GetBytes("e" + new string('́', 20_000) + "x");
        var feed = new TerminalByteFeed(t);

        var before = GC.GetAllocatedBytesForCurrentThread();
        feed.Write(input);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var cell = t.Buffer.Lines[t.Buffer.YBase]![0];
        Assert.StartsWith("é", cell.Content, StringComparison.Ordinal);
        Assert.True(cell.Content.Length <= InputHandler.MaxCellContentChars, $"cell holds {cell.Content.Length} chars");
        Assert.Equal("x", t.Buffer.Lines[t.Buffer.YBase]![1].Content);
        // Rebuilding the cell's string per mark was ~400 MB here (O(n^2)).
        Assert.True(allocated < 32L * 1024 * 1024, $"allocated {allocated:N0} bytes for 20k combining marks");
    }

    [Fact]
    public void CombiningMark_KeepsTheCellsHyperlink()
    {
        var t = NewTerminal();
        Feed(t, Esc + "]8;;https://example.com" + Bel + "é" + Esc + "]8;;" + Bel);
        var line = t.Buffer.Lines[t.Buffer.YBase]!;
        var cell = line[0];
        Assert.Equal("é", cell.Content);
        Assert.Equal("https://example.com", line.GetHyperlink(0));
    }

    [Fact]
    public void OverlongHyperlinkUri_DoesNotStartALink()
    {
        var t = NewTerminal();
        Feed(t, Esc + "]8;;https://example.com" + Bel + "a"
              + Esc + "]8;;https://x/" + new string('u', InputHandler.MaxHyperlinkUriChars) + Bel + "b");
        var line = t.Buffer.Lines[t.Buffer.YBase]!;
        Assert.Equal("https://example.com", line.GetHyperlink(0));
        Assert.Null(line.GetHyperlink(1));
        Assert.Null(t.CurrentHyperlink);
    }

    // ---- SOS / PM / APC and DCS ---------------------------------------------------------------

    [Theory]
    [InlineData("_", Esc + "\\")] // APC ... ST
    [InlineData("^", Esc + "\\")] // PM ... ST
    [InlineData("X", Esc + "\\")] // SOS ... ST
    [InlineData("_", Bel)]
    [InlineData("_", "\u0018")]   // CAN
    [InlineData("_", "\u001a")]   // SUB
    [InlineData("_", "\u009c")]   // 8-bit ST
    public void SosPmApc_EndsAtItsTerminator_AndTextAfterRenders(string introducer, string terminator)
    {
        var t = NewTerminal();
        Feed(t, Esc + introducer + "Gf=100,a=T;" + new string('Z', 10_000) + terminator + "after");
        Assert.Equal("after", Row(t));
    }

    [Fact]
    public void SosPmApc_PayloadIsNotAccumulated()
    {
        var p = new EscapeSequenceParser();
        p.Parse(Esc + "_" + new string('Z', 1_000_000));
        Assert.Equal(ParserState.SosPmApcString, p.State);
        Assert.True(p.OscBufferCapacity <= 4096);
        Assert.Equal(0, p.CollectLength);
    }

    [Fact]
    public void Dcs_TerminatedByEscBackslash_DoesNotPrintTheBackslash()
    {
        var t = NewTerminal();
        Feed(t, Esc + "Pq#0;2;0;0;0" + Esc + "\\after");
        Assert.Equal("after", Row(t));
    }
}
