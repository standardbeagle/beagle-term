using System.Text;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// OSC 133;A (a shell announcing a prompt) is kept on its line and re-emitted by a snapshot, so a
/// reattach hands the client the same prompt marks it would have seen live.
/// </summary>
public class TerminalPromptMarkTests
{
    private const string Esc = "\u001b";
    private const string Bel = "\u0007";

    private static XTermTerminal Feed(string input)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        t.Resize(20, 4);
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(input));
        return t;
    }

    [Fact]
    public void PromptStart_IsRecordedOnTheLineItArrivedOn_AndOnlyThere()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ ls\r\nfile\r\n");
        var lines = t.Buffer.Lines;
        Assert.True(lines[t.Buffer.YBase + 0]!.IsPromptStart);
        Assert.False(lines[t.Buffer.YBase + 1]!.IsPromptStart);
    }

    [Fact]
    public void OtherShellIntegrationLetters_AreIgnored()
    {
        var t = Feed($"{Esc}]133;D;0{Bel}{Esc}]133;B{Bel}text");
        Assert.False(t.Buffer.Lines[t.Buffer.YBase]!.IsPromptStart);
    }

    [Fact]
    public void Snapshot_ReproducesThePromptMarkAheadOfItsLine()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ one\r\nout\r\n{Esc}]133;A{Bel}$ two");
        var snapshot = TerminalSerializer.Serialize(t);
        Assert.Equal(2, snapshot.Split($"{Esc}]133;A{Bel}").Length - 1);
        Assert.Contains($"{Esc}]133;A{Bel}$ one", snapshot);

        // Round trip: a fresh terminal fed the snapshot has the marks on the same rows.
        var copy = Feed(snapshot);
        Assert.True(copy.Buffer.Lines[copy.Buffer.YBase + 0]!.IsPromptStart);
        Assert.False(copy.Buffer.Lines[copy.Buffer.YBase + 1]!.IsPromptStart);
        Assert.True(copy.Buffer.Lines[copy.Buffer.YBase + 2]!.IsPromptStart);
    }

    [Fact]
    public void ExitStatus_LandsOnThePromptLineOfTheCommandThatFinished()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ false\r\n{Esc}]133;D;1{Bel}{Esc}]133;A{Bel}$ ");
        var lines = t.Buffer.Lines;
        Assert.Equal(1, lines[t.Buffer.YBase + 0]!.ExitStatus);
        Assert.Null(lines[t.Buffer.YBase + 1]!.ExitStatus);
    }

    [Fact]
    public void ExitStatus_IgnoresJunkAndAStatusWithNoPrompt()
    {
        var t = Feed($"{Esc}]133;D;0{Bel}{Esc}]133;A{Bel}$ x\r\n{Esc}]133;D;abc{Bel}");
        Assert.Null(t.Buffer.Lines[t.Buffer.YBase + 0]!.ExitStatus);
    }

    [Fact]
    public void Snapshot_ReproducesTheExitStatusOnItsPromptLine()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ ok\r\n{Esc}]133;D;0{Bel}{Esc}]133;A{Bel}$ bad\r\n{Esc}]133;D;2{Bel}");
        var copy = Feed(TerminalSerializer.Serialize(t));
        Assert.Equal(0, copy.Buffer.Lines[copy.Buffer.YBase + 0]!.ExitStatus);
        Assert.Equal(2, copy.Buffer.Lines[copy.Buffer.YBase + 1]!.ExitStatus);
    }

    private static (int prompts, int statuses) CountMarks(XTermTerminal t)
    {
        int prompts = 0, statuses = 0;
        for (var i = 0; i < t.Buffer.Lines.Length; i++)
        {
            var l = t.Buffer.Lines[i];
            if (l is null) continue;
            if (l.IsPromptStart) prompts++;
            if (l.ExitStatus is not null) statuses++;
        }
        return (prompts, statuses);
    }

    [Fact]
    public void Resize_KeepsPromptMarksAndExitStatuses()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ ok\r\n{Esc}]133;D;0{Bel}{Esc}]133;A{Bel}$ bad\r\n{Esc}]133;D;2{Bel}");
        Assert.Equal((2, 2), CountMarks(t));

        t.Resize(10, 4);
        Assert.Equal((2, 2), CountMarks(t));
        t.Resize(30, 4);
        Assert.Equal((2, 2), CountMarks(t));
    }

    [Fact]
    public void Resize_WhileACommandRuns_StillReceivesItsStatus()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ sleep");
        t.Resize(8, 4);
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes($"\r\n{Esc}]133;D;5{Bel}"));
        Assert.Equal((1, 1), CountMarks(t));
    }

    [Theory]
    [InlineData("300", 300)]
    [InlineData("-1", -1)]
    [InlineData("3221225786", unchecked((int)3221225786))]
    public void ExitStatus_AcceptsAnyIntegerTheFrontendAccepts(string code, int expected)
    {
        var t = Feed($"{Esc}]133;A{Bel}$ x\r\n{Esc}]133;D;{code}{Bel}");
        Assert.Equal(expected, t.Buffer.Lines[t.Buffer.YBase]!.ExitStatus);
    }

    [Theory]
    [InlineData(" 1")]
    [InlineData("+1")]
    [InlineData("99999999999")]
    public void ExitStatus_RejectsWhatTheFrontendRejects(string code)
    {
        var t = Feed($"{Esc}]133;A{Bel}$ x\r\n{Esc}]133;D;{code}{Bel}");
        Assert.Null(t.Buffer.Lines[t.Buffer.YBase]!.ExitStatus);
    }

    [Fact]
    public void ClearScreen_ForgetsThePromptMarksOfTheRowsItBlanked()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ clear\r\n{Esc}[2J{Esc}[H{Esc}]133;D;0{Bel}");
        Assert.Equal((0, 0), CountMarks(t));
    }

    [Fact]
    public void Snapshot_ClosesAFinishedCommandThatGaveNoStatus_SoALaterOneIsNotStampedOnIt()
    {
        var t = Feed($"{Esc}]133;A{Bel}$ a\r\n{Esc}]133;D{Bel}{Esc}]133;A{Bel}$ b");
        var copy = Feed(TerminalSerializer.Serialize(t));
        new TerminalByteFeed(copy).Write(Encoding.UTF8.GetBytes($"\r\n{Esc}]133;D;3{Bel}"));
        Assert.Null(copy.Buffer.Lines[copy.Buffer.YBase + 0]!.ExitStatus);
        Assert.Equal(3, copy.Buffer.Lines[copy.Buffer.YBase + 1]!.ExitStatus);
    }
}
