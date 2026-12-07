using System.Text;
using XTerm;
using XTerm.Input;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Nested alternate screens (third_party/XTerm.NET/Terminal.AltScreenStack.cs). xterm has one
/// alternate screen, so a full-screen program started from another (vim from less, an agent's
/// <c>$EDITOR</c>) returned to the MAIN screen on exit and the outer program's frame was gone until
/// it redrew. The emulator now stacks them when the entry is genuine nesting — a different, live
/// program entering (<see cref="IScreenOwnerSource"/>) — and the inner exit brings the outer screen
/// back. A program entering twice gets xterm's single screen.
/// </summary>
public class TerminalAltScreenStackTests
{
    private const string Esc = "\u001b";
    private const string St = Esc + "\\";

    // Programs, as the daemon would name them (pid, start time).
    private static readonly ScreenOwner Shell = new(100, 1), Less = new(200, 2), Vim = new(300, 3), Third = new(400, 4);

    /// <summary>The foreground program is whatever the test says; programs die when the test says.</summary>
    private sealed class FakeOwners : IScreenOwnerSource
    {
        public ScreenOwner? Foreground { get; set; } = Shell;
        public HashSet<ScreenOwner> Dead { get; } = new();
        public int Calls { get; private set; }
        public ScreenOwner? Current() { Calls++; return Foreground; }
        public bool IsAlive(ScreenOwner owner) => !Dead.Contains(owner);
    }

