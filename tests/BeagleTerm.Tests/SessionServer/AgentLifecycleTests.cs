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
/// Through the handler (<c>process.reportActivity {lifecycle}</c>, what <c>bctl activity hook</c> sends), the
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

    /// <summary>What <c>bctl activity hook &lt;event&gt;</c> sends from inside the terminal.</summary>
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

    private const string Down = "\u001b[B";

    private static void Type(Rig rig, string keys, bool fromUser = true) =>
        rig.Proc.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)), fromUser);

    /// <summary>Output the program prints now, waited for (it is stamped as it is read).</summary>
    private static async Task PrintAsync(Rig rig, string text)
    {
        var before = rig.Proc.LastOutputAt;
        rig.Pty.Feed(text);
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; rig.Proc.LastOutputAt == before; await Task.Delay(5))
            Assert.True(DateTime.UtcNow < until, "the output was never read");
    }

    /// <summary>Keys and bytes that leave a question where it was: they move about it, or no hand pressed them.</summary>
    public static TheoryData<string> NotAnAnswer => new()
    {
        Down, "\u001bOA", "\t", "\u001b[Z", " ", "\u007f", "\u001b[5~",   // arrows, Tab, Shift+Tab, Space, Backspace, Page Up
        "\u001b[I", "\u001b[O", "\u001b[<0;10;5M",                         // focus in and out, a click
        "\u001b[12;40R", "\u001b[?62;c", "\u001b]11;rgb:1e1e/1e1e/1e1e\u001b\\", // what the terminal answers by itself
        "\u001b[200~yes\u001b[201~",                                      // a paste nobody has submitted
    };

    /// <summary>
    /// The user moves the choice with an arrow while the agent's question is on the screen: it is still asked, so the
    /// terminal still needs them. All three ways a program says it: a hook, <c>bctl activity report</c>, BeagleState.
    /// </summary>
    [Theory]
    [MemberData(nameof(NotAnAnswer))]
    public async Task AKeyThatAnswersNothing_LeavesTheQuestionAsked(string keys)
    {
        foreach (var fromUser in new[] { true, false })
        {
            var hook = Make();
            await HookAsync(hook, "Notification", "needs-input", "Claude needs your permission to use Bash");
            Type(hook, keys, fromUser);
            Assert.Equal(ActivityClassifier.NeedsInput, hook.Proc.CurrentActivity(DateTime.UtcNow)!.State);

            var report = Make("bash");
            await CallAsync(report, new { processId = report.Id, state = "needs-input", evidence = "Which host?" });
            Type(report, keys, fromUser);
            Assert.Equal(ActivityClassifier.NeedsInput, report.Proc.CurrentActivity(DateTime.UtcNow)!.State);

            var alias = Make("bash");
            await PrintAsync(alias, "\u001b]1337;BeagleState=needs-input;Which host?\u0007");
            Type(alias, keys, fromUser);
            Assert.Equal(ActivityClassifier.NeedsInput, alias.Proc.CurrentActivity(DateTime.UtcNow)!.State);
        }
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("y")]
    [InlineData("2")]
    [InlineData("\u001b")]        // Esc
    [InlineData("\u0003")]        // Ctrl-C
    [InlineData("\u001b[13u")]    // kitty Enter
    [InlineData("\u001b[27u")]    // kitty Esc
    [InlineData("\u001b[B\r")]    // the arrow and the Enter in one write
    public async Task AnAnswer_EndsTheQuestion_WhoeverGivesIt(string keys)
    {
        foreach (var fromUser in new[] { true, false })
        {
            var hook = Make();
            await HookAsync(hook, "Notification", "needs-input", "Claude needs your permission to use Bash");
            Type(hook, keys, fromUser);
            Assert.NotEqual(ActivityClassifier.NeedsInput, hook.Proc.CurrentActivity(DateTime.UtcNow)!.State);

            var report = Make("bash");
            await CallAsync(report, new { processId = report.Id, state = "needs-input", evidence = "Which host?" });
            Type(report, keys, fromUser);
            Assert.NotEqual(ActivityClassifier.NeedsInput, report.Proc.CurrentActivity(DateTime.UtcNow)!.State);

            var alias = Make("bash");
            await PrintAsync(alias, "\u001b]1337;BeagleState=needs-input;Which host?\u0007");
            Type(alias, keys, fromUser);
            Assert.NotEqual(ActivityClassifier.NeedsInput, alias.Proc.CurrentActivity(DateTime.UtcNow)!.State);
        }
    }

    [Fact]
    public async Task TheRedrawAfterAnArrow_IsNotTheProgramMovingOn()
    {
        var rig = Make("bash");
        // The arrow counts for a second. Its clock is a minute ahead, so a machine that stalls before the redraw is read
        // does not make the redraw late.
        rig.Proc.StatusClock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
        var asked = DateTime.UtcNow.AddMinutes(-1);
        rig.Proc.ReportActivity(ActivityClassifier.NeedsInput, "Which host?", asked);
        Type(rig, Down);
        await PrintAsync(rig, "  staging\r\n> production\r\n");
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(DateTime.UtcNow)!.State);

        // Without an arrow before it, the same output is the program going on.
        var other = Make("bash");
        other.Proc.ReportActivity(ActivityClassifier.NeedsInput, "Which host?", asked);
        await PrintAsync(other, "  staging\r\n> production\r\n");
        Assert.NotEqual(ActivityClassifier.NeedsInput, other.Proc.CurrentActivity(DateTime.UtcNow)!.State);
    }

    [Theory]
    [InlineData(Down, true)]
    [InlineData("y", false)]
    public async Task ALiveUpgrade_CarriesWhetherTheQuestionWasAnswered(string keys, bool stillAsked)
    {
        var donor = Make();
        await HookAsync(donor, "Notification", "needs-input", "Claude needs your permission to use Bash");
        Type(donor, keys);
        var adopter = Make();
        adopter.Proc.RestoreActivity(donor.Proc.DescribeActivity(), DateTime.UtcNow);
        Assert.Equal(stillAsked, adopter.Proc.CurrentActivity(DateTime.UtcNow)!.State == ActivityClassifier.NeedsInput);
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
        var (v, src) = AgentLifecycle.Decide(Said(ActivityClassifier.Idle), trust, TimeSpan.Zero, false, false, T0);
        Assert.Equal((ActivityClassifier.NeedsInput, "screen:prompt"), (v.State, src));
        // A generic "waiting" guess is not a question: the hook still decides.
        var generic = trust with { Generic = true };
        Assert.Equal(ActivityClassifier.Idle, AgentLifecycle.Decide(Said(ActivityClassifier.Idle), generic, TimeSpan.Zero, false, false, T0).Verdict.State);
    }

    [Fact]
    public void AnIdleReport_IsNeverOverriddenByTheBusyMarkerAlone()
    {
        var (v, src) = AgentLifecycle.Decide(Said(ActivityClassifier.Idle, "hook:SessionStart"), ScreenBusy, TimeSpan.Zero, false, false, T0.AddHours(1));
        Assert.Equal((ActivityClassifier.Idle, "hook:SessionStart", T0), (v.State, src, v.ReportedAt));
    }

    [Fact]
    public void AWorkingReport_HoldsAgainstAnIdleScreen_UntilStaleAfter()
    {
        var quiet = ActivityClassifier.QuietBeforeIdle + TimeSpan.FromSeconds(1);
        var early = AgentLifecycle.Decide(Said(ActivityClassifier.Working, "hook:PreToolUse"), ScreenIdle, quiet, false, false, T0 + AgentLifecycle.StaleAfter - TimeSpan.FromSeconds(1));
        Assert.Equal(ActivityClassifier.Working, early.Verdict.State);
        var late = AgentLifecycle.Decide(Said(ActivityClassifier.Working, "hook:PreToolUse"), ScreenIdle, quiet, false, false, T0 + AgentLifecycle.StaleAfter);
        Assert.Equal((ActivityClassifier.Idle, AgentLifecycle.HeuristicPrefix + "busy-marker-gone"), (late.Verdict.State, late.Source));
        // Still repainting (not quiet): the report holds however old it is.
        var noisy = AgentLifecycle.Decide(Said(ActivityClassifier.Working), ScreenIdle, TimeSpan.FromMilliseconds(200), false, false, T0.AddHours(1));
        Assert.Equal(ActivityClassifier.Working, noisy.Verdict.State);
    }

    [Theory]
    [InlineData("hook:Stop", true)]
    [InlineData("hook:", false)]
    [InlineData("Stop", false)]
    [InlineData("hook:a\u0007b", false)]
    public void TheWireSource_IsAHookName_BoundedAndPrintable(string source, bool accepted) =>
        Assert.Equal(accepted, AgentLifecycle.SourceOf(source) is not null);

    // ---- quiet: silence is the last thing asked (ActivityQuiet) --------------------------------------------------

    /// <summary>What <c>bctl activity hook</c> sends for an event that names a tool call or a subagent.</summary>
    private static Task<JsonElement> EventAsync(Rig rig, string hook, string? state = null, string? toolUseId = null,
        string? toolName = null, string? agentId = null, string? agentType = null) =>
        CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), state,
            lifecycle = state is null ? null : "hook:" + hook, @event = hook, hook = "claude",
            toolUseId, toolName, agentId, agentType,
        });

    /// <summary>
    /// A Bash call running a test suite prints nothing through the agent for as long as it runs. The 2026-12 inbox said
    /// "no output for a while" over every such call; the agent's own hooks say a tool is running, and that is not quiet.
    /// When the tool's end is reported and the silence goes on, it is — and it says what was checked.
    /// </summary>
    [Fact]
    public async Task ARunningTool_IsNeverQuiet_HoweverLongTheScreenIsSilent()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await EventAsync(rig, "UserPromptSubmit", "working");
        await EventAsync(rig, "PreToolUse", "working", toolUseId: "toolu_1", toolName: "Bash");

        var at = Later(20 * 60);
        var v = rig.Proc.CurrentActivity(at)!;
        Assert.Equal(ActivityClassifier.Working, v.State);
        Assert.Null(rig.Proc.QuietOf(v, at));

        await EventAsync(rig, "PostToolUse", "working", toolUseId: "toolu_1", toolName: "Bash");
        at = Later(20 * 60);
        v = rig.Proc.CurrentActivity(at)!;
        var quiet = rig.Proc.QuietOf(v, at);
        Assert.NotNull(quiet);
        Assert.Contains("no tool or subagent is running", quiet!.Why);
    }

    /// <summary>A failed tool ends as surely as one that succeeded (PostToolUseFailure), or the terminal would read as running it forever.</summary>
    [Fact]
    public async Task AFailedTool_EndsTheToolCall()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await EventAsync(rig, "PreToolUse", "working", toolUseId: "toolu_2", toolName: "Bash");
        await EventAsync(rig, "PostToolUseFailure", "working", toolUseId: "toolu_2", toolName: "Bash");
        var at = Later(20 * 60);
        Assert.NotNull(rig.Proc.QuietOf(rig.Proc.CurrentActivity(at), at));
    }

    /// <summary>A subagent works off screen: its start, and every hook of its, is the agent alive; its stop ends that.</summary>
    [Fact]
    public async Task ARunningSubagent_IsNeverQuiet_ItsStopEndsIt()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await EventAsync(rig, "UserPromptSubmit", "working");
        await EventAsync(rig, "SubagentStart", agentId: "a-1", agentType: "Explore");
        var at = Later(20 * 60);
        Assert.Null(rig.Proc.QuietOf(rig.Proc.CurrentActivity(at), at));

        await EventAsync(rig, "SubagentStop", agentId: "a-1", agentType: "Explore");
        at = Later(20 * 60);
        Assert.NotNull(rig.Proc.QuietOf(rig.Proc.CurrentActivity(at), at));
    }

    /// <summary>
    /// An agent with no tool hooks (a codex running cargo build) is told apart from a stuck one by the process tree: a
    /// process under the terminal using CPU is work. Only a tree that stays still for a while is quiet, and says so.
    /// </summary>
    [Fact]
    public async Task ABusyProcessUnderTheTerminal_IsNotQuiet_AStillOneIs()
    {
        long cpu = 100;
        var rig = Make();
        rig.Proc.ProcessTable = () => [new(1, 0, "claude", [], 10), new(5, 1, "cargo", ["build"], cpu)];
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await EventAsync(rig, "UserPromptSubmit", "working");

        var t = DateTime.UtcNow.AddMinutes(10);
        Assert.Null(rig.Proc.QuietOf(rig.Proc.CurrentActivity(t), t)); // a first look: a baseline, no claim
        cpu += 50;
        t = t.AddSeconds(1);
        Assert.Null(rig.Proc.QuietOf(rig.Proc.CurrentActivity(t), t)); // it used CPU: busy
        // Still for less than the hold: a build pausing on the network does not flip it.
        t = t.AddSeconds(ManagedProcess.ChildBusyHold.TotalSeconds / 2);
        Assert.Null(rig.Proc.QuietOf(rig.Proc.CurrentActivity(t), t));
        // Still for longer: quiet, and it says what it checked.
        t = t.AddSeconds(ManagedProcess.ChildBusyHold.TotalSeconds);
        rig.Proc.QuietOf(rig.Proc.CurrentActivity(t), t);
        t = t.AddSeconds(1);
        var quiet = rig.Proc.QuietOf(rig.Proc.CurrentActivity(t), t);
        Assert.NotNull(quiet);
        Assert.Contains("no process under it is using CPU", quiet!.Why);
    }

    /// <summary>Ctrl+Z: a suspended agent is waiting to be brought back, not stuck.</summary>
    [Fact]
    public async Task ASuspendedTerminal_IsNeverQuiet()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await EventAsync(rig, "UserPromptSubmit", "working");
        var at = Later(20 * 60);
        Assert.NotNull(rig.Proc.QuietOf(rig.Proc.CurrentActivity(at), at));
        rig.Proc.UnderJobParent = true;
        rig.Proc.StoppedProbe = _ => true;
        rig.Proc.RefreshSuspended();
        Assert.True(rig.Proc.IsSuspended);
        Assert.Null(rig.Proc.QuietOf(rig.Proc.CurrentActivity(at), at));
    }

    /// <summary>
    /// The agent quit (SessionEnd): nothing it said is still true. Its working report used to hold until the next process
    /// lookup — or, for an agent spawned as the terminal itself, for good — and the terminal read as working.
    /// </summary>
    [Fact]
    public async Task SessionEnd_LeavesNoWorkingRecord()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await EventAsync(rig, "UserPromptSubmit", "working");
        await EventAsync(rig, "PreToolUse", "working", toolUseId: "toolu_3", toolName: "Bash");
        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(Later(1))!.State);

        await EventAsync(rig, "SessionEnd");
        Assert.Null(rig.Proc.LifecycleForTest);
        var v = rig.Proc.CurrentActivity(Later(30))!;
        Assert.NotEqual(ActivityClassifier.Working, v.State);
        Assert.False(ActivityClassifier.IsOwnWord(v));
    }

    /// <summary>An event is the terminal's own word: another terminal's token, or none, is refused and changes nothing.</summary>
    [Fact]
    public async Task AnEvent_IsTheTerminalsOwnWordOnly()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await EventAsync(rig, "UserPromptSubmit", "working");
        var reply = await CallAsync(rig, new { processId = rig.Id, @event = "PreToolUse", toolUseId = "x", hook = "claude" });
        Assert.True(reply.TryGetProperty("error", out _));
        var at = Later(20 * 60);
        Assert.NotNull(rig.Proc.QuietOf(rig.Proc.CurrentActivity(at), at));
    }

    /// <summary>A hook this build has never heard of is ignored, not refused: a newer agent's events cost nothing.</summary>
    [Fact]
    public async Task AnUnknownEvent_IsIgnored()
    {
        var rig = Make();
        var reply = await CallAsync(rig, new { processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), @event = "SomeFutureHook", hook = "claude" });
        Assert.False(reply.TryGetProperty("error", out _));
    }

    // ---- order: a hook that fired earlier never overwrites one that fired later --------------------------------------

    /// <summary>A hook as bctl sends it, stamped with when it fired (<c>at</c>, unix ms).</summary>
    private static Task<JsonElement> FiredAsync(Rig rig, string hook, string? state, DateTime fired, string? toolUseId = null) =>
        CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), state,
            lifecycle = state is null ? null : "hook:" + hook, @event = hook, hook = "claude", toolUseId,
            at = new DateTimeOffset(DateTime.SpecifyKind(fired, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        });

    /// <summary>
    /// Each hook is its own bctl on its own connection, and process.reportActivity is unordered: a PostToolUse
    /// whose bctl was slow to dial lands after the Stop it preceded. Stamped on arrival, it was the newest word and
    /// held the terminal "working" until the next turn's Stop. Ordered by when it fired, it is older news.
    /// </summary>
    [Fact]
    public async Task ALateHook_NeverOverwritesOneThatFiredAfterIt()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        var t = DateTime.UtcNow.AddSeconds(-10);
        await FiredAsync(rig, "UserPromptSubmit", "working", t);
        await FiredAsync(rig, "Stop", "idle", t.AddSeconds(3));
        await FiredAsync(rig, "PostToolUse", "working", t.AddSeconds(2), "toolu_1");
        var v = rig.Proc.CurrentActivity(Later(1))!;
        Assert.Equal((ActivityClassifier.Idle, "hook:Stop"), (v.State, v.Source));
        // A hook that fired after the Stop is a new turn, and lands.
        await FiredAsync(rig, "UserPromptSubmit", "working", t.AddSeconds(4));
        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(Later(1))!.State);
    }

    /// <summary>A tool's start that lands after its end — or after the turn's end — starts nothing.</summary>
    [Fact]
    public async Task ALateToolStart_StartsNothing()
    {
        var rig = Make();
        var t = DateTime.UtcNow.AddSeconds(-10);
        await FiredAsync(rig, "UserPromptSubmit", "working", t);
        await FiredAsync(rig, "PostToolUse", "working", t.AddSeconds(2), "toolu_a");
        await FiredAsync(rig, "PreToolUse", "working", t.AddSeconds(1), "toolu_a");
        Assert.Equal(0, rig.Proc.AgentWorkForTest.Tools);

        await FiredAsync(rig, "Stop", "idle", t.AddSeconds(4));
        await FiredAsync(rig, "PreToolUse", "working", t.AddSeconds(3), "toolu_b");
        Assert.Equal(0, rig.Proc.AgentWorkForTest.Tools);
    }

    /// <summary>Nothing the agent fired before its session ended lands after it: an exited agent leaves no working record.</summary>
    [Fact]
    public async Task NothingThatFiredBeforeSessionEnd_LandsAfterIt()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        var t = DateTime.UtcNow.AddSeconds(-10);
        await FiredAsync(rig, "UserPromptSubmit", "working", t);
        await FiredAsync(rig, "SessionEnd", null, t.AddSeconds(5));
        await FiredAsync(rig, "PostToolUse", "working", t.AddSeconds(4), "toolu_c");
        await FiredAsync(rig, "PreToolUse", "working", t.AddSeconds(3), "toolu_d");
        Assert.Null(rig.Proc.LifecycleForTest);
        Assert.Equal(0, rig.Proc.AgentWorkForTest.Tools);
        Assert.NotEqual(ActivityClassifier.Working, rig.Proc.CurrentActivity(Later(30))!.State);
    }

    /// <summary>A hook's own clock may lie; it cannot place a report in the future, where nothing could overtake it.</summary>
    [Fact]
    public void AFiredTime_IsNeverInTheFuture_AndOldNewsStaysOld()
    {
        var now = DateTime.UtcNow;
        JsonRpcRequest Req(long ms) => JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.reportActivity", new { at = ms }))!;
        long Ms(DateTime d) => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        Assert.Equal(now, ProcessRpcHandler.FiredAt(Req(Ms(now.AddHours(1))), now));
        Assert.Equal(Ms(now.AddDays(-1)), Ms(ProcessRpcHandler.FiredAt(Req(Ms(now.AddDays(-1))), now)!.Value));
        Assert.Equal(Ms(now.AddSeconds(-5)), Ms(ProcessRpcHandler.FiredAt(Req(Ms(now.AddSeconds(-5))), now)!.Value));
        Assert.Null(ProcessRpcHandler.FiredAt(JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "x", new { }))!, now));
    }

    // ---- whose hook: a subagent's, or the agent's own (#7, #8 of the inbox review) -----------------------------------

    private static Task<JsonElement> AgentScopedAsync(Rig rig, string hook, string agentId, string? toolUseId = null) =>
        CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), hook = "claude", @event = hook,
            agentState = "working", agentLifecycle = "hook:" + hook, agentId, toolUseId,
        });

    /// <summary>
    /// A session started as <c>claude --agent reviewer</c> puts an agent_id on every hook of its own. Any agent_id used to
    /// be taken for a subagent's, so such a session's tool calls never said it was working, nor that a tool ran.
    /// </summary>
    [Fact]
    public async Task AnAgentSessionsOwnHooks_AreItsTurn_ASubagentsAreNot()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", "idle");
        await AgentScopedAsync(rig, "PreToolUse", "reviewer-main", "toolu_m");
        Assert.Equal((ActivityClassifier.Working, "hook:PreToolUse"), (rig.Proc.CurrentActivity(Later(1))!.State, rig.Proc.CurrentActivity(Later(1))!.Source));
        Assert.Equal(1, rig.Proc.AgentWorkForTest.Tools);

        // The turn ends (its Stop, as the plugin sends it: with the event, which ends the turn's tool calls).
        await EventAsync(rig, "Stop", "idle");
        await EventAsync(rig, "SubagentStart", agentId: "sub-1", agentType: "Explore");
        await AgentScopedAsync(rig, "PreToolUse", "sub-1", "toolu_s");
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(1))!.State);
        Assert.Equal(0, rig.Proc.AgentWorkForTest.Tools);
    }

    /// <summary>
    /// A subagent's SubagentStop carries the background list it saw. It replaced the main Stop's account, so "2 shells
    /// still running" became nothing running when a subagent stopped, and the terminal read as finished while its shells ran.
    /// </summary>
    [Fact]
    public async Task ASubagentStopsList_NeverReplacesTheStopsAccountOfTheTurn()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), hook = "claude", @event = "Stop",
            state = "idle", lifecycle = "hook:Stop",
            background = new { tasks = new object[] { new { id = "b1", type = "shell", status = "running" }, new { id = "b2", type = "shell", status = "running" } } },
        });
        var v = rig.Proc.CurrentActivity(Later(1))!;
        Assert.True(v.InBackground);

        await CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), hook = "claude", @event = "SubagentStop", agentId = "sub-1",
            background = new { tasks = Array.Empty<object>() },
        });
        v = rig.Proc.CurrentActivity(Later(2))!;
        Assert.Equal((ActivityClassifier.Working, true), (v.State, v.InBackground));
        Assert.Equal(2, v.Background?.Shells);
    }
    /// <summary>
    /// The agent's own Stop lists its running subagents with their ids (<c>background_tasks</c>) — the agent_id those
    /// subagents' hooks carry. A subagent this daemon never saw start (it started before a live upgrade, or before the
    /// plugin was installed) used to be taken for the terminal's own agent: its first tool call after the Stop replaced
    /// "working · background" with a live turn that held until the agent's next Stop, an hour later on the hub.
    /// </summary>
    [Fact]
    public async Task ASubagentTheStopNames_NeverRestartsTheTurn_ThoughItsStartWasNeverSeen()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, new
        {
            processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), hook = "claude", @event = "Stop",
            state = "idle", lifecycle = "hook:Stop",
            background = new { tasks = new object[] { new { id = "a25d51c06237b85a1", type = "subagent", status = "running", agentType = "general-purpose" } } },
        });
        var v = rig.Proc.CurrentActivity(Later(1))!;
        Assert.Equal((ActivityClassifier.Working, true), (v.State, v.InBackground));

        await AgentScopedAsync(rig, "PreToolUse", "a25d51c06237b85a1", "toolu_sub");
        await AgentScopedAsync(rig, "PostToolUse", "a25d51c06237b85a1", "toolu_sub");
        v = rig.Proc.CurrentActivity(Later(2))!;
        Assert.Equal((ActivityClassifier.Working, true), (v.State, v.InBackground));
        Assert.Equal("hook:Stop", rig.Proc.LifecycleForTest?.Source);
    }
}
