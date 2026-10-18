using System.Text;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Inserting characters shifts the rest of the line right. The vendored emulator copied the cells
/// front to back over an overlapping range, so every cell after the cursor became a copy of the
/// one under it — "abcdef" with one character inserted at column 0 read "Xaaaaaaaaa". Readline
/// inserts with ICH (<c>CSI @</c>) when you type in the middle of a line, so a reattach mid-edit
/// painted a line of repeated characters.
/// </summary>
public class TerminalInsertTests
{
    private static string Row0(string input, int cols = 10)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 0 });
        t.Resize(cols, 2);
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(input));
        return t.Buffer.Lines[t.Buffer.YBase]!.TranslateToString(trimRight: true);
    }

    [Fact]
    public void InsertMode_ShiftsTheLineRight_KeepingItsContent() =>
        Assert.Equal("XYabcdef", Row0("abcdef\r\x1b[4hXY"));

    [Fact]
    public void InsertChars_ShiftsTheLineRight_KeepingItsContent() =>
        Assert.Equal("ab  cdef", Row0("abcdef\x1b[1;3H\x1b[2@"));

    [Fact]
    public void InsertChars_PushesTheTailOffTheRightEdge() =>
        Assert.Equal("0123 45678", Row0("0123456789\x1b[1;5H\x1b[@"));

    [Fact]
    public void DeleteChars_StillShiftsLeft() =>
        Assert.Equal("abef", Row0("abcdef\x1b[1;3H\x1b[2P"));
}
