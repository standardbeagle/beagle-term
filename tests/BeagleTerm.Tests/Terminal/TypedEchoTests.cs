using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// <see cref="TypedEcho"/> with an agent that reads its input late and redraws its box as Claude Code does, on the session
/// server's own screen. Nothing here waits: when the agent reads, draws, or only turns its spinner is a step of the test.
/// </summary>
public sealed class TypedEchoTests
{
    /// <summary>An agent on a host short of CPU. What is typed lies in the terminal until it reads.</summary>
    private sealed class LateAgent
    {
        private const int Cols = 40, Rows = 16;
        private readonly PtyScreen _screen = new("late-agent", Cols, Rows);
        private readonly TypedEcho _echo = new();
        private readonly StringBuilder _unread = new(), _box = new(), _all = new();
        private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private long _seq;
        private int _frame;
        /// <summary>Ignores: it reads its keys and does nothing with them.</summary>
        public bool KernelSays = true, Collapses, Hint, Ignores;
        public DateTime Now => _now;

        public LateAgent() => Paint();

        public TypedEcho Echo => _echo;
        public long Through => _echo.Shown!.Value.Through;
        public TypingField Field => _screen.TryAgentBox("claude") ?? throw new InvalidOperationException("no box");
        /// <summary>What the window shows of the line: the program's box, and its own copy of the keys behind the last one shown.</summary>
        public string OnWindow => Bare(Field.Text) + Bare(Apply("", string.Concat(_keys.Skip((int)Through))));
        public string Typed => Bare(Apply("", _all.ToString()));
        private readonly List<string> _keys = [];

        public void Type(params string[] keys)
        {
            foreach (var key in keys)
            {
                _keys.Add(key);
                _all.Append(key);
                _echo.Typed(new TypedName("page", 1, ++_seq, false), Encoding.UTF8.GetBytes(key), _screen.TryAgentBox("claude"), _now);
                _unread.Append(key);
            }
        }

        public void Read(int characters = int.MaxValue)
        {
            var n = Math.Min(characters, _unread.Length);
            if (n > 0 && n < _unread.Length && _unread[n - 1] == '\x1b') n++; // Alt+Enter is one key
            var box = Ignores ? _box.ToString() : Apply(_box.ToString(), _unread.ToString(0, n));
            _unread.Remove(0, n);
            _box.Clear().Append(box);
        }

        /// <summary>The whole picture again, moved by the lines above it, as its spinner does many times a second.</summary>
        public void Draw() { Paint(); Look(drew: true); }

        /// <summary>The first part of a redraw: the screen is cleared, and the box is not there yet. <see cref="Draw"/> brings the rest.</summary>
        public void DrawFirstPart()
        {
            _screen.Feed("\x1b[?25l\x1b[H\x1b[2J* Working"u8);
            Look(drew: true);
        }

        public void Pass(TimeSpan time) { _now += time; Look(drew: false); }

        private void Look(bool drew) => _echo.Look(_screen.TryAgentBox("claude"), KernelSays ? _unread.Length : null, echoed: false, drew, _now);

        private void Paint()
        {
            var rule = new string('─', Cols - 1);
            var text = _box.ToString();
            if (Collapses && text.Length > 30) text = "[Pasted text #1 +4 lines]";
            var rows = new List<string>();
            foreach (var line in text.Split('\n'))
                for (var i = 0; i == 0 || i < line.Length; i += Cols - 6) rows.Add(line.Substring(i, Math.Min(Cols - 6, line.Length - i)));
            rows[^1] += "\x1b[7m \x1b[0m";
            if (Hint && text.Length == 0) rows[0] = "\x1b[7mT\x1b[0;2mry \"fix lint errors\"\x1b[0m";
            var above = Enumerable.Range(0, _frame++ % 3).Select(i => $"● step {i}");
            _screen.Feed(Encoding.UTF8.GetBytes("\x1b[?25l\x1b[H\x1b[2J" + string.Join("\r\n",
                [.. above, $"✻ Working… {_frame}s", rule, "❯ " + rows[0], .. rows.Skip(1).Select(r => "  " + r), rule, "  ? for shortcuts"])));
        }

