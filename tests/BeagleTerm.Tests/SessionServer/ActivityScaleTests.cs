using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.ActivityPush;

internal static class ListExtensions
{
    public static T AddAndReturn<T>(this List<T> list, T item) { list.Add(item); return item; }
}

/// <summary>A serial collection for the process-table seam (a static), so no other test reads a counting fake.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessTableSeamCollection
{
    public const string Name = "ProcessTableSeam";
}

/// <summary>
/// How the activity pipeline scales with the number of agent terminals, on a fake clock and with no real load: N
/// terminals each play a scripted agent session, the activity tick (<see cref="ActivityPublisher.Poll"/>) runs once a
/// simulated second, and the test counts what reaches a window (<c>process.activity</c> frames), what the event bus
/// carries (<c>process.state</c>, <c>process.programStatus</c>), and the tick's costly steps — full process-table
/// snapshots and screen reads. Bounded per terminal per session, so needless churn — a frame or an event with no
/// visible change, a state that flaps, a re-sent record — fails CI.
/// </summary>
[Collection(ProcessTableSeamCollection.Name)]
public sealed class ActivityScaleTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private long _snapshots;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    private static readonly IReadOnlyList<AgentProcessDetector.ProcInfo> Table =
        [new(1, 0, "bash", [], 0), new(2, 1, "claude", [], 0)];

    public ActivityScaleTests(ITestOutputHelper output)
    {
        _out = output;
        AgentProcessDetector.SnapshotSource = () => { Interlocked.Increment(ref _snapshots); return Table; };
        AgentProcessDetector.SharedClock = _time;
    }

    public void Dispose()
    {
        AgentProcessDetector.SnapshotSource = null;
        AgentProcessDetector.SharedClock = TimeProvider.System;
    }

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

    private sealed class Fleet
    {
        public required ProcessRpcHandler Handler;
        public required ActivityPublisher Publisher;
        public required MemoryStream Window;
        public required ServerClient Agent;
        public required List<ManagedProcess> Terminals;
        public required List<FeedablePty> Ptys;
        public readonly ConcurrentDictionary<string, int> Events = new();
    }

    private Fleet Make(int n, string command)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients) { ActivityClock = _time };
        var sink = new MemoryStream();
        var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        window.TryDeclareWindow();
        clients[window.Id] = window;
        var agent = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(Stream.Null));
        clients[agent.Id] = agent;
        var terminals = new List<ManagedProcess>();
        var ptys = new List<FeedablePty>();
        for (var i = 0; i < n; i++)
        {
            var id = $"scale-{i}-" + Guid.NewGuid().ToString("N")[..8];
            var p = new ManagedProcess(new ProcessModel
            {
                Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
                StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
            }, ptys.AddAndReturn(new FeedablePty()), onExited: null) { StatusClock = _time };
            p.AttachAndStartReading(null);
            handler.SeedProcessForTest(p);
            terminals.Add(p);
        }
        var fleet = new Fleet
        {
            Handler = handler, Publisher = new ActivityPublisher(handler), Window = sink, Agent = agent, Terminals = terminals, Ptys = ptys,
        };
        var bus = new BeagleTerm.SessionServer.Events.EventBus(_time) { Sink = e => fleet.Events.AddOrUpdate(e.Type, 1, (_, c) => c + 1) };
        fleet.Publisher.Bus = bus;
        return fleet;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private static int Frames(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(l => l.Contains("\"method\":\"process.activity\""));

    private static async Task HookAsync(Fleet f, ManagedProcess p, string hook, string? state, object? extra = null, string? evidence = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["processId"] = p.Model.Id, ["callerToken"] = ProcessTokens.Issue(p.Model.Id), ["hook"] = "claude", ["event"] = hook,
        };
        if (state is not null) { args["state"] = state; args["lifecycle"] = "hook:" + hook; }
        if (evidence is not null) args["evidence"] = evidence;
        if (extra is not null)
            foreach (var prop in extra.GetType().GetProperties()) args[prop.Name] = prop.GetValue(extra);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.reportActivity", args))!;
        await f.Handler.HandleAsync("process.reportActivity", f.Agent, request, CancellationToken.None);
    }

    private (long Snapshots, long ScreenReads) Work() => (Interlocked.Read(ref _snapshots), ManagedProcess.ScreenReadsForTest);

    private void Report(string scenario, Fleet f, int minutes, (long Snapshots, long ScreenReads) before, int ticks)
    {
        var (snapshots, reads) = Work();
        var n = f.Terminals.Count;
        var frames = Frames(f.Window);
        _out.WriteLine($"{scenario}: {n} terminals, {minutes} min, {ticks} ticks: " +
            $"{frames / (double)n / minutes:0.00} frames/terminal-min, " +
            $"{f.Events.GetValueOrDefault("process.state") / (double)n / minutes:0.00} process.state/terminal-min, " +
            $"{f.Events.GetValueOrDefault(ActivityPublisher.ProgramStatusEventType) / (double)n / minutes:0.00} programStatus/terminal-min, " +
            $"{(snapshots - before.Snapshots) / (double)ticks:0.00} process-table snapshots/tick, " +
            $"{(reads - before.ScreenReads) / (double)ticks:0.00} screen reads/tick");
    }

    /// <summary>
    /// A Claude turn of four minutes as its hooks report it: a prompt, quick tool calls, a Bash call that runs a minute
    /// in silence, a subagent making its own tool calls, a Stop with two background shells still running, the shells
    /// ending, and the final Stop. What the window must hear is the turn starting, the turn resting on its background
    /// work, and the turn ending — not every hook, and never "no output" while a tool or subagent runs.
    /// </summary>
    [Fact]
    public async Task AClaudeTurnWithToolsASubagentAndBackgroundShells_IsAFewFramesPerTerminal()
    {
        const int n = 40;
        var f = Make(n, "bash");
        var before = Work();
        var ticks = 0;
        async Task At(int second, Func<ManagedProcess, Task>? step)
        {
            while (Now < _start.AddSeconds(second)) { _time.Advance(TimeSpan.FromSeconds(1)); f.Publisher.Poll(Now); ticks++; }
            if (step is not null) foreach (var p in f.Terminals) await step(p);
        }
        _start = Now;
        await At(0, p => HookAsync(f, p, "UserPromptSubmit", ActivityClassifier.Working));
        for (var k = 0; k < 10; k++)
        {
            var tool = $"toolu_r{k}";
            await At(2 + 2 * k, p => HookAsync(f, p, "PreToolUse", ActivityClassifier.Working, new { toolUseId = tool, toolName = "Read" }));
            await At(3 + 2 * k, p => HookAsync(f, p, "PostToolUse", ActivityClassifier.Working, new { toolUseId = tool, toolName = "Read" }));
        }
        await At(30, p => HookAsync(f, p, "PreToolUse", ActivityClassifier.Working, new { toolUseId = "toolu_bash", toolName = "Bash" }));
        await At(90, p => HookAsync(f, p, "PostToolUse", ActivityClassifier.Working, new { toolUseId = "toolu_bash", toolName = "Bash" }));
        await At(91, p => HookAsync(f, p, "SubagentStart", null, new { agentId = "a-1", agentType = "Explore" }));
        for (var k = 0; k < 15; k++)
        {
            var tool = $"toolu_s{k}";
            await At(92 + 3 * k, p => HookAsync(f, p, "PreToolUse", null, new { toolUseId = tool, toolName = "Grep", agentId = "a-1" }));
            await At(93 + 3 * k, p => HookAsync(f, p, "PostToolUse", null, new { toolUseId = tool, toolName = "Grep", agentId = "a-1" }));
        }
        await At(140, p => HookAsync(f, p, "SubagentStop", null, new { agentId = "a-1", agentType = "Explore" }));
        var shells = new { background = new { tasks = new object[] { new { id = "b1", type = "shell", status = "running" }, new { id = "b2", type = "shell", status = "running" } } } };
        await At(141, p => HookAsync(f, p, "Stop", ActivityClassifier.Idle, shells));
        // The shells end and wake it: a new turn, which ends with nothing behind it.
        await At(200, p => HookAsync(f, p, "UserPromptSubmit", ActivityClassifier.Working));
        await At(205, p => HookAsync(f, p, "PreToolUse", ActivityClassifier.Working, new { toolUseId = "toolu_e", toolName = "Edit" }));
        await At(228, p => HookAsync(f, p, "PostToolUse", ActivityClassifier.Working, new { toolUseId = "toolu_e", toolName = "Edit" }));
        await At(230, p => HookAsync(f, p, "Stop", ActivityClassifier.Idle, new { background = new { tasks = Array.Empty<object>() } }, "Done."));
        await At(240, null);

        Report("claude turn", f, 4, before, ticks);
        var perTerminal = Frames(f.Window) / (double)n;
        // working; resting on 2 shells; working again; finished (idle with its outcome) — plus, for each tool call that
        // ran silent past the quiet threshold (the minute of Bash, the 23 s Edit), the moment its silence began and
        // ended: the why-line's "running Bash · last activity 20s ago" (ActivityWhy). Never a frame per hook.
        Assert.InRange(perTerminal, 3, 9);
        Assert.InRange(f.Events.GetValueOrDefault("process.state") / (double)n, 2, 4);
        // The process table is read at most once a tick for all forty terminals, never once per terminal.
        Assert.True(Work().Snapshots - before.Snapshots <= ticks + 1, $"{Work().Snapshots - before.Snapshots} snapshots in {ticks} ticks");
        // Nothing printed: no screen is read after the first look at each.
        Assert.True(Work().ScreenReads - before.ScreenReads <= n * 2, $"{Work().ScreenReads - before.ScreenReads} screen reads");
    }

    private DateTime _start;

    /// <summary>
    /// An agent CLI the daemon has no prompt rules for (opencode) streaming in bursts with pauses of a few seconds: its
    /// state is the screen's guess from silence. Read as idle after every pause, it flapped working → idle → working all
    /// turn — a frame, a process.state event and a "finished" Inbox row each time. Held working until a real pause, it is
    /// one frame when it starts and one when it settles.
    /// </summary>
    [Fact]
    public async Task ARulelessAgentStreamingInBursts_DoesNotFlap()
    {
        const int n = 20;
        var f = Make(n, "opencode");
        foreach (var pty in f.Ptys) pty.Feed("opencode ready\r\n");
        foreach (var p in f.Terminals)
            await Helpers.EventWaiters.WaitForConditionAsync(() => p.LastOutputAt is not null, Helpers.TestTimeouts.Hang, "output", TimeSpan.FromMilliseconds(5));
        var before = Work();
        var ticks = 0;
        // Two minutes: 3 s of output, 6 s of silence (thinking between tool calls), repeated; then it stops.
        for (var s = 0; s < 150; s++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            var streaming = s < 120 && s % 9 < 3;
            if (streaming) foreach (var p in f.Terminals) p.NoteOutputForTest(Now);
            f.Publisher.Poll(Now);
            ticks++;
        }
        Report("ruleless agent bursts", f, 2, before, ticks);
        var perTerminal = Frames(f.Window) / (double)n;
        Assert.True(perTerminal <= 3, $"{perTerminal:0.0} frames per terminal for one streamed turn");
        await Task.CompletedTask;
    }

    /// <summary>
    /// The working ring's flow (ActivityFlow) rides its own small frame, batched across terminals: the same bursty stream
    /// that must stay a few process.activity frames per terminal flips flow on and off every burst, and that is one
    /// process.flow frame per change for the whole fleet — never one per terminal, never one per output chunk, and none
    /// while nothing changes.
    /// </summary>
    [Fact]
    public async Task ABurstyStream_FlowIsOneBatchedFramePerChange_AndActivityStaysFew()
    {
        const int n = 20;
        var f = Make(n, "opencode");
        foreach (var pty in f.Ptys) pty.Feed("opencode ready\r\n");
        foreach (var p in f.Terminals)
            await Helpers.EventWaiters.WaitForConditionAsync(() => p.LastOutputAt is not null, Helpers.TestTimeouts.Hang, "output", TimeSpan.FromMilliseconds(5));
        var bursts = 0;
        for (var s = 0; s < 150; s++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            var streaming = s < 120 && s % 9 < 3;
            if (streaming && s % 9 == 0) bursts++;
            if (streaming) foreach (var p in f.Terminals) p.NoteOutputForTest(Now);
            f.Publisher.Poll(Now);
        }
        var lines = Encoding.UTF8.GetString(f.Window.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var flow = lines.Where(l => l.Contains("\"method\":\"process.flow\"")).Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.GetProperty("params")).ToList();
        _out.WriteLine($"{bursts} bursts: {flow.Count} process.flow frames, {Frames(f.Window) / (double)n:0.0} process.activity frames/terminal");
        // The window's first frame says what flows; after it, at most a start and a stop per burst.
        Assert.InRange(flow.Count, 2, 2 * bursts + 1);
        // Batched: every change frame names the whole fleet, which flips together.
        foreach (var frame in flow.Skip(1))
            Assert.Equal(n, frame.GetProperty("flowing").GetArrayLength() + frame.GetProperty("stopped").GetArrayLength());
        // The flow never leaks into the activity record: that stays a few frames per terminal for the turn.
        Assert.True(Frames(f.Window) / (double)n <= 3);
        // It ends still: 30 s after the last output nothing flows.
        var last = flow[^1];
        Assert.Equal(0, last.GetProperty("flowing").GetArrayLength());
    }

    /// <summary>
    /// An agent re-stating the same program-status record (OSC 7501 working, same id, same words) every two seconds:
    /// each restatement used to be a new record, a new frame to every window and a process.programStatus event. Saying
    /// the same thing again is not news; it only renews the record's age.
    /// </summary>
    [Fact]
    public void ARestatedStatusRecord_IsNotNews()
    {
        const int n = 20;
        var f = Make(n, "claude");
        var before = Work();
        var ticks = 0;
        for (var s = 0; s < 120; s++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            if (s % 2 == 0)
                foreach (var p in f.Terminals) p.OnOscForTest("7501;state=working:id=b1:app=claude-code:title=dGVzdHM=");
            f.Publisher.Poll(Now);
            ticks++;
        }
        Report("restated status record", f, 2, before, ticks);
        Assert.True(Frames(f.Window) / (double)n <= 2, $"{Frames(f.Window) / (double)n:0.0} frames per terminal");
        Assert.True(f.Events.GetValueOrDefault(ActivityPublisher.ProgramStatusEventType) / (double)n <= 1,
            $"{f.Events.GetValueOrDefault(ActivityPublisher.ProgramStatusEventType)} programStatus events");
    }
}
