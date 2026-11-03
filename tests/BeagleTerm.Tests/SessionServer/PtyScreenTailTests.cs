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