        private static string Apply(string box, string keys)
        {
            var text = new StringBuilder(box);
            foreach (var c in keys.Replace("\x1b\r", "\n"))
                if (c == '\r') text.Clear();
                else if (c == '\x7f') text.Length = Math.Max(0, text.Length - 1);
                else text.Append(c);
            return text.ToString();
        }

        private static string Bare(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
    }

    [Fact]
    public void AKeyTheProgramHasNotRead_IsNotShown_HoweverOftenItsSpinnerTurns()
    {
        var agent = new LateAgent();
        agent.Type("h", "i");
        for (var i = 0; i < 100; i++)
        {
            agent.Pass(TimeSpan.FromSeconds(1));
            agent.Draw();
        }
        Assert.Equal(0, agent.Through);
        Assert.Equal("hi", agent.OnWindow);
        agent.Read();
        agent.Draw();
        Assert.Equal(2, agent.Through);
        Assert.False(agent.Echo.Pending);
        Assert.True(agent.Echo.BoxEchoes);
    }

    /// <summary>Whatever it reads and draws when: the box and the window's own letters together are what was typed, never a letter twice.</summary>
    [Fact]
    public void TheProgramsOwnRedraw_ReplacesTheWindowsLetters_WithoutDoublingOrDroppingOne()
    {
        for (var seed = 1; seed <= 400; seed++)
        {
            var random = new Random(seed);
            var agent = new LateAgent { KernelSays = seed % 2 == 0 };
            var next = 0;
            for (var step = 0; step < 60; step++)
            {
                switch (random.Next(6))
                {
                    // Every letter is another one, so the box says which key it is at.
                    case 0 or 1: agent.Type(((char)(0x4e00 + next++)).ToString()); break;
                    case 2: agent.Type(random.Next(3) switch { 0 => " ", 1 => "\x1b\r", _ => "\u00e9" + (char)(0x4e00 + next++) }); break;
                    case 3: agent.Read(random.Next(1, 4)); break;
                    case 4: agent.Draw(); break;
                    default: agent.Pass(TimeSpan.FromMilliseconds(20)); break;
                }
                if (agent.Echo.Shown is null || !agent.Echo.Follows) continue;
                Assert.True(agent.OnWindow == agent.Typed, $"seed {seed} step {step}: shows {agent.OnWindow}, typed {agent.Typed}");
            }
            agent.Read();
            agent.Draw();
            agent.Pass(TimeSpan.FromSeconds(3));
            agent.Draw();
            Assert.False(agent.Echo.Pending, $"seed {seed}: still waiting after everything was read and drawn");
        }
    }

    [Fact]
    public void ALongPromptOfSeveralLines_IsFollowedThroughTheBoxsOwnWrapping()
    {
        var agent = new LateAgent();
        agent.Type("Please rename the invoice total everywhere it is used, ", "then run the tests", "\x1b\r", "and tell me what changed");
        agent.Read(60);
        agent.Draw();
        Assert.Equal(1, agent.Through); // 60 characters are in the middle of the second input
        agent.Read();
        agent.Draw();
        Assert.Equal(4, agent.Through);
        Assert.True(agent.Echo.Follows);
        Assert.Equal(agent.Typed, agent.OnWindow);
    }

    [Fact]
    public void TheHintInAnEmptyBox_IsNotText_AndEnterLeavesItEmpty()
    {
        var agent = new LateAgent { Hint = true };
        agent.Draw();
        Assert.Equal("", agent.Field.Text);
        agent.Type("g", "o", "\r");
        agent.Draw();
        Assert.Equal(0, agent.Through); // empty as before: that is no sign that the Enter came through
        agent.Read();
        agent.Draw();
        Assert.Equal(3, agent.Through);
    }

    [Fact]
    public void APasteTheProgramFoldsUp_IsCountedAndNotDrawn_AndEndsWhenItWasRead()
    {
        var agent = new LateAgent { Collapses = true };
        agent.Type("x");
        agent.Read();
        agent.Draw();
        agent.Type(new string('p', 60));
        Assert.True(agent.Echo.Follows);
        agent.Read();
        agent.Draw();
        Assert.False(agent.Echo.Pending);
    }

