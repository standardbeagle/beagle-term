using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>process.activity: sent to the owner when the classification moves, and only then.</summary>
public class ActivityPublisherTests
{
    private const string ClaudePrompt =
        "│ Bash command\r\n│   rm -rf build\r\n│ Do you want to proceed?\r\n│ ❯ 1. Yes\r\n│   2. No (esc)\r\n";

    private sealed class FeedablePty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public FeedablePty() => ReaderStream = new Reader(this);
        public void Feed(string s) { _q.Enqueue(Encoding.UTF8.GetBytes(s)); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                chunk!.CopyTo(b); return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private static (ActivityPublisher Pub, FeedablePty Pty, MemoryStream Sink, ManagedProcess Proc, ProcessRpcHandler Handler, ConcurrentDictionary<string, ServerClient> Clients) Rig(string command, TimeSpan? pollInterval = null)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = "p1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, pty, onExited: null);
        // FeedablePty says its pid is 1, and the real process table under pid 1 is the whole host: on a
        // Linux box running agents it holds a `claude`, and every pane here would be classified as one.
        // A test that is about the table supplies its own.
        proc.ProcessTable = () => [];
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest("p1", client.Id);
        return (new ActivityPublisher(handler, pollInterval), pty, sink, proc, handler, clients);
    }

    // ── The nudge: an answer is published at once, not on the next poll ─────────────────────────
    //
    // These start the real timer with an HOUR-long interval, so the regular tick never runs inside
    // the test: any tick that does run was asked for by the nudge.

    private static readonly TimeSpan NeverTicks = TimeSpan.FromHours(1);
    private const string StdinPrompt = "Do you want to continue? [Y/n] ";

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    /// <summary>Counts the nudges the process sends, still passing each one on to the publisher.</summary>
    private static Func<int> CountNudges(ProcessRpcHandler handler)
    {
        var count = 0;
        var publisher = handler.ActivityNudge!;
        handler.ActivityNudge = () => { Interlocked.Increment(ref count); publisher(); };
        return () => Volatile.Read(ref count);
    }

    [Fact]
    public async Task AnAnswer_AfterNeedsInput_IsPublishedByANudgedTick_NotTheNextPoll()
    {
        // The relight bug: the answered output reached the page at once, the "unknown" waited up to a
        // poll, and leaving the desktop in that window relit it — flash, chime, taskbar — for nothing.
        var (pub, pty, sink, proc, handler, _) = Rig("bash", NeverTicks);
        using var disposePub = pub;
        var nudges = CountNudges(handler);
        pty.Feed(StdinPrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(2));
        await SentEventually(sink, 1);
        Assert.Equal(new string?[] { "needs-input" }, States(sink));

        pub.Start();
        pty.Feed("y\r\nanswered:y\r\n");

        Assert.True(await EventuallyAsync(() => States(sink).Count >= 2), "the answer was never published");
        Assert.Equal(new string?[] { "needs-input", "unknown" }, States(sink));
        Assert.Equal(1, nudges());
    }

    [Fact]
    public async Task AnUnansweredRepaint_KeepsNeedsInput_ThroughTheNudgedTicks()
    {
        // The nudge must not turn a prompt's own repaint into a flicker: the early tick finds the same
        // question still waiting and holds it — and re-arms, so the next output nudges again.
        var (pub, pty, sink, proc, handler, _) = Rig("bash", NeverTicks);
        using var disposePub = pub;
        var nudges = CountNudges(handler);
        pty.Feed(StdinPrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(2));
        await SentEventually(sink, 1);
        pub.Start();

        for (var frame = 1; frame <= 3; frame++)
        {
            pty.Feed("\r\u001b[K" + StdinPrompt); // the same prompt, redrawn in place
            var expected = frame;
            // A second nudge can only come after a tick re-armed it, so this also proves a tick ran.
            Assert.True(await EventuallyAsync(() => nudges() >= expected), $"repaint {frame} did not nudge");
            // Wait for the tick it asked for to have re-armed the process before the next frame.
            Assert.True(await EventuallyAsync(() => proc.AwaitingAnswerForTest), $"repaint {frame}: the tick did not hold needs-input");
        }

        Assert.Equal(new string?[] { "needs-input" }, States(sink));
    }

