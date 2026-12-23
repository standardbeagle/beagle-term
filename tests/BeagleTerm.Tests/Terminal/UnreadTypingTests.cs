using System.Text;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// What a window typed and the program never read comes back to it: once, printable text only, and never anything that
/// was hidden when it was typed (<see cref="UnreadTyping"/>). The terminal is played here; the real one is
/// <c>UnreadTypingDaemonTests</c>.
/// </summary>
public sealed class UnreadTypingTests
{
    private const string Me = "block-1", Other = "block-2";
    private static readonly TypingMode Shown = new(Known: true, Visible: true, Standard: true, Utf8: true);

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>Types, with the terminal echoing it unless told otherwise.</summary>
    private static void Type(UnreadTyping t, string keys, string? typist = Me, bool visible = true, bool echoed = true)
    {
        var write = t.Writing(visible ? typist : null, B(keys), Shown);
        t.Written(typist, B(keys), write, Shown, visible);
        if (echoed) t.Output(B(keys.Replace("\r", "\r\n").Replace("\x7f", "\b \b")));
    }

    private static string After(UnreadTyping t, string unread, string typist = Me) => Ended(t, unread, typist).Text;

    private static UnreadText Ended(UnreadTyping t, string unread, string typist = Me)
    {
        t.Close(B(unread), returnsRefused: true);
        return t.Take(typist);
    }

    [Theory]
    [InlineData("echo next\r", "echo next\n", "echo next\n")]
    [InlineData("echo ne", "echo ne", "echo ne")]
    [InlineData("one\rtwo\rthr", "one\ntwo\nthr", "one\ntwo\nthr")]
    [InlineData("one\rtwo\rthr", "two\nthr", "two\nthr")]
    [InlineData("one\rtwo\r", "", "")]
    [InlineData("echoo\x7f hi\x7f\x7fyo", "echo yo", "echo yo")]
    [InlineData("caf\u00e9\u00e9\x7f ok", "caf\u00e9 ok", "caf\u00e9 ok")]
    [InlineData("wrong\x15right", "right", "right")]
    [InlineData("abc\x03" + "def", "def", "def")]
    [InlineData("ab\tc", "ab\tc", "abc")]
    public void OnlyWhatTheTerminalStillHolds_ComesBack(string typed, string unread, string back)
    {
        var t = new UnreadTyping();
        Type(t, typed, echoed: false);
        t.Output(B(typed));
        Assert.Equal(back, After(t, unread));
    }

    [Fact]
    public void ALineThatWasReadInPart_DoesNotComeBack()
    {
        var t = new UnreadTyping();
        Type(t, "one two");
        Assert.Equal("", After(t, "two"));
    }

    [Fact]
    public void WhatAProgramStillHoldingTheTerminalMayRead_DoesNotComeBack()
    {
        var t = new UnreadTyping();
        Type(t, "echo next\r");
        t.Close(null, returnsRefused: true);
        Assert.Equal("", t.Take(Me).Text);
    }