    private static (XTermTerminal T, FakeOwners Owners) NewTerminal(int cols = 20, int rows = 4)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        t.Resize(cols, rows);
        var owners = new FakeOwners();
        t.ScreenOwners = owners;
        return (t, owners);
    }

    private static void Feed(XTermTerminal t, string s) => new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(s));

    /// <summary>Feeds <paramref name="s"/> as written by <paramref name="who"/> in the foreground.</summary>
    private static void As(XTermTerminal t, FakeOwners owners, ScreenOwner who, string s)
    {
        owners.Foreground = who;
        Feed(t, s);
    }

    private static string Row(XTermTerminal t, int y) =>
        t.Buffer.Lines[t.Buffer.YBase + y]!.TranslateToString(trimRight: true);

    private static string Enter(int mode) => $"{Esc}[?{mode}h";
    private static string Leave(int mode) => $"{Esc}[?{mode}l";

    [Fact]
    public void ANestedProgramsExit_BringsTheOuterScreenBack_AndTheOuterExitTheMainScreen()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "shell$ ls\r\nfile.txt");
        As(t, o, Less, Enter(1049) + "A outer");
        As(t, o, Vim, Enter(1049) + "B inner");
        Assert.Equal(2, t.AltScreenDepth);
        Assert.Equal("B inner", Row(t, 0));

        As(t, o, Vim, Leave(1049));
        Assert.True(t.IsAlternateBufferActive);
        Assert.Equal(1, t.AltScreenDepth);
        Assert.Equal("A outer", Row(t, 0));

        As(t, o, Less, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal(0, t.AltScreenDepth);
        Assert.Equal("shell$ ls", Row(t, 0));
        Assert.Equal("file.txt", Row(t, 1));
        // The main screen's cursor is the one 1049 saved on the first entry, not one the nested
        // entry wrote over it.
        Assert.Equal((8, 1), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void TheSameProgramEnteringTwice_DoesNotStack_AndItsExitReturnsToTheShell()
    {
        // tput smcup twice, initscr again, a redraw that re-asserts the mode: xterm's one screen.
        var (t, o) = NewTerminal();
        As(t, o, Shell, "prompt");
        As(t, o, Less, Enter(1049) + "first frame");
        As(t, o, Less, Enter(1049) + "second frame");
        Assert.Equal(1, t.AltScreenDepth);
        Assert.Equal("second frame", Row(t, 0)); // 1049 clears on entry, as in xterm

        As(t, o, Less, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("prompt", Row(t, 0));
    }

    [Fact]
    public void AnEntryAfterTheOwnerHasGone_DoesNotStack()
    {
        // `tput smcup` is a new process each time: the first one is gone when the second enters.
        var (t, o) = NewTerminal();
        As(t, o, Shell, "prompt");
        As(t, o, Less, Enter(1049) + "drawn");
        o.Dead.Add(Less);
        As(t, o, Vim, Enter(1049) + "again");
        Assert.Equal(1, t.AltScreenDepth);
        As(t, o, Vim, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("prompt", Row(t, 0));
    }

    [Fact]
    public void WithNoOwnerSource_NothingIsEverStacked()
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        t.Resize(20, 4);
        Feed(t, "prompt" + Enter(1049) + "A" + Enter(1049) + "B");
        Assert.Equal(1, t.AltScreenDepth);
        Feed(t, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("prompt", Row(t, 0));
    }

    [Fact]
    public void WhenTheOwnerCannotBeNamed_NothingIsStacked()
    {
        var (t, o) = NewTerminal();
        As(t, o, Less, Enter(1049) + "A");
        o.Foreground = null;
        Feed(t, Enter(1049) + "B");
        Assert.Equal(1, t.AltScreenDepth);
    }

    [Fact]
    public void AnExitFromSomeoneElse_IsTheOldExit_ToTheMainScreen()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "prompt");
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        As(t, o, Third, Leave(1049)); // neither owner, both alive
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal(0, t.AltScreenDepth);
        Assert.Equal("prompt", Row(t, 0));
    }

    [Fact]
    public void AnExitParsedAfterItsWriterExited_StillPopsItsScreen()
    {
        // vim wrote its exit and was gone by the time the chunk was parsed: less is foreground again.
        var (t, o) = NewTerminal();
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        o.Dead.Add(Vim);
        As(t, o, Less, Leave(1049));
        Assert.Equal(1, t.AltScreenDepth);
        Assert.Equal("A", Row(t, 0));
    }

    [Fact]
    public void AnOuterProgramLeaving_TakesWhatItRanOnTopWithIt()
    {
        // An outer program leaves while the screen it ran on top is still up (its owner alive, in
        // another process group): the exit belongs to the outer layer, and the screens above it go.
        var (t, o) = NewTerminal();
        As(t, o, Shell, "prompt");
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        As(t, o, Third, Enter(1049) + "C");
        As(t, o, Vim, Leave(1049)); // vim leaves while Third's screen is on top of its own
        Assert.Equal(1, t.AltScreenDepth);
        Assert.Equal("A", Row(t, 0));
        As(t, o, Less, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("prompt", Row(t, 0));
    }

    [Fact]
    public void ASavedLayerWhoseOwnerHasGone_IsDropped()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "prompt");
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        As(t, o, Third, Enter(1049) + "C");
        Assert.Equal(3, t.AltScreenDepth);

        o.Dead.Add(Vim); // B's owner exited without leaving, under C
        As(t, o, Third, Leave(1049));
        Assert.Equal(1, t.AltScreenDepth);
        Assert.Equal("A", Row(t, 0)); // B is owed to nobody

        As(t, o, Less, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
    }

    [Fact]
    public void ANewLayerStartsClean_AndTheRestoredOneKeepsItsCursorAndDecsc()
    {
        var (t, o) = NewTerminal();
        // The outer program saves a cursor of its own (DECSC) and leaves the cursor at (3, 2).
        As(t, o, Less, Enter(1049) + "outer" + $"{Esc}[2;5H{Esc}7" + $"{Esc}[3;4H");
        As(t, o, Vim, Enter(1049));
        Assert.Equal("", Row(t, 0));
        Assert.Equal((0, 0), (t.Buffer.X, t.Buffer.Y));
        As(t, o, Vim, "inner" + $"{Esc}[4;10H" + Leave(1049));

        Assert.Equal((3, 2), (t.Buffer.X, t.Buffer.Y));
        As(t, o, Less, $"{Esc}8"); // the outer program's own restore
        Assert.Equal((4, 1), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void TheRestoredScreen_GetsBackTheModesTheOuterProgramSet()
    {
        var (t, o) = NewTerminal();
        As(t, o, Less, Enter(1049) + "outer" + $"{Esc}[?1h{Esc}[?1000h{Esc}[?1006h{Esc}[?2004h{Esc}[>1u");
        As(t, o, Vim, Enter(1049) + "inner" + $"{Esc}[?1l{Esc}[?1000l{Esc}[?2004l{Esc}[?25l{Esc}[>5u");
        Assert.Equal(5, t.KittyKeyboard.Flags); // the inner screen's own flags
        As(t, o, Vim, Leave(1049));

        Assert.True(t.ApplicationCursorKeys);
        Assert.True(t.BracketedPasteMode);
        Assert.True(t.CursorVisible);
        Assert.Equal(MouseTrackingMode.VT200, t.MouseTrackingMode);
        Assert.Equal(MouseEncoding.SGR, t.MouseEncoding);
        Assert.Equal(1, t.KittyKeyboard.Flags);
    }

    [Fact]
    public void LeavingWithNoSavedScreen_IsExactlyTheSingleAlternateScreen()
    {
        var (t, o) = NewTerminal();
        As(t, o, Less, "prompt" + Enter(1049) + "full" + Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.False(t.HasAltBuffer);
        Assert.Equal("prompt", Row(t, 0));
        Assert.Equal((6, 0), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void ABlankAlternateScreen_IsNotSaved()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "prompt");
        As(t, o, Less, Enter(1049));
        As(t, o, Vim, Enter(1049) + "drawn");
        Assert.Equal(1, t.AltScreenDepth);
        As(t, o, Vim, Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("prompt", Row(t, 0));
    }

    [Fact]
    public void PastTheDepthLimit_TheOldestLayerIsDropped_AndSaidSo()
    {
        var (t, o) = NewTerminal();
        var dropped = new List<string>();
        t.AltScreenLayerDropped += dropped.Add;

        As(t, o, Shell, "main");
        var screens = XTermTerminal.MaxSavedAltScreens + 2; // two more than can be kept under the top
        for (var i = 0; i < screens; i++)
            As(t, o, new ScreenOwner(1000 + i, i), Enter(1049) + $"layer {i}");

        Assert.Equal(XTermTerminal.MaxSavedAltScreens + 1, t.AltScreenDepth);
        Assert.Single(dropped);
        Assert.Contains("nested alternate screens", dropped[0]);

        // Unwinding: each kept layer comes back in order; layer 0 was dropped, so the exit of
        // layer 1's program shows the main screen.
        for (var i = screens - 1; i >= 2; i--)
        {
            As(t, o, new ScreenOwner(1000 + i, i), Leave(1049));
            Assert.Equal($"layer {i - 1}", Row(t, 0));
        }
        As(t, o, new ScreenOwner(1001, 1), Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("main", Row(t, 0));
    }

    [Fact]
    public void PastTheCellBudget_TheOldestLayerIsDropped()
    {
        // A screen this large cannot be kept even once: the nested exit returns to the main screen,
        // as it did before stacking, and the log says why.
        var (t, o) = NewTerminal(20, 4);
        t.SavedAltScreenCellBudget = 20 * 4 - 1;
        var dropped = new List<string>();
        t.AltScreenLayerDropped += dropped.Add;
        As(t, o, Shell, "main");
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        Assert.Equal(1, t.AltScreenDepth);
        Assert.Contains("cells", Assert.Single(dropped));
        As(t, o, Vim, Leave(1049));
        Assert.Equal("main", Row(t, 0));
    }

    [Fact]
    public void AFullReset_ClearsTheStack()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "main");
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        Assert.Equal(2, t.AltScreenDepth);
        Feed(t, $"{Esc}c");
        Assert.Equal(0, t.AltScreenDepth);
        Assert.False(t.HasAltBuffer);

        // Nothing saved survives: a new full-screen program's exit returns to the main screen.
        As(t, o, Shell, "after");
        As(t, o, Third, Enter(1049) + "X" + Leave(1049));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("after", Row(t, 0));
    }

    [Theory]
    [InlineData(1049, 47)]
    [InlineData(1049, 1047)]
    [InlineData(47, 1049)]
    [InlineData(1047, 1049)]
    [InlineData(47, 47)]
    public void MixedModes_NestAndUnwind(int outer, int inner)
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "main");
        As(t, o, Less, Enter(outer) + "A");
        As(t, o, Vim, Enter(inner) + "B");
        Assert.Equal(2, t.AltScreenDepth);
        // Every nested layer starts clean, whatever the mode (47 does not clear the screen it enters,
        // but the screen it enters is new).
        Assert.Equal("B", Row(t, 0));

        As(t, o, Vim, Leave(inner));
        Assert.Equal("A", Row(t, 0));
        As(t, o, Less, Leave(outer));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal("main", Row(t, 0));
    }

    [Fact]
    public void Mode47_Nested_LeavesTheMainScreensCursorWhereItWas()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "main");
        As(t, o, Less, Enter(47) + "A");
        As(t, o, Vim, Enter(47) + "B" + $"{Esc}[3;3H" + Leave(47));
        As(t, o, Less, Leave(47));
        Assert.False(t.IsAlternateBufferActive);
        Assert.Equal((4, 0), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void Mode1049_ExitAfterANestedPop_StillRestoresTheMainScreensCursor()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "ab");
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1047) + "B" + Leave(1047));
        As(t, o, Less, Leave(1049));
        Assert.Equal((2, 0), (t.Buffer.X, t.Buffer.Y));
    }

    [Fact]
    public void ARestoreIsAnnounced_ALeaveToTheMainScreenIsNot()
    {
        var (t, o) = NewTerminal();
        var restores = 0;
        t.AltScreenLayerRestored += () => restores++;
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B" + Leave(1049));
        Assert.Equal(1, restores);
        As(t, o, Less, Leave(1049));
        Assert.Equal(1, restores);
    }

    [Fact]
    public void SavedLayers_FollowAResize()
    {
        var (t, o) = NewTerminal(20, 4);
        As(t, o, Less, Enter(1049) + "A");
        As(t, o, Vim, Enter(1049) + "B");
        t.Resize(30, 6);
        As(t, o, Vim, Leave(1049));
        Assert.Equal("A", Row(t, 0));
        Assert.Equal(30, t.Buffer.Lines[0]!.Length);
        Assert.Equal(6, t.Buffer.Lines.Length);
    }

    [Fact]
    public void ImagesOnASavedLayer_SurviveTheInnerScreen_AndTheInnersGoWithIt()
    {
        var (t, o) = NewTerminal(20, 6);
        t.Images.SetCellSize(10, 20);
        var sixel = $"{Esc}Pq\"1;1;10;20#0~~~~{St}";
        As(t, o, Less, Enter(1049) + "A" + sixel);
        var outerImage = Assert.Single(t.Images.All);
        As(t, o, Vim, Enter(1049) + "B" + sixel + "\r\n" + sixel);
        Assert.Equal(3, t.Images.All.Count);

        As(t, o, Vim, Leave(1049));
        var kept = Assert.Single(t.Images.All);
        Assert.Equal(outerImage.Id, kept.Id);

        // The restored screen's snapshot re-emits it.
        var snapshot = TerminalSerializer.Serialize(t);
        Assert.Contains("\"1;1;10;20", snapshot);

        As(t, o, Less, Leave(1049));
        Assert.Empty(t.Images.All);
    }

    [Fact]
    public void ASnapshotWithTheNormalScreenUnder_PaintsBothScreens()
    {
        var (t, o) = NewTerminal();
        As(t, o, Shell, "shell$ ");
        As(t, o, Less, Enter(1049) + "A outer");
        As(t, o, Vim, Enter(1049) + "B inner" + Leave(1049));

        var snapshot = TerminalSerializer.Serialize(t, new TerminalSerializeOptions { IncludeNormalUnderAlternate = true });
        var target = new XTermTerminal(new TerminalOptions { Scrollback = 50 });
        target.Resize(20, 4);
        Feed(target, snapshot);
        Assert.True(target.IsAlternateBufferActive);
        Assert.Equal("A outer", Row(target, 0));

        // The program's own exit returns the receiver to the shell's screen and cursor.
        Feed(target, Leave(1049));
        Assert.Equal("shell$", Row(target, 0));
        Assert.Equal((7, 0), (target.Buffer.X, target.Buffer.Y));

        // Without the option only the alternate screen is sent, as before.
        var plain = TerminalSerializer.Serialize(t);
        Assert.DoesNotContain("shell$", plain);
    }

    [Fact]
    public void TheOwnerIsAskedOnlyAtAlternateScreenSwitches()
    {
        // The daemon's source reads /proc: never per byte, only where a screen changes hands.
        var (t, o) = NewTerminal();
        As(t, o, Less, Enter(1049));
        var calls = o.Calls;
        for (var i = 0; i < 100; i++) Feed(t, $"{Esc}[Hframe {i}\r\n");
        Assert.Equal(calls, o.Calls);
    }
}