    [Fact]
    public async Task NoNudge_WhenNothingIsAwaitingAnAnswer_AndOnlyOnePerBurstWhenSomethingIs()
    {
        var (pub, pty, _, proc, handler, _) = Rig("bash");
        var nudges = CountNudges(handler);

        // A shell printing: never classified as waiting, so its output never asks for a tick.
        pty.Feed("building...\r\n");
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(2));
        pty.Feed("still building...\r\n");
        at = await WaitForOutputAfterAsync(proc, at);
        // The read loop is sequential: once this chunk is in, the previous one's nudge check is done.
        pty.Feed("done\r\n");
        at = await WaitForOutputAfterAsync(proc, at);
        Assert.Equal(0, nudges());

        // Now a prompt, classified as waiting; then a burst of output with no tick in between.
        pty.Feed(StdinPrompt);
        at = await WaitForOutputAfterAsync(proc, at);
        pub.Poll(at + TimeSpan.FromSeconds(2));
        Assert.True(proc.AwaitingAnswerForTest);
        for (var i = 0; i < 3; i++)
        {
            pty.Feed($"y{i}\r\n");
            at = await WaitForOutputAfterAsync(proc, at);
        }
        pty.Feed("tail\r\n");
        await WaitForOutputAfterAsync(proc, at);
        Assert.Equal(1, nudges());
    }

    private static List<JsonElement> Sent(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "process.activity").ToList();

    private static async Task<DateTime> WaitForOutputAsync(ManagedProcess p)
    {
        await EventWaiters.WaitForConditionAsync(() => p.LastOutputAt is not null, TestTimeouts.Hang,
            "output", TimeSpan.FromMilliseconds(10));
        return p.LastOutputAt!.Value;
    }

    private static async Task<List<JsonElement>> SentEventually(MemoryStream sink, int count)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            var s = Sent(sink);
            if (s.Count >= count) return s;
            await Task.Delay(10);
        }
        return Sent(sink);
    }

    [Fact]
    public async Task APromptThatHasGoneQuiet_IsPushedOnce_WithItsEvidence()
    {
        var (pub, pty, sink, proc, _, _) = Rig("claude");
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);

        pub.Poll(at + TimeSpan.FromSeconds(3));
        pub.Poll(at + TimeSpan.FromSeconds(4)); // unchanged: nothing more

        var sent = Assert.Single(await SentEventually(sink, 1));
        var p = sent.GetProperty("params");
        Assert.Equal("p1", p.GetProperty("processId").GetString());
        Assert.Equal("needs-input", p.GetProperty("state").GetString());
        Assert.Contains("proceed", p.GetProperty("evidence").GetString());
    }

    private static async Task<DateTime> WaitForOutputAfterAsync(ManagedProcess p, DateTime after)
    {
        await EventWaiters.WaitForConditionAsync(() => p.LastOutputAt > after, TestTimeouts.Hang,
            "new output", TimeSpan.FromMilliseconds(10));
        return p.LastOutputAt!.Value;
    }

    private static List<string?> States(MemoryStream sink) =>
        Sent(sink).Select(e => e.GetProperty("params").GetProperty("state").GetString()).ToList();

    [Fact]
    public async Task APromptThatRepaints_IsPushedOnce_NotOncePerFrame()
    {
        // Each flip needs-input → working → needs-input raised the tab, the taskbar and the chime again.
        var (pub, pty, sink, proc, _, _) = Rig("claude");
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));
        await SentEventually(sink, 1);
        Assert.Equal(new string?[] { "needs-input" }, States(sink));

        for (var frame = 0; frame < 5; frame++)
        {
            pty.Feed("\u001b[2J\u001b[H" + ClaudePrompt); // the same dialog, repainted in place
            at = await WaitForOutputAfterAsync(proc, at);
            pub.Poll(at + TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(new string?[] { "needs-input" }, States(sink));
    }

    [Fact]
    public async Task ClaudeMidTurn_GoneQuiet_IsWorking_NeverNeedsInput()
    {
        // A permission dialog the user already answered is still on the live end of the screen, and
        // Claude has gone back to work below it — then said nothing for a while, as it does mid-turn.
        var (pub, pty, sink, proc, _, _) = Rig("claude");
        pty.Feed(ClaudePrompt + "● Bash(rm -rf build)\r\n  ⎿  (No content)\r\n\r\n✻ Cooking… (12s)\r\n\r\n" +
                 "  ⏵⏵ accept edits on · esc to interrupt\r\n");
        var at = await WaitForOutputAsync(proc);

        pub.Poll(at + TimeSpan.FromSeconds(2));
        pub.Poll(at + TimeSpan.FromSeconds(6));
        pub.Poll(at + TimeSpan.FromMinutes(2));

        await SentEventually(sink, 2);
        // Working throughout, never needs-input. Two minutes with its spinner frozen (Claude repaints it every second
        // while it works) and no hook is a real stall, and the second push says so (ActivityQuiet).
        Assert.Equal(new string?[] { "working", "working" }, States(sink));
        Assert.Equal(JsonValueKind.Object, Sent(sink)[1].GetProperty("params").GetProperty("quiet").ValueKind);
    }

    [Fact]
    public async Task AStdinPromptInAPlainShell_IsPushed_AndTheAnswerTakesItDown()
    {
        var (pub, pty, sink, proc, _, _) = Rig("bash");
        pty.Feed("Need to get 1,024 kB of archives.\r\nDo you want to continue? [Y/n] ");
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(2));
        var asked = Assert.Single(await SentEventually(sink, 1)).GetProperty("params");
        Assert.Equal("needs-input", asked.GetProperty("state").GetString());
        Assert.Equal("Do you want to continue? [Y/n]", asked.GetProperty("evidence").GetString());

        // The user answers; apt carries on.
        pty.Feed("y\r\nSetting up curl (8.5.0) ...\r\n");
        at = await WaitForOutputAfterAsync(proc, at);
        pub.Poll(at + TimeSpan.FromSeconds(2));

        await SentEventually(sink, 2);
        Assert.Equal(new string?[] { "needs-input", "unknown" }, States(sink));
    }

    [Fact]
    public async Task AShellLoopPrintingYesNo_IsNeverNeedsInput()
    {
        // Output that says "y/n" without asking anything — a grep over a transcript, a progress line.
        var (pub, pty, sink, proc, _, _) = Rig("bash");
        var at = DateTime.MinValue;
        for (var i = 0; i < 5; i++)
        {
            pty.Feed($"transcript.jsonl:{i}: answered y/n\r\n\rscanning y/n answers: {i * 20}%");
            at = await WaitForOutputAfterAsync(proc, at);
            pub.Poll(at + TimeSpan.FromMilliseconds(100));
            pub.Poll(at + TimeSpan.FromSeconds(3));
        }

        Assert.DoesNotContain("needs-input", States(sink));
    }

    [Fact]
    public async Task ANewOwner_IsToldTheCurrentState_ItMissedWhileTheGuiWasClosed()
    {
        var (pub, pty, sink, proc, handler, clients) = Rig("claude");
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));
        Assert.Single(await SentEventually(sink, 1));

        // The GUI goes away and a new one attaches: a different client now owns the process.
        var sink2 = new MemoryStream();
        var client2 = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink2, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client2.Id] = client2;
        handler.SeedOwnerForTest("p1", client2.Id);
        pub.Poll(at + TimeSpan.FromSeconds(10));

        var told = Assert.Single(await SentEventually(sink2, 1));
        Assert.Equal("needs-input", told.GetProperty("params").GetProperty("state").GetString());
    }

    private static (ServerClient Client, MemoryStream Sink) Window(ConcurrentDictionary<string, ServerClient> clients)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        Assert.True(client.TryDeclareWindow());
        clients[client.Id] = client;
        return (client, sink);
    }

    [Fact]
    public async Task AWindow_HearsATerminalItDoesNotHold_AndOneNobodyHolds()
    {
        // A disconnect detaches every process from its client, and a terminal on a desktop nobody looks
        // at is never attached again: an owner-only push left the window's Working row saying "running"
        // for hours after the agent went idle.
        var (pub, pty, sink, proc, handler, clients) = Rig("claude");
        var (_, windowSink) = Window(clients);
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));
        await SentEventually(sink, 1);
        Assert.Equal(["needs-input"], States(sink));
        Assert.Equal("needs-input", Assert.Single(await SentEventually(windowSink, 1)).GetProperty("params").GetProperty("state").GetString());

        // The owner goes; the window still hears the next change.
        handler.SeedOwnerForTest("p1", "gone-client");
        proc.ReportActivity("working", null, at + TimeSpan.FromSeconds(4));
        pub.Poll(at + TimeSpan.FromSeconds(5));
        await SentEventually(windowSink, 2);
        Assert.Equal(["needs-input", "working"], States(windowSink));
    }

    // ── Who holds it: what a "held in another window" card is re-checked against ──────────────────

    private static JsonElement Last(MemoryStream sink) => Sent(sink)[^1].GetProperty("params");

    private static string? Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Fact]
    public async Task EveryWindow_HearsWhoHoldsATerminal_AndThatTheHolderLetGo()
    {
        // The card stood after the other window closed: the refused window was never told anything more.
        var (pub, pty, _, proc, _, clients) = Rig("claude");
        var (_, refusedSink) = Window(clients);
        var (holder, holderSink) = Window(clients);
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        Assert.True(await proc.AttachAsync(holder, null, null));
        pub.Poll(at + TimeSpan.FromSeconds(3));
        await SentEventually(refusedSink, 1);
        await SentEventually(holderSink, 1);

        var seen = Last(refusedSink);
        Assert.Equal(ProcessHolding.Other, Str(seen, "held"));
        Assert.Equal(holder.Id, Str(seen, "holderClientId"));
        var own = Last(holderSink);
        Assert.Equal(ProcessHolding.You, Str(own, "held"));
        Assert.Null(Str(own, "holderClientId"));

        // The holder's connection ends (the other window closed): its hold is not live, and that is news.
        holder.Supersede();
        pub.Poll(at + TimeSpan.FromSeconds(4));
        await SentEventually(refusedSink, 2);
        Assert.Equal(ProcessHolding.None, Str(Last(refusedSink), "held"));
        Assert.Equal("needs-input", Str(Last(refusedSink), "state"));
    }

    [Fact]
    public async Task AHolderThatDetaches_IsNews_AndAClaimOrADetachNudgesATick()
    {
        var (pub, pty, _, proc, handler, clients) = Rig("claude");
        var nudges = CountNudges(handler);
        var (_, refusedSink) = Window(clients);
        var (holder, _) = Window(clients);
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        Assert.True(await proc.AttachAsync(holder, null, null));
        Assert.True(nudges() >= 1, "a claim did not ask for a tick");
        pub.Poll(at + TimeSpan.FromSeconds(3));
        await SentEventually(refusedSink, 1);

        var before = nudges();
        Assert.True(proc.DetachIf(holder));
        Assert.True(nudges() > before, "a release did not ask for a tick");
        pub.Poll(at + TimeSpan.FromSeconds(4));
        await SentEventually(refusedSink, 2);
        Assert.Equal(ProcessHolding.None, Str(Last(refusedSink), "held"));
    }

    [Fact]
    public async Task ATerminalThatEnded_IsSaidToBeGone_ToEveryWindowThatHeardIt()
    {
        var (pub, pty, _, proc, _, clients) = Rig("claude");
        var (_, windowSink) = Window(clients);
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));
        await SentEventually(windowSink, 1);

        proc.Model.State = ProcessModelState.Exited;
        pub.Poll(at + TimeSpan.FromSeconds(5));
        await SentEventually(windowSink, 2);
        var gone = Last(windowSink);
        Assert.True(gone.GetProperty("gone").GetBoolean());
        Assert.Equal(ProcessHolding.None, Str(gone, "held"));
    }

    [Fact]
    public void ANonWindow_IsToldWhetherItHolds_NeverWhoDoes()
    {
        var agent = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(Stream.Null));
        var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(Stream.Null));
        Assert.True(window.TryDeclareWindow());
        Assert.Equal(ProcessHolding.Other, ProcessHolding.HeldFor("someone", agent));
        Assert.Null(ProcessHolding.HolderIdFor("someone", agent));
        Assert.Equal("someone", ProcessHolding.HolderIdFor("someone", window));
        Assert.Equal(ProcessHolding.You, ProcessHolding.HeldFor(window.Id, window));
        Assert.Null(ProcessHolding.HolderIdFor(window.Id, window));
        Assert.Equal(ProcessHolding.None, ProcessHolding.HeldFor(null, window));
    }

    [Fact]
    public async Task AWindowThatArrivesLater_IsToldTheCurrentState_Once()
    {
        var (pub, pty, _, proc, _, clients) = Rig("claude");
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));

        var (_, windowSink) = Window(clients);
        pub.Poll(at + TimeSpan.FromSeconds(5));
        pub.Poll(at + TimeSpan.FromSeconds(7));
        await SentEventually(windowSink, 1);
        await Task.Delay(50);
        Assert.Equal(["needs-input"], States(windowSink));
    }

    [Fact]
    public async Task AWindowThatArrivesLater_IsToldAFinishedTurnNobodyRead()
    {
        // A redeploy restarts the window, and only terminals with a tile are attached again: a docked
        // agent, or one on a desktop that is not open, has no owner. Its finished turn is still held
        // here, and the new window must hear it, or its green To-review row is gone for good.
        var (pub, pty, _, proc, _, clients) = Rig("claude");
        pty.Feed("\x1b[2J\x1b[H● Reading files\r\n✻ Cooking… (4s)\r\n\r\n────────\r\n❯\r\n────────\r\n  esc to interrupt\r\n");
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(1));
        pty.Feed("\x1b[2J\x1b[H● Done. All 14 tests pass.\r\n\r\n────────\r\n❯\r\n────────\r\n  ? for shortcuts\r\n");
        var idleAt = await WaitForOutputAfterAsync(proc, at);
        pub.Poll(idleAt + TimeSpan.FromSeconds(10));

        var (_, windowSink) = Window(clients);
        pub.Poll(idleAt + TimeSpan.FromSeconds(12));
        var sent = await SentEventually(windowSink, 1);
        var p = Assert.Single(sent).GetProperty("params");
        Assert.Equal("idle", p.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Object, p.GetProperty("outcome").ValueKind);
        Assert.Equal("Done. All 14 tests pass.", p.GetProperty("outcome").GetProperty("said").GetString());
    }

    [Fact]
    public async Task AWindowThatHeardAProcess_IsToldWhenItIsGone()
    {
        // process.exited reaches the owner alone; a window that is not the owner would otherwise keep
        // the last state it heard for the life of the page.
        var (pub, pty, _, proc, _, clients) = Rig("claude");
        var (_, windowSink) = Window(clients);
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));
        await SentEventually(windowSink, 1);

        proc.Model.State = ProcessModelState.Exited;
        pub.Poll(at + TimeSpan.FromSeconds(5));
        await SentEventually(windowSink, 2);
        Assert.Equal(["needs-input", "unknown"], States(windowSink));
    }

    [Fact]
    public async Task OutputStillArriving_IsNotYetAPrompt_AndAPlainShellSaysNothing()
    {
        var (pub, pty, sink, proc, _, _) = Rig("claude");
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromMilliseconds(100)); // not quiet long enough
        Assert.DoesNotContain(Sent(sink), e => e.GetProperty("params").GetProperty("state").GetString() == "needs-input");

        var (pub2, pty2, sink2, proc2, _, _) = Rig("pwsh");
        pty2.Feed("PS> ls\r\n");
        var at2 = await WaitForOutputAsync(proc2);
        pub2.Poll(at2 + TimeSpan.FromSeconds(30)); // unknown program: never needs-input
        Assert.DoesNotContain(Sent(sink2), e => e.GetProperty("params").GetProperty("state").GetString() == "needs-input");
    }

    [Fact]
    public async Task AnExplicitReport_BeatsTheScreen_UntilTheUserTypes()
    {
        // A program the classifier knows nothing about: only its own word can say it is waiting.
        var (pub, pty, sink, proc, _, _) = Rig("some-agent");
        pty.Feed("thinking...\r\n");
        var at = await WaitForOutputAsync(proc);

        proc.ReportActivity("needs-input", "approve the plan?", at + TimeSpan.FromMilliseconds(50));
        pub.Poll(at + TimeSpan.FromSeconds(1));
        var told = Assert.Single(await SentEventually(sink, 1));
        Assert.Equal("approve the plan?", told.GetProperty("params").GetProperty("evidence").GetString());

        proc.WriteInput(Convert.ToBase64String("y\r"u8.ToArray()));
        Assert.Equal(ActivityClassifier.Unknown, proc.CurrentActivity(at + TimeSpan.FromSeconds(2))!.State);
    }

    /// <summary>
    /// The process-table snapshot (the one costly step, seconds on a loaded host) ran under
    /// <c>_activityLock</c> — which the emulator's OSC callback takes while the pump's lock is held,
    /// so every PTY read under this process stalled behind a scan. The scan runs outside it now.
    /// </summary>
    [Fact]
    public async Task TheProcessTableScan_DoesNotHoldTheActivityLock()
    {
        var (_, pty, _, proc, _, _) = Rig("pwsh");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        proc.ProcessTable = () =>
        {
            entered.Set();
            // Held until the test lets go (twice the hang bound, only a guard): while it is held, a
            // report can finish only if the scan does not hold the activity lock.
            release.Wait(TestTimeouts.Hang * 2);
            return [];
        };
        pty.Feed("PS> ");
        var at = await WaitForOutputAsync(proc);

        // Both on threads of their own. The report used to be a pool task raced against a 5s
        // Task.Delay, and under a loaded full suite the pool did not START it within 5s
        // ("Expected: Task { Status = WaitingToRun }") — a scheduling delay read as lock contention.
        var poll = Task.Factory.StartNew(() => proc.CurrentActivity(at + TimeSpan.FromSeconds(1)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang), "the scan never started");
            // Anything else that takes the activity lock — here a hook's report — must not wait on it.
            // The scan is still held, so the report finishing at all is the proof; the bound only stops
            // a regression from hanging the run, and is shorter than the scan's own guard.
            var report = Task.Factory.StartNew(() => proc.ReportActivity("working", null, at),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await report.WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            release.Set();
            await poll.WaitAsync(TestTimeouts.Hang);
        }
    }

    [Fact]
    public async Task ABareAgent_UnderAShellPane_IsFollowedLikeASpawnedOne()
    {
        // The pane was spawned as a shell; the user typed `claude`. The process table says so.
        var (_, pty, _, proc, _, _) = Rig("pwsh");
        proc.ProcessTable = () =>
        [
            new(1, 0, "pwsh.exe", []),
            new(2, 1, "claude.exe", []),
        ];
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);

        Assert.Equal(ActivityClassifier.NeedsInput, proc.CurrentActivity(at + TimeSpan.FromSeconds(2))!.State);
    }

    [Fact]
    public async Task ThePublishedActivity_NamesTheAgent_SpawnedOrFoundUnderTheShell()
    {
        // Spawned as the agent: named from its own command, path and extension dropped.
        var (pub, pty, sink, proc, _, _) = Rig(@"C:\tools\Codex.exe");
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);
        pub.Poll(at + TimeSpan.FromSeconds(3));
        var sent = Assert.Single(await SentEventually(sink, 1));
        Assert.Equal("codex", sent.GetProperty("params").GetProperty("agent").GetString());

        // A shell with an agent typed at its prompt: the one found under it.
        var (pub2, pty2, sink2, proc2, _, _) = Rig("pwsh");
        proc2.ProcessTable = () => [new(1, 0, "pwsh.exe", []), new(2, 1, "gemini.exe", [])];
        pty2.Feed("hello\r\n");
        var at2 = await WaitForOutputAsync(proc2);
        pub2.Poll(at2 + TimeSpan.FromSeconds(3));
        var sent2 = Assert.Single(await SentEventually(sink2, 1));
        Assert.Equal("gemini", sent2.GetProperty("params").GetProperty("agent").GetString());
        Assert.Equal("gemini", proc2.DetectedAgent);
    }

    [Fact]
    public async Task AnUnreadableProcessTable_KeepsTheAgentLastFound_AQuitAgentIsStillDropped()
    {
        // An empty snapshot is what AgentProcessDetector.Snapshot answers when it cannot read the table. It used to
        // clear the agent, and every window showed the bare program instead of the agent's project until the next
        // lookup found it again.
        var (_, pty, _, proc, _, _) = Rig("pwsh");
        IReadOnlyList<AgentProcessDetector.ProcInfo> table = [new(1, 0, "pwsh.exe", []), new(2, 1, "claude.exe", [])];
        proc.ProcessTable = () => table;
        pty.Feed("x\r\n");
        var at = await WaitForOutputAsync(proc);
        proc.CurrentActivity(at + TimeSpan.FromSeconds(3));
        Assert.Equal("claude", proc.DetectedAgent);

        // The pane draws again (a lookup is due only after output: a silent pane runs what it ran).
        pty.Feed("y\r\n");
        var at2 = await WaitForOutputAfterAsync(proc, at);
        table = [];
        proc.CurrentActivity(at2 + TimeSpan.FromSeconds(6));
        Assert.Equal("claude", proc.DetectedAgent);

        // A table that can be read and no longer has it: the user quit the agent (and the shell drew its prompt).
        pty.Feed("PS> ");
        var at3 = await WaitForOutputAfterAsync(proc, at2);
        table = [new(1, 0, "pwsh.exe", [])];
        proc.CurrentActivity(at3 + TimeSpan.FromSeconds(9));
        Assert.Null(proc.DetectedAgent);
    }

    [Fact]
    public async Task ASilentPane_IsNotLookedUpAgain_UntilItDrawsOrAMinutePasses()
    {
        // Every idle pane used to snapshot the process table every 2 s for as long as it was open. A pane that printed
        // nothing since the last lookup runs what it ran: it is asked again only after output, or a minute on.
        var (_, pty, _, proc, _, _) = Rig("pwsh");
        var reads = 0;
        proc.ProcessTable = () => { reads++; return [new(1, 0, "pwsh.exe", [])]; };
        pty.Feed("x\r\n");
        var at = await WaitForOutputAsync(proc);
        proc.CurrentActivity(at + TimeSpan.FromSeconds(3));
        Assert.Equal(1, reads);
        for (var s = 6; s <= 60; s += 3) proc.CurrentActivity(at + TimeSpan.FromSeconds(s));
        Assert.Equal(1, reads);
        proc.CurrentActivity(at + TimeSpan.FromSeconds(64));
        Assert.Equal(2, reads);
        pty.Feed("y\r\n");
        var at2 = await WaitForOutputAfterAsync(proc, at);
        proc.CurrentActivity(at2 + TimeSpan.FromSeconds(67));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task AnAgentStartedWithFlags_ThroughAnAlias_OrAsAgy_IsNamedAsTheAgent()
    {
        // The window names a terminal by the agent the daemon reports: a spawn line with flags, a user's alias or
        // wrapper (`alias cdsp='claude --dangerously-skip-permissions'`, run under a shell), and Antigravity's agy
        // all have to come out as the agent, or the row is left with the bare command line.
        var (_, _, _, flagged, _, _) = Rig("claude --dangerously-skip-permissions -c");
        Assert.Equal("claude", flagged.DetectedAgent);

        var (_, _, _, agy, _, _) = Rig("agy --dangerously-skip-permissions -c");
        Assert.Equal("agy", agy.DetectedAgent);

        var (_, pty, _, alias, _, _) = Rig("cdsp -c");
        alias.ProcessTable = () =>
        [
            new(1, 0, "bash", ["-c", "cdsp -c"]),
            new(2, 1, "/home/u/.local/bin/claude", ["--dangerously-skip-permissions", "-c"]),
        ];
        pty.Feed("x\r\n");
        var at = await WaitForOutputAsync(alias);
        alias.CurrentActivity(at + TimeSpan.FromSeconds(3));
        Assert.Equal("claude", alias.DetectedAgent);
    }

    [Fact]
    public async Task APlainProgram_NamesNoAgent()
    {
        var (_, pty, _, proc, _, _) = Rig("pwsh");
        proc.ProcessTable = () => [new(1, 0, "pwsh.exe", []), new(2, 1, "vim.exe", [])];
        pty.Feed("x\r\n");
        var at = await WaitForOutputAsync(proc);
        proc.CurrentActivity(at + TimeSpan.FromSeconds(2));
        Assert.Null(proc.DetectedAgent);
    }

    [Fact]
    public async Task AShellPane_WithNoAgentBelowIt_StaysUnknown_EvenShowingAPromptLikeScreen()
    {
        var (_, pty, _, proc, _, _) = Rig("pwsh");
        proc.ProcessTable = () => [new(1, 0, "pwsh.exe", []), new(2, 1, "vim.exe", [])];
        pty.Feed(ClaudePrompt);
        var at = await WaitForOutputAsync(proc);

        Assert.Equal(ActivityClassifier.Unknown, proc.CurrentActivity(at + TimeSpan.FromSeconds(2))!.State);
    }

    [Fact]
    public async Task AReport_IsDropped_WhenTheProgramPrintsAgain()
    {
        var (_, pty, _, proc, _, _) = Rig("some-agent");
        pty.Feed("first\r\n");
        var at = await WaitForOutputAsync(proc);
        proc.ReportActivity("needs-input", null, at - TimeSpan.FromSeconds(10));

        // Output arrived well after the report: the program has moved on.
        Assert.Equal(ActivityClassifier.Unknown, proc.CurrentActivity(at + TimeSpan.FromSeconds(1))!.State);
    }

    // ── The ended turn: kept by the daemon, so a window that comes back still has it ───────────────

    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AServicesTurnThatEnds_IsNoNews()
    {
        var (publisher, _, _, _, _, _) = Rig("claude");
        publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Working), T0, service: true);
        Assert.Null(publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Idle, "Done."), T0.AddSeconds(30), service: true));
    }

    [Fact]
    public void ATurnThatEnds_LeavesWhatItSaid_UntilItIsRead()
    {
        var (publisher, _, _, _, handler, _) = Rig("claude");

        publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Working), T0);
        var outcome = publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Idle, " Done: tests pass. "), T0.AddSeconds(30));

        Assert.Equal(new ActivityPublisher.TurnOutcome(T0.AddSeconds(30), "Done: tests pass."), outcome);
        // Later idle ticks keep it: nothing has read it.
        Assert.Equal(outcome, publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Idle, "x"), T0.AddMinutes(5)));

        Assert.True(handler.SettleOutcome!("p1", ActivityPublisher.WireMs(outcome!.At)));
        Assert.Null(publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Idle), T0.AddMinutes(6)));
        Assert.False(handler.SettleOutcome!("p1", null));
    }

    [Fact]
    public void AShortTurn_IsNotNews_AndANewTurnOrAQuestion_SupersedesTheLast()
    {
        var (publisher, _, _, _, _, _) = Rig("claude");
        var working = new ActivityClassifier.Verdict(ActivityClassifier.Working);
        var idle = new ActivityClassifier.Verdict(ActivityClassifier.Idle, "ok");

        publisher.TrackTurn("p1", working, T0);
        Assert.Null(publisher.TrackTurn("p1", idle, T0.AddSeconds(2)));

        publisher.TrackTurn("p1", working, T0.AddSeconds(10));
        Assert.NotNull(publisher.TrackTurn("p1", idle, T0.AddSeconds(30)));
        Assert.Null(publisher.TrackTurn("p1", working, T0.AddSeconds(40)));

        publisher.TrackTurn("p1", idle with { }, T0.AddSeconds(50));
        publisher.TrackTurn("p1", working, T0.AddSeconds(60));
        Assert.NotNull(publisher.TrackTurn("p1", idle, T0.AddSeconds(70)));
        Assert.Null(publisher.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Proceed?"), T0.AddSeconds(80)));
    }

    /// <summary>
    /// "No output for a while" is the daemon's word now, pushed with the activity: once when a working terminal goes
    /// quiet and once when it comes back — never per tick, and never decided by a window from <c>lastOutputAt</c>, which
    /// is as of the last frame (frames are sent on change, so a window's copy of it went stale the moment it arrived).
    /// </summary>
    [Fact]
    public async Task GoingQuiet_IsPushedOnceWhenItBegins_AndOnceWhenItEnds()
    {
        var (pub, pty, sink, proc, _, _) = Rig("some-agent");
        pty.Feed("thinking...\r\n");
        var at = await WaitForOutputAsync(proc);
        proc.ReportActivity("working", "on it", at);
        pub.Poll(at + TimeSpan.FromSeconds(1));
        for (var s = 2; s < 60; s++) pub.Poll(at + TimeSpan.FromSeconds(s));
        var sent = await SentEventually(sink, 2);
        Assert.Equal(2, sent.Count);
        Assert.False(HasQuiet(sent[0]));
        var quiet = sent[1].GetProperty("params").GetProperty("quiet");
        Assert.Equal(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), quiet.GetProperty("since").GetInt64());

        // Output again: no longer quiet, said once.
        pty.Feed("more\r\n");
        var again = await WaitForOutputAfterAsync(proc, at);
        proc.ReportActivity("working", "on it", again);
        for (var s = 0; s < 5; s++) pub.Poll(again + TimeSpan.FromSeconds(s));
        sent = await SentEventually(sink, 3);
        Assert.Equal(3, sent.Count);
        Assert.False(HasQuiet(sent[2]));
    }

    private static bool HasQuiet(JsonElement frame) =>
        frame.GetProperty("params").TryGetProperty("quiet", out var q) && q.ValueKind == JsonValueKind.Object;
    /// <summary>
    /// A read decided in a window lands later: the phone shows turn A's outcome, the user reads it, and by the time the
    /// settle lands the agent has finished turn B. The settle names A; B, which nobody has seen, stays in every Inbox.
    /// Before, the settle named only the terminal and cleared B.
    /// </summary>
    [Fact]
    public void ASettle_ClearsTheOutcomeItRead_NeverOneThatEndedSince()
    {
        var (pub, _, _, proc, _, _) = Rig("claude");
        var t0 = DateTime.UtcNow;
        pub.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Working), t0);
        var a = pub.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Idle, "first"), t0.AddSeconds(10))!;
        var readA = ActivityPublisher.WireMs(a.At);
        pub.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Working), t0.AddSeconds(20));
        var b = pub.TrackTurn("p1", new ActivityClassifier.Verdict(ActivityClassifier.Idle, "second"), t0.AddSeconds(30))!;

        Assert.False(pub.Settle("p1", readA));
        Assert.Equal("second", pub.OutcomeOf("p1")?.Said);
        Assert.True(pub.Settle("p1", ActivityPublisher.WireMs(b.At)));
        Assert.Null(pub.OutcomeOf("p1"));
        GC.KeepAlive(proc);
    }
}
