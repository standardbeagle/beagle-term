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
}