    [Fact]
    public void Arrows_AreDropped_AndAnEditAroundOneIsNotGuessed()
    {
        var plain = new UnreadTyping();
        Type(plain, "ab\x1b[Dc");
        Assert.Equal("abc", After(plain, "ab\x1b[Dc"));

        var edited = new UnreadTyping();
        Type(edited, "ab\x1b[D\x7f" + "c", echoed: false);
        edited.Output(B("ab\x1b[D\b \bc"));
        Assert.Equal("", After(edited, "ab\x1b[c"));
    }

    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("a\x1b[1;5Cb", "ab")]
    [InlineData("a\x1bOAb", "ab")]
    [InlineData("a\x1bxb", "ab")]
    [InlineData("a\x1b[1", null)]
    [InlineData("a\x1b]0;title\x07", null)]
    public void OnlyPrintableTextIsKept(string line, string? text) => Assert.Equal(text, UnreadTyping.Printable(B(line)));

    [Fact]
    public void BytesThatAreNoText_AreNotReturned() => Assert.Null(UnreadTyping.Printable([0x61, 0xc3, 0x20]));

    // ------------------------------------------------------------------ never what was hidden

    [Fact]
    public void ALineTypedWhereItDidNotShow_DoesNotComeBack()
    {
        var t = new UnreadTyping();
        Type(t, "hunter2\r", visible: false, echoed: false);
        Assert.Equal("", After(t, "hunter2\n"));
    }

    [Fact]
    public void OneHiddenKey_HidesItsWholeLine_AndOnlyThatLine()
    {
        var t = new UnreadTyping();
        Type(t, "hun");
        Type(t, "ter2\r", visible: false, echoed: false);
        Type(t, "ls");
        Assert.Equal("ls", After(t, "hunter2\nls"));
    }

    /// <summary>Both readings of the terminal said "shown", and a program had hidden it in between.</summary>
    [Fact]
    public void ALineWhoseEchoWasNeverSeen_DoesNotComeBack()
    {
        var t = new UnreadTyping();
        Type(t, "hunter2\r", echoed: false);
        t.Output(B("Password: \r\n"));
        Assert.Equal("", After(t, "hunter2\n"));
    }

    [Fact]
    public void AnEchoSplitOverTwoReads_IsSeen()
    {
        var t = new UnreadTyping();
        Type(t, "echo next\r", echoed: false);
        t.Output(B("tick\r\nech"));
        t.Output(B("o next\r\n"));
        Assert.Equal("echo next\n", After(t, "echo next\n"));
    }

    [Fact]
    public void KeysRefusedByATerminalLeftHidden_DoNotComeBack()
    {
        var t = new UnreadTyping();
        t.Close([], returnsRefused: false);
        t.Refused(Me, B("hunter2\r"));
        Assert.Equal("", t.Take(Me).Text);
    }

    // ------------------------------------------------------------------ and that something was dropped is said

    [Theory]
    [InlineData("hunter2\n", true)]
    [InlineData("hunter2", true)]
    [InlineData("", false)]                         // read: nothing was lost
    [InlineData("\n", false)]                       // only Enter
    [InlineData("\x1b[24;80R", false)]              // a terminal's own answer to its program
    [InlineData("\x1b]11;rgb:0/0/0\x1b\\", false)]
    public void WhatIsDropped_IsSaid_WithoutItsTextOrLength(string stillHeld, bool withheld)
    {
        var t = new UnreadTyping();
        Type(t, "hunter2\r", visible: false, echoed: false);
        Assert.Equal(new UnreadText("", withheld), Ended(t, stillHeld));
    }

    [Fact]
    public void WhatComesBackWhole_IsNotCalledDropped_AndBothCanBeTrue()
    {
        var whole = new UnreadTyping();
        Type(whole, "one\rtwo");
        Assert.Equal(new UnreadText("one\ntwo", false), Ended(whole, "one\ntwo"));

        var both = new UnreadTyping();
        Type(both, "hunter2\r", visible: false, echoed: false);
        Type(both, "ls");
        Assert.Equal(new UnreadText("ls", true), Ended(both, "hunter2\nls"));
    }

    [Fact]
    public void DroppedAfterTheEnd_IsSaidOnce()
    {
        var hidden = new UnreadTyping();
        hidden.Close(null, returnsRefused: false);
        hidden.Refused(Me, B("hunter2\r"));
        Assert.Equal(new UnreadText("", true), hidden.Take(Me));
        Assert.Equal(UnreadText.Nothing, hidden.Take(Me));

        var unknown = new UnreadTyping();   // a child still holds the terminal: it may yet read them
        Type(unknown, "echo next\r");
        unknown.Close(null, returnsRefused: true);
        Assert.Equal(UnreadText.Nothing, unknown.Take(Me));

        var partly = new UnreadTyping();
        partly.Uncertain(Me, B("echo next"), null);
        partly.Close(null, returnsRefused: true);
        Assert.Equal(new UnreadText("", true), partly.Take(Me));

        var tooMuch = new UnreadTyping();
        tooMuch.Close([], returnsRefused: true);
        for (var i = 0; i <= UnreadTyping.MaxLines + 1; i++) tooMuch.Refused(Me, B("x\r"));
        Assert.True(tooMuch.Take(Me).Withheld);
    }

    // ------------------------------------------------------------------ refused keys

    /// <summary>xterm answers a program's queries through the same path as typing; those answers were never typed.</summary>
    [Theory]
    [InlineData("\x1b[?1;2c", false)]
    [InlineData("\x1b[24;80R", false)]
    [InlineData("ls", true)]
    public void ATerminalsOwnAnswer_IsNotTypingThatWasLost(string refused, bool withheld)
    {
        var t = new UnreadTyping();
        t.Close([], returnsRefused: false);
        t.Refused(Me, B(refused));
        var back = t.Take(Me);
        Assert.Equal("", back.Text);
        Assert.Equal(withheld, back.Withheld);
    }

    [Fact]
    public void RefusedKeys_ComeBack_AfterWhatTheTerminalHeld()
    {
        var t = new UnreadTyping();
        Type(t, "echo ");
        t.Refused(Me, B("next"));       // refused before the terminal has been read back
        t.Close(B("echo "), returnsRefused: true);
        t.Refused(Me, B(" line\r"));    // and after
        Assert.Equal("echo next line\n", t.Take(Me).Text);
    }

    [Fact]
    public void TheEndOfALineWhoseBeginningWasRead_DoesNotComeBack()
    {
        var t = new UnreadTyping();
        Type(t, "rm -rf ./bu");
        t.Close([], returnsRefused: true);
        t.Refused(Me, B("ild\r"));
        t.Refused(Me, B("ls\r"));
        Assert.Equal("ls\n", t.Take(Me).Text);
    }

    // ------------------------------------------------------------------ whose, and how often

    [Fact]
    public void ItComesBackOnce()
    {
        var t = new UnreadTyping();
        Type(t, "ls\r");
        t.Close(B("ls\n"), returnsRefused: true);
        Assert.Equal("ls\n", t.Take(Me).Text);
        Assert.Equal("", t.Take(Me).Text);
        t.Refused(Me, B("late"));
        Assert.Equal("", t.Take(Me).Text);
    }

    [Fact]
    public void NobodyElseGetsIt_AndAskingDoesNotLoseIt()
    {
        var t = new UnreadTyping();
        Type(t, "ls\r");
        t.Close(B("ls\n"), returnsRefused: true);
        Assert.Equal("", t.Take(Other).Text);
        Assert.Equal("ls\n", t.Take(Me).Text);
    }

    [Fact]
    public void AskedBeforeTheProgramHasEnded_NothingIsGivenAndNothingLost()
    {
        var t = new UnreadTyping();
        Type(t, "ls\r");
        Assert.Equal("", t.Take(Me).Text);
        Assert.Equal("ls\n", After(t, "ls\n"));
    }

    [Fact]
    public void AnotherHandOnTheKeyboard_EndsWhatCanBeFollowed()
    {
        var t = new UnreadTyping();
        Type(t, "ec");
        Type(t, "XX", typist: null);
        Type(t, "ho\rls\r");
        Assert.Equal("ls\n", After(t, "ecXXho\nls\n"));

        var two = new UnreadTyping();
        Type(two, "mine\r");
        Type(two, "theirs\r", typist: Other);
        two.Close(B("mine\ntheirs\n"), returnsRefused: true);
        Assert.Equal("", two.Take(Me).Text);
        Assert.Equal("theirs\n", two.Take(Other).Text);
    }

    [Fact]
    public void AWriteThatFailedInPart_EndsWhatCanBeFollowed()
    {
        var t = new UnreadTyping();
        Type(t, "one\r");
        t.Uncertain(Me, B("two"), t.Writing(Me, B("two"), Shown));
        Assert.Equal("", After(t, "one\ntwo"));
    }

    [Fact]
    public void WhatIsKept_IsBounded()
    {
        var t = new UnreadTyping();
        t.Close([], returnsRefused: true);
        for (var i = 0; i < UnreadTyping.MaxLines * 3; i++) t.Refused(Me, B($"line {i}\r"));
        var lines = t.Take(Me).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.InRange(lines.Length, 1, UnreadTyping.MaxLines);
        Assert.Equal($"line {UnreadTyping.MaxLines * 3 - 1}", lines[^1]);

        var big = new UnreadTyping();
        big.Close([], returnsRefused: true);
        for (var i = 0; i < 64; i++) big.Refused(Me, B(new string('x', 1024)));
        Assert.Equal("", big.Take(Me).Text);
    }

    /// <summary>The settings a terminal of ours starts with: Porta.Pty writes 0xFF for "no second key ends a line".</summary>
    [Theory]
    [InlineData(0xff, true)]
    [InlineData(0x00, true)]
    [InlineData((int)';', false)]
    public void ATerminalWithTheUsualKeys_IsStandard(int secondLineEnd, bool standard)
    {
        var termios = new byte[64];
        BitConverter.TryWriteBytes(termios.AsSpan(0), 0x4100u);   // IUTF8 ICRNL
        BitConverter.TryWriteBytes(termios.AsSpan(12), 0x000bu);  // ISIG ICANON ECHO
        foreach (var (index, key) in new[] { (0, 0x03), (1, 0x1c), (2, 0x7f), (3, 0x15), (4, 0x04), (10, 0x1a) })
            termios[17 + index] = (byte)key;
        termios[17 + 11] = termios[17 + 16] = (byte)secondLineEnd;

        Assert.Equal(new TypingMode(Known: true, Visible: true, standard, Utf8: true), UnreadTerminal.Read(termios));
    }

    [Fact]
    public void AnEndedProcess_IsHeldForAMinute_AndOnlySoMany()
    {
        var time = new FakeTimeProvider();
        var held = new HeldTyping(time);
        var typing = new UnreadTyping();
        held.Hold("p1", typing);
        Assert.Same(typing, held.Find("p1"));
        time.Advance(HeldTyping.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Null(held.Find("p1"));

        for (var i = 0; i <= HeldTyping.MaxProcesses; i++)
        {
            held.Hold($"q{i}", new UnreadTyping());
            time.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Null(held.Find("q0"));
        Assert.NotNull(held.Find("q1"));
    }
}