    [Fact]
    public void AKeyTheProgramReadsAndIgnores_IsNotWaitedForForever()
    {
        var agent = new LateAgent();
        agent.Type("a");
        agent.Read();
        agent.Draw();
        agent.Type("\x1b[A");
        agent.Read(); // the fake takes the arrow for letters; it draws nothing of it
        agent.Pass(TypedEcho.Ignored);
        agent.Pass(TypedEcho.IgnoredInField);
        Assert.False(agent.Echo.Pending);
    }

    /// <summary>The program has read the letter, and its redraw arrives in two parts: with no box on the screen nothing is shown yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARedrawCutInTwo_NeitherShowsTheLetterEarly_NorLosesTheProof(bool kernelSays)
    {
        var agent = new LateAgent { KernelSays = kernelSays };
        agent.Type("h");
        agent.Read();
        agent.DrawFirstPart();
        agent.Pass(TypedEchoWatch.Every);
        Assert.Equal(0, agent.Through);
        agent.Draw();
        Assert.Equal(1, agent.Through);
        Assert.True(agent.Echo.Echoes(agent.Field));
        // And with a box that has shown letters before.
        agent.Type("i");
        agent.Read();
        agent.DrawFirstPart();
        Assert.Equal(1, agent.Through);
        agent.Draw();
        Assert.Equal(2, agent.Through);
        Assert.True(agent.Echo.Echoes(agent.Field));
    }

    /// <summary>Between the two parts an agent started without a shell seems to have a command line: the row its cursor is in.</summary>
    [Fact]
    public void ARowThatIsNoBox_InTheMiddleOfARedraw_IsNotTheAnswerToALetter()
    {
        var agent = new LateAgent();
        agent.Type("h");
        agent.Read();
        agent.Echo.Look(new("* Working", 0, 9, 0, 40, 16, "* Working", Box: false, Inside: false), unread: 0, echoed: false, drew: true, agent.Now);
        Assert.Equal(0, agent.Through);
        agent.Draw();
        Assert.True(agent.Echo.Echoes(agent.Field));
        Assert.False(agent.Echo.LineHides);
    }

    /// <summary>The box is gone for good: a question took its place, or the program ended.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABoxThatDoesNotComeBack_IsNotWaitedForForever(bool late)
    {
        var agent = new LateAgent();
        agent.Type("h");
        if (late) agent.Pass(TimeSpan.FromSeconds(2));
        agent.Read();
        agent.DrawFirstPart();
        Assert.True(agent.Echo.Pending);
        Assert.InRange(WaitedFor(agent), TimeSpan.Zero, late ? TypedEcho.Ignored : Unnoticed);
    }

    /// <summary>"/model", Enter: a menu takes the place of the box. At normal speed the Enter is never called late.</summary>
    [Fact]
    public void AnEnterThatTakesTheBoxAway_IsDoneBeforeTheWindowCallsItLate()
    {
        var agent = new LateAgent();
        agent.Type("\r");
        agent.Pass(TimeSpan.FromMilliseconds(30));
        agent.Read();
        agent.DrawFirstPart();
        // The watch looks every so often, so its first look may come just too early.
        agent.Pass(TypedEcho.SettlePrompt - TimeSpan.FromMilliseconds(1));
        Assert.True(agent.Echo.Pending);
        agent.Pass(TypedEchoWatch.Every);
        Assert.False(agent.Echo.Pending);
        Assert.InRange(agent.Now - new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.Zero, Unnoticed);
    }

    /// <summary>Something else is there for good, with the cursor on an empty row that reads like the empty box did.</summary>
    [Fact]
    public void AnEmptyRowWhereTheBoxWas_IsNotWaitedForLonger()
    {
        var agent = new LateAgent();
        agent.Type("h");
        agent.Read();
        var row = new TypingField("", 0, 0, 0, 40, 16, "", Box: false, Inside: false);
        agent.Echo.Look(row, unread: 0, echoed: false, drew: true, agent.Now);
        Assert.True(agent.Echo.Pending);
        agent.Echo.Look(row, unread: 0, echoed: false, drew: false, agent.Now + TypedEcho.Settle);
        Assert.False(agent.Echo.Pending);
    }

