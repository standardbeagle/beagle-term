using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// <c>msg.send {mode: typed, whenReady}</c> — <c>bctl msg send --typed --when-ready</c>: the input
/// writer's when-ready mode holds the line until the target is idle or needs-input, then types it with
/// its Enter confirmed. One test per outcome. The writer's clock is fake; the activity is reported, so
/// nothing here waits on the classifier's real-time quiet windows.
/// </summary>
public partial class MessageRpcTests
{
    private static FakeTimeProvider WriterClock(Rig rig)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        rig.Processes.Input.Time = time;
        return time;
    }

    /// <summary>Advances the fake clock in small steps until <paramref name="done"/>, bounded by real time.</summary>
    private static async Task AdvanceUntil(FakeTimeProvider time, Func<bool> done, string what)
    {
        var until = DateTime.UtcNow + Bound;
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new Xunit.Sdk.XunitException("never happened: " + what);
            time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5);
        }
    }

    /// <summary>Waits (real time, bounded) for something the daemon does on its own thread.</summary>
    private static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow + Bound;
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new Xunit.Sdk.XunitException("never happened: " + what);
            await Task.Delay(5);
        }
    }

    private static JsonElement TypedEvent(EventBus bus) =>
        JsonSerializer.SerializeToElement(Assert.Single(bus.Recent(EventFilter.Everything),
            e => e.Type == MessageRpcHandler.TypedEventType).Data);

    private static async Task<string> MailOf(Rig rig, string address)
    {
        var got = Result(await CallAsync(rig, "msg.recv", new { @as = address }));
        return string.Join("\n", got.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task WhenReady_ABusyTarget_IsQueued_ThenTypedWhenItGoesIdle()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var bus = new EventBus();
        rig.Handler.Bus = bus;
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);

        var reply = await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "rebase please", mode = "typed", whenReady = true });
        var d = Delivery(reply, rig.MatePane);
        Assert.False(d.GetProperty("delivered").GetBoolean());
        Assert.True(d.GetProperty("queued").GetBoolean());
        Assert.Equal("queued", d.GetProperty("reason").GetString());
        Assert.Equal(ActivityClassifier.Working, d.GetProperty("state").GetString());
        Assert.Equal((long)InputPolicy.DefaultReadyWait.TotalMilliseconds, d.GetProperty("timeoutMs").GetInt64());
        Assert.Equal("", rig.MatePty.Typed);

        // The reply has gone; the daemon still holds it. Going idle is what types it.
        var run = rig.Handler.WhenReadySettled(rig.Mate.Model.Id);
        Assert.False(run.IsCompleted);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await AdvanceUntil(time, () => run.IsCompleted, "the held message settles");
        await run.WaitAsync(Bound);

        Assert.StartsWith("[from " + rig.LeadPane, rig.MatePty.Typed);
        Assert.EndsWith("] rebase please\r", rig.MatePty.Typed); // the line, then its Enter on its own
        var e = TypedEvent(bus);
        Assert.Equal("typed", e.GetProperty("outcome").GetString());
        Assert.True(e.GetProperty("queued").GetBoolean());
        Assert.Equal(1, e.GetProperty("enterPresses").GetInt32());
        Assert.Equal(JsonValueKind.Null, e.GetProperty("submitted").ValueKind); // no input box on screen: unconfirmed
        Assert.Equal(0, rig.Handler.Mailboxes.Count(rig.LeadPane)); // typed: nothing to tell the sender
    }

    [Fact]
    public async Task WhenReady_ATargetThatNeverGetsReady_TimesOut_AndTheSenderIsTold()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var bus = new EventBus();
        rig.Handler.Bus = bus;
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);

        var reply = await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "x", mode = "typed", whenReady = true, timeoutMs = 5000 });
        Assert.True(Delivery(reply, rig.MatePane).GetProperty("queued").GetBoolean());
        var run = rig.Handler.WhenReadySettled(rig.Mate.Model.Id);
        await AdvanceUntil(time, () => run.IsCompleted, "the hold times out");
        await run.WaitAsync(Bound);

        Assert.Equal("", rig.MatePty.Typed);
        Assert.Equal(InputOutcome.TimedOut, TypedEvent(bus).GetProperty("outcome").GetString());
        var note = await MailOf(rig, rig.LeadPane);
        Assert.Contains("was not typed: timed-out", note);
        Assert.Contains("within 5s (last working)", note);
    }

    [Fact]
    public async Task WhenReady_ATargetThatExitsWhileQueued_IsExited_AndTheSenderIsTold()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);

        var reply = await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "x", mode = "typed", whenReady = true });
        Assert.True(Delivery(reply, rig.MatePane).GetProperty("queued").GetBoolean());
        var run = rig.Handler.WhenReadySettled(rig.Mate.Model.Id);
        rig.Mate.Model.State = ProcessModelState.Exited;
        await AdvanceUntil(time, () => run.IsCompleted, "the exit is noticed");
        await run.WaitAsync(Bound);

        Assert.Equal("", rig.MatePty.Typed);
        Assert.Contains("was not typed: exited: it exited first", await MailOf(rig, rig.LeadPane));
    }

    [Fact]
    public async Task WhenReady_IsRefusedAtTypeTime_WhenTheUsersWindowTookTheTerminalMeanwhile()
    {
        var rig = NewRig(windowDeclared: true);
        var time = WriterClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);

        // From the /claude chat: no pane, so not of the teammate's team. Nobody holds the teammate yet.
        var reply = await CallAsync(rig, "msg.send", new { from = "p-chat", to = rig.MatePane, text = "x", mode = "typed", whenReady = true });
        Assert.True(Delivery(reply, rig.MatePane).GetProperty("queued").GetBoolean());
        var run = rig.Handler.WhenReadySettled(rig.Mate.Model.Id);

        Assert.True(await rig.Mate.AttachAsync(rig.Window.Client, null, null).WaitAsync(Bound));
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await AdvanceUntil(time, () => run.IsCompleted, "the held message settles");
        await run.WaitAsync(Bound);

        Assert.Equal("", rig.MatePty.Typed);
        Assert.Contains("was not typed: user-held", await MailOf(rig, "p-chat"));
    }

    [Fact]
    public async Task WhenReady_TheUsersUnsentLine_KeepsItWaiting_AndIsNamedWhenTheWaitRunsOut()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        rig.Mate.Draft.ObserveUser("half a thou"u8);

        var reply = await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "x", mode = "typed", whenReady = true, timeoutMs = 3000 });
        Assert.True(Delivery(reply, rig.MatePane).GetProperty("queued").GetBoolean());
        var run = rig.Handler.WhenReadySettled(rig.Mate.Model.Id);
        await AdvanceUntil(time, () => run.IsCompleted, "the hold runs out");
        await run.WaitAsync(Bound);

        Assert.Equal("", rig.MatePty.Typed); // never typed after the user's text
        Assert.Contains("was not typed: draft-present", await MailOf(rig, rig.LeadPane));
    }

    [Fact]
    public async Task WhenReady_ARefusalWaitingCannotChange_IsGivenAtOnce()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var reply = await CallAsync(rig, "msg.send", new { from = "p-chat", to = rig.MatePane, text = "x", mode = "typed", whenReady = true });
        var d = Delivery(reply, rig.MatePane);
        Assert.Equal("user-held", d.GetProperty("reason").GetString());
        Assert.False(d.TryGetProperty("queued", out var q) && q.ValueKind == JsonValueKind.True);

        var chat = await CallAsync(rig, "msg.send", new { to = "p-chat", text = "x", mode = "typed", whenReady = true });
        Assert.Equal("no-terminal", Delivery(chat, "p-chat").GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task WhenReady_RefusesABadTimeout_AndInterrupt(int timeoutMs)
    {
        var rig = NewRig();
        Assert.Equal("bad-timeout", Reason(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "x", mode = "typed", whenReady = true, timeoutMs })));
        Assert.Equal("bad-mode", Reason(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "x", mode = "typed", whenReady = true, interrupt = true })));
        Assert.Equal("bad-mode", Reason(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "x", whenReady = true })));
    }

    // ---- the Enter, confirmed from the input box ----------------------------------------------

    /// <summary>A terminal whose screen the test draws; what is typed into it lands in <see cref="Typed"/>.</summary>
    private sealed class ScreenPty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        private readonly MemoryStream _writes = new();
        public ScreenPty() => ReaderStream = new Reader(this);
        public Stream ReaderStream { get; }
        public Stream WriterStream => _writes;
        public bool SupportsCancellableRead => true;
        public string Typed { get { lock (_writes) return Encoding.UTF8.GetString(_writes.ToArray()); } }
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Feed(string s) { _q.Enqueue(Encoding.UTF8.GetBytes(s)); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(ScreenPty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                var bytes = chunk!;
                bytes.CopyTo(b);
                return bytes.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private const string Rule = "────────────────────────────────────────";

    /// <summary>Claude Code at its prompt, its input box holding <paramref name="box"/>.</summary>
    private static string ClaudeScreen(string box) =>
        "\u001b[2J\u001b[H● Ready.\r\n\r\n" + Rule + "\r\n❯\u00a0" + box + "\r\n" + Rule + "\r\n  ? for shortcuts\r\n";

    private static async Task ShowAsync(ManagedProcess process, ScreenPty pty, string box)
    {
        pty.Feed(ClaudeScreen(box));
        await Until(() => process.Pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead)
            .Tail is { } tail && ActivityClassifier.InputBoxText(tail) == box, $"the box shows '{box}'");
    }

    [Fact]
    public async Task WhenReady_PressesEnterAgain_WhileTheInputBoxStillHoldsTheLine_ThenReportsItSubmitted()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var pty = new ScreenPty();
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "p-agent-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm-7", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null) { ProcessTable = () => [] };
        agent.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(agent);
        await ShowAsync(agent, pty, "");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        // Ready now: the reply waits for the outcome rather than saying "queued".
        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "hello there", mode = "typed", whenReady = true });
        await Until(() => pty.Typed.Contains("hello there"), "the line is typed");
        var line = pty.Typed;
        Assert.DoesNotContain("\r", line); // its Enter comes on its own

        // The agent took the line into its box, and swallows the first Enter.
        await ShowAsync(agent, pty, line);
        await AdvanceUntil(time, () => pty.Typed.Count(c => c == '\r') == 1, "the first Enter");
        await AdvanceUntil(time, () => pty.Typed.Count(c => c == '\r') == 2, "the line is still in the box: Enter again");
        // The second one took: the box is empty.
        await ShowAsync(agent, pty, "");
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is confirmed");

        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.Equal(2, d.GetProperty("enterPresses").GetInt32());
        Assert.True(d.GetProperty("submitted").GetBoolean());
        Assert.Equal(line + "\r\r", pty.Typed);
    }

    [Fact]
    public async Task WhenReady_ALineTheBoxNeverLetsGo_IsNotSubmitted_AfterTheRetries()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var pty = new ScreenPty();
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "p-agent-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm-7", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null) { ProcessTable = () => [] };
        agent.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(agent);
        await ShowAsync(agent, pty, "");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "stuck", mode = "typed", whenReady = true });
        await Until(() => pty.Typed.Contains("stuck"), "the line is typed");
        await ShowAsync(agent, pty, pty.Typed);
        await AdvanceUntil(time, () => send.IsCompleted, "the retries run out");

        // Typed, so delivered: the text is in the box, and a sender told otherwise would type it again.
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.True(d.GetProperty("typed").GetBoolean());
        Assert.Equal(InputOutcome.NotSubmitted, d.GetProperty("reason").GetString());
        Assert.Contains("do not resend", d.GetProperty("note").GetString());
        Assert.Equal(1 + TerminalInputWriter.DefaultEnterRetries, d.GetProperty("enterPresses").GetInt32());
        Assert.False(d.GetProperty("submitted").GetBoolean());
    }

    // ---- the pure halves ----------------------------------------------------------------------

    [Fact]
    public void InputBoxText_IsTheRowsBetweenTheLastTwoRules_WithoutThePromptGlyph()
    {
        Assert.Equal("fix the build", ActivityClassifier.InputBoxText($"● done\n{Rule}\n❯ fix the build\n{Rule}\n  ? for shortcuts"));
        Assert.Equal("", ActivityClassifier.InputBoxText($"● done\n{Rule}\n❯ \n{Rule}\n  footer"));
        Assert.Equal("a long line\nthat wraps", ActivityClassifier.InputBoxText($"{Rule}\n> a long line\n  that wraps\n{Rule}"));
        Assert.Null(ActivityClassifier.InputBoxText($"just output\n{Rule}\nno second rule"));
        Assert.Null(ActivityClassifier.InputBoxText("$ ls\nfile"));
        Assert.Null(ActivityClassifier.InputBoxText(null));
    }

    [Theory]
    [InlineData("[from %3 lead | m12] hello", false, "Submitted")]  // empty box
    [InlineData("[from %3 lead | m12] hello", false, "NotYet", "[from %3 lead | m12] hello")]
    [InlineData("[from %3 lead | m12] hello", false, "NotYet", "[from %3 lead | m12]\nhello")] // wrapped
    [InlineData("[from %3 lead | m12] hello", false, "NotYet", "[Pasted text #1 +3 lines]")]
    [InlineData("[from %3 lead | m12] hello", false, "Submitted", "something the user typed next")]
    [InlineData("x", true, "Submitted", null)]   // no box, the agent's busy marker up
    [InlineData("x", false, "Unknown", null)]    // no box, nothing to go on: no further Enter
    public void JudgeSubmit_ReadsTheBox_ThenTheBusyMarker(string line, bool busy, string expected, string? box = "")
    {
        Assert.Equal(Enum.Parse<TerminalInputWriter.SubmitCheckResult>(expected), TerminalInputWriter.JudgeSubmit(box, busy, line));
    }
}
