using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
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
    private readonly ProcessRpcHandler _processes;
    private readonly Program _program = new();
    private readonly ManagedProcess _term;
    private readonly (ServerClient Client, WireCapture Wire) _window;
    private long _id;

    public PromptAnswerTests()
    {
        _processes = new ProcessRpcHandler(new(), _clients);
        _window = Client(window: true);
        _term = new ManagedProcess(new ProcessModel
        {
            Id = "p-ask-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm-ask", Kind = ProcessKind.Pty, Command = "claude",
            Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, _program, onExited: null, hasScreen: true) { ProcessTable = () => [] };
        _term.AttachAndStartReading(null);
        _processes.SeedProcessForTest(_term);
    }

    public void Dispose() => _term.Dispose();

    private (ServerClient Client, WireCapture Wire) Client(bool window)
    {
        var made = WireCapture.NewClient();
        _clients[made.Client.Id] = made.Client;
        if (window) Assert.True(made.Client.TryDeclareWindow());
        return made;
    }

    private PromptView? Shown() => _processes.ProjectTerminalOf(_term).Prompt;

    private async Task<PromptView> AskAsync(string subject = "make release", string[]? choices = null, int highlighted = 0)
    {
        _program.Ask(subject, choices ?? ["Yes", "Yes, and don't ask again", "No"], highlighted);
        PromptView? seen = null;
        await UntilAsync(() => (seen = Shown()) is not null && (seen.Detail.Contains(subject) || seen.Detail.Contains("  " + subject)));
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
        await _processes.HandleAsync("process.answerPrompt", by ?? _window.Client,
            new JsonRpcRequest((int)id, "process.answerPrompt", JsonSerializer.SerializeToElement(args)), CancellationToken.None).WaitAsync(Bound);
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
        var second = await AskAsync();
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
        await UntilAsync(() => Shown() is { } now && now.Id != drawn.Id);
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
    public async Task AQuestionThatStaysUpAfterItsAnswer_IsNotOfferedAgain_UntilItLeft()
    {
        _program.StaysUp = true;
        var prompt = await AskAsync();
        var reply = await SendAsync(new { processId = _term.Id, promptId = prompt.Id, choice = 0, label = "Yes" });
        Assert.False(reply.GetProperty("result").GetProperty("confirmed").GetBoolean());
        Assert.Null(Shown());
        Assert.Equal("answered", await PressAsync(prompt, "Yes"));
        Assert.Single(_program.Heard);

        _program.StaysUp = false;
        _program.Rest();
        await UntilAsync(() => { Shown(); return _term.AnsweredPrompt?.Fingerprint is null; });
        Assert.NotNull(await AskAsync());
    }

    /// <summary>
    /// The program took its answer late and went on working, and no window looked meanwhile. The activity tick saw the question
    /// leave, so the same question asked again is a new one and can be answered.
    /// </summary>
    [Fact]
    public async Task TheSameQuestionAskedAgain_IsOffered_ThoughNoWindowSawTheFirstLeave()
    {
        using var publisher = new ActivityPublisher(_processes, TimeSpan.FromHours(1));
        _program.StaysUp = true;
        var first = await AskAsync();
        await SendAsync(new { processId = _term.Id, promptId = first.Id, choice = 0, label = "Yes" });
        publisher.Poll(DateTime.UtcNow);
        Assert.Null(Shown());

        _program.StaysUp = false;
        _program.Rest();
        await UntilAsync(() => _term.WatchFrame(styles: false) is { } f && PromptReader.Read("claude", f.Frame) is null);
        publisher.Poll(DateTime.UtcNow);
        Assert.Null(_term.AnsweredPrompt?.Fingerprint);

        var again = await AskAsync();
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

        public bool AppCursor { get; set; }
        public bool IsTrust { get; set; }
        public bool IgnoresArrows { get; set; }
        public bool StaysUp { get; set; }
        public string? AsksOnArrow { get; set; }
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

        private void Draw()
        {
            var state = !IsTrust ? "" : _subject is null ? "\u001b]7501;state=working:app=claude\u001b\\"
                : "\u001b]7501;state=blocked:kind=permission:app=claude:msg=" + Convert.ToBase64String("trust this folder"u8) + "\u001b\\";
            var menu = string.Concat(_choices.Select((c, i) => $" {(i == _highlighted ? '❯' : ' ')} {(IsTrust ? "" : $"{i + 1}. ")}{c}\r\n"));
            Print((AppCursor ? "\u001b[?1h" : "") + "\u001b[2J\u001b[H" + state + (_subject is null ? "● Working\r\n"
                : IsTrust ? $"{Rule}\r\n Trust this folder?\r\n\r\n {_subject}\r\n\r\n{menu}\r\n Enter to confirm\r\n"
                : $"{Rule}\r\n Bash command\r\n   {_subject}\r\n\r\n Do you want to proceed?\r\n{menu}\r\n Esc to cancel · Tab to amend\r\n"));
        }

        private void Hear(string keys)
        {
            lock (_lock)
            {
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

        private void Print(string text) { _out.Enqueue(Encoding.UTF8.GetBytes(text)); _ready.Release(); }

        public Stream ReaderStream { get; }
        public Stream WriterStream { get; }
        public int Pid => 0;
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
                await p._ready.WaitAsync(ct);
                if (!p._out.TryDequeue(out var chunk) || chunk is null) return 0;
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