    /// <summary>A look between an Enter's number and its write finds nothing unread. The next one, with the Enter unread, takes that back.</summary>
    [Fact]
    public void AnEnterThatIsUnreadWhileTheBoxIsAway_IsNotAnswered()
    {
        static TypingField Box(string text) => new(text, 3, 2 + text.Length, 2, 80, 24, "\u276f " + text, Box: true, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "\r"u8, Box("a"), now);
        echo.Look(null, unread: 0, echoed: false, drew: true, now);
        echo.Look(null, unread: 1, echoed: false, drew: false, now);
        echo.Typed(new TypedName("page", 1, 2, false), "k"u8, null, now);
        for (var i = 0; i < 5; i++) echo.Look(Box("a"), unread: 2, echoed: false, drew: true, now += TypedEcho.IgnoredInField);
        Assert.True(echo.ActsPending);
        Assert.Equal(0, echo.Shown!.Value.Through);
    }

    /// <summary>What a window calls late (SHOW_MS), less the time to say so.</summary>
    private static readonly TimeSpan Unnoticed = TimeSpan.FromMilliseconds(240);

    /// <summary>Looks as the watch does while <paramref name="agent"/> does nothing, and says how long keys were waited for.</summary>
    private static TimeSpan WaitedFor(LateAgent agent)
    {
        var waited = TimeSpan.Zero;
        while (agent.Echo.Pending && waited < TimeSpan.FromSeconds(10))
        {
            agent.Pass(TypedEchoWatch.Every);
            waited += TypedEchoWatch.Every;
        }
        return waited;
    }

    /// <summary>At normal speed nothing may appear, for a key that does nothing either.</summary>
    [Theory]
    [InlineData("\x7f", false)]
    [InlineData("\x1b[A", false)]
    [InlineData("\x1b", false)]
    [InlineData("\r", false)]
    [InlineData("l", true)]
    public void AKeyAnUnhurriedProgramIgnores_IsDoneBeforeTheWindowCallsItLate(string key, bool draws)
    {
        var agent = new LateAgent { Ignores = true };
        agent.Type(key);
        agent.Read();
        if (draws) agent.Draw();
        Assert.InRange(WaitedFor(agent), TimeSpan.Zero, Unnoticed);
    }

    /// <summary>A letter held down in vim mode: the box draws each time and never shows one.</summary>
    [Fact]
    public void AHeldKeyTheBoxDoesNotShow_IsNeverLate()
    {
        var agent = new LateAgent { Ignores = true };
        var typedAt = new List<DateTime>();
        for (var i = 0; i < 100; i++)
        {
            agent.Type("l");
            typedAt.Add(agent.Now);
            agent.Read();
            agent.Draw();
            agent.Pass(TimeSpan.FromMilliseconds(33));
            if (agent.Echo.Pending) Assert.InRange(agent.Now - typedAt[(int)agent.Through], TimeSpan.Zero, Unnoticed);
        }
    }

    /// <summary>"/exit", Enter, "sudo -i", Enter, a password: typed blind into an agent that has read none of it.</summary>
    [Fact]
    public void BehindAnEnterThatIsNotAnswered_NothingIsProven()
    {
        var agent = new LateAgent();
        agent.Type("/exit");
        Assert.False(agent.Echo.ActsPending);
        agent.Read();
        agent.Draw();
        agent.Type("\r");
        agent.Draw();
        Assert.True(agent.Echo.ActsPending);
        agent.Type("s", "u");
        Assert.True(agent.Echo.ActsPending);
        agent.Read(1);
        agent.Draw();
        Assert.False(agent.Echo.ActsPending);
        Assert.Equal(2, agent.Through);
        // A new line in the box and a letter taken back submit nothing.
        agent.Type("\x1b\r", "\x7f");
        Assert.False(agent.Echo.ActsPending);
    }

