using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ScreenTail;

/// <summary>
/// The tail is what a finished operation leaves for someone who was not watching: plain text from the
/// end of the terminal, not the bytes (and escape sequences) that went past.
/// </summary>
public class PtyScreenTailTests
{
    private static PtyScreen ScreenWith(string output, int cols = 40, int rows = 5)
    {
        var screen = new PtyScreen("tail-test", cols, rows);
        screen.Feed(Encoding.UTF8.GetBytes(output));
        return screen;
    }

    private static PreviewRun[] Row(string output, int row = 0)
    {
        var viewport = ScreenWith(output, cols: 20, rows: 3).TryViewport()!;
        return viewport.Runs[row];
    }

    [Fact]
    public void Runs_CarryPaletteTrueColourAndAttributes_AndMergeEqualNeighbours()
    {
        var runs = Row("\u001b[31mred\u001b[0m \u001b[1;38;2;1;2;3mtc\u001b[0m");

        Assert.Equal(
            new[]
            {
                new PreviewRun("red", 1, null, 0),
                new PreviewRun(" ", null, null, 0),
                new PreviewRun("tc", "#010203", null, 1),
            },
            runs);
    }

    [Fact]
    public void Runs_KeepABlankBackgroundBar_ButTrimPlainTrailingSpace()
    {
        // A status bar is spaces on a coloured background; trimming by text would erase it.
        var bar = Row("\u001b[44m     \u001b[0m");
        Assert.Equal(new[] { new PreviewRun("     ", null, 4, 0) }, bar);

        Assert.Empty(Row("plain   ", row: 1));
    }

    [Fact]
    public void Runs_TextMatchesTheViewportLines()
    {
        var viewport = ScreenWith("\u001b[32mgo\u001b[0m\r\nnext", cols: 20, rows: 3).TryViewport()!;
        for (var i = 0; i < viewport.Rows; i++)
            Assert.Equal(viewport.Lines[i], string.Concat(viewport.Runs[i].Select(r => r.Text)).TrimEnd());
    }

    [Fact]
    public void Runs_ResolveAPaletteEntryTheProgramRedefined_ToTrueColour()
    {
        var runs = Row("\u001b]4;1;rgb:ff/80/00\u0007\u001b[31mx\u001b[0m\u001b]11;#102030\u0007");
        Assert.Equal(new PreviewRun("x", "#ff8000", null, 0), Assert.Single(runs));
        Assert.Equal("#102030", ScreenWith("\u001b]11;#102030\u0007").TryViewport()!.Background);
    }

    [Fact]
    public void Tail_IsPlainText_WithEscapeSequencesApplied()
    {
        var screen = ScreenWith("\u001b[31mfailed\u001b[0m\r\nexit 1\r\n");

        Assert.Equal("failed\nexit 1", screen.TryTailText(10, 1000));
    }

    [Fact]
    public void Tail_KeepsOnlyTheLastLines_IncludingScrollback()
    {
        var screen = ScreenWith(string.Join("\r\n", Enumerable.Range(1, 30).Select(i => $"line {i}")) + "\r\n");

        var tail = screen.TryTailText(3, 1000);

        Assert.Equal("line 28\nline 29\nline 30", tail);
    }

    [Fact]
    public void Tail_IsCutFromTheFront_WhenOverTheCharacterBudget()
    {
        var screen = ScreenWith("aaaaaaaaaa\r\nbbbbbbbbbb\r\n");

        var tail = screen.TryTailText(10, 12);

        Assert.Equal(12, tail!.Length);
        Assert.EndsWith("bbbbbbbbbb", tail);
    }

    [Fact]
    public void Tail_JoinsWrappedRows_WhenAsked_AndOnlyThose()
    {
        // 20 columns: the address breaks inside a word, "two words" at a space on the edge, and "next" is a line of its own.
        var screen = ScreenWith("https://example.com/a/long/path\r\nnineteen characters two\r\nnext\r\n", cols: 20, rows: 8);

        Assert.Equal("https://example.com/\na/long/path\nnineteen characters\ntwo\nnext", screen.TryTailText(10, 1000));
        Assert.Equal("https://example.com/a/long/path\nnineteen characters two\nnext", screen.TryTailText(10, 1000, joinWrapped: true));
    }

    [Fact]
    public void Viewport_IsTheVisibleRowsAtTheScreensOwnGeometry()
    {
        var screen = ScreenWith("one\r\ntwo", cols: 30, rows: 6);

        var (cols, rows, lines) = screen.TryViewportText()!.Value;

        Assert.Equal(30, cols);
        Assert.Equal(6, rows);
        // Every row is present, blank ones included: that is what keeps a miniature the panel's shape.
        Assert.Equal(["one", "two", "", "", "", ""], lines);
    }

    [Fact]
    public void Viewport_ExcludesScrollback_AndFollowsTheBottomOfTheOutput()
    {
        var screen = ScreenWith(string.Join("\r\n", Enumerable.Range(1, 20).Select(i => $"line {i}")), rows: 4);

        var (_, rows, lines) = screen.TryViewportText()!.Value;

        Assert.Equal(4, rows);
        Assert.Equal(["line 17", "line 18", "line 19", "line 20"], lines);
    }

    [Fact]
    public void Tail_OfAnEmptyScreen_IsEmpty()
    {
        Assert.Equal(string.Empty, new PtyScreen("tail-test", 40, 5).TryTailText(10, 1000));
    }
}
