using System.Text;
using BeagleTerm.SessionServer.Shutdown;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Shutdown;

/// <summary><see cref="PastText"/>: old lines are shown again as text and colours, and make a terminal do nothing.</summary>
public sealed class PastTextTests
{
    private const string Esc = "\u001b";

    [Theory]
    [InlineData("a\u001b[31mb\u001b[0m", "a\u001b[31mb\u001b[0m")]
    [InlineData("a\r\nb\nc", "a\r\nb\r\nc")]
    [InlineData("a\u001b[6nb", "ab")]                                  // asks for the cursor's place
    [InlineData("a\u001b[cb\u001b[>0qc", "abc")]                       // asks what terminal this is
    [InlineData("a\u001b]0;title\u0007b", "ab")]
    [InlineData("a\u001b]52;c;aGk=\u001b\\b", "ab")]                   // the clipboard
    [InlineData("a\u001b]8;;https://example.com\u001b\\b", "ab")]      // a link
    [InlineData("a\u001bP$qm\u001b\\b", "ab")]
    [InlineData("a\u001b[2Jb\u001b[?1049hc\u001b[Hd", "abcd")]
    [InlineData("a\u009b6nb", "a6nb")]                                 // the one-character form of ESC [
    [InlineData("a\u001b[>4;1mb", "ab")]                               // ends in m, and is no colour
    [InlineData("a\u0007\u0005\tb", "ab")]
    [InlineData("a\u001b[31", "a")]
    [InlineData("a\u001b", "a")]
    public void OnlyTextAndColours_AreLeft(string shown, string kept) => Assert.Equal(kept, PastText.Clean(shown));

    [Fact]
    public void TheLastLines_AreKept_WholeAndWithinTheBounds()
    {
        var lines = PastText.Clean(string.Concat(Enumerable.Range(0, 2000).Select(i => $"line {i}\n"))).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(PastText.MaxLines, lines.Length);
        Assert.Equal("line 1500", lines[0]);

        var wide = PastText.Clean(string.Concat(Enumerable.Repeat(new string('\u00e9', 5000) + "\n", 100)));
        Assert.InRange(Encoding.UTF8.GetByteCount(wide), 1, PastText.MaxBytes);
        Assert.All(wide.Split("\r\n", StringSplitOptions.RemoveEmptyEntries), l => Assert.Equal(5000, l.Length));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("\U0001F43E")]
    [InlineData("\u001b[31my\u001b[0m")]
    public void ALastLineThatIsTooLong_IsCut_NotLost(string piece)
    {
        var kept = PastText.Clean("above\n" + string.Concat(Enumerable.Repeat(piece, PastText.MaxBytes)) + "THE END\n\n");
        Assert.InRange(Encoding.UTF8.GetByteCount(kept), PastText.MaxBytes / 2, PastText.MaxBytes);
        Assert.EndsWith("THE END\r\n\r\n", kept, StringComparison.Ordinal);
        Assert.Equal(kept, PastText.Clean(kept));
        // Neither half a character nor half a colour.
        Assert.False(char.IsLowSurrogate(kept[0]));
        Assert.Empty(System.Text.RegularExpressions.Regex.Replace(kept, "\u001b\\[[0-9]*m|\U0001F43E|[xy]|THE END|\r\n", ""));
    }

    [Fact]
    public void AScreensLines_AreReadWithoutLinks_AlsoUnderAFullScreenProgram()
    {
        var t = Terminal(20, 4);
        Feed(t, $"one\r\n{Esc}]8;;https://example.com{Esc}\\two{Esc}]8;;{Esc}\\\r\n{Esc}[31mthree{Esc}[0m\r\n");
        Feed(t, $"{Esc}[?1049h{Esc}[Hfull screen");
        var rows = TerminalSerializer.SerializePastRows(t, 500);

        Assert.Equal(rows, PastText.Clean(rows));
        Assert.DoesNotContain("full screen", rows, StringComparison.Ordinal);
        Assert.Equal(["one", "two", "three"], Text(rows));
        Assert.Equal(["three"], Text(TerminalSerializer.SerializePastRows(t, 1)));
    }

    /// <summary>What the user cleared is not among the lines: <c>clear</c> also erases the scrollback (<c>CSI 3 J</c>), which leaves the screen alone.</summary>
    [Fact]
    public void WhatWasCleared_IsNotRead_AndTheScreenGoesOn()
    {
        var t = Terminal(20, 4);
        Feed(t, string.Concat(Enumerable.Range(1, 30).Select(i => $"old {i}\r\n")));
        Feed(t, $"{Esc}[H{Esc}[2J{Esc}[3J$ new");
        Assert.Equal(["$ new"], Text(TerminalSerializer.SerializePastRows(t, 500)));

        Feed(t, string.Concat(Enumerable.Range(1, 6).Select(i => $"\r\nmore {i}")));
        Assert.Equal(["$ new", .. Enumerable.Range(1, 6).Select(i => $"more {i}")], Text(TerminalSerializer.SerializePastRows(t, 500)));
        Feed(t, $"{Esc}[3J");
        Assert.Equal(["more 3", "more 4", "more 5", "more 6"], Text(TerminalSerializer.SerializePastRows(t, 500)));
    }

    /// <summary>
    /// What clears the screen first thing (ConPTY's first paint does, see <see cref="PastText.AsSeed"/>) takes nothing of the
    /// old lines away. SIMULATED: the bytes are written here, no Windows console sent them.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(40)]
    public void ANewScreensFirstPaint_LeavesTheOldLinesInTheScrollback(int count)
    {
        var t = Terminal(40, 10);
        var past = string.Join("\r\n", Enumerable.Range(1, count).Select(i => $"old {i}"));
        Feed(t, Encoding.UTF8.GetString(PastText.AsSeed(past, "Reopened after a restart", 10)));
        Feed(t, $"{Esc}[?25l{Esc}[2J{Esc}[m{Esc}[H$ ");

        var rows = Text(TerminalSerializer.SerializePastRows(t, 500)).Where(l => l.Length > 0).ToList();
        Assert.Equal([.. Enumerable.Range(1, count).Select(i => $"old {i}"), "Reopened after a restart", "$"], rows);
    }

    private static XTermTerminal Terminal(int cols, int rows)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 500 });
        t.Resize(cols, rows);
        return t;
    }

    private static void Feed(XTermTerminal t, string s) => new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(s));

    private static List<string> Text(string rows) =>
        [.. System.Text.RegularExpressions.Regex.Replace(rows, "\u001b\\[[0-9;:]*m", "").Split("\r\n").Select(l => l.TrimEnd())];
}
