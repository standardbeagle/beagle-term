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
    public async Task AnUnansweredQuestion_WithBackgroundWorkRunning_IsWaitingForYou_NamingTheWork()
    {
        // Questions waiting on the user outrank everything the terminal is doing: an agent that asks while its
        // subagents run must still light the tab. The work is named beside the question, never in its place.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent,
            new { type = "shell", status = "running", description = "fleet-run tests" }));
        var wait = rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");

        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.False(verdict.InBackground);
        Assert.Equal("Waiting for your answer: Plan · 1 subagent, 1 shell running", verdict.Evidence);
        rig.Proc.EndUserWait(wait, answered: true, DateTime.UtcNow);
    }

    [Fact]
    public async Task AnAnsweredQuestion_WhoseLongPollIsStillOpen_IsTheBackgroundWork_NotWaitingForYou()
    {
        // The report: "waiting for input" on a terminal with 12 background tasks, its review submitted, a
        // surface.waitEvent on it still in flight. The answer settles the question when it is recorded; the
        // lingering long-poll does not hold the terminal on the user.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent,
            new { type = "shell", status = "running", description = "fleet-run tests" }));
        var lingering = rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(Later(10))!.State);

        rig.Proc.SettleUserWait("plan");
        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal("waiting on 1 subagent, 1 shell", verdict.Evidence);

        // The long-poll finally returns empty: no grace for a question already settled.
        var returned = DateTime.UtcNow;
        rig.Proc.EndUserWait(lingering, answered: false, returned);
        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(returned)!.State);
    }

    [Fact]
    public async Task AnAnsweredQuestion_WithNothingRunning_IsWhatTheLifecycleSays()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        var lingering = rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");
        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.NeedsInput, verdict.State);
        Assert.Equal("Waiting for your answer: Plan", verdict.Evidence);

        // A wait on another question is untouched by this one's answer.
        var other = rig.Proc.BeginUserWait("review", "Waiting for your answer: Review");
        rig.Proc.SettleUserWait("plan");
        Assert.Equal("Waiting for your answer: Review", rig.Proc.CurrentActivity(Later(10))!.Evidence);
        rig.Proc.EndUserWait(other, answered: true, DateTime.UtcNow);

        // Both settled, the plan's long-poll still open: the idle screen decides.
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(11))!.State);
        rig.Proc.EndUserWait(lingering, answered: false, DateTime.UtcNow);
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(DateTime.UtcNow.AddSeconds(1))!.State);
    }

    [Fact]
    public async Task APermissionPrompt_StillStops_WhateverRunsInTheBackground()
    {
        // A real question from the agent (its Notification hook: a permission prompt) stands as it is: an open
        // review wait beside it does not replace its evidence.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        var wait = rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");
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
        rig.Proc.EndUserWait(wait, answered: true, DateTime.UtcNow);
    }

    [Fact]
    public void TheRule_AnOpenQuestionIsNeedsInput_AndLeavesAnyOtherNeedsInputAlone()
    {
        var work = new ActivityClassifier.BackgroundWork(0, 0, 0, Other: 12);
        var asked = new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Allow?", Background: work);
        Assert.Same(asked, ActivityClassifier.OverUserWait(asked, "Waiting for your answer: Plan"));

        var held = new ActivityClassifier.Verdict(ActivityClassifier.Working, "waiting on 12 background tasks",
            Background: work, InBackground: true);
        var open = ActivityClassifier.OverUserWait(held, "Waiting for your answer: Plan");
        Assert.Equal((ActivityClassifier.NeedsInput, false, "Waiting for your answer: Plan · 12 background tasks running"),
            (open.State, open.InBackground, open.Evidence));
        Assert.Same(work, open.Background);

        var quiet = ActivityClassifier.OverUserWait(new ActivityClassifier.Verdict(ActivityClassifier.Idle), "Waiting for your answer: Plan");
        Assert.Equal((ActivityClassifier.NeedsInput, "Waiting for your answer: Plan"), (quiet.State, quiet.Evidence));
    }

    [Fact]
    public async Task ShellsAFinishedSubagentLeft_LeaveTheTurnDone_AndAreNamedAsLeftover()
    {
        // The 2026-12-09 report through the wire: the main Stop lists only shells, each found in a subagent's
        // transcript, and that subagent is no longer in the list — it reported. The turn is done.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id),
            new { type = "shell", status = "running", description = "Watch CI", id = "b1", launchedBy = "a-reported" },
            new { type = "shell", status = "running", description = "Watch CI", id = "b2", launchedBy = "a-reported" }));

        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.False(verdict.InBackground);
        Assert.Equal(new ActivityClassifier.BackgroundWork(0, 2, 0), verdict.Leftover);
    }

    [Fact]
    public async Task AShellTheMainAgentLaunched_HoldsTheTurn_SinceItEnded()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id),
            new { type = "shell", status = "running", description = "dotnet build", id = "b1", launchedBy = "main" }));

        var at = Later(10);
        var verdict = rig.Proc.CurrentActivity(at)!;
        Assert.True(verdict.InBackground);
        Assert.Equal(at, verdict.BackgroundSince);
        Assert.False(verdict.Stale);
        // The since holds across polls; the wait is measured from when it began.
        Assert.Equal(at, rig.Proc.CurrentActivity(at.AddMinutes(1))!.BackgroundSince);
    }

    [Fact]
    public async Task BackgroundWork_GoesStale_AfterHalfAnHourWithNoOutput_ButNotWhileItWrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bt-stale-" + Guid.NewGuid().ToString("N"), "tasks");
        Directory.CreateDirectory(dir);
        try
        {
            var output = Path.Combine(dir, "b1.output");
            File.WriteAllText(output, "building…");
            var rig = Make();
            await ShowAsync(rig, IdleClaude, "bypass permissions");
            await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id),
                new { type = "shell", status = "running", description = "dotnet build", id = "b1", launchedBy = "main", outputFile = output }));

            var began = Later(10);
            Assert.False(rig.Proc.CurrentActivity(began)!.Stale);

            // An hour on, the build wrote a minute ago: a quiet turn over a live build is not stale.
            var hourOn = began.AddHours(1);
            File.SetLastWriteTimeUtc(output, hourOn.AddMinutes(-1));
            Assert.False(rig.Proc.CurrentActivity(hourOn)!.Stale);

            // Two hours on, nothing written since: a watcher nobody reads.
            Assert.True(rig.Proc.CurrentActivity(began.AddHours(2))!.Stale);
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); }
    }

    [Fact]
    public async Task ASubagentStop_DoesNotHoldTheMainTurn_ForTheAgentThatStopped()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id),
            background = new
            {
                stoppingAgent = "a1",
                tasks = new object[]
                {
                    new { type = "subagent", status = "running", id = "a1", agentType = "general-purpose" },
                    new { type = "shell", status = "running", id = "b1", launchedBy = "a1" },
                },
            },
        });

        var verdict = rig.Proc.CurrentActivity(Later(10))!;
        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.Equal(new ActivityClassifier.BackgroundWork(0, 1, 0), verdict.Leftover);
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
