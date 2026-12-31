using System.Text;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using XTerm;
using XTerm.Images;
using XTerm.Options;
using XTerm.Parser;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Inline images (sixel, iTerm2 OSC 1337 File) on the daemon's screen. The emulator used to
/// discard every DCS payload and drop OSC 1337, so an image moved the window's cursor (xterm.js +
/// @xterm/addon-image) by its height in rows and the daemon's by nothing; a reattach then painted
/// the text after the image that many rows too high, and never the image. These pin the parser's
/// capture and its bound, the addon-exact cursor advance, the tile invalidation, and the
/// serializer's re-emission.
/// </summary>
public class TerminalImageTests
{
    private const string Esc = "\u001b";
    private const string St = Esc + "\\";

    private static XTermTerminal NewTerminal(int cols = 20, int rows = 6, double cw = 10, double ch = 20)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        t.Resize(cols, rows);
        if (cw > 0) t.Images.SetCellSize(cw, ch);
        return t;
    }

    private static void Feed(XTermTerminal t, string input) =>
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(input));

    /// <summary>A sixel with raster attributes: exactly <paramref name="w"/> × <paramref name="h"/> pixels.</summary>
    private static string Sixel(int w, int h, string data = "#0~~~~") => $"{Esc}Pq\"1;1;{w};{h}{data}{St}";

    private static string Row(XTermTerminal t, int y) =>
        t.Buffer.Lines[t.Buffer.YBase + y]!.TranslateToString(trimRight: true);

    private static long Tile(XTermTerminal t, int y, int x) =>
        t.Buffer.Lines[t.Buffer.YBase + y]!.GetImageTile(x);

    // ---- parser ----

    private sealed class RecordingDcs : IDcsHandler
    {
        public readonly StringBuilder Data = new();
        public string? Hooked;
        public bool? Ended;
        public bool Accept = true;

        public bool Hook(string collect, Params parameters, int finalChar)
        {
            Hooked = collect + (char)finalChar;
            return Accept;
        }

        public void Put(int code) => Data.Append((char)code);
        public void Unhook(bool success) => Ended = success;
    }

    [Fact]
    public void Parser_StreamsAnAcceptedDcsPayload_AndConsumesTheStringTerminator()
    {
        var dcs = new RecordingDcs();
        var parser = new EscapeSequenceParser { DcsHandler = dcs };
        var printed = new StringBuilder();
        parser.PrintCodePoint += c => printed.Append((char)c);
        parser.PrintAsciiRun += run => printed.Append(run);

        parser.Parse($"a{Esc}P1;2q#0~~-~~{St}b");

        Assert.Equal("q", dcs.Hooked);
        Assert.Equal("#0~~-~~", dcs.Data.ToString());
        Assert.True(dcs.Ended);
        Assert.Equal("ab", printed.ToString());
    }

    [Fact]
    public void Parser_CanAbortsAnAcceptedDcsPayload()
    {
        var dcs = new RecordingDcs();
        var parser = new EscapeSequenceParser { DcsHandler = dcs };
        parser.Parse($"{Esc}Pq~~~\u0018");
        Assert.False(dcs.Ended);
    }

    [Fact]
    public void Parser_ARefusedDcsIsSkippedWhole()
    {
        var dcs = new RecordingDcs { Accept = false };
        var parser = new EscapeSequenceParser { DcsHandler = dcs };
        var printed = new StringBuilder();
        parser.PrintAsciiRun += run => printed.Append(run);
        parser.Parse($"{Esc}P$qm{St}x");
        Assert.Equal("$q", dcs.Hooked);
        Assert.Equal("", dcs.Data.ToString());
        Assert.Null(dcs.Ended);
        Assert.Equal("x", printed.ToString());
    }

    [Fact]
    public void Terminal_OnlySixelIsCaptured_OtherDcsLeavesTheScreenAlone()
    {
        var t = NewTerminal();
        Feed(t, $"{Esc}P$qm{St}{Esc}P+q544e{St}{Esc}P1$r0m{St}ok");
        Assert.Equal("ok", Row(t, 0));
        Assert.Empty(t.Images.All);
    }

    // ---- cursor advance ----

    [Fact]
    public void Sixel_WithoutACellSize_MovesNothing_AsBefore()
    {
        var t = NewTerminal(cw: 0);
        Feed(t, "ab" + Sixel(30, 50) + "c");
        Assert.Equal(0, t.Buffer.Y);
        Assert.Equal("abc", Row(t, 0));
        Assert.Empty(t.Images.All);
    }

    [Fact]
    public void Sixel_AdvancesLikeTheAddon_RowsMinusOneLineFeeds_CursorBackAtTheOrigin()
    {
        // 30 x 50 px at 10 x 20 px cells: ceil(3) cols, ceil(2.5) = 3 rows -> two line feeds.
        var t = NewTerminal();
        Feed(t, "ab" + Sixel(30, 50) + "c");

        Assert.Equal(2, t.Buffer.Y);
        Assert.Equal(3, t.Buffer.X);
        Assert.Equal("ab", Row(t, 0));
        Assert.Equal("  c", Row(t, 2));

        var image = Assert.Single(t.Images.All);
        Assert.Equal((3, 3), (image.Cols, image.Rows));
        Assert.Equal(ImageTile.Pack(image.Id, 0), Tile(t, 0, 2));
        Assert.Equal(ImageTile.Pack(image.Id, 2), Tile(t, 0, 4));
        Assert.Equal(ImageTile.Pack(image.Id, 7), Tile(t, 2, 3));
        Assert.Equal(0, Tile(t, 0, 5));
    }

    [Fact]
    public void Sixel_AtTheBottom_ScrollsTheScreen()
    {
        var t = NewTerminal(rows: 4);
        Feed(t, "1\r\n2\r\n3\r\n4" + Sixel(10, 60)); // 3 rows from the last row: scrolls twice
        Assert.Equal(3, t.Buffer.Y);
        Assert.Equal("3", Row(t, 0));
        Assert.Equal("4", Row(t, 1));
    }

    [Fact]
    public void Sixel_ClippedAtTheRightMargin_PutsTilesOnlyOnScreen()
    {
        var t = NewTerminal(cols: 10);
        Feed(t, "12345678" + Sixel(50, 20));
        Assert.Equal(0, t.Buffer.Y);
        Assert.Equal(8, t.Buffer.X);
        var image = Assert.Single(t.Images.All);
        Assert.Equal(5, image.Cols);
        Assert.NotEqual(0, Tile(t, 0, 9));
    }

    [Theory]
    // No raster attributes: width = widest band, height = 6 per finished band + the pending band's top bit.
    [InlineData("#0~~~~-~~", 4, 12)]
    [InlineData("#0!7~$~-", 7, 6)]
    [InlineData("#0@@@", 3, 1)]          // '@' = bit 0 only: the pending band is 1 px tall
    [InlineData("#0BBB", 3, 2)]          // 'B' = bit 1: 2 px
    [InlineData("#0???", 3, 0)]          // drew no bits: zero height, nothing placed
    // Raster attributes before data win, whatever the data draws.
    [InlineData("\"1;1;100;7#0~", 100, 7)]
    // Raster attributes after data are ignored.
    [InlineData("#0~~\"1;1;100;7", 2, 6)]
    public void SixelScanner_ReportsTheDecodersSize(string data, int width, int height)
    {
        var scanner = new SixelScanner();
        scanner.Reset();
        foreach (var c in data) scanner.Put(c);
        Assert.False(scanner.Aborted);
        Assert.Equal(width, scanner.Width);
        Assert.Equal(height, scanner.Height);
    }

    [Fact]
    public void SixelScanner_OverThePixelLimit_Aborts()
    {
        var scanner = new SixelScanner();
        scanner.Reset();
        foreach (var c in "\"1;1;10000;10000#0~") scanner.Put(c);
        Assert.True(scanner.Aborted);
    }

    [Fact]
    public void Decset80_PutsTheImageTopLeft_AndLeavesTheCursorWhereItWas()
    {
        var t = NewTerminal();
        Feed(t, $"\r\n\r\nxy{Esc}[?80h" + Sixel(20, 40) + "z");
        Assert.Equal(2, t.Buffer.Y);
        Assert.Equal("xyz", Row(t, 2));
        Assert.False(t.Images.SixelScrolling);
        var image = Assert.Single(t.Images.All);
        Assert.Equal(ImageTile.Pack(image.Id, 0), Tile(t, 0, 0));
        Assert.Equal(ImageTile.Pack(image.Id, 3), Tile(t, 1, 1));

        Feed(t, $"{Esc}[?80l");
        Assert.True(t.Images.SixelScrolling);
    }

    [Fact]
    public void ZeroWidthSixelWithAHeight_StillAdvances()
    {
        var t = NewTerminal();
        Feed(t, $"{Esc}Pq#0-----{St}x"); // five empty bands: 30 px, 2 rows
        Assert.Equal(1, t.Buffer.Y);
        Assert.Empty(t.Images.All);
    }

    // ---- invalidation ----

    [Fact]
    public void TextAndErase_OverAnImage_RemoveItsTiles()
    {
        var t = NewTerminal();
        Feed(t, Sixel(30, 40)); // 3 x 2 at (0,0)
        var id = Assert.Single(t.Images.All).Id;
        Feed(t, $"{Esc}[1;1HA");
        Assert.Equal(0, Tile(t, 0, 0));
        Assert.Equal(ImageTile.Pack(id, 1), Tile(t, 0, 1));
        Feed(t, $"{Esc}[2;1H{Esc}[K");
        Assert.Equal(0, Tile(t, 1, 0));
        Assert.Equal(0, Tile(t, 1, 2));
    }

    [Fact]
    public void ImagesWithNoTileLeft_AreDroppedOnTheNextPlacement()
    {
        var t = NewTerminal();
        Feed(t, Sixel(10, 20));
        Feed(t, $"{Esc}[1;1HX\r\n");
        Feed(t, Sixel(10, 20));
        Assert.Single(t.Images.All);
    }

    [Fact]
    public void Ris_AndDecstr_ForgetImages_AndRestoreScrolling()
    {
        var t = NewTerminal();
        Feed(t, $"{Esc}[?80h" + Sixel(10, 20));
        Assert.NotEmpty(t.Images.All);
        Feed(t, $"{Esc}[!p");
        Assert.Empty(t.Images.All);
        Assert.True(t.Images.SixelScrolling);

        Feed(t, Sixel(10, 20));
        Feed(t, $"{Esc}c");
        Assert.Empty(t.Images.All);
    }

    [Fact]
    public void AlternateScreenImages_GoWhenTheScreenSwitches_NormalOnesStay()
    {
        var t = NewTerminal();
        Feed(t, Sixel(10, 20));
        Feed(t, $"{Esc}[?1049h" + Sixel(10, 20));
        Assert.Equal(2, t.Images.All.Count);
        Feed(t, $"{Esc}[?1049l");
        var kept = Assert.Single(t.Images.All);
        Assert.False(kept.Alternate);
    }

    [Fact]
    public void AColumnChange_DropsImages_ARowChangeKeepsThem()
    {
        var t = NewTerminal();
        Feed(t, Sixel(10, 20));
        t.Resize(20, 8);
        Assert.Single(t.Images.All);
        t.Resize(30, 8);
        Assert.Empty(t.Images.All);
    }

    // ---- bounds ----

    [Fact]
    public void APayloadOverTheCaptureBound_IsNotKept_ButStillMovesTheCursor()
    {
        var t = NewTerminal();
        var data = new StringBuilder("\"1;1;10;40#0");
        data.Append('~', TerminalImages.MaxCaptureBytes + 10);
        Feed(t, $"{Esc}Pq{data}{St}x");
        var image = Assert.Single(t.Images.All);
        Assert.Null(image.Sequence);
        Assert.Equal(1, t.Buffer.Y);
        Assert.Equal(0, t.Images.RetainedBytes);
    }

    [Fact]
    public void RetainedImages_AreBoundedInCountAndBytes()
    {
        var t = NewTerminal(cols: 200, rows: 50);
        for (var i = 0; i < TerminalImages.MaxImages + 20; i++)
            Feed(t, $"{Esc}[{1 + i % 40};{1 + (i / 40) * 2}H" + Sixel(10, 20));
        Assert.True(t.Images.All.Count <= TerminalImages.MaxImages);
        Assert.True(t.Images.RetainedBytes <= TerminalImages.MaxRetainedBytes);
    }

    // ---- iTerm2 inline images ----

    private static byte[] Png(int w, int h)
    {
        var b = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }.CopyTo(b, 0);
        b[16] = (byte)(w >> 24); b[17] = (byte)(w >> 16); b[18] = (byte)(w >> 8); b[19] = (byte)w;
        b[20] = (byte)(h >> 24); b[21] = (byte)(h >> 16); b[22] = (byte)(h >> 8); b[23] = (byte)h;
        return b;
    }

    private static string Iip(byte[] file, string extra = "inline=1") =>
        $"{Esc}]1337;File={extra};size={file.Length}:{Convert.ToBase64String(file)}\u0007";

    [Fact]
    public void InlineImage_AtItsOwnSize_AdvancesByItsRows()
    {
        var t = NewTerminal();
        Feed(t, "a" + Iip(Png(30, 50)) + "b");
        var image = Assert.Single(t.Images.All);
        Assert.Equal((30, 50), (image.PixelWidth, image.PixelHeight));
        Assert.Equal(2, t.Buffer.Y);
        Assert.Equal(" b", Row(t, 2));
        Assert.Equal(2, t.Buffer.X);
    }

    [Fact]
    public void InlineImage_LargerThanTheScreen_IsShrunkToFit()
    {
        // 200 x 120 px screen; auto size: f = min(200/400, (120-20)/100) = 0.5 -> 200 x 50 px.
        var t = NewTerminal();
        Feed(t, Iip(Png(400, 100)));
        var image = Assert.Single(t.Images.All);
        Assert.Equal((200, 50), (image.PixelWidth, image.PixelHeight));
    }

    [Theory]
    [InlineData("inline=1;width=5", 50, 50)]        // 5 cells wide, pixel aspect kept
    [InlineData("inline=1;height=40px", 40, 40)]
    [InlineData("inline=1;width=50%;height=2;preserveAspectRatio=0", 100, 40)]
    public void InlineImage_HonoursWidthAndHeight(string header, int w, int h)
    {
        var t = NewTerminal();
        Feed(t, Iip(Png(100, 100), header));
        var image = Assert.Single(t.Images.All);
        Assert.Equal((w, h), (image.PixelWidth, image.PixelHeight));
    }

    [Theory]
    [InlineData("name=Zm9v")]                 // not inline: a download, nothing drawn
    [InlineData("inline=1;width=abc")]        // a malformed size aborts
    [InlineData("inline=x")]
    public void InlineImage_ThatTheAddonRefuses_MovesNothing(string header)
    {
        var t = NewTerminal();
        Feed(t, Iip(Png(30, 50), header) + "b");
        Assert.Empty(t.Images.All);
        Assert.Equal(0, t.Buffer.Y);
        Assert.Equal("b", Row(t, 0));
    }

    [Theory]
    [InlineData("")]           // chafa: no size, which the protocol allows
    [InlineData(";size=44")]   // ranger: the length of the base64 text
    [InlineData(";size=10")]
    [InlineData(";size=99999999")]
    public void InlineImage_WithoutItsRightSize_IsDrawn_AsTheWindowPutsItRight(string size)
    {
        var t = NewTerminal();
        Feed(t, $"{Esc}]1337;File=inline=1{size}:{Convert.ToBase64String(Png(30, 50))}\u0007" + "b");
        var image = Assert.Single(t.Images.All);
        Assert.Equal((30, 50), (image.PixelWidth, image.PixelHeight));
        Assert.Equal(2, t.Buffer.Y);
    }

    [Fact]
    public void InlineImage_TooLongForTheWindowToPutRight_NeedsItsRightSize()
    {
        // Over 10,000,000 characters xterm.js hands the sequence to the image addon alone.
        var file = new byte[7_600_000];
        Png(30, 50).CopyTo(file, 0);
        var body = Convert.ToBase64String(file);
        Assert.True(body.Length > InlineImageDecoder.NormalizedTextLimit);

        var refused = NewTerminal();
        Feed(refused, $"{Esc}]1337;File=inline=1;size={file.Length - 1}:{body}\u0007");
        Assert.Empty(refused.Images.All);

        var drawn = NewTerminal();
        Feed(drawn, $"{Esc}]1337;File=inline=1;size={file.Length}:{body}\u0007");
        Assert.Single(drawn.Images.All);
    }

    /// <summary>A TIFF as chafa 1.18 writes it: header, RGBA pixels, and only then the directory.</summary>
    private static byte[] Tiff(int w, int h, bool little = true, params (ushort Tag, uint Value)[] other)
    {
        var pixels = w * h * 4;
        var tags = new SortedDictionary<ushort, uint>
        {
            [256] = (uint)w, [257] = (uint)h, [262] = 2, [273] = 8, [274] = 1, [277] = 4,
            [278] = (uint)h, [279] = (uint)pixels, [284] = 1, [338] = 2,
        };
        foreach (var (tag, value) in other) tags[tag] = value;
        var ms = new MemoryStream();
        void U16(ushort v) { var b = BitConverter.GetBytes(v); if (!little) Array.Reverse(b); ms.Write(b); }
        void U32(uint v) { var b = BitConverter.GetBytes(v); if (!little) Array.Reverse(b); ms.Write(b); }
        ms.Write(little ? "II"u8 : "MM"u8);
        U16(42);
        U32((uint)(8 + pixels));
        ms.Write(new byte[pixels]);
        U16((ushort)(tags.Count + 1));
        // BitsPerSample: a list elsewhere in the file, which is not read.
        U16(258); U16(3); U32(4); U32((uint)(8 + pixels + 2 + (tags.Count + 1) * 12 + 4));
        foreach (var (tag, value) in tags) { U16(tag); U16(4); U32(1); U32(value); }
        U32(0);
        for (var i = 0; i < 4; i++) U16(8);
        return ms.ToArray();
    }

    [Theory]
    [InlineData(30, 50, true)]
    [InlineData(30, 50, false)]
    [InlineData(200, 100, true)] // its directory lies behind the prefix the decoder keeps
    public void InlineImage_Tiff_AdvancesByItsRows(int w, int h, bool little)
    {
        var file = Tiff(w, h, little);
        var t = NewTerminal(cols: 40, rows: 20);
        Feed(t, $"{Esc}]1337;File=inline=1:{Convert.ToBase64String(file)}\u0007b");
        var image = Assert.Single(t.Images.All);
        Assert.Equal((w, h), (image.PixelWidth, image.PixelHeight));
        Assert.Equal((h + 19) / 20 - 1, t.Buffer.Y);
        Assert.Equal(TileMap(t), TileMap(RoundTrip(t)));
    }

    [Theory]
    [InlineData(259, 5u)]    // compressed
    [InlineData(262, 1u)]    // not RGB
    [InlineData(274, 6u)]    // turned
    [InlineData(284, 2u)]    // separate planes
    [InlineData(256, 29u)]   // of another sample size
    [InlineData(273, 4000u)] // its pixels are not in the file
    [InlineData(257, 4000000000u)]
    public void InlineImage_ATiffTheWindowCannotDraw_MovesNothing(int tag, uint value)
    {
        var t = NewTerminal();
        Feed(t, Iip(Tiff(30, 20, other: ((ushort)tag, value))) + "b");
        Assert.Empty(t.Images.All);
        Assert.Equal("b", Row(t, 0));
    }

    [Fact]
    public void InlineImage_ATiffAfterAnother_IsReadByItsOwnDirectory()
    {
        var t = NewTerminal();
        Feed(t, Iip(Tiff(30, 20)) + Iip(Tiff(20, 40)) + Iip(Png(10, 10)));
        Assert.Equal([(30, 20), (20, 40), (10, 10)], t.Images.All.Select(i => (i.PixelWidth, i.PixelHeight)));
    }

    [Fact]
    public void InlineImage_IsNotHeldByTheOrdinaryOscCap()
    {
        // Over MaxOscPayloadChars (1 MiB), which drops an ordinary OSC: an image streams instead.
        var file = new byte[900_000];
        Png(30, 50).CopyTo(file, 0);
        var t = NewTerminal();
        Feed(t, Iip(file));
        var image = Assert.Single(t.Images.All);
        Assert.NotNull(image.Sequence);
    }

    // ---- serializer ----

    private static XTermTerminal RoundTrip(XTermTerminal source)
    {
        var snapshot = TerminalSerializer.Serialize(source);
        var target = NewTerminal(source.Cols, source.Rows, source.Images.CellWidth, source.Images.CellHeight);
        Feed(target, snapshot);
        return target;
    }

    private static List<(int Y, int X, int Tile)> TileMap(XTermTerminal t)
    {
        var map = new List<(int, int, int)>();
        for (var y = 0; y < t.Rows; y++)
            for (var x = 0; x < t.Cols; x++)
                if (Tile(t, y, x) is var tile and not 0)
                    map.Add((y, x, ImageTile.TileIndex(tile)));
        return map;
    }

    [Fact]
    public void Serializer_ReEmitsAVisibleImage_SoTheReattachedScreenMatches()
    {
        var source = NewTerminal();
        Feed(source, "$ img\r\n" + Sixel(30, 50) + "\r\n$ ");

        var target = RoundTrip(source);

        Assert.Single(target.Images.All);
        Assert.Equal(TileMap(source), TileMap(target));
        Assert.Equal((source.Buffer.X, source.Buffer.Y), (target.Buffer.X, target.Buffer.Y));
        for (var y = 0; y < source.Rows; y++) Assert.Equal(Row(source, y), Row(target, y));
    }

    [Fact]
    public void Serializer_TextWrittenOverPartOfAnImage_StaysOverIt()
    {
        var source = NewTerminal();
        Feed(source, Sixel(40, 60) + $"{Esc}[2;2HXY{Esc}[6;1H");

        var target = RoundTrip(source);

        Assert.Equal(TileMap(source), TileMap(target));
        Assert.Equal("XY", Row(target, 1).Trim());
    }

    [Fact]
    public void Serializer_ANonScrollingImage_IsSentInsideMode80()
    {
        var source = NewTerminal();
        Feed(source, $"{Esc}[?80h" + Sixel(20, 40) + $"{Esc}[?80l{Esc}[4;5Hhi");

        var snapshot = TerminalSerializer.Serialize(source);
        Assert.Contains($"{Esc}[?80h{Esc}P0q\"1;1;20;40", snapshot); // P1 = 0 is the default aspect
        var target = RoundTrip(source);
        Assert.Equal(TileMap(source), TileMap(target));
        Assert.True(target.Images.SixelScrolling);
        Assert.Equal((source.Buffer.X, source.Buffer.Y), (target.Buffer.X, target.Buffer.Y));
    }

    [Fact]
    public void Serializer_KeepsTheProgramsMode80()
    {
        var source = NewTerminal();
        Feed(source, $"{Esc}[?80h");
        Assert.Contains($"{Esc}[?80h", TerminalSerializer.Serialize(source));
    }

    [Fact]
    public void Serializer_AnImageWhoseTopScrolledOff_IsNotReEmitted()
    {
        var source = NewTerminal(rows: 4);
        Feed(source, Sixel(10, 40) + "\r\n\r\n\r\n\r\n"); // top row now in scrollback
        Assert.DoesNotContain($"{Esc}P", TerminalSerializer.Serialize(source));
    }

    [Fact]
    public void Serializer_ACellSizeThatPutsTheImageOnOtherCells_SkipsIt()
    {
        var source = NewTerminal();
        Feed(source, Sixel(40, 60));
        source.Images.SetCellSize(16, 32);
        Assert.DoesNotContain($"{Esc}P", TerminalSerializer.Serialize(source));
    }

    /// <summary>xterm rounds a cell's width to the whole row: the page that loads again measured a hair more or less.</summary>
    [Theory]
    [InlineData(8.4000001)]
    [InlineData(8.3928571)]
    public void Serializer_ACellSizeAHairDifferent_KeepsTheImage(double width)
    {
        var source = NewTerminal(cw: 8.4, ch: 16);
        Feed(source, Sixel(40, 60));
        source.Images.SetCellSize(width, 16);

        var target = RoundTrip(source);

        Assert.NotEmpty(TileMap(source));
        Assert.Equal(TileMap(source), TileMap(target));
    }

    [Fact]
    public void Serializer_ReEmitsAnInlineImage()
    {
        var source = NewTerminal();
        Feed(source, Iip(Png(30, 50)) + "\r\n");
        var target = RoundTrip(source);
        Assert.Equal(TileMap(source), TileMap(target));
    }

    // ---- daemon and GUI plumbing ----

    private static JsonRpcRequest Request(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new JsonRpcRequest(1, "process.resize", doc.RootElement.Clone());
    }

    [Theory]
    [InlineData("""{ "cellWidth": 8.4296875, "cellHeight": 17 }""", true)]
    [InlineData("""{ "cellWidth": 0, "cellHeight": 17 }""", false)]
    [InlineData("""{ "cellWidth": 9000, "cellHeight": 17 }""", false)]
    [InlineData("""{ "cellWidth": "8", "cellHeight": 17 }""", false)]
    [InlineData("""{ "cellWidth": 8 }""", false)]
    [InlineData("""{ }""", false)]
    public void CellPixelSize_IsAnOptionalHint_ValidatedOrIgnored(string json, bool accepted)
    {
        var cell = CellPixelSize.FromRequest(Request(json));
        Assert.Equal(accepted, cell is not null);
        if (accepted) Assert.Equal(8.4296875, cell!.Value.Width); // unrounded: the addon divides by exactly this
    }

    [Fact]
    public void CellPixelSize_GivesThePtyItsPixelSize()
    {
        var cell = new CellPixelSize(8.5, 17);
        Assert.Equal(((ushort)680, (ushort)408), cell.PixelsFor(80, 24));
    }

    [Fact]
    public void PtyScreen_SnapshotCarriesTheImage_OnceTheCellSizeIsKnown()
    {
        var screen = new PtyScreen("test", 20, 6);
        screen.SetCellSize(new CellPixelSize(10, 20));
        screen.Feed(Encoding.ASCII.GetBytes(Sixel(30, 50) + "after"));
        var snapshot = Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
        Assert.Contains("q\"1;1;30;50", snapshot);
    }

    [Fact]
    public void Gui_RelaysTheCellSize_OnlyWhenBothAreNumbers()
    {
        var with = new Dictionary<string, object?>();
        using (var doc = JsonDocument.Parse("""{ "cellWidth": 9.25, "cellHeight": 18.5 }"""))
            ProcessHandler.AddCellSize(doc.RootElement, with);
        Assert.Equal(9.25, with["cellWidth"]);
        Assert.Equal(18.5, with["cellHeight"]);

        var without = new Dictionary<string, object?>();
        using (var doc = JsonDocument.Parse("""{ "cellWidth": 9.25 }"""))
            ProcessHandler.AddCellSize(doc.RootElement, without);
        Assert.Empty(without);
    }
}
