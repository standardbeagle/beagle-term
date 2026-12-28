using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ScreenErase;

/// <summary>
/// A row that continued a long line continues nothing once it is erased, or once a line feed goes to it: what is written there
/// next is a line of its own (xterm.js, lineFeed and eraseInDisplay). The mark stayed, so when the terminal became narrower the
/// line above was taken at its full old width, and the cursor came to stand in the middle of the row.
/// </summary>
public class PtyScreenStaleWrapTests
{
    private const string Esc = "\u001b";
    private static readonly string Long = new('x', 25);

    private static string Narrowed(string output)
    {
        var screen = new PtyScreen("wrap-test", 20, 6);
        screen.Feed(Encoding.UTF8.GetBytes(output));
        screen.Resize(12, 6);
        return Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
    }

    /// <summary>
    /// What Clear-Host prints, and each other way back to a row that was a continuation. Where the first row keeps its 20
    /// characters it becomes two rows of its own, and the cursor's row is the third.
    /// </summary>
    [Theory]
    [InlineData(Esc + "[H" + Esc + "[2J" + Esc + "[3J", 2)]
    [InlineData(Esc + "[H" + Esc + "[J", 2)]
    [InlineData(Esc + "[2K" + Esc + "[A" + Esc + "[2K\r", 2)]
    [InlineData(Esc + "[H", 3)]
    public void ALineFeed_AfterALongLine_LeavesTheCursorAtTheStartOfTheRow(string back, int row)
    {
        var snapshot = Narrowed($"{Long}{back}one\r\n");
        Assert.Contains($"{Esc}[{row};1H", snapshot);
    }

    /// <summary>The cursor goes to the erased row by itself, without a line feed.</summary>
    [Theory]
    [InlineData("[2J", 2)]
    [InlineData("[1;1H" + Esc + "[J", 2)]
    [InlineData("[6;1H" + Esc + "[1J", 2)]
    [InlineData("[2;3H" + Esc + "[1J", 2)] // the erase ends in the row itself
    [InlineData("[1;20H" + Esc + "[1J", 2)] // the erase takes all that the row continued
    [InlineData("[2;1H" + Esc + "[K", 3)]
    [InlineData("[2;1H" + Esc + "[2K", 3)]
    public void AnErasedRow_IsNoContinuation(string erase, int row)
    {
        var snapshot = Narrowed($"{Long}{Esc}{erase}{Esc}[1;1Hone{Esc}[2;1Htwo{Esc}[2;1H");
        Assert.Contains($"{Esc}[{row};1H", snapshot);
    }

    /// <summary>A long line is still one line: made narrower, it is split anew.</summary>
    [Fact]
    public void ALongLine_StillWraps()
    {
        var snapshot = Narrowed(Long);
        Assert.Contains(Long, snapshot);
        Assert.Contains($"{Esc}[3;2H", snapshot);
    }
}
