using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// <c>process.reportActivity {background}</c> — what the agent's Stop / SubagentStop hook says still runs
/// behind its turn — through the handler, the process and the publisher: it holds an idle screen working
/// in background, only the terminal itself may say it, and a new turn retires it.
/// </summary>
public class BackgroundReportTests
{
    private const string Clear = "\u001b[2J\u001b[H";

    private const string IdleClaude =
        "● Started two agents; I'll pick up their results.\r\n\r\n" +
        "────────────────────────────────────────\r\n❯\r\n────────────────────────────────────────\r\n" +
        "  ⏵⏵ bypass permissions on · ↓ to manage\r\n";

    private const string BusyClaude =
        "● Reading the results.\r\n\r\n✢ Puttering… (3s)\r\n\r\n" +
        "────────────────────────────────────────\r\n❯\r\n────────────────────────────────────────\r\n" +
        "  ⏵⏵ bypass permissions on · esc to interrupt · ↓ to manage\r\n";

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

    private sealed record Rig(string Id, ProcessRpcHandler Handler, ManagedProcess Proc, FeedablePty Pty,
        ServerClient Client, MemoryStream Sink);

    private static Rig Make()
    {
        // A process id of its own: tokens are process-wide, and a shared "p1" is revoked by other suites.
        var id = "bg-" + Guid.NewGuid().ToString("N");
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [] };
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest(id, client.Id);
        return new Rig(id, handler, proc, pty, client, sink);
    }

    private static async Task ShowAsync(Rig rig, string screen, string marker)
    {
        rig.Pty.Feed(Clear + screen);
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until;)
        {
            var (tail, _) = rig.Proc.Pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
            if (tail?.Contains(marker) == true && !(marker != "esc to interrupt" && tail.Contains("esc to interrupt"))) return;
            await Task.Delay(10);
        }
        Assert.Fail($"the screen never showed '{marker}'");
    }

    private static async Task<JsonElement> CallAsync(Rig rig, object args)
    {
        rig.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "process.reportActivity", args))!;
        await rig.Handler.HandleAsync("process.reportActivity", rig.Client, request, CancellationToken.None);
        return JsonDocument.Parse(rig.Sink.ToArray()).RootElement.Clone();
    }

    private static object Report(string id, string? token, params object[] tasks) =>
        token is null
            ? new { processId = id, background = new { tasks } }
            : new { processId = id, callerToken = token, background = new { tasks } };

    private static readonly object RunningAgent = new { type = "subagent", status = "running", description = "Run the suites", agentType = "general-purpose" };

    /// <summary>Far enough past the last output that the screen's verdict is settled.</summary>
    private static DateTime Later(int seconds) => DateTime.UtcNow.AddSeconds(seconds);

    [Fact]
    public async Task AReportedAgent_HoldsAnIdleScreen_WorkingInBackground()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(10))!.State);

        var reply = await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        Assert.True(reply.TryGetProperty("result", out _), reply.ToString());

        var verdict = rig.Proc.CurrentActivity(Later(20))!;
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal("waiting on 1 subagent", verdict.Evidence);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Run the suites", null), Assert.Single(verdict.Background!.Subagents));
    }

    [Fact]
    public async Task AQuestionHeldOpen_WithBackgroundWorkRunning_IsWorkingInBackground_NotWaitingForYou()
    {
        // The report: "waiting for input" on a terminal with 12 background tasks. Something in it waited on a review
        // panel (surface.waitEvent), and that wait used to decide needs-input before anything else was read.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent,
            new { type = "shell", status = "running", description = "fleet-run tests" }));
        rig.Proc.BeginUserWait("Waiting for your answer: Plan");

        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        // The question is still named: it is not lost, only not a stop.
        Assert.Equal("waiting on 1 subagent, 1 shell · Waiting for your answer: Plan", verdict.Evidence);

        // The work ends (the next Stop says nothing runs): the open question is the terminal's state again.
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id)));
        var after = rig.Proc.CurrentActivity(Later(30))!;
        Assert.Equal(ActivityClassifier.NeedsInput, after.State);
        Assert.Equal("Waiting for your answer: Plan", after.Evidence);
        rig.Proc.EndUserWait(answered: true, DateTime.UtcNow);
    }

    [Fact]
    public async Task AQuestionHeldOpen_WithNothingRunning_IsWaitingForYou_AsBefore()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        rig.Proc.BeginUserWait("Waiting for your answer: Plan");
        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal("Waiting for your answer: Plan", verdict.Evidence);
        rig.Proc.EndUserWait(answered: true, DateTime.UtcNow);
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(11))!.State);
    }

    [Fact]
    public async Task APermissionPrompt_StillStops_WhateverRunsInTheBackground()
    {
        // A real question from the agent (its Notification hook: a permission prompt) is the agent stopped on the
        // user: background work does not hide it, and neither does an open review wait beside it.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        rig.Proc.BeginUserWait("Waiting for your answer: Plan");
        rig.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(8, "process.reportActivity", new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), state = "needs-input",
            lifecycle = "hook:Notification", evidence = "Claude needs your permission to use Bash",
        }))!;
        await rig.Handler.HandleAsync("process.reportActivity", rig.Client, request, CancellationToken.None);

        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal("Claude needs your permission to use Bash", verdict.Evidence);
        rig.Proc.EndUserWait(answered: true, DateTime.UtcNow);
    }

    [Fact]
    public void TheRule_LeavesAnyOtherNeedsInputAlone()
    {
        var work = new ActivityClassifier.BackgroundWork(0, 0, 0, Other: 12);
        var asked = new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Allow?", Background: work);
        Assert.Same(asked, ActivityClassifier.OverUserWait(asked, "Waiting for your answer: Plan"));

        var idle = new ActivityClassifier.Verdict(ActivityClassifier.Idle, Background: work);
        var held = ActivityClassifier.OverUserWait(idle, null);
        Assert.Equal((ActivityClassifier.Working, true, "waiting on 12 background tasks"), (held.State, held.InBackground, held.Evidence));

        var quiet = ActivityClassifier.OverUserWait(new ActivityClassifier.Verdict(ActivityClassifier.Idle), "Waiting for your answer: Plan");
        Assert.Equal((ActivityClassifier.NeedsInput, "Waiting for your answer: Plan"), (quiet.State, quiet.Evidence));
    }

    [Fact]
    public async Task AnEmptyReport_IsNothingRunning()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id)));

        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(10))!.State);
    }

    [Fact]
    public async Task OnlyTheTerminalItself_MayReportItsBackground()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");

        var anonymous = await CallAsync(rig, Report(rig.Id, null, RunningAgent));
        Assert.Equal("no-identity", anonymous.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var other = await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue("bg-other-" + Guid.NewGuid().ToString("N")), RunningAgent));
        Assert.Equal("not-you", other.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(10))!.State);
    }

    [Fact]
    public async Task ANewTurn_RetiresTheReport_AndItsEndIsFinished()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        Assert.True(rig.Proc.CurrentActivity(Later(10))!.InBackground);

        // The agent woke to read what its subagent left: a turn, whose own Stop will report again.
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        Assert.True(rig.Proc.CurrentActivity(Later(1))!.Busy);

        // That turn ended and its Stop hook never ran (interrupted): the old report does not outlive it.
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        var after = rig.Proc.CurrentActivity(Later(30))!;
        Assert.Equal(ActivityClassifier.Idle, after.State);
        Assert.False(after.InBackground);
    }

    [Fact]
    public async Task AStopHookThatRunsUnderTheSpinner_IsKeptForTheIdleScreen()
    {
        // Claude Code runs the Stop hook before it takes the spinner down: the report lands mid-"turn".
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        Assert.True(rig.Proc.CurrentActivity(Later(1))!.Busy);
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        Assert.True(rig.Proc.CurrentActivity(Later(1))!.Busy);

        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Assert.True(rig.Proc.CurrentActivity(Later(10))!.InBackground);
    }

    [Fact]
    public async Task TheLastTaskEnding_IsHeldForTheWake_ThenFinished()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        var t = Later(10);
        Assert.True(rig.Proc.CurrentActivity(t)!.InBackground);

        // The subagent's SubagentStop: nothing left. Claude is about to wake; that moment is not "finished".
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id)));
        Assert.True(rig.Proc.CurrentActivity(t.AddSeconds(1))!.InBackground);
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(t + ActivityClassifier.BackgroundEndGrace + TimeSpan.FromSeconds(1))!.State);
    }

    [Fact]
    public async Task ThePush_SaysPhaseBackground()
    {
        var rig = Make();
        using var publisher = new ActivityPublisher(rig.Handler, TimeSpan.FromHours(1));
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));

        rig.Sink.SetLength(0);
        publisher.Poll(Later(10));
        var pushed = Encoding.UTF8.GetString(rig.Sink.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement)
            .Single(e => e.GetProperty("method").GetString() == "process.activity").GetProperty("params");

        Assert.Equal("working", pushed.GetProperty("state").GetString());
        Assert.Equal("background", pushed.GetProperty("phase").GetString());
        Assert.Equal(1, pushed.GetProperty("background").GetProperty("agents").GetInt32());
    }
}
