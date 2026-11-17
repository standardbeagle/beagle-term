using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Porta.Pty;
using Xunit;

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

    private static (ActivityPublisher Pub, FeedablePty Pty, MemoryStream Sink, ManagedProcess Proc, ProcessRpcHandler Handler, ConcurrentDictionary<string, ServerClient> Clients) Rig(string command)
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
        return (new ActivityPublisher(handler), pty, sink, proc, handler, clients);
    }

    private static List<JsonElement> Sent(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "process.activity").ToList();

    private static async Task<DateTime> WaitForOutputAsync(ManagedProcess p)
    {
        for (var i = 0; i < 200 && p.LastOutputAt is null; i++) await Task.Delay(10);
        return p.LastOutputAt ?? throw new TimeoutException("no output seen");
    }

    private static async Task<List<JsonElement>> SentEventually(MemoryStream sink, int count)
    {
        for (var i = 0; i < 200; i++)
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
        for (var i = 0; i < 200 && !(p.LastOutputAt > after); i++) await Task.Delay(10);
        return p.LastOutputAt is { } at && at > after ? at : throw new TimeoutException("no new output seen");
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

        await SentEventually(sink, 1);
        Assert.Equal(new string?[] { "working" }, States(sink));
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
}
