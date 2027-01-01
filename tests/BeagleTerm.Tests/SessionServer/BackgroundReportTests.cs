using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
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

    private static Rig Make(Func<string?, string?, string?, ActivityClassifier.Verdict>? read = null, string command = "claude")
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
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [], MatchPrompt = read ?? ActivityClassifier.MatchPrompt };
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

    /// <summary>One hook as bctl relays it, fired <paramref name="ago"/> before now (its <c>at</c>).</summary>
    private static Task<JsonElement> HookAsync(Rig rig, string hook, string? state, object? background = null, TimeSpan ago = default, string? agentId = null,
        string? session = null, string? sessionSource = null)
    {
        var args = new Dictionary<string, object>
        {
            ["processId"] = rig.Id, ["callerToken"] = ProcessTokens.Issue(rig.Id), ["hook"] = ClaudeHookScope.Agent, ["event"] = hook,
            ["at"] = DateTimeOffset.UtcNow.Subtract(ago).ToUnixTimeMilliseconds(),
        };
        if (state is not null) (args["state"], args["lifecycle"]) = (state, "hook:" + hook);
        if (background is not null) args["background"] = background;
        if (agentId is not null) args["agentId"] = agentId;
        if (session is not null) args["session"] = session;
        if (sessionSource is not null) args["sessionSource"] = sessionSource;
        return CallAsync(rig, args);
    }

    private static object Account(string said, int? wakeups = 0) =>
        wakeups is null ? new { tasks = Array.Empty<object>(), said } : new { tasks = Array.Empty<object>(), wakeups, said };

    /// <summary>The backlog's slot rests on this account (BacklogSlotRule): it must hold for that rest, and no longer.</summary>
    [Fact]
    public async Task AStopsAccount_IsInForce_UntilTheNextTurn_AndThroughTheIdleReminder()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);

        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."));
        var done = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal(("ready", true, true, 0, false), (done.Activity, done.OwnWord, done.TurnEnded, done.WakeUps, done.Asked));
        Assert.NotNull(done.IdleSince);

        await HookAsync(rig, "Notification", ActivityClassifier.Idle);
        Assert.Equal(done.IdleSince, rig.Handler.BacklogFactsOf(rig.Id)!.IdleSince);

        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
        await HookAsync(rig, "StopFailure", ActivityClassifier.Idle);
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded); // cut off: nobody said it was done
    }

    [Fact]
    public async Task AStopsAccount_SaysWhetherItAsked_AndWhatItScheduled_OrThatItDidNotSay()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Both work. Shall I merge it?", wakeups: 2));
        var asked = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((true, 2), (asked.Asked, asked.WakeUps));

        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = Array.Empty<object>() });
        var unsaid = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.True(unsaid.TurnEnded);
        Assert.Null(unsaid.Asked);
        Assert.Null(unsaid.WakeUps);
    }

    private static BacklogBeginFacts BeginOf(Rig rig, string agent = "claude", int startedSecondsAgo = 0) => rig.Handler.BacklogBeginOf(new BacklogItem
    {
        Id = "bl_1", Project = "a", ProjectName = "a", Title = "t", Prompt = "do it", Agent = agent, ProcessId = rig.Id,
        Begin = new(BacklogBeginStep.Awaited, DateTime.UtcNow.AddSeconds(-startedSecondsAgo)),
    })!;

    private static bool? BegunOf(Rig rig, string agent = "claude") => BeginOf(rig, agent).Begun;

    /// <summary>The plugin disabled in Claude, a policy, an old version: it works, and no hook will ever say so.</summary>
    [Fact]
    public async Task AClaudeWhoseHooksDoNotCome_IsNotJudged_OnceItIsSeenAtWork()
    {
        var rig = Make();
        await ShowAsync(rig, "Choose the text style that looks best with your terminal\r\n❯ 1. Dark mode ✔\r\n  2. Light mode", "Light mode");
        Assert.Equal((false, true), (BeginOf(rig, startedSecondsAgo: 60).Begun, BeginOf(rig, startedSecondsAgo: 60).Reports));
        await ShowAsync(rig, "\u001b[2J\u001b[H" + BusyClaude, "esc to interrupt");
        Assert.Equal((null, true), (BeginOf(rig, startedSecondsAgo: 5).Begun, BeginOf(rig, startedSecondsAgo: 5).Reports));
        Assert.False(BeginOf(rig, startedSecondsAgo: 60).Reports);
    }

    /// <summary>A long first answer without a tool: the user got it past its page, and it writes.</summary>
    [Fact]
    public async Task ClaudeHasBegun_OnceItsSubmittedPromptIsWorkedOnForAWhile()
    {
        var rig = Make();
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        Assert.Null(BegunOf(rig));
        rig.Handler.ActivityClock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.True(BegunOf(rig));
    }

    /// <summary>A live upgrade in the middle of its first turn.</summary>
    [Fact]
    public async Task AnAgentThatWorked_HasBegun_ForTheNextDaemonToo()
    {
        var donor = Make();
        await HookAsync(donor, "PreToolUse", ActivityClassifier.Working);
        await HookAsync(donor, "StopFailure", ActivityClassifier.Idle);
        var next = Make();
        next.Proc.RestoreActivity(System.Text.Json.JsonSerializer.Deserialize<BeagleTerm.SessionServer.LiveUpgrade.HandedActivity>(
            System.Text.Json.JsonSerializer.Serialize(donor.Proc.DescribeActivity())), DateTime.UtcNow);
        Assert.True(BegunOf(next));
    }

    /// <summary>What Claude Code 2.1.358 sends: nothing at all on its first pages, and a prompt that failed at once when it is not signed in.</summary>
    [Fact]
    public async Task ClaudeHasBegun_OnceItsHooksShowWork_NotForAScreenOrAPromptThatFailed()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        Assert.Null(BegunOf(rig)); // a screen is no beginning
        await HookAsync(rig, "SessionStart", ActivityClassifier.Idle);
        Assert.False(BegunOf(rig));
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        Assert.Null(BegunOf(rig)); // it thinks: neither yes nor no
        await HookAsync(rig, "StopFailure", ActivityClassifier.Idle);
        Assert.False(BegunOf(rig));

        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        await HookAsync(rig, "PreToolUse", ActivityClassifier.Working);
        Assert.True(BegunOf(rig));
        await HookAsync(rig, "StopFailure", ActivityClassifier.Idle);
        Assert.True(BegunOf(rig));
    }

    [Fact]
    public async Task ClaudeHasBegun_WhenItsFirstTurnEndedWithoutATool()
    {
        var rig = Make();
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Nothing to do."));
        Assert.True(BegunOf(rig));
    }

    /// <summary>Its prompt was submitted and its hooks say no more: the screen alone tells that nothing goes on.</summary>
    [Fact]
    public async Task ClaudeHasNotBegun_AtAUsedUpLimit_AlthoughItsPromptWasSubmitted()
    {
        var rig = Make();
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        await ShowAsync(rig, "❯ do it\r\n  ⎿  You've hit your weekly limit · resets 5pm\r\n" + IdleClaude, "bypass permissions");
        Assert.Null(BegunOf(rig)); // the hook's word holds for a moment
        rig.Handler.ActivityClock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.False(BegunOf(rig));
    }

    /// <summary>agy 1.6.4 asks what the terminal understands, and says `blocked` at its trust question, before it has begun.</summary>
    [Fact]
    public async Task AgyHasBegun_OnceItSaysItWorked_NotAtItsTrustQuestion()
    {
        var rig = Make(command: "agy");
        Assert.Null(BegunOf(rig, "agy")); // an agy that knows nothing of these records
        async Task Says(string body, string marker) => await ShowAsync(rig, $"\u001b]7501;{body}\u001b\\{marker}\r\n", marker);
        await Says("?", "asked");
        Assert.False(BegunOf(rig, "agy"));
        await Says("state=blocked:kind=permission:app=antigravity", "trust");
        Assert.False(BegunOf(rig, "agy"));
        await Says("state=idle:app=antigravity", "prompt");
        Assert.False(BegunOf(rig, "agy"));
        await Says("state=working:app=something-else", "other");
        Assert.False(BegunOf(rig, "agy"));
        await Says("state=working:app=antigravity", "works");
        await Says("state=idle:app=antigravity", "stopped");
        Assert.True(BegunOf(rig, "agy"));
    }

    /// <summary>What agy 1.6.4 prints over OSC 7501 is all it ever says of a turn: only its `done` ends one, whatever it draws after it.</summary>
    [Fact]
    public async Task AgysDone_IsItsAccountOfTheTurn_AndHoldsThroughARedraw_UntilItSaysSomethingElse()
    {
        var rig = Make(command: "agy");
        var screens = 0;
        async Task<BacklogAgentFacts> Says(string state, string? msg = null, string app = "antigravity")
        {
            var words = msg is null ? "" : ":msg=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(msg));
            var marker = $"screen {++screens}";
            await ShowAsync(rig, $"\u001b]7501;state={state}:app={app}{words}\u001b\\{marker}\r\n", marker);
            return rig.Handler.BacklogFactsOf(rig.Id)!;
        }
        var idle = await Says("idle"); // at its first prompt, or stopped with Esc
        Assert.Equal(("ready", false), (idle.Activity, idle.TurnEnded));
        var busy = await Says("working");
        Assert.Equal(("working", false), (busy.Activity, busy.TurnEnded));

        var done = await Says("done", "Merged and deployed.");
        Assert.Equal(("ready", true, true, 0, null), (done.Activity, done.OwnWord, done.TurnEnded, done.WakeUps, done.Asked));
        Assert.True((await Says("done", "Both work. Which one should I merge?")).Asked);

        // Drawn again long after it said so (a resize): its word stands.
        rig.Proc.StatusClock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-5));
        done = await Says("done", "Merged.");
        Assert.Equal(("ready", true, true), (done.Activity, done.OwnWord, done.TurnEnded));

        rig.Proc.StatusClock = TimeProvider.System;
        var blocked = await Says("blocked:kind=permission", "npm test");
        Assert.Equal(("needs-input", false), (blocked.Activity, blocked.TurnEnded));
        Assert.False((await Says("idle")).TurnEnded);
        Assert.False((await Says("done", "Merged.", app: "something-else")).TurnEnded);

        // Reported at work after it said so: that is the newer word.
        Assert.True((await Says("done", "Merged.")) is { TurnEnded: true, NeverSaysAsked: true });
        rig.Proc.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow.AddSeconds(1));
        var later = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal(("working", false), (later.Activity, later.TurnEnded));
    }

    /// <summary>What the backlog needs to tell a job elsewhere from work here: what runs, whether agents do it, and what it uses.</summary>
    [Fact]
    public async Task AJobBehindTheTurn_IsNamed_AndIsQuietOnlyWhileItUsesNothingHere_AndNoAgentRunsIt()
    {
        var rig = Make();
        var cpu = TimeSpan.Zero;
        rig.Handler.HostCpuOverride = _ => cpu;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        rig.Handler.ActivityClock = clock;
        BacklogAgentFacts Later(double used)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            cpu += TimeSpan.FromSeconds(30 * used);
            return rig.Handler.BacklogFactsOf(rig.Id)!;
        }
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        object shell = new { type = "shell", status = "running", description = "curl -H password=hunter22hunter22 host" };
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { shell, shell }, wakeups = 0, said = "Running." });
        var first = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((true, true, false, null), (first.InBackground, first.Behind, first.Helpers, first.QuietSince));
        Assert.EndsWith("” and 1 more job", first.WaitsFor);
        Assert.DoesNotContain("hunter22", first.WaitsFor);
        Assert.NotNull(Later(0).QuietSince);
        Assert.Null(Later(1).QuietSince);
        // A cloud session works elsewhere: it is waited for like any job. A kind this build does not know may be an agent.
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new object[] { new { type = "cloud session", status = "running", description = "port it" } }, wakeups = 0, said = "Running." });
        Later(0);
        var cloud = Later(0);
        Assert.Equal((true, false, "“port it”"), (cloud.Behind, cloud.Helpers, cloud.WaitsFor));
        Assert.NotNull(cloud.QuietSince);
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new object[] { new { type = "robot", status = "running" } }, wakeups = 0, said = "Running." });
        Assert.True(Later(0).Helpers);

        // It asks in the middle of a turn that goes on building here: the question does not hide the build.
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");
        Later(1);
        var asks = Later(1);
        Assert.Equal(("needs-input", null), (asks.Activity, asks.QuietSince));
        rig.Proc.SettleUserWait("plan");

        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { shell, RunningAgent }, wakeups = 0, said = "Running." });
        Later(0);
        var helped = Later(0);
        Assert.Equal((true, null), (helped.Helpers, helped.QuietSince));
    }

    /// <summary>What it says of itself and what its processes are, together: an agent that only waits, behind its turn or within it.</summary>
    [Fact]
    public async Task AnAgentThatOnlyWaits_IsKnownFromItsHooksAndItsProcesses_AtTheFirstLook()
    {
        var rig = Make();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        rig.Handler.ActivityClock = clock;
        AgentProcessDetector.ProcInfo P(int pid, int parent, params string[] line) => new(pid, parent, line[0], line[1..], 0);
        AgentProcessDetector.ProcInfo agent = P(1, 0, "claude"), mcp = P(2, 1, "node", "mcp.js"), shell = P(3, 1, "bash", "-c", "x"), waits = P(4, 3, "sleep", "900");
        rig.Proc.ProcessTable = () => [agent, mcp];
        BacklogAgentFacts Look()
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            return rig.Handler.BacklogFactsOf(rig.Id)!;
        }
        var call = 0;
        // In whole milliseconds, as every hook's time arrives: a finer one is newer than a Stop of the same millisecond, which then leaves the tool open.
        void Tool(string hook, string tool) => rig.Proc.ReportHook(new AgentHook(hook, "t" + call, tool, null, null,
            DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime));

        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        Assert.Null(Look().OnlyWaitsFor);
        Assert.Null(Look().OnlyWaitsFor);

        // Within its turn: the command it runs sleeps. It thinks beside it, or uses another tool: it works.
        rig.Proc.ProcessTable = () => [agent, mcp, shell, waits];
        Assert.Null(Look().OnlyWaitsFor);
        Tool("PreToolUse", "Bash");
        Assert.Equal(("working", "a timer"), (Look().Activity, Look().OnlyWaitsFor));
        call++;
        Tool("PreToolUse", "Edit");
        Assert.Null(Look().OnlyWaitsFor);
        Tool("PostToolUse", "Edit");
        Assert.Equal("a timer", Look().OnlyWaitsFor);

        // Behind its turn; and with a subagent at work.
        object job = new { type = "shell", status = "running", description = "wait" };
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { job }, wakeups = 0, said = "Waiting." });
        Assert.Equal((true, "a timer"), (Look().InBackground, Look().OnlyWaitsFor));
        rig.Handler.FreeWaitsAtOnce = () => false;
        Assert.Null(Look().OnlyWaitsFor);
        rig.Handler.FreeWaitsAtOnce = () => true;
        Look();
        Assert.Equal("a timer", Look().OnlyWaitsFor);
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { job, RunningAgent }, wakeups = 0, said = "Waiting." });
        Assert.Equal((true, null), (Look().Helpers, Look().OnlyWaitsFor));
    }

    [Fact]
    public async Task AStopThatArrivesLate_ReplacesNothingOfTheNewerOne()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { RunningAgent }, wakeups = 3, said = "Shall I go on?" });
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), ago: TimeSpan.FromSeconds(20));
        var facts = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((true, 3, true), (facts.InBackground, facts.WakeUps, facts.Asked));
    }

    /// <summary>The idle reminder fires a minute after its Stop and can overtake it: the Stop still says how the turn ended.</summary>
    [Fact]
    public async Task AStopThatLandsAfterItsOwnReminder_StillGivesItsAccount()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, ago: TimeSpan.FromSeconds(90));
        await HookAsync(rig, "Notification", ActivityClassifier.Idle);
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { RunningAgent }, wakeups = 0, said = "Running." }, ago: TimeSpan.FromSeconds(60));
        var facts = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((true, true, false), (facts.TurnEnded, facts.InBackground, facts.Asked));
    }

    /// <summary>A Stop is one report: one of the turn before, landing in this one, brings neither its account nor its task list.</summary>
    [Fact]
    public async Task AStopOfTheTurnBefore_IsIgnoredWhole()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, ago: TimeSpan.FromSeconds(30));
        await HookAsync(rig, "Notification", ActivityClassifier.Idle, ago: TimeSpan.FromSeconds(10));
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { RunningAgent }, wakeups = 0, said = "Merged." }, ago: TimeSpan.FromSeconds(40));
        var facts = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((false, false), (facts.TurnEnded, facts.InBackground));
    }

    [Fact]
    public async Task ALaterTaskListAlone_EndsTheAccountThatSpokeForAnother()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), ago: TimeSpan.FromSeconds(5));
        Assert.True(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id), RunningAgent));
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
    }

    /// <summary>A <c>claude -p</c> in a tool call has the terminal's identity and hooks: its Stop does not end the turn that waits for it.</summary>
    [Fact]
    public async Task TheHooksOfAClaudeTheAgentRuns_AreNotTheAgents()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, session: "main", ago: TimeSpan.FromSeconds(9));
        foreach (var (hook, state) in new[] { ("SessionStart", "idle"), ("UserPromptSubmit", "working"), ("Stop", "idle"), ("SessionEnd", null) })
        {
            var reply = await HookAsync(rig, hook, state is null ? null : state == "idle" ? ActivityClassifier.Idle : ActivityClassifier.Working,
                hook == "Stop" ? Account("Merged.") : null, session: "nested", ago: TimeSpan.FromSeconds(5));
            Assert.Equal("nested-session", reply.GetProperty("result").GetProperty("ignored").GetString());
        }
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);

        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), session: "main");
        Assert.True(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
    }

    /// <summary>
    /// Esc has no hook in every case, and a killed SessionEnd sends none: the terminal reads "working" for a session that is
    /// gone. The one the user clears or resumes to is the terminal's all the same; one resumed inside a tool call is not.
    /// </summary>
    [Theory]
    [InlineData("clear", false, true)]
    [InlineData("clear", true, true)]
    [InlineData("resume", false, true)]
    [InlineData("resume", true, false)]
    [InlineData("startup", false, false)]
    [InlineData(null, false, false)]
    public async Task ASessionTheUserStartsAtThePrompt_TakesOver_ThoughTheOldOneNeverEnded(string? source, bool toolOpen, bool takesOver)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, session: "one", ago: TimeSpan.FromSeconds(9));
        if (toolOpen) rig.Proc.ReportHook(new AgentHook("PreToolUse", "toolu_1", "Bash", null, null, DateTime.UtcNow.AddSeconds(-8)));
        var start = await HookAsync(rig, "SessionStart", ActivityClassifier.Idle, session: "two", sessionSource: source, ago: TimeSpan.FromSeconds(7));
        Assert.Equal(!takesOver, start.GetProperty("result").TryGetProperty("ignored", out _));
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, session: "two", ago: TimeSpan.FromSeconds(6));
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), session: "two", ago: TimeSpan.FromSeconds(5));
        Assert.Equal(takesOver, rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
    }

    /// <summary>The reminder of turn B lands before all of B's own hooks, and A's Stop between them: B's still count.</summary>
    [Fact]
    public async Task ALateStopOfTheTurnBefore_AfterTheReminder_DoesNotHideTheTurnBetween()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, ago: TimeSpan.FromSeconds(100));
        await HookAsync(rig, "Notification", ActivityClassifier.Idle, ago: TimeSpan.FromSeconds(5));
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), ago: TimeSpan.FromSeconds(90));
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, ago: TimeSpan.FromSeconds(80));
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks = new[] { RunningAgent }, wakeups = 0, said = "Running." }, ago: TimeSpan.FromSeconds(70));
        var facts = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((true, true), (facts.TurnEnded, facts.InBackground));
    }

    /// <summary>A subagent sent on after it ended runs again under its id, in whatever order the hooks land.</summary>
    [Theory]
    [InlineData(30, 20, 10)]
    [InlineData(30, 10, 20)]
    [InlineData(10, 30, 20)]
    [InlineData(10, 20, 30)]
    [InlineData(20, 10, 30)]
    public void ASubagentSentOnAfterItEnded_Runs(params int[] landed)
    {
        var rig = Make();
        var now = DateTime.UtcNow;
        AgentHook Hook(string name, int ago) => new(name, null, null, "a1", "general-purpose", now.AddSeconds(-ago));
        // Started 30 s ago, ended 20 s ago, sent on 10 s ago.
        foreach (var ago in landed) rig.Proc.ReportHook(Hook(ago == 20 ? "SubagentStop" : "SubagentStart", ago));
        Assert.Equal(1, rig.Proc.RestAccount.Subtasks);
        rig.Proc.ReportHook(Hook("SubagentStop", 5));
        Assert.Equal(0, rig.Proc.RestAccount.Subtasks);
    }

    /// <summary>A Stop and a subagent's list of running work of the same millisecond: in doubt there is work.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkASubagentSawInTheMomentOfTheStop_TakesTheStopsAccount(bool stopLandsLast)
    {
        var rig = Make();
        var now = DateTime.UtcNow;
        void Stop() => rig.Proc.ReportTurnEnd(ActivityClassifier.Idle, ManagedProcess.StopHookSource, null, now, now, [], "claude", 0, false);
        if (!stopLandsLast) Stop();
        rig.Proc.ReportSubagentBackground([new ActivityClassifier.ReportedTask("shell", "running", null, null)], "claude", now);
        if (stopLandsLast) Stop();
        Assert.Null(rig.Proc.RestAccount.Stop);
    }

    /// <summary>However late a Stop lands (the host slept), it does not end the turn that began after it.</summary>
    [Fact]
    public async Task AStopThatIsMinutesLate_DoesNotEndTheTurnAfterIt()
    {
        var rig = Make();
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, ago: TimeSpan.FromMinutes(5));
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), ago: TimeSpan.FromMinutes(6));
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
        Assert.Equal(ActivityClassifier.Working, rig.Proc.LifecycleForTest!.State);
    }

    /// <summary>
    /// A subagent that stopped after the Stop saw work still running, which the Stop did not know of: whichever lands first,
    /// the turn is over and the agent is not known to be done. One it saw end says nothing against the Stop.
    /// </summary>
    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, true, true)]
    public async Task WorkASubagentSawRunningAfterTheStop_TakesTheStopsAccount(bool stopLandsLast, bool running, bool reminded, bool done)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, ago: TimeSpan.FromSeconds(30));
        async Task StopAsync() => await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), ago: TimeSpan.FromSeconds(10));
        if (!stopLandsLast) await StopAsync();
        if (reminded) await HookAsync(rig, "Notification", ActivityClassifier.Idle, ago: TimeSpan.FromSeconds(1));
        var saw = running ? RunningAgent : new { type = "shell", status = "completed" };
        await HookAsync(rig, "SubagentStop", null, new { tasks = new[] { saw } }, ago: TimeSpan.FromSeconds(5));
        if (stopLandsLast) await StopAsync();
        Assert.Equal(done, rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.LifecycleForTest!.State);
    }

    /// <summary>After /clear or /resume (or a session whose end was lost) the next one speaks for the terminal, once the old one rests.</summary>
    [Fact]
    public async Task ANewSession_TakesOver_FromOneAtRest()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), session: "one", ago: TimeSpan.FromSeconds(9));
        var next = await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working, session: "two", ago: TimeSpan.FromSeconds(5));
        Assert.False(next.GetProperty("result").TryGetProperty("ignored", out _));
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);

        var late = await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), session: "one", ago: TimeSpan.FromSeconds(7));
        Assert.True(late.GetProperty("result").TryGetProperty("ignored", out _));
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASubagentListedAsEnded_IsNotStartedByItsLateStart(bool startFirst)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Task Start() => HookAsync(rig, "SubagentStart", null, agentId: "a1", ago: TimeSpan.FromSeconds(9));
        if (startFirst)
        {
            await Start();
            Assert.Equal(1, rig.Handler.BacklogFactsOf(rig.Id)!.Subtasks);
        }
        await HookAsync(rig, "Stop", ActivityClassifier.Idle,
            new { tasks = new[] { new { id = "a1", type = "subagent", status = "completed" } }, wakeups = 0, said = "Merged." }, ago: TimeSpan.FromSeconds(5));
        if (!startFirst) await Start();
        Assert.Equal(0, rig.Handler.BacklogFactsOf(rig.Id)!.Subtasks);
    }

    /// <summary>A session that ran hundreds of background tasks lists them all: what is past the bound runs only if it says so.</summary>
    [Theory]
    [InlineData("completed", false)]
    [InlineData("running", true)]
    [InlineData(null, true)]
    public async Task ATaskPastTheBound_RunsUnlessItSaysItEnded(string? last, bool runs)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        var tasks = Enumerable.Range(0, ActivityClassifier.MaxReportedTasks).Select(_ => (object)new { type = "shell", status = "completed" })
            .Append(last is null ? new { type = "other" } : new { type = "other", status = last }).ToArray();
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new { tasks, wakeups = 0, said = "Merged." });
        Assert.Equal(runs, rig.Handler.BacklogFactsOf(rig.Id)!.InBackground);
    }

    [Fact]
    public async Task AStopWithoutAnAccount_DoesNotInheritTheOneBefore()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Merged."), ago: TimeSpan.FromSeconds(20));
        await HookAsync(rig, "Stop", ActivityClassifier.Idle);
        var facts = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.True(facts.TurnEnded);
        Assert.Null(facts.WakeUps);
        Assert.Null(facts.Asked);
    }

    [Fact]
    public async Task ABackgroundReportAlone_SaysNothingOfATurnsEnd()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "SessionStart", ActivityClassifier.Idle);
        await CallAsync(rig, new { processId = rig.Id, callerToken = ProcessTokens.Issue(rig.Id), background = Account("Done.") });
        Assert.False(rig.Handler.BacklogFactsOf(rig.Id)!.TurnEnded);
    }

    /// <summary>A lost SubagentStop must not hold the slot for ever: the agent's own Stop says the subagent ended.</summary>
    [Fact]
    public async Task ASubagentTheStopListsAsEnded_NoLongerRuns()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "SubagentStart", null, agentId: "a-1", ago: TimeSpan.FromSeconds(20));
        await HookAsync(rig, "SubagentStart", null, agentId: "a-2", ago: TimeSpan.FromSeconds(20));
        Assert.Equal(2, rig.Handler.BacklogFactsOf(rig.Id)!.Subtasks);
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, new
        {
            tasks = new[] { new { id = "a-1", type = "subagent", status = "completed" }, Subagent("a-2") }, wakeups = 0, said = "Done.",
        });
        Assert.Equal(1, rig.Handler.BacklogFactsOf(rig.Id)!.Subtasks);
    }

    private static object Subagent(string? id, string type = "subagent", string status = "running") =>
        id is null ? new { type, status } : new { id, type, status };

    private static object Lists(params object[] tasks) => new { tasks, wakeups = 0, said = "Merged." };

    /// <summary>One that was stopped sends no hook at all: the agent's next Stop just lists it no more, and its slot is free.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASubagentTheNextStopNoLongerLists_HasEnded_HoweverLateItsStartLands(bool startFirst)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Task Start() => HookAsync(rig, "SubagentStart", null, agentId: "a1", ago: TimeSpan.FromSeconds(20));
        if (startFirst)
        {
            await Start();
            Assert.Equal(1, rig.Handler.BacklogFactsOf(rig.Id)!.Subtasks);
        }
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Lists(), ago: TimeSpan.FromSeconds(5));
        if (!startFirst) await Start();
        var facts = rig.Handler.BacklogFactsOf(rig.Id)!;
        Assert.Equal((0, false), (facts.Subtasks, facts.Helpers));
        Assert.Equal(BacklogSlotKind.Done, BacklogSlotRule.Decide(facts).Kind); // `bctl backlog done` counts
    }

    /// <summary>What is no full account of the agent's subagents, from before the Stop or after it, ends none of them.</summary>
    [Theory]
    [InlineData("no list")]
    [InlineData("no time")]
    [InlineData("older")]
    [InlineData("cut short")]
    [InlineData("no id")]
    [InlineData("workflow")]
    [InlineData("teammate")]
    [InlineData("a subagent's")]
    [InlineData("listed")]
    public async Task ASubagent_StaysThroughAListThatDoesNotAccountForIt(string list)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "SubagentStart", null, agentId: "a1", ago: TimeSpan.FromSeconds(20));
        Task StopAsync(object? background, int ago = 5) => HookAsync(rig, "Stop", ActivityClassifier.Idle, background, ago: TimeSpan.FromSeconds(ago));
        switch (list)
        {
            case "no list": await StopAsync(null); break;
            case "no time":
                rig.Proc.ReportTurnEnd(ActivityClassifier.Idle, ManagedProcess.StopHookSource, null, DateTime.UtcNow, null, [], "claude", 0, false);
                break;
            case "older": await StopAsync(Lists(), ago: 30); break;
            // As bctl sends it: 256 tasks, then the statuses past them.
            case "cut short": await StopAsync(Lists([.. Enumerable.Repeat(Subagent(null, "shell", "completed"), ActivityClassifier.MaxReportedTasks + 1)])); break;
            case "no id": await StopAsync(Lists(Subagent(null))); break;
            case "workflow" or "teammate": await StopAsync(Lists(Subagent("w1", list))); break;
            case "a subagent's": await HookAsync(rig, "SubagentStop", null, new { tasks = Array.Empty<object>() }, ago: TimeSpan.FromSeconds(5), agentId: "a2"); break;
            case "listed": await StopAsync(Lists(Subagent("a1"))); break;
        }
        Assert.Equal(1, rig.Proc.RestAccount.Subagents);
    }

    /// <summary>It began, or was sent on under its id, after the Stop: whichever lands first, it runs.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASubagentSentOnAfterTheStop_Runs(bool stopLandsLast)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "SubagentStart", null, agentId: "a1", ago: TimeSpan.FromSeconds(20));
        Task Stop() => HookAsync(rig, "Stop", ActivityClassifier.Idle, Lists(), ago: TimeSpan.FromSeconds(10));
        if (!stopLandsLast) await Stop();
        await HookAsync(rig, "SubagentStart", null, agentId: "a1", ago: TimeSpan.FromSeconds(5));
        if (stopLandsLast) await Stop();
        Assert.Equal(1, rig.Proc.RestAccount.Subagents);
    }

    /// <summary>A start and a Stop of the same millisecond: in doubt it runs.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASubagentThatBeganInTheMomentOfTheStop_Runs(bool stopLandsLast)
    {
        var rig = Make();
        var now = DateTime.UtcNow;
        void Stop() => rig.Proc.ReportTurnEnd(ActivityClassifier.Idle, ManagedProcess.StopHookSource, null, now, now, [], "claude", 0, false);
        if (!stopLandsLast) Stop();
        rig.Proc.ReportHook(new AgentHook("SubagentStart", null, null, "a1", "general-purpose", now));
        if (stopLandsLast) Stop();
        Assert.Equal(1, rig.Proc.RestAccount.Subagents);
    }

    private sealed record RecordedHook(string Case, int Ms, string Event, string? AgentId, string? AgentType, JsonElement? Tasks);

    private static readonly RecordedHook[] Recorded = [.. File.ReadLines(RecordedHooks()).Select(l => JsonDocument.Parse(l).RootElement).Select(h => new RecordedHook(
        h.GetProperty("case").GetString()!, h.GetProperty("ms").GetInt32(), h.GetProperty("hook_event_name").GetString()!,
        h.TryGetProperty("agent_id", out var id) ? id.GetString() : null, h.TryGetProperty("agent_type", out var type) ? type.GetString() : null,
        h.TryGetProperty("background_tasks", out var tasks) ? tasks : null))];

    private static string RecordedHooks()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "fixtures", "claude-code-hooks", "subagent-ends.jsonl");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("tests/fixtures/claude-code-hooks/subagent-ends.jsonl");
    }

    public static TheoryData<string> RecordedCases() => new(Recorded.Select(h => h.Case).Distinct());

    /// <summary>
    /// What Claude Code 2.1.358 really sent, recorded with a stand-in for its API (the ids are its own): a subagent that ends with
    /// an API error sends StopFailure and no SubagentStop, and one stopped with TaskStop sends nothing. Whatever its end, none runs after
    /// the agent's last Stop; and until then each that a Stop lists does.
    /// </summary>
    [Theory]
    [MemberData(nameof(RecordedCases))]
    public async Task ARecordedSubagent_HasEndedByTheAgentsLastStop(string name)
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        var hooks = Recorded.Where(h => h.Case == name).ToList();
        var began = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds();
        foreach (var h in hooks)
        {
            var args = new Dictionary<string, object>
            {
                ["processId"] = rig.Id, ["callerToken"] = ProcessTokens.Issue(rig.Id), ["hook"] = ClaudeHookScope.Agent, ["event"] = h.Event, ["at"] = began + h.Ms,
            };
            var state = h.Event switch { "UserPromptSubmit" => ActivityClassifier.Working, "Stop" or "StopFailure" => ActivityClassifier.Idle, _ => null };
            // As bctl does: the turn of a hook with an agent_id is the daemon's to judge.
            if (state is not null) (args[h.AgentId is null ? "state" : "agentState"], args[h.AgentId is null ? "lifecycle" : "agentLifecycle"]) = (state, "hook:" + h.Event);
            if (h.AgentId is not null) (args["agentId"], args["agentType"]) = (h.AgentId, h.AgentType!);
            if (h.Tasks is { } tasks) args["background"] = new { tasks, wakeups = 0, said = "Merged." };
            Assert.True((await CallAsync(rig, args)).TryGetProperty("result", out _));
            if (h.Event == "StopFailure") Assert.Equal(hooks.Count(x => x.Event == "SubagentStart") - 1, rig.Proc.RestAccount.Subagents);
            if (h is { Event: "Stop", Tasks: { } listed } && listed.EnumerateArray().Count(t => t.GetProperty("type").GetString() == "subagent") is > 0 and var running)
                Assert.Equal(running, rig.Proc.RestAccount.Subagents);
        }
        Assert.Equal(BacklogSlotKind.Done, BacklogSlotRule.Decide(rig.Handler.BacklogFactsOf(rig.Id)).Kind);
    }

    [Fact]
    public void AnOlderDonorsChild_IsCountedByItsProvenParent_ANewerOnesByItsStarter()
    {
        var agent = Make();
        BeagleTerm.SessionServer.LiveUpgrade.HandedProcess Handed(string id) => new()
        {
            Id = id, SessionManagerId = "sm", Pid = 1, MasterFd = 0, Command = "bash", ProvenParent = agent.Id,
        };
        ManagedProcess Child(string id) => new(new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, new FeedablePty(), onExited: null) { ProcessTable = () => [] };

        agent.Handler.AdoptHandedOver(Child("old-" + agent.Id), Handed("old-" + agent.Id));
        Assert.Equal(1, agent.Handler.BacklogFactsOf(agent.Id)!.Children);
        // This build's donor says nobody's program started it (the user split it off): the link is no start.
        agent.Handler.AdoptHandedOver(Child("new-" + agent.Id), Handed("new-" + agent.Id) with { StartersRecorded = true });
        Assert.Equal(1, agent.Handler.BacklogFactsOf(agent.Id)!.Children);
        agent.Handler.AdoptHandedOver(Child("own-" + agent.Id), Handed("own-" + agent.Id) with { StartersRecorded = true, StartedBy = agent.Id });
        Assert.Equal(2, agent.Handler.BacklogFactsOf(agent.Id)!.Children);
    }

    /// <summary>An operation reads no notes: what it runs is told to the agent that started it, and to itself where there is none.</summary>
    [Fact]
    public async Task TheAgentToTellOfAnOperationsRun_IsTheOneThatStartedIt()
    {
        var agent = Make();
        await ShowAsync(agent, IdleClaude, "bypass permissions");
        ManagedProcess Shell(string id) => new(new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, new FeedablePty(), onExited: null) { ProcessTable = () => [] };
        var (op, nested, alone) = ("op-" + agent.Id, "nested-" + agent.Id, "alone-" + agent.Id);
        foreach (var id in new[] { op, nested, alone }) agent.Handler.SeedProcessForTest(Shell(id));
        agent.Handler.RecordStarter(op, agent.Id);
        agent.Handler.RecordStarter(nested, op);

        Assert.Equal([op, agent.Id], agent.Handler.StartersOf(nested));
        Assert.Equal(agent.Id, agent.Handler.AgentOver(nested));
        Assert.Equal(agent.Id, agent.Handler.AgentOver(agent.Id));
        Assert.Equal(alone, agent.Handler.AgentOver(alone));
        Assert.Empty(agent.Handler.StartersOf(alone));
        // Two that name each other: every step is taken once.
        agent.Handler.RecordStarter(agent.Id, nested);
        Assert.Equal([op, agent.Id], agent.Handler.StartersOf(nested));
    }

    [Fact]
    public void ATerminalTheAgentStarted_IsItsChild_WhileItRuns()
    {
        var agent = Make();
        var model = new ProcessModel
        {
            Id = "child-" + agent.Id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        };
        agent.Handler.SeedProcessForTest(new ManagedProcess(model, new FeedablePty(), onExited: null) { ProcessTable = () => [] });
        Assert.Equal(0, agent.Handler.BacklogFactsOf(agent.Id)!.Children);
        agent.Handler.RecordStarter(model.Id, agent.Id);
        agent.Handler.RecordStarter("long-gone", agent.Id);
        Assert.Equal(1, agent.Handler.BacklogFactsOf(agent.Id)!.Children);
        // What a terminal of its started is under it too, also through one that has ended.
        foreach (var starter in new[] { model.Id, "long-gone" })
        {
            var under = new ProcessModel
            {
                Id = $"under-{starter}", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
                StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
            };
            agent.Handler.SeedProcessForTest(new ManagedProcess(under, new FeedablePty(), onExited: null) { ProcessTable = () => [] });
            agent.Handler.RecordStarter(under.Id, starter);
        }
        Assert.Equal(3, agent.Handler.BacklogFactsOf(agent.Id)!.Children);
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
    public void AnAnsweredQuestion_IsToldAtOnce_NotAtTheNextTick()
    {
        var rig = Make();
        var nudges = 0;
        rig.Proc.ActivityNudge = () => nudges++;
        rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");
        var before = nudges;

        rig.Proc.SettleUserWait("another");
        Assert.Equal(before, nudges);
        rig.Proc.SettleUserWait("plan");
        Assert.Equal(before + 1, nudges);
        rig.Proc.SettleUserWait("plan");
        Assert.Equal(before + 1, nudges);

        // Its long-poll lapsed first and the question is held for the caller's next one: answered then, it is told too.
        var lapsed = rig.Proc.BeginUserWait("plan", "Waiting for your answer: Plan");
        rig.Proc.EndUserWait(lapsed, answered: false, DateTime.UtcNow);
        before = nudges;
        rig.Proc.SettleUserWait("plan");
        Assert.Equal(before + 1, nudges);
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
    public async Task AnEmptyReport_IsNothingRunning()
    {
        var rig = Make();
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await CallAsync(rig, Report(rig.Id, ProcessTokens.Issue(rig.Id)));

        Assert.Equal(ActivityClassifier.Idle, rig.Proc.CurrentActivity(Later(10))!.State);
    }

    /// <summary>Whoever can see a program's first screen can see when it was written: without that the screen is nobody's output, and unknown.</summary>
    [Fact]
    public async Task TheFirstScreen_IsSeenWithItsTime()
    {
        var pump = new PtyOutputPump("test", hasScreen: true, 80, 24, 4096, 16, new OutputNotificationFrame("process.output", "processId", "p"));
        Task<(string?, DateTime?)>? seen = null;
        // Called while the chunk is fed: the other thread gets the screen the moment the feed lets go of it.
        pump.OscObserver = _ => seen ??= Task.Run(() => (pump.TryScreenTailAndCursor(5, 500).Tail, pump.LastOutputAt));
        var chunk = Encoding.UTF8.GetBytes("\u001b]0;title\u0007hello");
        pump.Append(chunk, chunk.Length);
        var (tail, at) = await seen!.WaitAsync(TestTimeouts.Hang);
        Assert.Contains("hello", tail);
        Assert.NotNull(at);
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

    // An older Claude's Stop does not say what it left running; its footer does, and only a reading sees that.
    [Fact]
    public async Task AStopThatSaysNothingOfItsBackground_IsLeftToTheScreen_AndIsNoChangeWhenThatShowsWork()
    {
        var rig = Make((_, tail, _) => tail?.Contains("esc to interrupt") == true
            ? new(ActivityClassifier.Working, Marked: true, Busy: true)
            : new(ActivityClassifier.Idle, Marked: true, Background: new(1, 0, 0)));
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(DateTime.UtcNow)!.State);
        var before = rig.Proc.ActivityChangesNow().All;

        await ShowAsync(rig, IdleClaude, "bypass permissions");
        await HookAsync(rig, "Stop", ActivityClassifier.Idle);

        Assert.Equal(ActivityClassifier.Working, rig.Proc.CurrentActivity(Later(20))!.State);
        Assert.Equal(before, rig.Proc.ActivityChangesNow().All);
    }

    // What a wait's first look finds is the state the wait started in, however long nobody had looked before.
    [Fact]
    public async Task WaitActivity_AfterChange_WhatItsFirstLookFindsIsNoChange()
    {
        var rig = Make((_, _, _) => new(ActivityClassifier.NeedsInput, "Allow edit?"));
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(Later(5))!.State);
        rig.Proc.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        await HookAsync(rig, "PreToolUse", ActivityClassifier.Working);
        Assert.Equal(ActivityClassifier.Working, rig.Proc.HandedState);

        rig.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(8, "process.waitActivity",
            new { processId = rig.Id, until = "needs-input", afterChange = true, timeoutMs = 100 }))!;
        await rig.Handler.HandleAsync("process.waitActivity", rig.Client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.HandedState);
        Assert.Contains("timed-out", Encoding.UTF8.GetString(rig.Sink.ToArray()));
    }

    // Nobody read the shell's new output between the two questions, so nobody can say what the state was; it was not the first one's.
    [Fact]
    public async Task ASecondQuestion_AfterTheFirstWasSettled_IsAChange_ThoughTheScreenIsUnread()
    {
        var rig = Make((_, _, _) => ActivityClassifier.Verdict.UnknownVerdict);
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        rig.Proc.BeginUserWait("t1", "asks something");
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(DateTime.UtcNow)!.State);
        var before = rig.Proc.ActivityChangesNow().All;
        await ShowAsync(rig, BusyClaude, "esc to interrupt");

        rig.Proc.SettleUserWait("t1");
        rig.Proc.BeginUserWait("t2", "asks something else");

        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.HandedState);
        Assert.Equal(before + 2, rig.Proc.ActivityChangesNow().All);
    }

    // A question that was on the screen before another state came into force is history, though its reading is still the last.
    [Fact]
    public async Task ATurnAfterAQuestionThatWasWithdrawn_IsCounted()
    {
        var rig = Make((_, _, _) => new(ActivityClassifier.NeedsInput, "Allow edit?"));
        await ShowAsync(rig, IdleClaude, "bypass permissions");
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Proc.CurrentActivity(Later(5))!.State);
        await ShowAsync(rig, BusyClaude, "esc to interrupt");
        rig.Proc.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        Assert.Equal(ActivityClassifier.Idle, rig.Proc.HandedState);
        var before = rig.Proc.ActivityChangesNow().All;

        await HookAsync(rig, "UserPromptSubmit", ActivityClassifier.Working);
        await HookAsync(rig, "Stop", ActivityClassifier.Idle, Account("Done."));

        Assert.Equal(ActivityClassifier.Idle, rig.Proc.HandedState);
        Assert.Equal(before + 2, rig.Proc.ActivityChangesNow().All);
    }

    // Counting reads what was said and settles nothing: a reading, or the next statement, finds it as it was.
    [Fact]
    public async Task CountingAStatement_KeepsTheOthersThatWereMade()
    {
        var rig = Make();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-1));
        rig.Proc.StatusClock = clock;
        rig.Proc.OnOscForTest("1337;BeagleState=working");
        Assert.Single(rig.Proc.ProgramStatus);
        await ShowAsync(rig, IdleClaude, "bypass permissions");

        rig.Proc.ReportBackground(null);

        Assert.Single(rig.Proc.ProgramStatus);
    }
}