    [Fact]
    public void AnEnterThatWasNeverAnswered_LeavesTheBoxUnproven()
    {
        var agent = new LateAgent();
        agent.Type("a");
        agent.Read();
        agent.Draw();
        Assert.True(agent.Echo.BoxEchoes);
        agent.Ignores = true;
        agent.Type("\r");
        agent.Read();
        agent.Pass(TimeSpan.FromSeconds(1));
        agent.Pass(TypedEcho.IgnoredInField);
        Assert.False(agent.Echo.Pending);
        Assert.False(agent.Echo.BoxEchoes);
    }

    [Fact]
    public void AKeyAStoppedProgramIsNeverGiven_IsDone()
    {
        var echo = new TypedEcho();
        echo.Typed(new TypedName("page", 1, 1, false), "\x03"u8, null, DateTime.UnixEpoch);
        echo.Spent(new TypedName("page", 1, 1, false));
        Assert.Equal(1, echo.Shown!.Value.Through);
        Assert.False(echo.Pending);
    }

    /// <summary>Windows, macOS: nobody can say what was read. The box still can.</summary>
    [Fact]
    public void WithoutTheKernelsWord_TheBoxDecides_AndASilentProgramIsWaitedFor()
    {
        var agent = new LateAgent { KernelSays = false };
        agent.Type("a", "b");
        agent.Pass(TimeSpan.FromSeconds(20));
        Assert.Equal(0, agent.Through);
        agent.Read();
        agent.Draw();
        Assert.Equal(2, agent.Through);
    }

    [Fact]
    public void AProgramWithNoFieldToRead_IsWaitedForUntilItReads()
    {
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "j"u8, null, now);
        echo.Look(null, unread: 1, echoed: false, drew: true, now.AddMinutes(1));
        Assert.Equal(0, echo.Shown!.Value.Through);
        echo.Look(null, unread: 0, echoed: false, drew: false, now.AddMinutes(2));
        Assert.Equal(1, echo.Shown!.Value.Through);
    }

    /// <summary><c>stty -echo</c> at the shell: its line leaves out what is typed, so nothing may be drawn there either.</summary>
    [Fact]
    public void AShellLineThatLeavesALetterOut_Hides_UntilItShowsOne()
    {
        static TypingField Line(string text) => new(text, 0, text.Length, 0, 80, 24, text, Box: false, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "x"u8, Line("$ "), now);
        echo.Look(Line("$ "), unread: 0, echoed: false, drew: false, now);
        Assert.False(echo.LineHides);
        echo.Look(Line("$ "), unread: 0, echoed: false, drew: false, now += TypedEcho.IgnoredInField);
        Assert.True(echo.LineHides);
        echo.Typed(new TypedName("page", 1, 2, false), "y"u8, Line("$ "), now);
        echo.Look(Line("$ y"), unread: 0, echoed: false, drew: true, now);
        Assert.False(echo.LineHides);
    }

    /// <summary>
    /// After a slow link's pause several keys come at once, and the shell has echoed more of them than were looked at. The place of the
    /// next letter is behind the space, so the space is shown: a window would draw it a second time.
    /// </summary>
    [Fact]
    public void ASpaceAShellLineShows_IsShown_WithTheLetterInFrontOfItAndAlone()
    {
        static TypingField Line(string row) => new(row.TrimEnd(), 0, row.Length, 0, 80, 24, row.TrimEnd(), Box: false, Inside: false)
            { Blanks = row.Length - row.TrimEnd().Length };
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        foreach (var (key, i) in "k  b".Select((c, i) => (c, i))) echo.Typed(new TypedName("page", 1, i + 1, false), [(byte)key], Line("$ quic"), now);
        echo.Look(Line("$ quick "), unread: 1, echoed: false, drew: true, now);
        Assert.Equal(2, echo.Shown!.Value.Through);
        echo.Look(Line("$ quick  "), unread: 1, echoed: false, drew: true, now);
        Assert.Equal(3, echo.Shown!.Value.Through);
        echo.Look(Line("$ quick  b"), unread: 0, echoed: false, drew: true, now);
        Assert.False(echo.Pending);
        Assert.False(echo.LineHides);

        // A space and a Backspace that nobody has read look like the line as it is.
        echo.Typed(new TypedName("page", 1, 5, false), " "u8, Line("$ quick  b"), now);
        echo.Typed(new TypedName("page", 1, 6, false), "\x7f"u8, Line("$ quick  b"), now);
        echo.Look(Line("$ quick  b"), unread: 2, echoed: false, drew: false, now);
        Assert.Equal(4, echo.Shown!.Value.Through);
    }

