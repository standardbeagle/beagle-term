using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What a live upgrade carries about an agent beyond its bytes (docs/design/live-upgrade.md §4): the activity the
/// daemon holds for it — its lifecycle report, the questions waiting on the user — and, for a pipes process, its
/// line-protocol state. Each goes through the manifest's own JSON, as the wire carries it between two builds.
/// </summary>
public class AgentHandoverStateTests
{
    private static T OverTheWire<T>(T state) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(state, HandoverManifest.Json), HandoverManifest.Json)!;

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    /// <summary>A connection whose output the test writes, chunk by chunk.</summary>
    private sealed class FeedablePipe : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        public FeedablePipe() => ReaderStream = new Reader(this);
        public Stream ReaderStream { get; }
        public MemoryStream Written { get; } = new();
        public Stream WriterStream => Written;
        public int Pid => 1;
        public int ExitCode => 0;
        /// <summary>The reader honours its token, so <see cref="ManagedProcess.FreezeAsync"/> can stop it.</summary>
        public bool SupportsCancellableRead => true;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Feed(string s) { _q.Enqueue(Encoding.UTF8.GetBytes(s)); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePipe p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                chunk!.CopyTo(b);
                return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private static ManagedProcess NewProcess(IPtyConnection connection, bool hasScreen) => new(
        new ProcessModel
        {
            Id = "ah-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        },
        connection, onExited: null, hasScreen: hasScreen) { ProcessTable = () => [] };

    private static async Task Until(Func<bool> done, string what)
    {
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until; await Task.Delay(10))
            if (done()) return;
        Assert.Fail($"timed out waiting for {what}");
    }

    [Fact]
    public void AWorkingAgent_IsStillWorking_OnTheAdopter_UntilItsNextReport()
    {
        var now = DateTime.UtcNow;
        var donor = NewProcess(new FeedablePipe(), hasScreen: true);
        donor.ReportLifecycle(ActivityClassifier.Working, "hook:UserPromptSubmit", "a prompt", now);
        Assert.Equal(ActivityClassifier.Working, donor.CurrentActivity(now)!.State);

        var adopter = NewProcess(new FeedablePipe(), hasScreen: true);
        adopter.RestoreActivity(OverTheWire(donor.DescribeActivity()), now);

        var verdict = adopter.CurrentActivity(now.AddSeconds(5))!;
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        // The report is the agent's, and the agent's next report replaces it, as on the donor.
        adopter.ReportLifecycle(ActivityClassifier.Idle, "hook:Stop", null, now.AddSeconds(6));
        Assert.Equal(ActivityClassifier.Idle, adopter.CurrentActivity(now.AddSeconds(7))!.State);
    }

    [Fact]
    public void AnUnansweredQuestion_StillNeedsInput_OnTheAdopter_UntilItIsSettled()
    {
        // #134: a question the user has not answered is needs-input, whatever else the agent says. The long-poll that
        // held it open was on the donor; the adopter holds it for the caller until it polls again or it is answered.
        var now = DateTime.UtcNow;
        var donor = NewProcess(new FeedablePipe(), hasScreen: true);
        donor.ReportLifecycle(ActivityClassifier.Working, "hook:UserPromptSubmit", null, now);
        donor.BeginUserWait("surface:plan", "Waiting for your answer: Plan");
        Assert.Equal(ActivityClassifier.NeedsInput, donor.CurrentActivity(now)!.State);

        var adopter = NewProcess(new FeedablePipe(), hasScreen: true);
        adopter.RestoreActivity(OverTheWire(donor.DescribeActivity()), now);
        Assert.Equal(ActivityClassifier.NeedsInput, adopter.CurrentActivity(now.AddSeconds(30))!.State);

        // The caller's poll comes back here: the question is its wait now, and ends with it.
        var wait = adopter.BeginUserWait("surface:plan", "Waiting for your answer: Plan");
        Assert.Equal(ActivityClassifier.NeedsInput, adopter.CurrentActivity(now.AddSeconds(31))!.State);
        adopter.SettleUserWait("surface:plan");
        Assert.Equal(ActivityClassifier.Working, adopter.CurrentActivity(now.AddSeconds(32))!.State);
        _ = wait;
    }

    [Fact]
    public void AHandedQuestion_NobodyPollsFor_IsHeldNoLongerThanAReconnectCouldTake()
    {
        var now = DateTime.UtcNow;
        var donor = NewProcess(new FeedablePipe(), hasScreen: true);
        donor.ReportLifecycle(ActivityClassifier.Working, "hook:UserPromptSubmit", null, now);
        donor.BeginUserWait("surface:plan", "Waiting for your answer: Plan");

        var adopter = NewProcess(new FeedablePipe(), hasScreen: true);
        adopter.RestoreActivity(OverTheWire(donor.DescribeActivity()), now);
        Assert.Equal(ActivityClassifier.NeedsInput, adopter.CurrentActivity(now + ManagedProcess.HandedUserWaitHold - TimeSpan.FromSeconds(1))!.State);
        Assert.Equal(ActivityClassifier.Working, adopter.CurrentActivity(now + ManagedProcess.HandedUserWaitHold + TimeSpan.FromSeconds(1))!.State);
    }

    [Fact]
    public void NothingHeld_DescribesAsNothing()
    {
        Assert.Null(NewProcess(new FeedablePipe(), hasScreen: true).DescribeActivity());
    }

    [Fact]
    public async Task APipesAgentMidTurn_ContinuesOnTheAdopter_FromTheSameByte()
    {
        // The turn began on the donor and its result line is split across the handover: the adopter must hold the
        // first half (the turn reader's partial line) to read the result, and the turn count to end the right turn.
        var donorPipe = new FeedablePipe();
        var donor = NewProcess(donorPipe, hasScreen: false);
        donor.AttachAndStartReading(null);
        donor.WriteTurnStart(B64("go\n"));
        const string Before = "{\"type\":\"assistant\",\"n\":0}\n{\"type\":\"res";
        donorPipe.Feed(Before);
        await Until(() => donor.BufferedBytes == Before.Length, "the donor to read the first half");
        var turnsBefore = donor.Turns!.Snapshot();
        Assert.Equal((1L, 0L), (turnsBefore.TurnOrdinal, turnsBefore.CompletedOrdinal));

        // Frozen first, as the donor does (SessionServer.LiveUpgrade): the read loop appends a chunk to the ring and
        // only then gives it to the turn reader, so a full ring does not mean the half line is held yet. Described in
        // that gap, the state had no tail, and the adopter waited two minutes for a result it could never read.
        Assert.True(await donor.FreezeAsync(TestTimeouts.Hang), "the donor's read did not stop");
        var state = OverTheWire(donor.DescribePipeState());
        var adopterPipe = new FeedablePipe();
        var adopter = NewProcess(adopterPipe, hasScreen: false);
        adopter.RestorePipeState(state, transcripts: null, claudeResume: null);
        adopter.AttachAndStartReading(null);

        // The retained transcript came over whole: a new attach replays it from the top, as on the donor.
        Assert.Equal(Before.Length, adopter.BufferedBytes);
        var turns = adopter.Turns!;
        Assert.Equal((1L, 0L), (turns.Snapshot().TurnOrdinal, turns.Snapshot().CompletedOrdinal));

        const string After = "ult\",\"subtype\":\"success\",\"is_error\":false}\n";
        adopterPipe.Feed(After);
        await Until(() => turns.Snapshot().CompletedOrdinal == 1, "the result read across the handover to end the turn");
        Assert.Equal(Before.Length + After.Length, adopter.BufferedBytes);
        Assert.Equal("done", turns.Snapshot().LastOutcome?.Outcome);
    }

    [Fact]
    public void AScreenTerminal_HasNoLineProtocolState()
    {
        Assert.Throws<InvalidOperationException>(() => NewProcess(new FeedablePipe(), hasScreen: true).DescribePipeState());
    }

    /// <summary>
    /// What the agent's hooks said is running crosses a live upgrade: an agent twenty minutes into a Bash call is still
    /// running it on the adopter (never "quiet" a minute after the upgrade), and a start that fired before the donor's
    /// last Stop still starts nothing.
    /// </summary>
    [Fact]
    public void ARunningToolAndTheTurnsEnd_CrossALiveUpgrade()
    {
        var now = DateTime.UtcNow;
        var donor = NewProcess(new FeedablePipe(), hasScreen: true);
        donor.ReportLifecycle(ActivityClassifier.Working, "hook:UserPromptSubmit", null, now, now.AddSeconds(-30));
        donor.ReportHook(new AgentHook("Stop", null, null, null, null, now.AddSeconds(-20)));
        donor.ReportHook(new AgentHook("PreToolUse", "toolu_1", "Bash", null, null, now.AddSeconds(-10)));
        donor.ReportHook(new AgentHook("SubagentStart", null, null, "a-1", "Explore", now.AddSeconds(-5)));
        Assert.Equal((1, 1), (donor.AgentWorkForTest.Tools, donor.AgentWorkForTest.Subagents));

        var adopter = NewProcess(new FeedablePipe(), hasScreen: true);
        adopter.RestoreActivity(OverTheWire(donor.DescribeActivity()), now);
        Assert.Equal((1, 1), (adopter.AgentWorkForTest.Tools, adopter.AgentWorkForTest.Subagents));
        // A start that fired before the donor's Stop, landing on the adopter, starts nothing.
        adopter.ReportHook(new AgentHook("PreToolUse", "toolu_0", "Read", null, null, now.AddSeconds(-25)));
        Assert.Equal(1, adopter.AgentWorkForTest.Tools);
    }
    /// <summary>
    /// Live hub, 2026-12-19: a terminal whose claude ended its turn with two background agents running read "working ·
    /// background" at its Stop, and eight seconds later a plain live turn, for the rest of their 1h40m — every tool call
    /// those agents made reported working as the terminal's own. They had started before the 16:11 live upgrade, and the
    /// adopter had not been told their ids were subagents' (AgentWork's announced set), so ProcessRpcHandler took each
    /// <c>agentState</c> for the main agent's. Running and ended subagents alike stay subagents across the upgrade.
    /// </summary>
    [Fact]
    public void SubagentsAnnouncedBeforeALiveUpgrade_AreStillSubagents_OnTheAdopter()
    {
        var now = DateTime.UtcNow;
        var donor = NewProcess(new FeedablePipe(), hasScreen: true);
        donor.ReportHook(new AgentHook("SubagentStart", null, null, "a-running", "general-purpose", now.AddSeconds(-60)));
        donor.ReportHook(new AgentHook("SubagentStart", null, null, "a-ended", "Explore", now.AddSeconds(-50)));
        donor.ReportHook(new AgentHook("SubagentStop", null, null, "a-ended", "Explore", now.AddSeconds(-40)));
        Assert.True(donor.IsSubagent("a-running") && donor.IsSubagent("a-ended"));

        var adopter = NewProcess(new FeedablePipe(), hasScreen: true);
        adopter.RestoreActivity(OverTheWire(donor.DescribeActivity()), now);

        Assert.True(adopter.IsSubagent("a-running"), "a subagent still running is a stranger to the adopter");
        Assert.True(adopter.IsSubagent("a-ended"), "an ended subagent's late hooks are the terminal's turn on the adopter");
        Assert.False(adopter.IsSubagent("reviewer-main"));
    }

    /// <summary>An older donor sends no announced set: a subagent it hands over as running is a subagent all the same.</summary>
    [Fact]
    public void ARunningSubagentFromAnOlderDonor_IsASubagent()
    {
        var now = DateTime.UtcNow;
        var adopter = NewProcess(new FeedablePipe(), hasScreen: true);
        adopter.RestoreActivity(new HandedActivity
        {
            Subagents = [new HandedWork("a-old", "general-purpose", now.AddMinutes(-5))],
        }, now);
        Assert.True(adopter.IsSubagent("a-old"));
    }
}
