using BeagleTerm.SessionServer.StatusItems;
using Xunit;

namespace BeagleTerm.Tests.StatusItems;

/// <summary>The text rules of a status-bar item: one short line, escapes gone, bounded.</summary>
public class StatusItemTextTests
{
    [Theory]
    [InlineData("usage", true)]
    [InlineData("ai.usage:today-1_x", true)]
    [InlineData("", false)]
    [InlineData("-lead", false)]
    [InlineData("has space", false)]
    [InlineData("slash/no", false)]
    public void AKey_IsShortAndPlain(string key, bool valid) => Assert.Equal(valid, StatusItemText.IsValidKey(key));

    [Fact]
    public void AKey_IsAtMost64()
    {
        Assert.True(StatusItemText.IsValidKey(new string('k', 64)));
        Assert.False(StatusItemText.IsValidKey(new string('k', 65)));
    }

    [Fact]
    public void OneLine_StripsEscapes_TakesTheFirstLine_AndCollapsesWhitespace()
    {
        Assert.Equal("$3.20 today", StatusItemText.OneLine("\u001b[32m$3.20\u001b[0m   today\nsecond line"));
        Assert.Equal("title gone", StatusItemText.OneLine("\u001b]0;window title\u0007title gone"));
        Assert.Equal("next", StatusItemText.OneLine("\n  \n\tnext"));
        Assert.Equal("", StatusItemText.OneLine("\u001b[2J\n \n"));
    }

    [Fact]
    public void OneLine_CutsWithAnEllipsis_AndNeverSplitsASurrogatePair()
    {
        var text = StatusItemText.OneLine(new string('x', 200));
        Assert.Equal(StatusItemText.MaxTextChars, text.Length);
        Assert.EndsWith("…", text);

        var emoji = new string('a', StatusItemText.MaxTextChars - 2) + "😀😀";
        var cut = StatusItemText.OneLine(emoji);
        Assert.False(char.IsHighSurrogate(cut[^2]), "a lone high surrogate before the ellipsis");
    }

    [Fact]
    public void LastLine_IsTheLastNonEmptyLine_AsAProgressBarLeftIt()
    {
        Assert.Equal("second", StatusItemText.LastLine("first\r\nsecond\r\n\r\n"));
        Assert.Equal("100% done", StatusItemText.LastLine("10%\r50%\r100% done\n"));
        Assert.Equal("ok", StatusItemText.LastLine("\u001b[1mok\u001b[0m\n\u001b[K\n"));
        Assert.Equal("", StatusItemText.LastLine(""));
    }

    [Fact]
    public void Tail_KeepsTheLastLines_AndTitleKeepsNewlinesButNotControls()
    {
        Assert.Equal("c\nd", StatusItemText.Tail("a\nb\nc\nd\n", lines: 2));
        Assert.Equal("one\ntwo", StatusItemText.Title("one\r\n\u0007two"));
        Assert.True(StatusItemText.Title(new string('t', 2000)).Length <= StatusItemText.MaxTitleChars);
    }
}