    /// <summary>
    /// An agent's box is redrawn with a letter and the space behind it at once, or a shell's line goes on in a new row there. Until the
    /// space is counted, the place behind it is not the place behind the letter.
    /// </summary>
    [Theory]
    [InlineData(true, "❯ quick", 1)]
    [InlineData(false, "", 0)]
    public void APlaceBehindASpaceThatIsNotCounted_IsNotGiven(bool box, string before, int blanks)
    {
        var start = new TypingField(box ? "quic" : "$ quic", 0, 6, 2, 80, 24, box ? "❯ quic" : "$ quic", box, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        foreach (var (key, i) in "k w".Select((c, i) => (c, i))) echo.Typed(new TypedName("page", 1, i + 1, false), [(byte)key], start, now);
        echo.Look(start with { Text = start.Text + "k", Before = before, Blanks = blanks }, unread: 1, echoed: false, drew: true, now);
        Assert.Equal(1, echo.Shown!.Value.Through);
        Assert.False(echo.Follows);
        echo.Look(start with { Text = start.Text + "k w", Before = before + " w", Blanks = 0 }, unread: 0, echoed: false, drew: true, now);
        Assert.False(echo.Pending);
        Assert.True(echo.Follows);
    }

    /// <summary>The same with a sign in place of each letter.</summary>
    [Fact]
    public void AShellLineThatShowsSomethingElseForALetter_Hides()
    {
        static TypingField Line(string text) => new(text, 0, text.Length, 0, 80, 24, text, Box: false, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "x"u8, Line("$ "), now);
        echo.Look(Line("$ *"), unread: 0, echoed: false, drew: true, now);
        echo.Look(Line("$ *"), unread: 0, echoed: false, drew: true, now += TypedEcho.IgnoredInField);
        Assert.False(echo.Pending);
        Assert.True(echo.LineHides);
    }

    /// <summary>A password that begins with the very sign the box shows for each letter: the box holds what was typed, and proves nothing.</summary>
    [Fact]
    public void APasswordThatBeginsWithTheMaskSign_IsNoProof()
    {
        static TypingField Box(string text) => new(text, 3, 2 + text.Length, 2, 80, 24, "\u276f " + text, Box: true, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "h"u8, Box(""), now);
        echo.Look(Box("h"), unread: 0, echoed: false, drew: true, now);
        Assert.True(echo.Echoes(Box("h")));
        // The same box, now empty and for a password.
        echo.Typed(new TypedName("page", 1, 2, false), "*"u8, Box(""), now);
        echo.Look(Box("*"), unread: 0, echoed: false, drew: true, now);
        Assert.False(echo.Pending);
        Assert.False(echo.Echoes(Box("*")));
    }

    /// <summary>Letters show in the window only in a box that is known to be for messages. Everything else gets a count.</summary>
    [Theory]
    [InlineData("claude", "\u276f", "", "\u273b Working\u2026 (12s \u00b7 \u2191 1.2k tokens)", "? for shortcuts", true)]
    [InlineData("claude", "\u276f", "ry \"fix lint errors\"", "", "Claude Code in ~/code/key/app", true)]
    [InlineData("claude", "\u276f", "", "Paste your API key", "", false)]
    [InlineData("claude", "\u276f", "", "Password", "", false)]
    [InlineData("claude", "\u276f", "nter the code", "", "", false)]
    [InlineData("claude", "\u276f", "", "", "Your PIN is not stored", false)]
    [InlineData("claude", ">", "", "", "", false)]
    [InlineData("claude", "Token:", "", "", "", false)]
    [InlineData("codex", "\u276f", "", "", "", false)]
    [InlineData("agy", ">", "", "", "", false)]
    [InlineData("copilot", "\u276f", "", "", "", false)]
    public void OnlyAKnownMessageBoxWithNoWordOfASecretNearIt_IsOne(string agent, string sign, string hint, string above, string below, bool known)
    {
        var screen = new PtyScreen("boxes", 60, 12);
        var rule = new string('\u2500', 59);
        screen.Feed(Encoding.UTF8.GetBytes(string.Join("\r\n", above, "", rule,
            $"{sign} \x1b[7m{(hint.Length > 0 ? "T" : " ")}\x1b[0;2m{hint}\x1b[0m", rule, "  " + below)));
        Assert.Equal(known, screen.TryAgentBox(agent)!.Value.Message);
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY:", true)]
    [InlineData("Enter GITHUB_TOKEN", true)]
    [InlineData("Password/token:", true)]
    [InlineData("apikey", true)]
    [InlineData("authToken", true)]
    [InlineData("Your 2FA number", true)]
    [InlineData("Step 2 token:", true)]
    [InlineData("exit code 1", true)]
    [InlineData("Enter pass phrase for id_rsa:", true)]
    [InlineData("accessKey:", true)]
    [InlineData("passkey:", true)]
    [InlineData("TOTP:", true)]
    [InlineData("Enter your Claude code:", true)]
    [InlineData("Kennwort /PIN:", true)]
    [InlineData("Login /token:", true)]
    [InlineData("Enter 2 tokens:", true)]
    [InlineData("Welcome to Claude Code", false)]
    [InlineData("/srv/token/app", false)]
    [InlineData("\u273b Working (12s \u00b7 \u2191 1.2k tokens)", false)]
    [InlineData("Claude Code in ~/code/key/app", false)]
    [InlineData("me@host:~/token$", false)]
    [InlineData("keyboard shortcuts, encoded", false)]
    [InlineData("", false)]
    public void AWordForASecret_IsFoundInNamesToo_AndNotInPathsOrCounts(string text, bool found) =>
        Assert.Equal(found, ActivityClassifier.MentionsSecret(text));

    /// <summary>The program answers an arrow, a Tab or an Escape with a box that holds a label.</summary>
    [Fact]
    public void ABoxWhoseTextAnotherKeyChanged_NeedsANewProof()
    {
        static TypingField Box(string text) => new(text, 3, 2 + text.Length, 2, 80, 24, "\u276f " + text, Box: true, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "h"u8, Box(""), now);
        echo.Look(Box("h"), unread: 0, echoed: false, drew: true, now);
        Assert.True(echo.Echoes(Box("h")));
        echo.Typed(new TypedName("page", 1, 2, false), "\x1b[A"u8, Box("h"), now);
        echo.Look(Box("Token:"), unread: 0, echoed: false, drew: true, now);
        echo.Look(Box("Token:"), unread: 0, echoed: false, drew: true, now += TypedEcho.IgnoredInField);
        Assert.False(echo.Pending);
        Assert.False(echo.Echoes(Box("Token:")));
        Assert.True(echo.BoxDiffers);
    }

    /// <summary>A Backspace in the empty box changes nothing, so a text that is there after it came from the program.</summary>
    [Fact]
    public void ALabelThatComesWithABackspace_NeedsANewProof()
    {
        static TypingField Box(string text) => new(text, 3, 2 + text.Length, 2, 80, 24, "\u276f " + text, Box: true, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "h"u8, Box(""), now);
        echo.Look(Box("h"), unread: 0, echoed: false, drew: true, now);
        echo.Typed(new TypedName("page", 1, 2, false), "\x7f"u8, Box("h"), now);
        echo.Look(Box(""), unread: 0, echoed: false, drew: true, now);
        Assert.True(echo.Echoes(Box("")));
        echo.Typed(new TypedName("page", 1, 3, false), "\x7f"u8, Box(""), now);
        echo.Look(Box("Token:"), unread: 0, echoed: false, drew: true, now);
        Assert.False(echo.Pending);
        Assert.False(echo.Echoes(Box("Token:")));
    }

    /// <summary>A label in the box itself, as plain text: the letter typed behind it shows, and it is a secret all the same.</summary>
    [Fact]
    public void ABoxWithAWordForASecretInIt_IsNotProvenByALetter_UntilItWasEmpty()
    {
        static TypingField Box(string text) => new(text, 3, 2 + text.Length, 2, 80, 24, "\u276f " + text, Box: true, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        void Type(string key, long seq, TypingField before, TypingField after)
        {
            echo.Typed(new TypedName("page", 1, seq, false), Encoding.UTF8.GetBytes(key), before, now);
            echo.Look(after, unread: 0, echoed: false, drew: true, now);
            Assert.False(echo.Pending);
        }
        Type("h", 1, Box("Password: "), Box("Password: h"));
        Assert.False(echo.Echoes(Box("Password: h")));
        // The user's own words are no label.
        Type("fix the code", 2, Box(""), Box("fix the code"));
        Assert.True(echo.Echoes(Box("fix the code")));
        Type("s", 3, Box("fix the code"), Box("fix the codes"));
        Assert.True(echo.Echoes(Box("fix the codes")));
    }

    /// <summary>An agent asks for an API key in the box it reads prompts in: with a sign for each letter, or with another sign in front.</summary>
    [Fact]
    public void ABoxThatShowsSomethingElseForALetter_OrHasAnotherSign_IsNotTheOneThatShowedLetters()
    {
        static TypingField Box(string sign, string text) => new(text, 3, 2 + text.Length, 2, 80, 24, sign + " " + text, Box: true, Inside: false);
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        void Type(string key, long seq, TypingField before, TypingField after)
        {
            echo.Typed(new TypedName("page", 1, seq, false), Encoding.UTF8.GetBytes(key), before, now);
            echo.Look(after, unread: 0, echoed: false, drew: true, now);
            echo.Look(after, unread: 0, echoed: false, drew: true, now += TypedEcho.IgnoredInField);
            Assert.False(echo.Pending);
        }

        Type("h", 1, Box("\u276f", ""), Box("\u276f", "h"));
        Assert.True(echo.Echoes(Box("\u276f", "h")));
        Assert.True(echo.Echoes(Box("\u276f", "")));
        Assert.False(echo.Echoes(Box("Key:", "")));

        Type("s", 2, Box("\u276f", ""), Box("\u276f", "*"));
        Assert.False(echo.Echoes(Box("\u276f", "*")));
        Assert.False(echo.Echoes(Box("\u276f", "")));
        Assert.True(echo.BoxDiffers);
        // The password contains the very sign.
        Type("*", 3, Box("\u276f", "*"), Box("\u276f", "**"));
        Assert.False(echo.Echoes(Box("\u276f", "**")));
        Assert.True(echo.BoxDiffers);
        Type("i", 4, Box("\u276f", ""), Box("\u276f", "i"));
        Assert.True(echo.Echoes(Box("\u276f", "i")));
        Assert.False(echo.BoxDiffers);

        // A program types here while a key is on its way: a sign in its place would go unseen.
        echo.Typed(new TypedName("page", 1, 7, false), "k"u8, Box("\u276f", "j"), now);
        echo.TypedByAnother();
        Assert.False(echo.BoxEchoes);
        Assert.True(echo.BoxDiffers);
        echo.Look(Box("\u276f", "jk"), unread: 0, echoed: false, drew: true, now += TypedEcho.IgnoredInField);
        Type("l", 8, Box("\u276f", ""), Box("\u276f", "l"));
        Assert.True(echo.BoxEchoes);

        // Another box with words of its own in it: not what the last key left there.
        Assert.False(echo.Echoes(Box("\u276f", "Paste your key")));
        echo.Typed(new TypedName("page", 1, 9, false), "s"u8, Box("\u276f", "Paste your key"), now);
        Assert.False(echo.BoxEchoes);
    }

    [Fact]
    public void AKeyThatWasRefused_IsNotCalledShown()
    {
        var echo = new TypedEcho();
        var now = DateTime.UnixEpoch;
        echo.Typed(new TypedName("page", 1, 1, false), "a"u8, null, now);
        echo.NotWritten(new TypedName("page", 1, 1, false));
        echo.Look(null, unread: 0, echoed: false, drew: true, now);
        Assert.Equal(0, echo.Shown!.Value.Through);
    }
}
