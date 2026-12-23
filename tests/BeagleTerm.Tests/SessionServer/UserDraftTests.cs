using System.Text;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// <see cref="UserDraft"/>: which of the user's bytes make an unfinished line, and how a typed send
/// waits on one. Cases after herdr-core's input gate tests, including its terminal-reply fix (#374).
/// </summary>
public class UserDraftTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private static int Draft(params string[] chunks)
    {
        var d = new UserDraft(new FakeTimeProvider());
        foreach (var c in chunks) d.ObserveUser(Encoding.UTF8.GetBytes(c));
        return d.Length;
    }

    // ---- classification -----------------------------------------------------------------------

    [Fact]
    public void PrintableText_AndEachUtf8Character_CountOne() => Assert.Equal(4, Draft("hey", "é"));

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\u0003")]          // Ctrl-C
    [InlineData("\u0015")]          // Ctrl-U
    [InlineData("\u001b[13u")]      // kitty Enter
    [InlineData("\u001b[99;5u")]    // kitty Ctrl-C
    [InlineData("\u001b[117;5:1u")] // kitty Ctrl-U, press
    [InlineData("\u001b[99;133u")]  // kitty Ctrl-C with Num Lock
    [InlineData("\u001b[67;46;3;1;8;1_")] // win32-input-mode Ctrl-C
    public void EnterCtrlCAndCtrlU_EndTheDraft(string clear) => Assert.Equal(0, Draft("hey", clear));

    [Theory]
    [InlineData("\u0003", 1)]
    [InlineData("\u0003\u0003", 2)]
    [InlineData("\u001b[99;5u", 1)]              // kitty
    [InlineData("\u001b[99;5:1u\u001b[99;5:3u", 1)] // kitty, press and release
    [InlineData("\u001b[99;133u", 1)]            // kitty, Num Lock on
    [InlineData("\u001b[99;69u", 1)]             // kitty, Caps Lock on
    [InlineData("\u001b[67;46;3;1;8;1_\u001b[67;46;3;0;8;1_", 1)] // win32-input-mode, press and release
    [InlineData("\u001b[67;46;3;1;4;1_", 1)]     // win32-input-mode, right Ctrl
    [InlineData("\u001b[200~a\u0003b\u001b[201~", 0)] // inside a paste it is text
    [InlineData("\u001b[99u\u001b[99;6uc\r\u0015\u0004", 0)]
    public void CtrlC_IsCountedInEachFormATerminalIsSent(string input, int times)
    {
        var user = new UserDraft(new FakeTimeProvider());
        user.ObserveUser(Encoding.UTF8.GetBytes(input));
        var other = new UserDraft(new FakeTimeProvider());
        other.ObserveOther(Encoding.UTF8.GetBytes(input));
        var split = new UserDraft(new FakeTimeProvider());
        foreach (var b in Encoding.UTF8.GetBytes(input)) split.ObserveUser([b]);

        Assert.Equal([times, times, times], new[] { user.InterruptSeq, other.InterruptSeq, split.InterruptSeq });
    }

    [Fact]
    public void Backspace_TakesCharactersBack() => Assert.Equal(0, Draft("hi\u007f\b\u007f"));

    [Fact]
    public void KittyKeys_CountText_AndReleasesTypeNothing()
    {
        Assert.Equal(1, Draft("\u001b[97u\u001b[98;;98u\u001b[127u"));
        Assert.Equal(2, Draft("\u001b[97;1:1u\u001b[97;1:2u\u001b[97;1:3u"));
        Assert.Equal(3, Draft("hey\u001b[13;1:3u\u001b[99;5:3u"));
    }

    [Fact]
    public void ShiftEnter_IsANewlineInTheLine_NotASubmit()
    {
        Assert.Equal(3, Draft("hey\u001b[13;2u"));
        Assert.Equal(3, Draft("hey\u001b\r"));
    }

    [Fact]
    public void ALoneEsc_ThenEnter_InTheNextWrite_IsEnter() => Assert.Equal(0, Draft("hey\u001b", "\r"));

    [Fact]
    public void ALoneEsc_DoesNotClear() => Assert.Equal(3, Draft("hey", "\u001b"));

    [Fact]
    public void CursorKeys_AltKeys_Focus_AndMouse_TypeNothing()
    {
        Assert.Equal(0, Draft("\u001b[A\u001bOB\u001bb\u001b[120;3u\u001b[13;2u\u001b[I\u001b[O\u001b[<0;1;1M"));
        Assert.Equal(0, Draft("\u001b[M !!"));
    }

    [Fact]
    public void BracketedPaste_CountsItsText_AndAPastedEnterDoesNotSubmit()
    {
        Assert.Equal(3, Draft("\u001b[200~a\rb\u001b[201~"));
        Assert.Equal(0, Draft("\u001b[200~a\u001b\u001b[201~\r"));
        Assert.Equal(2, Draft("\u001b", "\u001b[200~a\r\u001b[201~"));
    }

    [Fact]
    public void SequencesSplitAcrossWrites_AreStillSequences() =>
        Assert.Equal(0, Draft("\u001b[20", "0~ab\u001b[20", "1~\u001b[13", "u"));

    [Theory]
    [InlineData("\u001b[12;40R")]                       // cursor position report
    [InlineData("\u001b[?1;2c")]                        // device attributes
    [InlineData("\u001b[?62;22c")]
    [InlineData("\u001b]10;rgb:ffff/ffff/ffff\u0007")]  // foreground colour
    [InlineData("\u001b]11;rgb:1e1e/1e1e/2e2e\u001b\\")] // background colour, ST
    [InlineData("\u001bP1+r544e=78\u001b\\")]           // XTGETTCAP (DCS)
    [InlineData("\u001b_Gi=31;OK\u001b\\")]             // kitty graphics (APC)
    public void TerminalReplies_AreNotTyping(string reply)
    {
        Assert.Equal(0, Draft(reply));
        Assert.Equal(2, Draft("hi", reply));
    }

    [Fact]
    public void ATerminalReplySplitAcrossWrites_IsStillAReply()
    {
        Assert.Equal(2, Draft("\u001b_Gi=3", "1;OK\u001b", "\\hi"));
        Assert.Equal(0, Draft("\u001b[12;", "40R"));
        Assert.Equal(0, Draft("\u001b]11;rgb:1e1e", "/1e1e/2e2e", "\u0007"));
        var d = new UserDraft(new FakeTimeProvider());
        d.ObserveUser("hi"u8);
        foreach (var b in "\u001b_Gi=31;OK\u001b\\"u8.ToArray()) d.ObserveUser([b]);
        Assert.Equal(2, d.Length);
    }

    [Fact]
    public void ALongReply_IsStillAReply() =>
        Assert.Equal(0, Draft("\u001b]52;c;" + new string('A', 300) + "\u0007"));

    [Fact]
    public void AnOscOpenerThatNoTerminatorCloses_IsAltBracket_AndWhatFollowsIsTyping()
    {
        Assert.Equal(2, Draft("\u001b]", "hi"));
        Assert.Equal(4, Draft("\u001b]0;x\u001b[97u"));
        Assert.Equal(7, Draft("\u001b]hi", "there", "\u0007"));
    }

    [Fact]
    public void AReplyDoesNotRestartTheWindow()
    {
        var time = new FakeTimeProvider();
        var d = new UserDraft(time);
        d.ObserveUser("draft"u8);
        time.Advance(TimeSpan.FromSeconds(59));
        d.ObserveUser("\u001b[12;40R\u001b]11;rgb:0/0/0\u0007"u8);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(d.IsOpen(Window));
    }

    [Fact]
    public void AgentInput_NeverOpensADraft_ButItsEnterEndsOne()
    {
        var d = new UserDraft(new FakeTimeProvider());
        d.ObserveOther("agent text"u8);
        Assert.Equal(0, d.Length);
        d.ObserveUser("mine"u8);
        d.ObserveOther("more"u8);
        Assert.Equal(4, d.Length);
        d.ObserveOther("go\r"u8);
        Assert.Equal(0, d.Length);
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData("", 60)]
    [InlineData("junk", 60)]
    [InlineData("-3", 60)]
    [InlineData("0", 0)]
    [InlineData("2.5", 2.5)]
    [InlineData("99999", 600)]
    public void TheSetting_IsSecondsWithZeroOff(string? value, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), UserDraft.WaitFromSetting(value));

    // ---- waiting ------------------------------------------------------------------------------

    [Fact]
    public async Task NoDraft_DoesNotWait()
    {
        var d = new UserDraft(new FakeTimeProvider());
        var r = await d.WaitAsync(Window, CancellationToken.None).WaitAsync(Bound);
        Assert.False(r.Held);
    }

    [Fact]
    public async Task AnOpenDraft_HoldsUntilTheUserPressesEnter()
    {
        var time = new FakeTimeProvider();
        var d = new UserDraft(time);
        d.ObserveUser("half a li"u8);
        var wait = d.WaitAsync(Window, CancellationToken.None);
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(5));
        d.ObserveUser("ne\r"u8);
        var r = await wait.WaitAsync(Bound);
        Assert.True(r.Held);
        Assert.False(r.Expired);
        Assert.Equal(TimeSpan.FromSeconds(5), r.Waited);
    }

    [Fact]
    public async Task AnOpenDraft_IsReleasedByCtrlU()
    {
        var d = new UserDraft(new FakeTimeProvider());
        d.ObserveUser("oops"u8);
        var wait = d.WaitAsync(Window, CancellationToken.None);
        Assert.False(wait.IsCompleted);
        d.ObserveUser("\u0015"u8);
        Assert.False((await wait.WaitAsync(Bound)).Expired);
    }

    [Fact]
    public async Task AWalkedAwayDraft_IsReleasedWhenTheWindowPassesSinceTheLastKey()
    {
        var time = new FakeTimeProvider();
        var d = new UserDraft(time);
        d.ObserveUser("draft"u8);
        time.Advance(TimeSpan.FromSeconds(30));
        var wait = d.WaitAsync(Window, CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(2));
        var r = await wait.WaitAsync(Bound);
        Assert.True(r.Expired);
        Assert.Equal(TimeSpan.FromSeconds(31), r.Waited);
    }

    [Fact]
    public async Task EachKey_RestartsTheWindow()
    {
        var time = new ArmedTime();
        var d = new UserDraft(time);
        d.ObserveUser("a"u8);
        var wait = d.WaitAsync(Window, CancellationToken.None);
        Assert.Equal(1, time.Armed);
        time.Advance(TimeSpan.FromSeconds(50));
        d.ObserveUser("b"u8);
        await time.UntilArmedAsync(2); // the wait goes on elsewhere: move time only once it is waiting again
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(41));
        Assert.True((await wait.WaitAsync(Bound)).Expired);
    }

    [Fact]
    public async Task TimePassingBeforeTheTimerStarts_MakesTheWaitLateByThatMuch_NotEndless()
    {
        var time = new ArmedTime();
        time.BeforeArming = n => { if (n == 1) time.Advance(TimeSpan.FromSeconds(5)); };
        var d = new UserDraft(time);
        d.ObserveUser("a"u8);
        var wait = d.WaitAsync(Window, CancellationToken.None);
        time.Advance(Window - TimeSpan.FromSeconds(1));
        Assert.False(wait.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        var r = await wait.WaitAsync(Bound);
        Assert.True(r.Expired);
        Assert.Equal(Window + TimeSpan.FromSeconds(5), r.Waited);
    }

    [Fact]
    public async Task EnterBeforeTheTimerStarts_StillReleasesTheWait()
    {
        var time = new ArmedTime();
        var d = new UserDraft(time);
        time.BeforeArming = n => { if (n == 1) d.ObserveUser("\r"u8); };
        d.ObserveUser("a"u8);
        var r = await d.WaitAsync(Window, CancellationToken.None).WaitAsync(Bound);
        Assert.True(r.Held);
        Assert.False(r.Expired);
    }

    [Fact]
    public async Task ADraftOlderThanTheWindow_DoesNotHoldAtAll()
    {
        var time = new FakeTimeProvider();
        var d = new UserDraft(time);
        d.ObserveUser("old"u8);
        time.Advance(TimeSpan.FromSeconds(61));
        var r = await d.WaitAsync(Window, CancellationToken.None).WaitAsync(Bound);
        Assert.False(r.Held);
    }

    [Fact]
    public async Task AZeroWindow_IsOff()
    {
        var d = new UserDraft(new FakeTimeProvider());
        d.ObserveUser("draft"u8);
        var r = await d.WaitAsync(TimeSpan.Zero, CancellationToken.None).WaitAsync(Bound);
        Assert.False(r.Held);
        Assert.False(d.IsOpen(TimeSpan.Zero));
    }

    [Fact]
    public async Task TheWait_HonoursCancellation()
    {
        var d = new UserDraft(new FakeTimeProvider());
        d.ObserveUser("draft"u8);
        using var cts = new CancellationTokenSource();
        var wait = d.WaitAsync(Window, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Bound));
    }
}
