using System.Text;
using BeagleTerm.SessionServer;
using XTerm;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Events.Parser;
using XTerm.Input;
using XTerm.Options;
using XTerm.Parser;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Control codes the daemon's emulator misread, and the state a reattach snapshot dropped:
/// colon sub-parameters (<c>CSI 4:3 m</c> read as 43, a yellow background), prefixed CSI
/// sequences dispatched as their unprefixed namesakes (<c>CSI &gt; 4;2 m</c> as underline + dim,
/// the kitty keyboard sequences as restore-cursor, XTVERSION as a cursor-style change), SGR
/// 21/53/55/58/59 and underline styles, and the modes a snapshot did not carry.
/// </summary>
public class TerminalControlCodeTests
{
    private const string Esc = "\u001b";
    private const string Csi = Esc + "[";

    private static XTermTerminal Feed(string input, List<string>? replies = null, int cols = 20, int rows = 5)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 10 });
        t.Resize(cols, rows);
        if (replies is not null)
            t.DataReceived += (_, e) => replies.Add(e.Data);
        Write(t, input);
        return t;
    }

    private static void Write(XTermTerminal t, string input) =>
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(input));

    private static AttributeData AttrAt(XTermTerminal t, int row, int col) =>
        t.Buffer.Lines[t.Buffer.YBase + row]![col].Attributes;

    private static (string Id, Params P) ParseOne(string sequence)
    {
        var p = new EscapeSequenceParser();
        var seen = new List<(string, Params)>();
        p.Csi += (_, e) => seen.Add((e.Identifier, e.Parameters));
        p.Parse(sequence);
        return Assert.Single(seen);
    }

    // ---- 1. Sub-parameters -------------------------------------------------------------------

    [Fact]
    public void Parser_KeepsColonSubParameters_OnTheirOwnParameter()
    {
        var (id, p) = ParseOne(Csi + "4:3m");
        Assert.Equal("m", id);
        Assert.Equal(1, p.Length);
        Assert.Equal(4, p.GetParam(0));
        Assert.Equal([3], p.GetSubParams(0));
    }

    [Fact]
    public void Parser_KeepsAnEmptySubParameter_AsAbsent()
    {
        var (_, p) = ParseOne(Csi + "1;38:2::10:20:30;4m");
        Assert.Equal(3, p.Length);
        Assert.Equal(new[] { 1, 38, 4 }, p.ToArray());
        Assert.Equal([2, -1, 10, 20, 30], p.GetSubParams(1));
        Assert.Equal(0, p.SubParamCount(0));
        Assert.Equal(0, p.SubParamCount(2));
        Assert.Equal(7, p.GetSubParam(1, 1, 7)); // empty → the default
    }

    [Fact]
    public void Parser_BoundsSubParameters_AndDropsTheDigitsOfOnesPastTheCap()
    {
        var many = string.Concat(Enumerable.Repeat(":9", 100));
        var (_, p) = ParseOne(Csi + "4" + many + ";1m");
        Assert.Equal(Params.MaxSubParams, p.SubParamCount(0));
        Assert.All(p.GetSubParams(0), v => Assert.Equal(9, v));
        Assert.Equal(1, p.GetParam(1)); // the parameter after them is intact
    }

    [Fact]
    public void Sgr_ColonUnderlineStyle_IsAStyle_NotABackground()
    {
        var t = Feed(Csi + "4:3mX");
        var a = AttrAt(t, 0, 0);
        Assert.Equal(AttributeData.UnderlineCurly, a.GetUnderlineStyle());
        Assert.True(a.IsUnderline());
        Assert.Equal(257, a.GetBgColor()); // default: it used to read as SGR 43, yellow
    }

    [Theory]
    [InlineData("4:0", 0)]
    [InlineData("4:1", 1)]
    [InlineData("4:2", 2)]
    [InlineData("4:3", 3)]
    [InlineData("4:4", 4)]
    [InlineData("4:5", 5)]
    [InlineData("4", 1)]
    [InlineData("21", 2)]
    [InlineData("4:3;24", 0)]
    [InlineData("4:3;4", 1)]
    public void Sgr_UnderlineStyles(string sgr, int expected)
    {
        var t = Feed(Csi + sgr + "mX");
        Assert.Equal(expected, AttrAt(t, 0, 0).GetUnderlineStyle());
    }

    [Theory]
    [InlineData("38:2::10:20:30", true, 0x0A141E, 1)]
    [InlineData("38:2:10:20:30", true, 0x0A141E, 1)]
    [InlineData("38;2;10;20;30", true, 0x0A141E, 1)]
    [InlineData("38:5:200", true, 200, 0)]
    [InlineData("38;5;200", true, 200, 0)]
    [InlineData("48:2::1:2:3", false, 0x010203, 1)]
    [InlineData("48;5;9", false, 9, 0)]
    public void Sgr_ExtendedColours_InBothForms(string sgr, bool fg, int color, int mode)
    {
        var a = AttrAt(Feed(Csi + sgr + "mX"), 0, 0);
        Assert.Equal(color, fg ? a.GetFgColor() : a.GetBgColor());
        Assert.Equal(mode, fg ? a.GetFgColorMode() : a.GetBgColorMode());
    }

    [Fact]
    public void Sgr_SemicolonColours_StillConsumeTheirParameters()
    {
        var a = AttrAt(Feed(Csi + "38;2;1;2;3;48;5;9;1mX"), 0, 0);
        Assert.Equal(0x010203, a.GetFgColor());
        Assert.Equal(9, a.GetBgColor());
        Assert.True(a.IsBold());
        Assert.False(a.IsUnderline());
    }

    [Theory]
    [InlineData("38;2;300;0;0")]
    [InlineData("38:2::300:0:0")]
    [InlineData("38;5;256")]
    [InlineData("38:5:999")]
    public void Sgr_OutOfRangeColours_ChangeNothing(string sgr)
    {
        var a = AttrAt(Feed(Csi + sgr + "mX"), 0, 0);
        Assert.Equal(256, a.GetFgColor());
        Assert.Equal(0, a.GetFgColorMode());
    }

    // ---- 4. Overline, underline colour --------------------------------------------------------

    [Fact]
    public void Sgr_Overline_SetsAndClears()
    {
        var t = Feed(Csi + "53mA" + Csi + "55mB");
        Assert.True(AttrAt(t, 0, 0).IsOverline());
        Assert.False(AttrAt(t, 0, 1).IsOverline());
    }

    [Theory]
    [InlineData("58:2::1:2:3", AttributeData.UnderlineColorRgb, 0x010203)]
    [InlineData("58:2:255:254:253", AttributeData.UnderlineColorRgb, 0xFFFEFD)]
    [InlineData("58;2;255;128;7", AttributeData.UnderlineColorRgb, 0xFF8007)]
    [InlineData("58:5:100", AttributeData.UnderlineColorPalette, 100)]
    [InlineData("58;5;7", AttributeData.UnderlineColorPalette, 7)]
    public void Sgr_UnderlineColour(string sgr, int mode, int color)
    {
        var a = AttrAt(Feed(Csi + "4;" + sgr + "mX"), 0, 0);
        Assert.Equal(mode, a.GetUnderlineColorMode());
        Assert.Equal(color, a.GetUnderlineColor());
    }

    [Fact]
    public void UnderlineColour_SharesNoBitsWithTheCellColours()
    {
        // Every bit of the 24-bit underline colour set, then the colours changed after it, then
        // SGR 59: none of them may disturb the others.
        var t = Feed(Csi + "58:2::255:255:255;38;2;1;2;3;48;5;4mA" + Csi + "31;42mB" + Csi + "59mC");
        var a = AttrAt(t, 0, 0);
        Assert.Equal(0xFFFFFF, a.GetUnderlineColor());
        Assert.Equal(0x010203, a.GetFgColor());
        Assert.Equal(1, a.GetFgColorMode());
        Assert.Equal(4, a.GetBgColor());
        Assert.Equal(0, a.GetBgColorMode());

        var b = AttrAt(t, 0, 1);
        Assert.Equal(0xFFFFFF, b.GetUnderlineColor());
        Assert.Equal(1, b.GetFgColor());
        Assert.Equal(2, b.GetBgColor());

        var c = AttrAt(t, 0, 2);
        Assert.Equal(AttributeData.UnderlineColorDefault, c.GetUnderlineColorMode());
        Assert.Equal(1, c.GetFgColor());
        Assert.Equal(2, c.GetBgColor());
    }

    [Fact]
    public void Erase_FillsWithTheBackgroundOnly_NotTheUnderlineColour()
    {
        var t = Feed(Csi + "58:2::255:255:255;44m" + Csi + "2K");
        var a = AttrAt(t, 0, 5);
        Assert.Equal(4, a.GetBgColor());
        Assert.Equal(AttributeData.UnderlineColorDefault, a.GetUnderlineColorMode());
        Assert.Equal(0, a.GetUnderlineColor());
    }

    // ---- 2. Prefixes --------------------------------------------------------------------------

    [Fact]
    public void ModifyOtherKeys_IsNotSgr()
    {
        var a = AttrAt(Feed(Csi + ">4;2mX"), 0, 0);
        Assert.Equal(AttributeData.Default, a);
    }

    [Theory]
    [InlineData(">1u")]
    [InlineData("<u")]
    [InlineData("=1;1u")]
    [InlineData("?u")]
    [InlineData("?r")]
    [InlineData("?5W")]
    [InlineData(">5;5t")]
    public void PrefixedSequences_DoNotRunAsTheirUnprefixedNamesakes(string seq)
    {
        // Cursor saved at (2,1) with CSI s, then moved to (6,3): restore-cursor would put it back.
        var t = Feed(Csi + "2;3H" + Csi + "s" + Csi + "4;7H" + Csi + "2;4r" + Csi + "4;7H");
        Write(t, Csi + seq);
        Assert.Equal((6, 3), (t.Buffer.X, t.Buffer.Y));
        Assert.Equal((1, 3), (t.Buffer.ScrollTop, t.Buffer.ScrollBottom));
    }

    [Fact]
    public void Xtversion_IsNotACursorStyle_AndDecll_IsNotEither()
    {
        var t = Feed(Csi + ">q" + Csi + "1q");
        Assert.Equal(0, t.CursorShape);
        Assert.Equal(CursorStyle.Block, t.Options.CursorStyle);
        Assert.False(t.Options.CursorBlink);

        Write(t, Csi + "5 q");
        Assert.Equal(5, t.CursorShape);
        Assert.Equal(CursorStyle.Bar, t.Options.CursorStyle);
    }

    [Fact]
    public void RealDecPrivateSequences_StillDispatch()
    {
        var replies = new List<string>();
        var t = Feed(Csi + "?1h" + Csi + "?2004h" + Csi + "?25l" + Csi + ">c" + Csi + "?6n", replies);
        Assert.True(t.ApplicationCursorKeys);
        Assert.True(t.BracketedPasteMode);
        Assert.False(t.CursorVisible);
        Assert.Contains("\u001b[>0;10;0c", replies);
        Assert.Contains("\u001b[?1;1R", replies);

        Write(t, Csi + "?2004l");
        Assert.False(t.BracketedPasteMode);
    }

    [Fact]
    public void Decrqm_ReportsTrackedModes()
    {
        var replies = new List<string>();
        Feed(Csi + "?2004h" + Csi + "?2004$p" + Csi + "?1000$p" + Csi + "?31337$p" + Csi + "4$p", replies);
        Assert.Equal(["\u001b[?2004;1$y", "\u001b[?1000;2$y", "\u001b[?31337;0$y", "\u001b[4;2$y"], replies);
    }

    [Fact]
    public void KittyKeyboard_IsTrackedAsScreenState()
    {
        var replies = new List<string>();
        var t = Feed(Csi + ">1u", replies);
        Assert.Equal(1, t.KittyKeyboard.Flags);

        Write(t, Csi + "=4;2u"); // OR
        Assert.Equal(5, t.KittyKeyboard.Flags);
        Write(t, Csi + "=1;3u"); // AND NOT
        Assert.Equal(4, t.KittyKeyboard.Flags);
        Write(t, Csi + "=31u");  // replace (mode defaults to 1)
        Assert.Equal(31, t.KittyKeyboard.Flags);
        Write(t, Csi + "?u");
        Assert.Equal(["\u001b[?31u"], replies);

        Write(t, Csi + "<u");
        Assert.Equal(0, t.KittyKeyboard.Flags);

        // One stack per screen: the alternate screen's flags go with it.
        Write(t, Csi + ">2u" + Csi + "?1049h" + Csi + ">8u");
        Assert.Equal(8, t.KittyKeyboard.Flags);
        Write(t, Csi + "?1049l");
        Assert.Equal(2, t.KittyKeyboard.Flags);
        Write(t, Csi + "?1049h");
        Assert.Equal(0, t.KittyKeyboard.Flags);
    }

    [Fact]
    public void KittyKeyboard_StackIsBounded()
    {
        var t = Feed(string.Concat(Enumerable.Repeat(Csi + ">1u", 10_000)));
        Assert.Equal(KittyKeyboardState.MaxDepth, t.KittyKeyboard.Depth);
        Write(t, Csi + "<100000u");
        Assert.Equal(0, t.KittyKeyboard.Depth);
        Assert.Equal(0, t.KittyKeyboard.Flags);
    }

    [Fact]
    public void Deckpam_AndDecalnDoNotRestoreTheCursor()
    {
        var t = Feed(Esc + "=");
        Assert.True(t.ApplicationKeypad);
        Write(t, Esc + ">");
        Assert.False(t.ApplicationKeypad);

        // ESC # 8 (DECALN) used to run DECRC too. DECALN homes the cursor; DECRC would have put it
        // back where ESC 7 saved it.
        Write(t, Csi + "3;5H" + Esc + "7" + Csi + "4;9H" + Esc + "#8");
        Assert.Equal((0, 0), (t.Buffer.X, t.Buffer.Y));
        Assert.Equal('E', (char)t.Buffer.Lines[t.Buffer.YBase + 2]![4].CodePoint);
    }

    [Fact]
    public void Decstbm_RegionOfFewerThanTwoRows_IsIgnored()
    {
        var t = Feed(Csi + "3;4H" + Csi + "3;3r");
        Assert.Equal((0, 4), (t.Buffer.ScrollTop, t.Buffer.ScrollBottom));
        Assert.Equal((3, 2), (t.Buffer.X, t.Buffer.Y));

        Write(t, Csi + "2;99r");
        Assert.Equal((1, 4), (t.Buffer.ScrollTop, t.Buffer.ScrollBottom));
    }

    [Fact]
    public void Reset_EndsMouseFocusCursorShapeAndKeyboardModes()
    {
        var t = Feed(Csi + "?1003h" + Csi + "?1006h" + Csi + "?1004h" + Csi + "6 q" + Csi + ">3u" + Esc + "c");
        Assert.Equal(MouseTrackingMode.None, t.MouseTrackingMode);
        Assert.Equal(MouseEncoding.Default, t.MouseEncoding);
        Assert.False(t.SendFocusEvents);
        Assert.Equal(0, t.CursorShape);
        Assert.Equal(0, t.KittyKeyboard.Flags);
    }

    // ---- Serializer round trips ---------------------------------------------------------------

    private static XTermTerminal RoundTrip(XTermTerminal source, TerminalSerializeOptions? options = null)
    {
        var text = TerminalSerializer.Serialize(source, options);
        var copy = new XTermTerminal(new TerminalOptions { Scrollback = 10 });
        copy.Resize(source.Cols, source.Rows);
        Write(copy, text);
        return copy;
    }

    [Fact]
    public void Serializer_RoundTripsUnderlineStylesColoursAndOverline()
    {
        var t = Feed(
            Csi + "4:3;58:2::255:0:128mA" +
            Csi + "0;4:2;58:5:33mB" +
            Csi + "0;53;4;38:2::1:2:3mC" +
            Csi + "0;4:5mD" +
            Csi + "0;58:2::0:0:255mE");
        var copy = RoundTrip(t);
        for (var col = 0; col < 5; col++)
            Assert.Equal(AttrAt(t, 0, col), AttrAt(copy, 0, col));

        var text = TerminalSerializer.Serialize(t);
        Assert.Contains(Csi + "0;4:3;58:2::255:0:128m", text);
        Assert.Contains(Csi + "0;4:2;58:5:33m", text);
        Assert.Contains(Csi + "0;4;53;38;2;1;2;3m", text);
    }

    [Fact]
    public void Serializer_CarriesFocusKeypadCursorShapeAndKeyboardFlags()
    {
        var t = Feed(Csi + "?1004h" + Esc + "=" + Csi + "4 q" + Csi + ">5u");
        var text = TerminalSerializer.Serialize(t);
        Assert.Contains(Csi + "?1004h", text);
        Assert.Contains(Esc + "=", text);
        Assert.Contains(Csi + "4 q", text);
        Assert.Contains(Csi + ">5u", text);

        var copy = RoundTrip(t);
        Assert.True(copy.SendFocusEvents);
        Assert.True(copy.ApplicationKeypad);
        Assert.Equal(4, copy.CursorShape);
        Assert.Equal(5, copy.KittyKeyboard.Flags);
        Assert.Equal(1, copy.KittyKeyboard.Depth);
    }

    [Fact]
    public void Serializer_LeavesUnsetModesOut()
    {
        var text = TerminalSerializer.Serialize(Feed("plain"), new TerminalSerializeOptions { IncludeMouseModes = true });
        Assert.DoesNotContain("1004", text);
        Assert.DoesNotContain(" q", text);
        Assert.DoesNotContain(Csi + ">", text);
        Assert.DoesNotContain("r", text.Replace("plain", ""));
        Assert.DoesNotContain(Esc + "=", text);
        Assert.DoesNotContain("?100", text);
    }

    [Fact]
    public void Serializer_RestoresTheScrollRegion_AndPlacesTheCursorAfterIt()
    {
        var t = Feed(Csi + "2;4r" + Csi + "3;6Hx", cols: 20, rows: 6);
        var copy = RoundTrip(t);
        Assert.Equal((1, 3), (copy.Buffer.ScrollTop, copy.Buffer.ScrollBottom));
        Assert.Equal((t.Buffer.X, t.Buffer.Y), (copy.Buffer.X, copy.Buffer.Y));
    }

    [Fact]
    public void Serializer_RestoresOriginMode_WithTheCursorRelativeToTheRegion()
    {
        var t = Feed(Csi + "3;5r" + Csi + "?6h" + Csi + "2;4Hx", cols: 20, rows: 6);
        Assert.Equal((4, 3), (t.Buffer.X, t.Buffer.Y));
        var copy = RoundTrip(t);
        Assert.True(copy.OriginMode);
        Assert.Equal((2, 4), (copy.Buffer.ScrollTop, copy.Buffer.ScrollBottom));
        Assert.Equal((4, 3), (copy.Buffer.X, copy.Buffer.Y));
    }

    [Fact]
    public void Serializer_EmitsMouseModes_OnlyWhenAskedTo()
    {
        var t = Feed(Csi + "?1002h" + Csi + "?1006h");
        Assert.DoesNotContain("?1002h", TerminalSerializer.Serialize(t));

        var copy = RoundTrip(t, new TerminalSerializeOptions { IncludeMouseModes = true });
        Assert.Equal(MouseTrackingMode.ButtonEvent, copy.MouseTrackingMode);
        Assert.Equal(MouseEncoding.SGR, copy.MouseEncoding);

        var pixels = RoundTrip(Feed(Csi + "?1003h" + Csi + "?1016h"), new TerminalSerializeOptions { IncludeMouseModes = true });
        Assert.Equal(MouseTrackingMode.AnyEvent, pixels.MouseTrackingMode);
        Assert.Equal(MouseEncoding.SGRPixels, pixels.MouseEncoding);
    }

    [Fact]
    public void PtyScreenSnapshot_CarriesTheMouseModes_TheHolderNeedsAfterAReattach()
    {
        var screen = new PtyScreen("mouse-test", 40, 10);
        screen.Feed(Encoding.UTF8.GetBytes(Csi + "?1049h" + Csi + "?1000h" + Csi + "?1006h" + "lazygit"));
        var snapshot = Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
        Assert.Contains(Csi + "?1000h", snapshot);
        Assert.Contains(Csi + "?1006h", snapshot);
        Assert.True(snapshot.IndexOf("?1049h", StringComparison.Ordinal) < snapshot.IndexOf("?1000h", StringComparison.Ordinal));

        // The program turned them off: the next snapshot says nothing about the mouse.
        screen.Feed(Encoding.UTF8.GetBytes(Csi + "?1000l" + Csi + "?1006l" + Csi + "?1049l"));
        var after = Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
        Assert.DoesNotContain("?1000h", after);
        Assert.DoesNotContain("?1006h", after);
    }
}
