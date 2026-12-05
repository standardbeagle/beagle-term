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

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// A typed message's Enter, its reported outcome, and when a terminal counts as ready for one. Each of
/// these failed on one delivery into a Claude Code TUI: the line and its Enter went in one write, which
/// the TUI reads as a paste (the Enter became a newline in its box); a target running only background
/// work was "working" for the whole hold; and the sender was not told when the user would be asked.
/// The writer's clock is fake; nothing here races a real sleep.
/// </summary>
public partial class MessageRpcTests
{
    /// <summary>A terminal whose screen the test draws, recording each write on its own with the fake clock's time.</summary>
    private sealed class ChunkPty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        private readonly List<(string Text, DateTimeOffset At)> _writes = [];
        public ChunkPty(TimeProvider clock)
        {
            ReaderStream = new Reader(this);
            WriterStream = new Writer(this, clock);
        }
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; }
        public (string Text, DateTimeOffset At)[] Writes { get { lock (_writes) return _writes.ToArray(); } }
        public string Typed => string.Concat(Writes.Select(w => w.Text));
        public int Enters => Typed.Count(c => c == '\r');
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

        private sealed class Writer(ChunkPty p, TimeProvider clock) : Stream
        {
            public override void Write(byte[] b, int o, int c)
            {
                lock (p._writes) p._writes.Add((Encoding.UTF8.GetString(b, o, c), clock.GetUtcNow()));
            }
            public override void Write(ReadOnlySpan<byte> b) => Write(b.ToArray(), 0, b.Length);
            public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override int Read(byte[] b, int o, int c) => 0;
        }

        private sealed class Reader(ChunkPty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                chunk!.CopyTo(b);
                return chunk!.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    /// <summary>A Claude Code agent at its prompt with an empty box, on the rig, its writes recorded.</summary>
    private static async Task<(ManagedProcess Agent, ChunkPty Pty)> ClaudeAtPromptAsync(Rig rig, FakeTimeProvider time)
    {
        var pty = new ChunkPty(time);
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "p-agent-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm-7", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null) { ProcessTable = () => [] };
        agent.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(agent);
        await ShowBoxAsync(agent, pty, "");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        return (agent, pty);
    }

    private static async Task ShowBoxAsync(ManagedProcess process, ChunkPty pty, string box)
    {
        pty.Feed(ClaudeScreen(box));
        await Until(() => process.Pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead)
            .Tail is { } tail && ActivityClassifier.InputBoxText(tail) == box, $"the box shows '{box}'");
    }

    [Fact]
    public async Task Typed_TheLineAndItsEnter_AreSeparateWrites_WithAGap()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);

        // A plain typed send (no when-ready): the path that wrote line + CR as one burst.
        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "hello there", mode = "typed" });
        await Until(() => pty.Writes.Length == 1, "the line is written");
        var line = pty.Writes[0].Text;
        Assert.Contains("hello there", line);
        Assert.DoesNotContain("\r", line);

        // The box echoes it; only then, and never in the same write, the Enter.
        await ShowBoxAsync(agent, pty, line);
        await AdvanceUntil(time, () => pty.Writes.Length == 2, "the Enter");
        var (enter, at) = pty.Writes[1];
        Assert.Equal("\r", enter);
        Assert.True(at - pty.Writes[0].At >= TerminalInputWriter.EchoPoll, $"gap {at - pty.Writes[0].At}");

        await ShowBoxAsync(agent, pty, "");
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is confirmed");
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.True(d.GetProperty("typed").GetBoolean());
        Assert.True(d.GetProperty("submitted").GetBoolean());
        Assert.Equal(1, d.GetProperty("enterPresses").GetInt32());
    }

    [Fact]
    public async Task Typed_TheEnterWaitsForTheEcho_ButNoLongerThanTheEchoWait()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);

        // The box never echoes the line (an echo slower than the probe): the Enter still goes, after the wait.
        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "slow echo", mode = "typed" });
        await Until(() => pty.Writes.Length == 1, "the line is written");
        await AdvanceUntil(time, () => pty.Writes.Length == 2, "the Enter");
        Assert.True(pty.Writes[1].At - pty.Writes[0].At >= TerminalInputWriter.EchoWait);

        // Never shown, so an empty box proves nothing: every retry is pressed, and it is reported unconfirmed.
        await AdvanceUntil(time, () => send.IsCompleted, "the retries run out");
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.Equal(1 + TerminalInputWriter.DefaultEnterRetries, d.GetProperty("enterPresses").GetInt32());
        Assert.False(d.TryGetProperty("submitted", out var s) && s.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task Typed_PressesEnterAgain_WhileTheTextIsStillInTheBox()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);

        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "still stuck", mode = "typed" });
        await Until(() => pty.Writes.Length == 1, "the line is written");
        var line = pty.Writes[0].Text;
        await ShowBoxAsync(agent, pty, line);
        await AdvanceUntil(time, () => pty.Enters == 1, "the first Enter");
        var first = pty.Writes[^1].At;
        // The box keeps the line (the Enter became a newline in it): Enter again, after the settle.
        await AdvanceUntil(time, () => pty.Enters == 2, "a second Enter");
        Assert.True(pty.Writes[^1].At - first >= TerminalInputWriter.EnterSettle);

        await ShowBoxAsync(agent, pty, "");
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is confirmed");
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("submitted").GetBoolean());
        Assert.Equal(2, d.GetProperty("enterPresses").GetInt32());
    }

    [Fact]
    public async Task Typed_PressesNoFurtherEnter_OnceTheTextHasLeftTheBox()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);

        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "took at once", mode = "typed" });
        await Until(() => pty.Writes.Length == 1, "the line is written");
        await ShowBoxAsync(agent, pty, pty.Writes[0].Text);
        await AdvanceUntil(time, () => pty.Enters == 1, "the first Enter");
        await ShowBoxAsync(agent, pty, "");
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is confirmed");

        // Well past every retry delay: still the one Enter.
        time.Advance(TimeSpan.FromSeconds(30));
        await Task.Delay(50);
        Assert.Equal(1, pty.Enters);
        Assert.True(Delivery(await send.WaitAsync(Bound), agent.Model.Id).GetProperty("submitted").GetBoolean());
    }

    [Fact]
    public async Task WhenReady_OnceTheTextIsTyped_TheOutcomeIsTyped_NeverTimedOut_EvenPastTheDeadline()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var bus = new EventBus();
        rig.Handler.Bus = bus;
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);
        agent.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var start = time.GetUtcNow();

        // From the lead pane, so the sender has a mailbox to be told in. 3s to get ready.
        var reply = await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = agent.Model.Id, text = "late but typed", mode = "typed", whenReady = true, timeoutMs = 3000 });
        Assert.True(Delivery(reply, agent.Model.Id).GetProperty("queued").GetBoolean());
        var run = rig.Handler.WhenReadySettled(agent.Model.Id);

        // Ready just before the deadline: typed then. Its Enter never takes, and the retries run well past 3s.
        await AdvanceUntil(time, () => time.GetUtcNow() - start >= TimeSpan.FromMilliseconds(2500), "most of the hold passes");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await AdvanceUntil(time, () => pty.Writes.Length >= 1, "the line is typed");
        await ShowBoxAsync(agent, pty, pty.Writes[0].Text);
        await AdvanceUntil(time, () => run.IsCompleted, "the retries run out");
        await run.WaitAsync(Bound);
        Assert.True(time.GetUtcNow() - start > TimeSpan.FromMilliseconds(3000));

        var e = TypedEvent(bus);
        Assert.Equal("typed", e.GetProperty("outcome").GetString());
        Assert.Equal("not-submitted", e.GetProperty("submit").GetString());
        var note = await MailOf(rig, rig.LeadPane);
        Assert.Contains("was typed, but not submitted", note);
        Assert.DoesNotContain("not typed", note);
        Assert.DoesNotContain(InputOutcome.TimedOut, note);
    }

    [Fact]
    public async Task Typed_ATerminalWorkingOnlyInTheBackground_AtItsPrompt_IsReady()
    {
        var rig = NewRig();
        // Claude Code's turn is over (idle at its box), but a subagent it started is still running.
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        rig.Mate.ReportBackground(new ActivityClassifier.BackgroundWork(1, 0, 0));
        var verdict = rig.Mate.CurrentActivity(DateTime.UtcNow)!;
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal("background", ActivityPublisher.PhaseOf(verdict));

        var d = Delivery(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "ready anyway", mode = "typed" }), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.Contains("] ready anyway", rig.MatePty.Typed);
    }

    [Fact]
    public async Task WhenReady_ATerminalWorkingOnlyInTheBackground_IsTypedAtOnce_NotQueued()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        rig.Mate.ReportBackground(new ActivityClassifier.BackgroundWork(0, 1, 0));

        var send = CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "x", mode = "typed", whenReady = true });
        await AdvanceUntil(time, () => send.IsCompleted, "typed and settled");
        var d = Delivery(await send.WaitAsync(Bound), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.False(d.TryGetProperty("queued", out var q) && q.ValueKind == JsonValueKind.True);
    }

    [Fact]
    public async Task Typed_ATurnInProgress_IsStillBusy_WhateverRunsInTheBackground()
    {
        var rig = NewRig();
        // The agent's own busy marker: a turn, not a prompt — background work does not change that.
        Assert.False(TerminalInputWriter.AtPrompt(new ActivityClassifier.Verdict(ActivityClassifier.Working,
            Background: new ActivityClassifier.BackgroundWork(1, 0, 0), Busy: true), needsInputCounts: true));
        Assert.False(TerminalInputWriter.AtPrompt(new ActivityClassifier.Verdict(ActivityClassifier.Working,
            InBackground: true, Busy: true), needsInputCounts: true));
        Assert.True(TerminalInputWriter.AtPrompt(new ActivityClassifier.Verdict(ActivityClassifier.Working,
            InBackground: true), needsInputCounts: true));
        Assert.False(TerminalInputWriter.AtPrompt(new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput), needsInputCounts: false));

        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "x", mode = "typed" }), rig.MatePane);
        Assert.Equal("busy", d.GetProperty("reason").GetString());
        Assert.Equal("", rig.MatePty.Typed);
    }

    // ---- the user's hold: what the sender is told -------------------------------------------

    [Fact]
    public async Task Typed_UserHeld_WithoutForce_IsRefused_AndTheNoteSaysHowToAskTheUser()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { from = "p-chat", to = rig.MatePane, text = "x", mode = "typed", whenReady = true }), rig.MatePane);
        Assert.Equal(InputOutcome.UserHeld, d.GetProperty("reason").GetString());
        var note = d.GetProperty("note").GetString()!;
        Assert.Contains("resend with force \"user\" to ask the user", note);
        Assert.DoesNotContain("--force", note); // never a ready-made bypass: force "user" only asks
        Assert.False(d.GetProperty("typed").GetBoolean());
    }

    [Fact]
    public async Task WhenReady_ForceUser_OnABusyTarget_IsQueued_AndSaysTheUserIsAskedOnceItIsReady()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        WriterClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);

        var d = Delivery(await CallAsync(rig, "msg.send", new { from = "p-chat", to = rig.MatePane, text = "x", mode = "typed", whenReady = true, force = "user" }), rig.MatePane);
        Assert.True(d.GetProperty("queued").GetBoolean());
        Assert.True(d.GetProperty("asksUser").GetBoolean());
        var note = d.GetProperty("note").GetString()!;
        Assert.Contains($"waiting for {rig.MatePane} to be at its prompt", note);
        Assert.Contains("the user will be asked to allow it then (not now)", note);
    }

    [Fact]
    public async Task WhenReady_Queued_ForATargetNobodyHolds_DoesNotSayTheUserIsAsked()
    {
        var rig = NewRig();
        WriterClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "x", mode = "typed", whenReady = true }), rig.MatePane);
        Assert.True(d.GetProperty("queued").GetBoolean());
        Assert.False(d.TryGetProperty("asksUser", out var a) && a.ValueKind == JsonValueKind.True);
        Assert.DoesNotContain("asked", d.GetProperty("note").GetString()!);
    }

    // ---- the pure halves ----------------------------------------------------------------------

    [Theory]
    [InlineData("", false, "Silent")]                                // never shown: an empty box proves nothing
    [InlineData("", true, "Submitted")]                              // ...unless the agent's busy marker is up
    [InlineData("…the very end of it", false, "NotYet", "a long message that wraps and scrolls to the very end of it")]
    public void JudgeSubmit_ABoxThatNeverShowedTheLine_ProvesNothingByBeingEmpty(string box, bool busy, string expected, string line = "[from %3 | m2] hello")
    {
        Assert.Equal(Enum.Parse<TerminalInputWriter.SubmitCheckResult>(expected),
            TerminalInputWriter.JudgeSubmit(box, busy, line, shown: false));
    }
}
