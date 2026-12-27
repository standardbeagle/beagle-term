using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ScreenErase;

/// <summary>
/// ED 3 (<c>CSI 3 J</c>) drops the lines above the screen and leaves the screen and the cursor, as xterm.js does in the window
/// (eraseInDisplay). It did the opposite here, so the server's screen and the window differed after it. The expected rows are
/// what @xterm/headless 6.0.0 has after the same bytes.
/// </summary>
public class PtyScreenEraseScrollbackTests
{
    private const string Esc = "\u001b";
    private const int Rows = 5;

    /// <summary>More lines than the scrollback holds, so that the list of lines is full and has wrapped around.</summary>
    private static readonly int Printed = PtyScreen.ScrollbackLines + Rows + 100;

    private static PtyScreen FullScreen()
    {
        var screen = new PtyScreen("erase-scrollback-test", 20, Rows);
        Feed(screen, string.Join("\r\n", Enumerable.Range(1, Printed).Select(i => $"line {i}")));
        Assert.Equal(PtyScreen.ScrollbackLines + Rows, All(screen).Length);
        return screen;
    }

    private static void Feed(PtyScreen screen, string output) => screen.Feed(Encoding.UTF8.GetBytes(output));

    /// <summary>The scrollback and the screen.</summary>
    private static string[] All(PtyScreen screen) => screen.TryTailText(int.MaxValue, int.MaxValue)!.Split('\n');

    private static string[] Shown(PtyScreen screen) => screen.TryViewportText()!.Value.Lines;

    private static string[] LastLines(int count) =>
        [.. Enumerable.Range(Printed - count + 1, count).Select(i => $"line {i}")];

    [Fact]
    public void AFullScrollback_IsDropped_AndTheScreenAndTheCursorStay()
    {
        var screen = FullScreen();
        Feed(screen, $"{Esc}[2;4H{Esc}[3J");

        Assert.Equal(LastLines(Rows), Shown(screen));
        Assert.Equal(LastLines(Rows), All(screen));

        Feed(screen, "#"); // goes to where the cursor was: row 2, column 4
        var expected = LastLines(Rows);
        expected[1] = expected[1].Remove(3, 1).Insert(3, "#");
        Assert.Equal(expected, Shown(screen));
    }

    [Fact]
    public void WhatIsPrintedAfterwards_FillsTheScrollbackAnew()
    {
        var screen = FullScreen();
        Feed(screen, $"{Esc}[3J\r\nnew 1\r\nnew 2");
        Assert.Equal([.. LastLines(Rows), "new 1", "new 2"], All(screen));
        Assert.Equal([.. LastLines(Rows - 2), "new 1", "new 2"], Shown(screen));

        Feed(screen, string.Concat(Enumerable.Range(3, Printed).Select(i => $"\r\nnew {i}")));
        var all = All(screen);
        Assert.Equal(PtyScreen.ScrollbackLines + Rows, all.Length);
        Assert.Equal($"new {Printed + 2}", all[^1]);
        Assert.Equal($"new {Printed + 3 - all.Length}", all[0]);
    }

    /// <summary>The alternate screen has no scrollback: nothing is erased there, and the shell's lines are still there afterwards.</summary>
    [Fact]
    public void OnTheAlternateScreen_NothingIsErased()
    {
        var screen = FullScreen();
        var before = All(screen);
        Feed(screen, $"{Esc}[?1049h{Esc}[Hfull screen{Esc}[3J");
        Assert.True(screen.IsAlternateScreen);
        Assert.Equal("full screen", Shown(screen)[0]);

        Feed(screen, $"{Esc}[?1049l");
        Assert.Equal(before, All(screen));
        Assert.Equal(LastLines(Rows), Shown(screen));
    }
}
