using System.Text;
using BeagleTerm.SessionServer;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A height change keeps the cursor's row on the screen, as xterm.js does (<c>Buffer.resize</c>): made lower, the rows below
/// the cursor go first, then the top rows go to the scrollback, and a full scrollback gives up its oldest lines. Made taller,
/// lines come back from the scrollback. The server's screen lost its newest lines instead, and kept the cursor on another row.
/// </summary>
public class TerminalHeightChangeTests
{
    private const string Esc = "\u001b";
    private const int Scrollback = 50;

    private static XTermTerminal NewTerminal(int rows, string output)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = Scrollback });
        t.Resize(20, rows);
        t.Write(output);
        return t;
    }

    private static string Lines(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(i => $"line{i}\r\n")) + "prompt> ";

    /// <summary>The screen, the lines above it and the cursor.</summary>
    private static string Picture(XTermTerminal t, int scrollback = Scrollback) =>
        TerminalSerializer.Serialize(t, new TerminalSerializeOptions { ScrollbackLines = scrollback });

    private static string Row(XTermTerminal t, int row) =>
        t.Buffer.Lines[t.Buffer.YBase + row]!.TranslateToString(trimRight: true);

    private sealed class ScreenOwners : IScreenOwnerSource
    {
        public ScreenOwner Foreground = new(1, 1);
        public ScreenOwner? Current() => Foreground;
        public bool IsAlive(ScreenOwner owner) => true;
    }

    [Theory]
    [InlineData(20, 6, 0)]
    [InlineData(16, 5, 0)]
    [InlineData(20, 6, 1)]
    [InlineData(16, 5, 2)]
    public void Resize_RestoresFullScreenScrolling(int cols, int rows, int depth)
    {
        var t = NewTerminal(5, "");
        var owners = new ScreenOwners();
        t.ScreenOwners = owners;
        if (depth > 0)
            t.Write($"{Esc}[?1049h");
        t.Write($"first\r\nsecond{Esc}[2;4r");
        Assert.Contains($"{Esc}[2;4r", Picture(t));
        if (depth == 2)
        {
            owners.Foreground = new(2, 2);
            t.Write($"{Esc}[?1049h");
        }
        Assert.Equal(depth, t.AltScreenDepth);

        t.Resize(cols, rows);
        if (depth == 2)
            t.Write($"{Esc}[?1049l");

        t.Write($"{Esc}[{rows};1Hbottom\r\nnext");
        Assert.Equal("second", Row(t, 0));
        Assert.Equal("bottom", Row(t, rows - 2));
        Assert.Equal("next", Row(t, rows - 1));
        Assert.DoesNotContain($"{Esc}[2;4r", Picture(t));
    }

    [Fact]
    public void SameSize_KeepsTheScrollRegion()
    {
        var t = NewTerminal(5, $"{Esc}[2;4r");
        t.Resize(20, 5);
        Assert.Contains($"{Esc}[2;4r", Picture(t));
    }

    /// <summary>
    /// Output that only goes on downwards looks the same whether the terminal was that low from the start or became it later.
    /// The counts: nothing to scroll, rows left below the cursor, a full screen, a scrollback partly full, just full, long full.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(15)]
    [InlineData(23)]
    [InlineData(40)]
    [InlineData(59)]
    [InlineData(65)]
    [InlineData(73)]
    [InlineData(300)]
    public void MadeLower_ItIsWhatALowTerminalShows(int lines)
    {
        var t = NewTerminal(24, Lines(lines));
        t.Resize(20, 10);

        var low = NewTerminal(10, Lines(lines));
        Assert.Equal(Picture(low), Picture(t));
        Assert.Equal("prompt>", Row(t, t.Buffer.Y));

        // What the program prints next goes on at the prompt.
        t.Write("dir\r\nnext");
        low.Write("dir\r\nnext");
        Assert.Equal(Picture(low), Picture(t));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(15)]
    [InlineData(40)]
    [InlineData(300)]
    public void MadeTaller_LinesComeBackFromTheScrollback(int lines)
    {
        var t = NewTerminal(10, Lines(lines));
        t.Resize(20, 24);

        var tall = NewTerminal(24, Lines(lines));
        Assert.Equal(Picture(tall, scrollback: 0), Picture(t, scrollback: 0));

        t.Write("dir\r\nnext");
        tall.Write("dir\r\nnext");
        Assert.Equal(Picture(tall, scrollback: 0), Picture(t, scrollback: 0));
    }

    [Fact]
    public void LowerAndTallerAgain_WithAFullScrollback_ShowsTheSameScreen()
    {
        var t = NewTerminal(24, Lines(300));
        var before = Picture(t, scrollback: 0);
        for (var i = 0; i < 3; i++)
        {
            t.Resize(20, 10);
            t.Resize(20, 24);
        }
        Assert.Equal(before, Picture(t, scrollback: 0));
    }

    /// <summary>More lines than the scrollback can give back: the rest of the screen stays empty below the cursor.</summary>
    [Fact]
    public void MadeTallerThanAllLines_TheRestIsBlank()
    {
        var t = NewTerminal(4, Lines(6));
        t.Resize(20, 12);
        Assert.Equal(0, t.Buffer.YBase);
        Assert.Equal(6, t.Buffer.Y);
        Assert.Equal("line1", Row(t, 0));
        Assert.Equal("", Row(t, 11));
    }

    /// <summary>Rows below the cursor mean that the program is not at the end of its output: nothing is pulled down.</summary>
    [Fact]
    public void MadeTaller_WithRowsBelowTheCursor_AddsBlankRows()
    {
        var t = NewTerminal(10, Lines(40) + $"{Esc}[4;1H");
        var top = Row(t, 0);
        t.Resize(20, 14);
        Assert.Equal(top, Row(t, 0));
        Assert.Equal(3, t.Buffer.Y);
        Assert.Equal("", Row(t, 13));
    }

    /// <summary>The place a program saved (DECSC) stays on the line it was saved on.</summary>
    [Fact]
    public void TheSavedCursor_StaysOnItsLine()
    {
        var t = NewTerminal(24, Lines(300) + $"{Esc}7");
        t.Resize(20, 10);
        t.Write($"{Esc}[H{Esc}8X");
        Assert.Equal("prompt> X", Row(t, 9));

        t.Resize(20, 24);
        t.Write($"{Esc}[H{Esc}8Y");
        Assert.Equal("prompt> Y", Row(t, 23));
    }

    /// <summary>Its line may leave the screen for a while, above it or below it, and is found again with it.</summary>
    [Theory]
    [InlineData(3, 24, "")]
    [InlineData(21, 4, "")]
    [InlineData(21, 4, "[?1049h")]
    public void TheSavedCursor_IsFoundAgain_WhenItsLineComesBack(int saved, int cursor, string screen)
    {
        var enter = screen.Length > 0 ? Esc + screen : "";
        var t = NewTerminal(24, Lines(40) + $"{enter}{Esc}[{saved};1H{Esc}7{Esc}[{cursor};1H");
        t.Resize(20, 10);
        t.Resize(20, 24);
        t.Write($"{Esc}8");
        Assert.Equal(saved - 1, t.Buffer.Y);
    }

    [Fact]
    public void WithoutASavedCursor_RestoreGoesHome()
    {
        var t = NewTerminal(10, Lines(300));
        t.Resize(20, 24);
        t.Write($"{Esc}8");
        Assert.Equal((0, 0), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void AFullScreenProgramsCursorRow_StaysOnTheScreen()
    {
        var t = NewTerminal(24, Lines(300) + $"{Esc}[?1049h{Esc}[Htop{Esc}[24;1Hstatus");
        t.Resize(20, 10);
        Assert.Equal("status", Row(t, 9));
        Assert.Equal(9, t.Buffer.Y);
        Assert.Equal(10, t.Buffer.Lines.Length);

        t.Write($"{Esc}[?1049l");
        Assert.Equal(Picture(NewTerminal(10, Lines(300))), Picture(t));
    }

    /// <summary>What a window is painted from on the next attach, and whether it is said that lines are missing.</summary>
    [Fact]
    public void TheServersScreen_KeepsTheNewestLines_AndSaysWhenOldestAreGone()
    {
        var screen = new PtyScreen("height-test", 20, 24);
        screen.Feed(Encoding.UTF8.GetBytes(Lines(PtyScreen.ScrollbackLines + 23)));
        Assert.False(screen.LinesTrimmed);

        screen.Resize(20, 10);

        var snapshot = Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
        Assert.Contains($"line{PtyScreen.ScrollbackLines + 23}\r\nprompt>", snapshot);
        Assert.Equal("prompt>", screen.TryCursorLine());
        Assert.True(screen.LinesTrimmed);
    }

    [Fact]
    public void MadeLower_WithRoomInTheScrollback_NoLineIsMissing()
    {
        var screen = new PtyScreen("height-test", 20, 24);
        screen.Feed(Encoding.UTF8.GetBytes(Lines(40)));
        screen.Resize(20, 10);
        Assert.False(screen.LinesTrimmed);
        Assert.StartsWith("line1\n", screen.TryTailText(100, 10_000));
    }
}
