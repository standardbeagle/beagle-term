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
/// An agent's lifecycle hooks are the authority on its activity (<see cref="AgentLifecycle"/>): each report holds until
/// the next, through the repaints that used to expire it a second later; the screen speaks only where a hook cannot.
/// Through the handler (<c>process.reportActivity {lifecycle}</c>, what <c>beaglectl activity hook</c> sends), the
/// process and its verdict, plus the rule itself.
/// </summary>
public class AgentLifecycleTests
{
    private const string Clear = "\u001b[2J\u001b[H";

    private const string IdleClaude =
        "● Done.\r\n\r\n" +
        "────────────────────────────────────────\r\n❯\r\n────────────────────────────────────────\r\n" +
        "  ⏵⏵ bypass permissions on · ↓ to manage\r\n";

    private const string BusyClaude =
        "● Resuming.\r\n\r\n✢ Puttering… (3s)\r\n\r\n" +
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

    private static Rig Make(string command = "claude", IReadOnlyList<AgentProcessDetector.ProcInfo>? table = null)
    {
        // A process id of its own: tokens are process-wide, and a shared "p1" is revoked by other suites.
        var id = "lc-" + Guid.NewGuid().ToString("N");
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => table ?? [] };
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

    /// <summary>What <c>beaglectl activity hook &lt;event&gt;</c> sends from inside the terminal.</summary>
    private static Task<JsonElement> HookAsync(Rig rig, string hook, string state, string? evidence = null) =>
        CallAsync(rig, new { processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), state, lifecycle = "hook:" + hook, evidence });

    private static DateTime Later(int seconds) => DateTime.UtcNow.AddSeconds(seconds);

    private static AgentProcessDetector.ProcInfo P(int pid, int ppid, string name, params string[] args) => new(pid, ppid, name, args);

    /// <summary>
    /// The 2026-12-13 agy terminal: agy (typed into bash) ran <c>claude -p</c> as a tool. That Claude inherited the
    /// terminal's identity and the beagleterm plugin, and its hooks reported for the terminal: SessionStart flipped a
    /// working agy to idle, and Stop held idle for the rest of agy's turn. They are a Claude's that agy started, and
    /// the terminal's agent is agy: nothing of them lands.
    /// </summary>
    [Fact]
    public async Task AClaudeThatAgyStarted_DoesNotReportForAgysTerminal()
    {
        var rig = Make("bash", [P(1, 0, "bash"), P(10, 1, "agy", "--dangerously-skip-permissions"), P(20, 10, "claude", "-p", "review this")]);
        rig.Pty.Feed("\u001b]7501;state=working:app=antigravity\u001b\\");
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && rig.Proc.CurrentActivity(DateTime.UtcNow)?.State != ActivityClassifier.Working;)
            await Task.Delay(10);
        Assert.Equal("agy", rig.Proc.DetectedAgent);

        foreach (var (hook, state) in new[] { ("SessionStart", ActivityClassifier.Idle), ("UserPromptSubmit", ActivityClassifier.Working), ("Stop", ActivityClassifier.Idle) })
        {
            var reply = await HookAsync(rig, hook, state);
            Assert.Equal("nested-agent", reply.GetProperty("result").GetProperty("ignored").GetString());
        }
        Assert.Null(rig.Proc.LifecycleForTest);
        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(DateTime.UtcNow)!.State);

        // Its Stop hook's background report, which carries no state, is the nested Claude's too.
        var background = await CallAsync(rig, new { processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), hook = "claude",
            background = new { tasks = new[] { new { type = "shell", description = "x" } } } });
        Assert.Equal("nested-agent", background.GetProperty("result").GetProperty("ignored").GetString());
    }

    [Fact]
    public async Task AClaudeHook_ForATerminalSpawnedAsAgy_IsIgnored()
    {
        var rig = Make("agy");
        var reply = await HookAsync(rig, "Stop", ActivityClassifier.Idle);
        Assert.Equal("nested-agent", reply.GetProperty("result").GetProperty("ignored").GetString());
        Assert.Null(rig.Proc.LifecycleForTest);
    }

    /// <summary>A Claude typed into a shell is the terminal's agent: its hooks still decide, as always.</summary>
    [Fact]
    public async Task AClaudeInAShell_StillReportsForItsTerminal()
    {
        var rig = Make("bash", [P(1, 0, "bash"), P(10, 1, "claude"), P(20, 10, "agy", "-p", "a second opinion")]);
        var reply = await HookAsync(rig, "Stop", ActivityClassifier.Idle);
        Assert.False(reply.GetProperty("result").TryGetProperty("ignored", out _));
        Assert.Equal("hook:Stop", rig.Proc.LifecycleForTest?.Source);
    }

    [Fact]
    public async Task AResumedSession_ReachesIdle_BySessionStart_WithNoFurtherOutput()
    {
        // A resumed Claude draws its busy marker while it loads — the screen alone says "working", for good.
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        Assert.True(rig.Proc.CurrentActivity(Later(1))!.Busy);

        var reply = await HookAsync(rig, "SessionStart", "idle", "resumed");
        Assert.True(reply.TryGetProperty("result", out _), reply.ToString());

        // Nothing more is printed: the hook's word is the verdict, now and later, whatever the frozen screen shows.
        foreach (var at in new[] { 0, 1, 30, 600 })
        {
            var v = rig.Proc.CurrentActivity(Later(at))!;
            Assert.Equal(ActivityClassifier.Idle, v.State);
            Assert.Equal("hook:SessionStart", v.Source);
        }
    }

    [Fact]
    public async Task AStopReport_HoldsThroughRepaints_ThatUsedToExpireItASecondLater()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await HookAsync(rig, "Stop", "idle");

        // The footer repaints (spinner still up as Stop runs, then the idle prompt): no new turn without input.
        await ShowAsync(rig, BusyClaude + " ", "esc to interrupt");
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(2))!.State);
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Assert.Equal(("idle", "hook:Stop"), (rig.Proc.CurrentActivity(Later(1))!.State, rig.Proc.CurrentActivity(Later(1))!.Source));
    }

    [Fact]
    public async Task UserPromptSubmit_IsWorking_UntilStop_EvenOnAQuietIdleLookingScreen()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", "working");
        // Thinking, quiet, the busy marker not yet drawn: the hook says working.
        var v = rig.Proc.CurrentActivity(Later(5))!;
        Assert.Equal((ActivityClassifier.Working, "hook:UserPromptSubmit"), (v.State, v.Source));

        await HookAsync(rig, "PreToolUse", "working");
        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(Later(1))!.State);
        await HookAsync(rig, "Stop", "idle");
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(1))!.State);
    }

    [Fact]
    public async Task AWorkingReport_GivesWayToASettledIdlePrompt_AfterAnInterruptThatFiresNoStop()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", "working");
        // Esc ends the turn with no Stop hook: the prompt is back, its marker gone, quiet. Believed only past StaleAfter.
        var v = rig.Proc.CurrentActivity(Later(60))!;
        Assert.Equal(ActivityClassifier.Idle, v.State);
        Assert.StartsWith(AgentLifecycle.HeuristicPrefix, v.Source);
    }

    [Fact]
    public async Task APermissionNotification_IsNeedsInput_UntilItIsAnswered()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Notification", "needs-input", "Claude needs your permission to use Bash");
        var v = rig.Proc.CurrentActivity(Later(30))!;
        Assert.Equal((ActivityClassifier.NeedsInput, "Claude needs your permission to use Bash", "hook:Notification"), (v.State, v.Evidence, v.Source));

        // The user answers: the question is over, whatever the next hook says.
        rig.Proc.WriteInput(Convert.ToBase64String("1"u8.ToArray()), fromUser: true);
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(Later(30))!.State);
    }

    [Fact]
    public async Task InputAfterAnIdleReport_WithTheBusyMarkerUp_IsATurnTheHookDidNotReport()
    {
        // Codex reports only a turn's end (notify → BeagleState=idle): its next turn is the user's input plus the marker.
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", "idle");
        rig.Proc.WriteInput(Convert.ToBase64String("go\r"u8.ToArray()), fromUser: true);
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        var v = rig.Proc.CurrentActivity(Later(1))!;
        Assert.Equal(ActivityClassifier.Working, v.State);
        Assert.StartsWith(AgentLifecycle.HeuristicPrefix, v.Source);
    }

    [Fact]
    public async Task OnlyTheTerminalItself_MayReportItsLifecycle()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        var anonymous = await CallAsync(rig, new { processId = rig.Id, state = "idle", lifecycle = "hook:Stop" });
        Assert.Equal("no-identity", anonymous.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        var other = await CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue("lc-other-" + Guid.NewGuid().ToString("N")),
            state = "idle", lifecycle = "hook:Stop"
        });
        Assert.Equal("not-you", other.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Null(rig.Proc.LifecycleForTest);
    }

    [Fact]
    public async Task ABeagleStateHook_IsALifecycleReport_ThatHoldsPastTheProgramsNextOutput()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        rig.Pty.Feed("\u001b]1337;BeagleState=idle\u0007");
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && rig.Proc.LifecycleForTest is null;) await Task.Delay(10);
        Assert.Equal("hook:beagle-state", rig.Proc.LifecycleForTest!.Source);

        await ShowAsync(rig, BusyClaude + "  ", "esc to interrupt");   // a repaint, seconds later
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(5))!.State);
    }

    // ── The rule alone ──────────────────────────────────────────────────────────────────

    private static readonly DateTime T0 = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private static LifecycleReport Said(string state, string hook = "hook:Stop") => new(state, hook, null, T0, 0);
    private static readonly ActivityClassifier.Verdict ScreenBusy = new(ActivityClassifier.Working, Marked: true, Busy: true);
    private static readonly ActivityClassifier.Verdict ScreenIdle = new(ActivityClassifier.Idle, Marked: true);

    [Fact]
    public void ASpecificQuestionOnScreen_IsNeedsInput_WhateverWasReported()
    {
        var trust = new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Do you trust this folder?");
        var (v, src) = AgentLifecycle.Decide(Said(ActivityClassifier.Idle), trust, TimeSpan.Zero, false, T0);
        Assert.Equal((ActivityClassifier.NeedsInput, "screen:prompt"), (v.State, src));
        // A generic "waiting" guess is not a question: the hook still decides.
        var generic = trust with { Generic = true };
        Assert.Equal(ActivityClassifier.Idle, AgentLifecycle.Decide(Said(ActivityClassifier.Idle), generic, TimeSpan.Zero, false, T0).Verdict.State);
    }

    [Fact]
    public void AnIdleReport_IsNeverOverriddenByTheBusyMarkerAlone()
    {
        var (v, src) = AgentLifecycle.Decide(Said(ActivityClassifier.Idle, "hook:SessionStart"), ScreenBusy, TimeSpan.Zero, false, T0.AddHours(1));
        Assert.Equal((ActivityClassifier.Idle, "hook:SessionStart", T0), (v.State, src, v.ReportedAt));
    }

    [Fact]
    public void AWorkingReport_HoldsAgainstAnIdleScreen_UntilStaleAfter()
    {
        var quiet = ActivityClassifier.QuietBeforeIdle + TimeSpan.FromSeconds(1);
        var early = AgentLifecycle.Decide(Said(ActivityClassifier.Working, "hook:PreToolUse"), ScreenIdle, quiet, false, T0 + AgentLifecycle.StaleAfter - TimeSpan.FromSeconds(1));
        Assert.Equal(ActivityClassifier.Working, early.Verdict.State);
        var late = AgentLifecycle.Decide(Said(ActivityClassifier.Working, "hook:PreToolUse"), ScreenIdle, quiet, false, T0 + AgentLifecycle.StaleAfter);
        Assert.Equal((ActivityClassifier.Idle, AgentLifecycle.HeuristicPrefix + "busy-marker-gone"), (late.Verdict.State, late.Source));
        // Still repainting (not quiet): the report holds however old it is.
        var noisy = AgentLifecycle.Decide(Said(ActivityClassifier.Working), ScreenIdle, TimeSpan.FromMilliseconds(200), false, T0.AddHours(1));
        Assert.Equal(ActivityClassifier.Working, noisy.Verdict.State);
    }

    [Theory]
    [InlineData("hook:Stop", true)]
    [InlineData("hook:", false)]
    [InlineData("Stop", false)]
    [InlineData("hook:a\u0007b", false)]
    public void TheWireSource_IsAHookName_BoundedAndPrintable(string source, bool accepted) =>
        Assert.Equal(accepted, AgentLifecycle.SourceOf(source) is not null);
}
