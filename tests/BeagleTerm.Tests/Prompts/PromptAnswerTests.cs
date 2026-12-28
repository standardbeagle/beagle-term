using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Prompts;

/// <summary>
/// <c>process.answerPrompt</c> against a played program: a menu that moves its highlight on an arrow and takes the highlighted
/// choice on Enter. No agent runs.
/// </summary>
public sealed class PromptAnswerTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string Rule = "────────────────────────────────────────";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private ProcessRpcHandler _processes;
    private readonly Program _program = new();
    private ManagedProcess _term;
    private readonly (ServerClient Client, WireCapture Wire) _window;
    private long _id;
    /// <summary>The claude under a shell has ended; the shell runs on.</summary>
    private volatile bool _agentQuit;
    /// <summary>
    /// Time passes only in <see cref="RunUntilAsync"/> and while a press is answered, and not while the daemon has yet to read what
    /// the program drew. A slow machine therefore never uses up the time the daemon gives the program.
    /// </summary>
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    public PromptAnswerTests()
    {
        _window = Client(window: true);
        (_processes, _term) = Daemon("p-ask-" + Guid.NewGuid().ToString("N")[..8]);
        _term.AttachAndStartReading(null);
        _processes.SeedProcessForTest(_term);
    }

    /// <summary>One daemon and its half of the program's terminal, which it does not read yet.</summary>
    private (ProcessRpcHandler, ManagedProcess) Daemon(string id, string command = "claude") =>
        (new ProcessRpcHandler(new(), _clients) { ActivityClock = _clock }, new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-ask", Kind = ProcessKind.Pty, Command = command,
            Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _program, onExited: null, hasScreen: true)
        {
            ProcessTable = () => command == "claude" ? [] : _agentQuit ? [new(Program.ShellPid, 1, command, [])]
                : [new(Program.ShellPid, 1, command, []), new(Program.ShellPid + 1, Program.ShellPid, "claude", [])],
            StatusClock = _clock,
        });

    public void Dispose() => _term.Dispose();

    private (ServerClient Client, WireCapture Wire) Client(bool window)
    {
        var made = WireCapture.NewClient();
        _clients[made.Client.Id] = made.Client;
        if (window) Assert.True(made.Client.TryDeclareWindow());
        return made;
    }

    /// <summary>
    /// Lets the test clock run in small steps until <paramref name="done"/>; it stands still again once that holds. A question is
    /// only read when its terminal has been quiet for a moment, so waiting for one takes time too.
    /// </summary>
    private Task RunUntilAsync(Func<bool> done) => UntilAsync(() =>
    {
        if (done()) return true;
        if (_program.DrawnIsRead) _clock.Advance(TimeSpan.FromMilliseconds(20));
        return false;
    });

    private bool OnScreen() => _term.WatchFrame(styles: false) is { } f && PromptReader.Read("claude", f.Frame) is not null;

    private PromptView? Shown() => _processes.ProjectTerminalOf(_term).Prompt;

    private async Task<PromptView> AskAsync(string subject = "make release", string[]? choices = null, int highlighted = 0)
    {
        _program.Ask(subject, choices ?? ["Yes", "Yes, and don't ask again", "No"], highlighted);
        PromptView? seen = null;
        await RunUntilAsync(() => (seen = Shown()) is not null && (seen.Detail.Contains(subject) || seen.Detail.Contains("  " + subject)));
        return seen!;
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "never came true");
            await Task.Delay(5);
        }
    }

    /// <summary>Null when it was sent, else the reason it was refused.</summary>
    private async Task<string?> PressAsync(PromptView prompt, string label, ServerClient? by = null, WireCapture? wire = null)
    {
        var choice = prompt.Choices.Single(c => c.Label == label);
        return Reason(await SendAsync(new { processId = _term.Id, promptId = prompt.Id, choice = choice.Index, label }, by, wire));
    }

    private async Task<JsonElement> SendAsync(object args, ServerClient? by = null, WireCapture? wire = null)
    {
        var id = Interlocked.Increment(ref _id);
        var handled = _processes.HandleAsync("process.answerPrompt", by ?? _window.Client,
            new JsonRpcRequest((int)id, "process.answerPrompt", JsonSerializer.SerializeToElement(args)), CancellationToken.None);
        await RunUntilAsync(() => handled.IsCompleted);
        await handled;
        return await (wire ?? _window.Wire).ReplyAsync(id, Bound);
    }

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    [Theory]
    [InlineData("Yes", "\r")]
    [InlineData("No", "\u001b[B\u001b[B\r")]
    public async Task APress_ChoosesThatChoice_AndNothingElse(string label, string typed)
    {
        var prompt = await AskAsync();
        Assert.Null(await PressAsync(prompt, label));
        Assert.Equal([("make release", label)], _program.Heard);
        Assert.Equal(typed, _program.Typed);
        Assert.Null(Shown());
    }

    [Fact]
    public async Task AChoiceAboveTheHighlight_IsReached_InAProgramThatWantsApplicationArrows()
    {
        _program.AppCursor = true;
        var prompt = await AskAsync(highlighted: 2);
        Assert.Null(await PressAsync(prompt, "Yes"));
        Assert.Equal([("make release", "Yes")], _program.Heard);
        Assert.Equal("\u001bOA\u001bOA\r", _program.Typed);
    }

    [Fact]
    public async Task TheFolderQuestion_SaysWhatEachAnswerDoes_AndKeepsTheProgramsOwnWords()
    {
        _program.IsTrust = true;
        var prompt = await AskAsync("/work/demo", ["No, exit", "Yes, I trust this folder"]);
        Assert.Equal("Trust this folder?", prompt.Question);
        Assert.Equal([("Yes, I trust this folder", 1, "Trust folder"), ("No, exit", 0, "Don't trust, stop Claude")],
            prompt.Choices.Select(c => (c.Label, c.Index, c.Title!)));
        Assert.All(prompt.Choices, c => Assert.False(string.IsNullOrEmpty(c.Effect)));
        Assert.Contains("will not ask again", prompt.Choices[0].Effect);

        Assert.Null(await PressAsync(prompt, "No, exit"));
        Assert.Equal([("/work/demo", "No, exit")], _program.Heard);
    }

    [Fact]
    public async Task ASetupQuestion_IsAnsweredInTheProgramsOwnWords_AndIsNoPermission()
    {
        _program.Title = PromptReaderTests.Entries;
        var prompt = await AskAsync("Adds to your settings.", ["Add to them", "Start fresh", "Cancel"]);
        Assert.True(prompt.IsSetup);
        Assert.Equal(PromptReaderTests.Entries, prompt.Question);
        Assert.Equal([("Add to them", null, null), ("Start fresh", null, null), ("Cancel", null, null)], prompt.Choices.Select(c => (c.Label, c.Title, c.Effect)));

        Assert.Null(await PressAsync(prompt, "Cancel"));
        Assert.Equal([("Adds to your settings.", "Cancel")], _program.Heard);
    }

    [Fact]
    public async Task OnlyTheUsersWindow_MayPress()
    {
        var prompt = await AskAsync();
        var (agent, wire) = Client(window: false);
        Assert.Equal("not-window", await PressAsync(prompt, "Yes", agent, wire));
        Assert.Equal("", _program.Typed);
    }

    [Fact]
    public async Task AQuestionThatChangedSinceItWasDrawn_HearsNothing()
    {
        var drawn = await AskAsync();
        await AskAsync("rm -rf build");
        Assert.Equal("changed", await PressAsync(drawn, "Yes"));
        Assert.Equal("", _program.Typed);
    }

    [Fact]
    public async Task TheSameWordsAskedAgain_AreANewQuestion()
    {
        var first = await AskAsync();
        Assert.Null(await PressAsync(first, "Yes"));
        await RunUntilAsync(() => _term.AnsweredPrompt!.Left);
        var second = await AskAsync(highlighted: 2);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("answered", await PressAsync(first, "Yes"));
        Assert.Single(_program.Heard);
        Assert.Null(await PressAsync(second, "No"));
        Assert.Equal("changed", await PressAsync(first, "Yes"));
        Assert.Equal(2, _program.Heard.Count);
    }

    [Fact]
    public async Task AKeyFromAnyoneSinceItWasDrawn_MakesItOld()
    {
        var drawn = await AskAsync();
        _term.WriteInput(Convert.ToBase64String("\u001b[B"u8), fromUser: true);
        await RunUntilAsync(() => Shown() is { } now && now.Id != drawn.Id);
        Assert.Equal("changed", await PressAsync(drawn, "Yes"));
        Assert.Empty(_program.Heard);
    }

    [Fact]
    public async Task TwoDevicesAtOnce_AreHeardOnce()
    {
        var prompt = await AskAsync();
        var phone = Client(window: true);
        var both = await Task.WhenAll(PressAsync(prompt, "Yes"), PressAsync(prompt, "No", phone.Client, phone.Wire));
        Assert.Single(_program.Heard);
        Assert.Equal(1, both.Count(r => r is null));
        Assert.Contains(both, r => r is "answered" or "changed");
    }

    [Fact]
    public async Task OtherWordsThanTheChoiceHas_AreRefused()
    {
        var prompt = await AskAsync();
        Assert.Equal("changed", Reason(await SendAsync(new { processId = _term.Id, promptId = prompt.Id, choice = 0, label = "No" })));
        Assert.Equal("changed", Reason(await SendAsync(new { processId = _term.Id, promptId = prompt.Id, choice = 9, label = "Yes" })));
        Assert.Equal("bad-request", Reason(await SendAsync(new { processId = _term.Id, promptId = prompt.Id, label = "Yes" })));
        Assert.Equal("exited", Reason(await SendAsync(new { processId = "p-gone", promptId = prompt.Id, choice = 0, label = "Yes" })));
        Assert.Equal("", _program.Typed);
    }

    [Fact]
    public async Task AProgramThatDoesNotMoveItsHighlight_IsNeverSentEnter()
    {
        _program.IgnoresArrows = true;
        var prompt = await AskAsync();
        Assert.Equal("not-moved", await PressAsync(prompt, "No"));
        Assert.Empty(_program.Heard);
        Assert.DoesNotContain("\r", _program.Typed);
    }

    /// <summary>
    /// The program was busy and has not read the arrow of the refused press. An Enter typed now would be read after that arrow and
    /// take the choice below the one the user pressed.
    /// </summary>
    [Fact]
    public async Task APressBesideAnArrowTheProgramHasNotRead_NeverChoosesAnother()
    {
        _program.Busy = true;
        Assert.Equal("not-moved", await PressAsync(await AskAsync(), "No"));
        var second = await PressAsync(Shown()!, "Yes");
        _program.ReadsItsKeys();
        Assert.Empty(_program.Heard);
        Assert.Equal("not-moved", second);

        await RunUntilAsync(() => _term.UnseenArrow is null);
        Assert.Null(await PressAsync(Shown()!, "Yes"));
        Assert.Equal([("make release", "Yes")], _program.Heard);
        Assert.Equal("\u001b[B\u001b[A\r", _program.Typed);
    }

    /// <summary>
    /// A resize takes the question off the screen, but the program has not read its arrow; what it printed while the question was
    /// up (<paramref name="printedBefore"/>) does not say otherwise.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResize_DoesNotMakeAnUnreadArrowRead(bool printedBefore)
    {
        _program.Busy = true;
        Assert.Equal("not-moved", await PressAsync(await AskAsync(), "No"));
        if (printedBefore)
        {
            _program.DrawAgain();
            await PassAsync();
        }
        _term.Resize(100, 4);
        Assert.False(OnScreen());
        await PassAsync();
        Assert.NotNull(_term.UnseenArrow);
    }

    /// <summary>Longer than a question must be away for the daemon to believe that it has gone.</summary>
    private Task PassAsync()
    {
        var later = _clock.GetUtcNow() + 3 * ProcessRpcHandler.PromptAwayFor;
        return RunUntilAsync(() => _clock.GetUtcNow() >= later);
    }

    /// <summary>The next daemon may already have its copy of the terminal: a key from this one would be a key it does not know of.</summary>
    [Fact]
    public async Task APressWhileTheTerminalIsHandedOver_TypesNothing()
    {
        var prompt = await AskAsync();
        Assert.True(await _term.FreezeAsync(Bound));
        Assert.Equal("upgrading", await PressAsync(prompt, "No"));
        Assert.Equal("upgrading", await PressAsync(prompt, "Yes"));
        Assert.Equal("", _program.Typed);

        await _term.ThawAsync(); // the upgrade failed
        Assert.Null(await PressAsync(prompt, "Yes"));
        Assert.Equal([("make release", "Yes")], _program.Heard);
    }

    /// <summary>
    /// The next daemon knows of the arrow, also when claude runs under a shell (<paramref name="command"/>): it finds out which
    /// agent runs there only when somebody asks, and until then reads no question on a screen that shows one.
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("bash")]
    public async Task ALiveUpgrade_HandsAnUnreadArrowOver(string command)
    {
        _program.Busy = true;
        Assert.Equal("not-moved", await PressAsync(await AskAsync(), "No"));
        _program.DrawAgain(); // printed after the arrow, which it still has not read
        await PassAsync();

        await UpgradeAsync(command);

        _program.DrawAgain();
        await PassAsync();
        Assert.NotNull(_term.UnseenArrow);
        await RunUntilAsync(() => Shown() is not null);
        Assert.Equal("not-moved", await PressAsync(Shown()!, "Yes"));
        Assert.Empty(_program.Heard);

        // The new daemon sees by itself that the arrow was read.
        _program.ReadsItsKeys();
        await RunUntilAsync(() => _term.UnseenArrow is null);
        Assert.Null(await PressAsync(Shown()!, "Yes"));
        Assert.Equal([("make release", "Yes")], _program.Heard);
    }

    /// <summary>A live upgrade: the next daemon takes the terminal over from what the manifest says, its screen still empty.</summary>
    /// <param name="edit">Changes the manifest on its way.</param>
    private async Task UpgradeAsync(string command = "claude", Action<JsonNode>? edit = null)
    {
        Assert.True(await _term.FreezeAsync(Bound));
        var wire = JsonSerializer.SerializeToNode(_processes.DescribeForHandover(_term, 0, -1, screen: null), HandoverManifest.Json)!;
        edit?.Invoke(wire);
        var handed = wire.Deserialize<HandedProcess>(HandoverManifest.Json)!;
        var (donor, was) = (_processes, _term);
        (_processes, _term) = Daemon(was.Id, command);
        _term.RestoreActivity(handed.Activity, _clock.GetUtcNow().UtcDateTime);
        _processes.AdoptHandedOver(_term, handed);
        donor.ForgetHandedOver(was);
    }

    /// <summary>The daemon reads the terminal as waiting on the user, knows its agent, and offers no buttons all the while.</summary>
    private Task StaysWithoutButtonsAsync() => RunUntilAsync(() =>
    {
        var asks = OnScreen() && _term.CurrentActivity(_clock.GetUtcNow().UtcDateTime)?.State == ActivityClassifier.NeedsInput
            && _term.DetectedAgent is not null;
        Assert.Null(Shown());
        return asks;
    });

    /// <summary>
    /// The program has not read the Enter yet, so its question still stands when the next daemon takes over. A second Enter could
    /// land on its next question. Once the program went on, the same words are a new question here too, with an id of its own.
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("bash")]
    public async Task ALiveUpgrade_HandsAnAnswerOver_ThatTheProgramHasNotRead(string command)
    {
        var first = await AskAsync();
        _program.Busy = true;
        Assert.Null(await PressAsync(first, "Yes"));
        _program.DrawAgain(); // printed after the Enter, which it still has not read
        await PassAsync();

        await UpgradeAsync(command);
        await PassAsync();
        Assert.False(_term.AnsweredPrompt?.Left ?? true, "the next daemon does not hold the answer");
        _program.DrawAgain();
        await StaysWithoutButtonsAsync();
        Assert.Equal("answered", await PressAsync(first, "Yes"));

        _program.ReadsItsKeys();
        Assert.Equal([("make release", "Yes")], _program.Heard);
        await RunUntilAsync(() => _term.AnsweredPrompt!.Left);
        var again = await AskAsync();
        Assert.NotEqual(first.Id, again.Id);
        Assert.Null(await PressAsync(again, "Yes"));
        Assert.Equal("\r\r", _program.Typed);
    }

    /// <summary>The upgrade failed after the terminal was described: the old daemon goes on with the answer it held.</summary>
    [Fact]
    public async Task ALiveUpgradeThatIsCalledOff_KeepsTheAnswer()
    {
        var first = await AskAsync();
        _program.Busy = true;
        Assert.Null(await PressAsync(first, "Yes"));
        Assert.True(await _term.FreezeAsync(Bound));
        _ = _processes.DescribeForHandover(_term, 0, -1, screen: null);
        await _term.ThawAsync();

        _program.DrawAgain();
        await PassAsync();
        await StaysWithoutButtonsAsync();
        Assert.Equal("answered", await PressAsync(first, "Yes"));
        _program.ReadsItsKeys();
        Assert.Equal("\r", _program.Typed);
        await RunUntilAsync(() => _term.AnsweredPrompt!.Left);
    }

    /// <summary>An older server does not say that a question was answered: its question is offered, as it always was.</summary>
    [Fact]
    public async Task ALiveUpgradeFromAnOlderServer_HandsNoAnswer()
    {
        var first = await AskAsync();
        _program.Busy = true;
        Assert.Null(await PressAsync(first, "Yes"));
        await UpgradeAsync(edit: wire => wire["activity"]!.AsObject().Remove("answer"));
        Assert.Null(_term.AnsweredPrompt);
        _program.DrawAgain();
        await RunUntilAsync(() => Shown() is not null);
    }

    /// <summary>
    /// A resize takes the question off the screen, but the program has not read the Enter: the question comes back with the next
    /// drawing, and is still the answered one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResize_DoesNotMakeAnAnsweredQuestionNew(bool printedBefore)
    {
        var first = await AskAsync();
        _program.Busy = true;
        Assert.Null(await PressAsync(first, "Yes"));
        if (printedBefore)
        {
            _program.DrawAgain();
            await PassAsync();
        }
        _term.Resize(100, 4);
        Assert.False(OnScreen());
        await PassAsync();
        Assert.False(_term.AnsweredPrompt!.Left);

        _term.Resize(100, 30);
        _program.DrawAgain();
        await StaysWithoutButtonsAsync();
        Assert.Equal("answered", await PressAsync(first, "Yes"));
    }

    /// <summary>
    /// The answer made claude quit, and the shell it ran under was seen without it before the question had been away for long. The
    /// next claude asks in the same words, which is a new question.
    /// </summary>
    [Fact]
    public async Task TheSameQuestionFromTheNextAgentUnderAShell_IsOffered()
    {
        await UpgradeAsync("bash");
        Assert.Null(await PressAsync(await AskAsync(), "No"));
        _agentQuit = true;
        _term.RunsAnotherAgentThan("claude", _clock.GetUtcNow().UtcDateTime); // looks now
        Assert.Null(_term.DetectedAgent);
        Assert.False(_term.AnsweredPrompt!.Left);
        await RunUntilAsync(() => _term.AnsweredPrompt!.Left);

        _agentQuit = false;
        Assert.Null(await PressAsync(await AskAsync(), "Yes"));
        Assert.Equal([("make release", "No"), ("make release", "Yes")], _program.Heard);
    }

    /// <summary>The user answered in the terminal after a refused press; later the program asks in the same words.</summary>
    [Fact]
    public async Task AQuestionAskedAgain_AfterAnArrowWithoutEffect_CanBeAnswered()
    {
        _program.IgnoresArrows = true;
        Assert.Equal("not-moved", await PressAsync(await AskAsync(), "No"));
        _program.Rest();
        await RunUntilAsync(() => _term.UnseenArrow is null);
        Assert.Null(await PressAsync(await AskAsync(), "Yes"));
        Assert.Equal([("make release", "Yes")], _program.Heard);
    }

    [Fact]
    public async Task AQuestionThatChangesUnderTheArrows_IsNeverSentEnter()
    {
        _program.AsksOnArrow = "rm -rf build";
        var prompt = await AskAsync();
        Assert.Equal("changed", await PressAsync(prompt, "No"));
        Assert.Empty(_program.Heard);
        Assert.DoesNotContain("\r", _program.Typed);
    }

    [Fact]
    public async Task AQuestionThatStaysUpAfterItsAnswer_IsNotOfferedAgain()
    {
        _program.StaysUp = true;
        var prompt = await AskAsync();
        var reply = await SendAsync(new { processId = _term.Id, promptId = prompt.Id, choice = 0, label = "Yes" });
        Assert.False(reply.GetProperty("result").GetProperty("confirmed").GetBoolean());
        Assert.Null(Shown());
        Assert.Equal("answered", await PressAsync(prompt, "Yes"));
        Assert.Single(_program.Heard);
    }

    /// <summary>
    /// The program draws its screen anew: for a moment the question is not there, or half of it, or the terminal reads as working.
    /// It is still the answered question, so it gets no buttons and hears no second answer, however long it stands.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("● Working\r\n")]
    [InlineData(Rule + "\r\n Bash command\r\n   make release\r\n\r\n Do you want to proceed?\r\n ❯ 1. Yes\r\n")]
    public async Task AnAnsweredQuestion_IsNotOfferedAgain_WhenItsScreenFlickers(string frame)
    {
        _program.StaysUp = true;
        var prompt = await AskAsync();
        Assert.Null(await PressAsync(prompt, "Yes"));
        var answered = _term.AnsweredPrompt!;

        _program.Flash(frame);
        await UntilAsync(() => !OnScreen());
        await RunUntilAsync(() => answered.AwaySince != 0);
        Assert.Null(Shown());

        _program.DrawAgain();
        await UntilAsync(OnScreen);
        await RunUntilAsync(() => answered.AwaySince == 0);
        var later = _clock.GetUtcNow() + 3 * ProcessRpcHandler.PromptAwayFor;
        await RunUntilAsync(() => _clock.GetUtcNow() >= later);
        Assert.False(answered.Left);
        await RunUntilAsync(() => _term.CurrentActivity(_clock.GetUtcNow().UtcDateTime)?.State == ActivityClassifier.NeedsInput);
        Assert.Null(Shown());
        Assert.Equal("answered", await PressAsync(prompt, "Yes"));
        Assert.Equal([("make release", "Yes")], _program.Heard);
    }

    /// <summary>
    /// The program took its answer late and went on working, and nothing read the terminal meanwhile. The daemon saw the question
    /// leave by itself, so the same question asked again is a new one and can be answered.
    /// </summary>
    [Fact]
    public async Task TheSameQuestionAskedAgain_IsOffered_ThoughNobodyLookedMeanwhile()
    {
        _program.StaysUp = true;
        var first = await AskAsync();
        Assert.Null(await PressAsync(first, "Yes"));
        _program.Rest();
        await RunUntilAsync(() => _term.AnsweredPrompt!.Left);

        var again = await AskAsync(highlighted: 2);
        Assert.NotEqual(first.Id, again.Id);
        Assert.Null(await PressAsync(again, "No"));
        Assert.Equal([("make release", "Yes"), ("make release", "No")], _program.Heard);
    }

    /// <summary>The program: it draws its menu, and hears keys.</summary>
    private sealed class Program : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]?> _out = new();
        private readonly SemaphoreSlim _ready = new(0);
        private readonly Lock _lock = new();
        private readonly StringBuilder _typed = new();
        private readonly List<(string Subject, string Choice)> _heard = [];
        private string? _subject;
        private string[] _choices = [];
        private int _highlighted;
        private volatile bool _ended;
        private readonly List<string> _unread = [];
        private long _drawn, _taken, _read;

        public bool AppCursor { get; set; }
        public bool IsTrust { get; set; }
        /// <summary>It asks this, one of Claude Code's setup questions.</summary>
        public string? Title { get; set; }
        public bool IgnoresArrows { get; set; }
        public bool StaysUp { get; set; }
        public string? AsksOnArrow { get; set; }
        /// <summary>It leaves its keys unread until <see cref="ReadsItsKeys"/>.</summary>
        public bool Busy { get; set; }
        /// <summary>The daemon came back for more after the last thing drawn, so that is on its screen.</summary>
        public bool DrawnIsRead => Interlocked.Read(ref _read) == Interlocked.Read(ref _drawn);
        public string Typed { get { lock (_lock) return _typed.ToString(); } }
        public IReadOnlyList<(string Subject, string Choice)> Heard { get { lock (_lock) return [.. _heard]; } }

        public Program()
        {
            ReaderStream = new Reader(this);
            WriterStream = new Writer(this);
        }

        public void Ask(string subject, string[] choices, int highlighted)
        {
            lock (_lock) { (_subject, _choices, _highlighted) = (subject, choices, highlighted); Draw(); }
        }

        public void Rest() { lock (_lock) { _subject = null; Draw(); } }

        /// <summary>One frame that is not the whole question, which the program still asks.</summary>
        public void Flash(string frame) => Print("\u001b[2J\u001b[H" + frame);
        public void DrawAgain() { lock (_lock) Draw(); }

        private void Draw()
        {
            var state = !IsTrust ? "" : _subject is null ? "\u001b]7501;state=working:app=claude\u001b\\"
                : "\u001b]7501;state=blocked:kind=permission:app=claude:msg=" + Convert.ToBase64String("trust this folder"u8) + "\u001b\\";
            var menu = string.Concat(_choices.Select((c, i) => $" {(i == _highlighted ? '❯' : ' ')} {(IsTrust ? "" : $"{i + 1}. ")}{c}\r\n"));
            Print((AppCursor ? "\u001b[?1h" : "") + "\u001b[2J\u001b[H" + state + (_subject is null ? "● Working\r\n"
                : IsTrust ? $"{Rule}\r\n Trust this folder?\r\n\r\n {_subject}\r\n\r\n{menu}\r\n Enter to confirm\r\n"
                : Title is not null ? $"{new string('▔', 100)}\r\n  {Title}\r\n\r\n  {_subject}\r\n\r\n{menu}\r\n  enter to confirm · esc to cancel\r\n"
                : $"{Rule}\r\n Bash command\r\n   {_subject}\r\n\r\n Do you want to proceed?\r\n{menu}\r\n Esc to cancel · Tab to amend\r\n"));
        }

        private void Hear(string keys)
        {
            lock (_lock)
            {
                if (Busy) { _unread.Add(keys); return; }
                _typed.Append(keys);
                if (_subject is null) return;
                if (keys is "\r")
                {
                    _heard.Add((_subject, _choices[_highlighted]));
                    if (!StaysUp) _subject = null;
                }
                else if (AsksOnArrow is { } next) (_subject, _highlighted) = (next, 0);
                else if (!IgnoresArrows) _highlighted = Math.Clamp(_highlighted + (keys[^1] == 'A' ? -1 : 1), 0, _choices.Length - 1);
                Draw();
            }
        }

        public void ReadsItsKeys()
        {
            string[] keys;
            lock (_lock) { Busy = false; keys = [.. _unread]; _unread.Clear(); }
            foreach (var key in keys) Hear(key);
        }

        private void Print(string text) { Interlocked.Increment(ref _drawn); _out.Enqueue(Encoding.UTF8.GetBytes(text)); _ready.Release(); }

        public Stream ReaderStream { get; }
        public Stream WriterStream { get; }
        public bool SupportsCancellableRead => true;
        /// <summary>Above any real process id.</summary>
        public const int ShellPid = 2_000_000_001;
        public int Pid => ShellPid;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => _ended;
        public void Kill() { _ended = true; _out.Enqueue(null); _ready.Release(); }
        public void Resize(int c, int r) { }
        public void Dispose() => Kill();

        private sealed class Reader(Program p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                Interlocked.Exchange(ref p._read, Interlocked.Read(ref p._taken));
                await p._ready.WaitAsync(ct);
                if (!p._out.TryDequeue(out var chunk) || chunk is null) return 0;
                Interlocked.Increment(ref p._taken);
                chunk.CopyTo(b);
                return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }

        private sealed class Writer(Program p) : Stream
        {
            public override void Write(byte[] b, int o, int c) => p.Hear(Encoding.UTF8.GetString(b, o, c));
            public override void Write(ReadOnlySpan<byte> b) => p.Hear(Encoding.UTF8.GetString(b));
            public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override int Read(byte[] b, int o, int c) => 0;
        }
    }
}
