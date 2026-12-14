using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// "Upgrades sort chats instead of counting them" (docs/design/agent-chat-improvements.md §6.2, D3): the daemon's preview
/// classes each chat a live upgrade cuts — defers (mid-turn), resumes (idle, resumable), asks (would start over) — and
/// stamps the verdict; an until-idle plan waits out working chats as well as terminals, says when it has waited as long
/// as its requester asked (<c>overdue</c>), and records each chat as it is at the cut, so a turn that ended during the
/// wait is not continued and an idle resumable chat comes back ready.
/// </summary>
public sealed class ChatUpgradeClassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-chat-upgrade-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class Host : IShutdownHost
    {
        public readonly List<ShutdownTerminal> Live = [];
        public readonly List<LedgerTerminal> Other = [];
        public LiveUpgradeReadiness Readiness = new(true, null, new HashSet<string>(StringComparer.Ordinal));

        public IReadOnlyList<ShutdownTerminal> Terminals() => Live.ToList();
        public Task<bool> MailAsync(string processId, string text, CancellationToken ct) => Task.FromResult(true);
        public void Emit(string type, object data) { }
        public void NotifyClients(string method, object payload) { }
        public Task FinalStopAsync(string reason, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<LedgerTerminal> OtherWork() => Other.ToList();
        public LiveUpgradeReadiness LiveUpgrade() => Readiness;

        /// <summary>A /claude pipes process: a chat that cannot move.</summary>
        public void Claude(string id, string state, bool resumable)
        {
            Live.RemoveAll(t => t.ProcessId == id);
            Live.Add(new ShutdownTerminal(id, null, id, state, null, "claude", "claude --print") { Chat = true, Resumable = resumable });
        }

        public void Acp(string session, string state, bool resumable)
        {
            var id = LedgerKinds.ChatId(LedgerKinds.Acp, session);
            Other.RemoveAll(w => w.ProcessId == id);
            Other.Add(new LedgerTerminal(id, state, LedgerKinds.Acp, null)
            {
                Kind = LedgerKinds.Acp, Chat = true, Resumable = resumable,
                ConversationKey = LedgerKinds.Conversation(LedgerKinds.Acp, "agent-" + session),
            });
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    private static ShutdownRequest DeferredUpgrade(TimeSpan? askAfter = null)
        => new(ShutdownPlanner.ActionReplace, "upgrading", TimeSpan.FromSeconds(30), false, false, null, "window",
            UntilIdle: true, LiveUpgrade: true, AskAfter: askAfter);

    private static string Json(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    [Fact]
    public void Preview_SortsTheChatsItCuts_AndDefers_WhenWorkingChatsAreAllThatStandsInTheWay()
    {
        var host = new Host();
        host.Claude("claude-idle", ActivityClassifier.Idle, resumable: true);
        host.Acp("busy", ActivityClassifier.Working, resumable: true);
        host.Acp("idle", ActivityClassifier.Idle, resumable: true);
        using var planner = new ShutdownPlanner(host, new FakeTimeProvider(T0), startTimer: false);

        var preview = planner.Preview(liveUpgrade: true);

        Assert.Equal(new ChatClassCounts(Defers: 1, Resumes: 2, Asks: 0), preview.ChatClasses);
        // A /claude chat is sorted with the chats, not counted as a terminal that restarts.
        Assert.Equal(0, preview.Total);
        Assert.Equal(3, preview.Chats);
        Assert.False(preview.NoImpact);
        Assert.True(preview.Defer);
        var wire = Json(preview.Wire());
        Assert.Contains("\"defer\":true", wire);
        Assert.Contains("\"chatClasses\":{\"defers\":1,\"resumes\":2,\"asks\":0}", wire);
    }

    [Fact]
    public void IdleResumableChats_AreNoImpact_AndOneThatWouldStartOver_IsAQuestion()
    {
        var host = new Host();
        host.Claude("c", ActivityClassifier.Idle, resumable: true);
        host.Acp("a", ActivityClassifier.Idle, resumable: true);
        using var planner = new ShutdownPlanner(host, new FakeTimeProvider(T0), startTimer: false);
        Assert.True(planner.Preview(liveUpgrade: true).NoImpact);

        // An ACP agent without loadSession, or a /claude before its init line: it would start over.
        host.Acp("fresh", ActivityClassifier.Idle, resumable: false);
        var preview = planner.Preview(liveUpgrade: true);
        Assert.False(preview.NoImpact);
        Assert.False(preview.Defer);
        Assert.Equal(1, preview.ChatClasses!.Value.Asks);

        // Not a live upgrade: nothing is sorted, as before.
        Assert.Null(planner.Preview().ChatClasses);
    }

    [Fact]
    public async Task AnUntilIdlePlan_WaitsOutAWorkingAcpChat_AndCountsIt()
    {
        var host = new Host();
        host.Acp("busy", ActivityClassifier.Working, resumable: true);
        using var planner = new ShutdownPlanner(host, new FakeTimeProvider(T0), startTimer: false);

        var announced = await planner.AnnounceAsync(DeferredUpgrade());

        // No terminal at all: it used to proceed at once ("nothing-running") and cut the chat mid-turn.
        Assert.Equal(ShutdownPlanner.StatePending, announced.Plan.State);
        Assert.Equal(1, announced.Plan.Working);

        host.Acp("busy", ActivityClassifier.NeedsInput, resumable: true);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StatePending, planner.Current()!.State);
        Assert.Equal(1, planner.Current()!.NeedsInput);

        host.Acp("busy", ActivityClassifier.Idle, resumable: true);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);
        Assert.Equal("idle", planner.Current()!.Trigger);
    }

    [Fact]
    public async Task AWaitAskedToReportBack_SaysOverdue_AndKeepsWaiting()
    {
        var host = new Host();
        host.Acp("busy", ActivityClassifier.Working, resumable: true);
        var time = new FakeTimeProvider(T0);
        using var planner = new ShutdownPlanner(host, time, startTimer: false);
        await planner.AnnounceAsync(DeferredUpgrade(LiveUpgradePolicy.DeferAskAfter));

        time.Advance(LiveUpgradePolicy.DeferAskAfter - TimeSpan.FromSeconds(1));
        Assert.False(planner.Current()!.Overdue);

        time.Advance(TimeSpan.FromSeconds(2));
        await planner.TickAsync();
        var plan = planner.Current()!;
        Assert.True(plan.Overdue);
        Assert.Equal(ShutdownPlanner.StatePending, plan.State);
        Assert.Contains("\"overdue\":true", Json(plan.Wire()));
    }

    [Fact]
    public async Task AChatWhoseTurnEndedDuringTheWait_IsNotContinued_AndComesBackReady()
    {
        var host = new Host();
        host.Acp("busy", ActivityClassifier.Working, resumable: true);
        host.Claude("claude", ActivityClassifier.Working, resumable: true);
        host.Acp("fresh", ActivityClassifier.Idle, resumable: false);
        var time = new FakeTimeProvider(T0);
        var path = Path.Combine(_dir, ShutdownLedger.FileName);
        var ledger = new ShutdownLedger(path, BeagleTerm.SessionServer.SessionServer.InstanceId, time) { AutoRestart = true, ExtraNoRerun = "" };
        using var planner = new ShutdownPlanner(host, time, startTimer: false, ledger);

        await planner.AnnounceAsync(DeferredUpgrade());
        // Both finish their turns on their own: chats are never told to park.
        host.Acp("busy", ActivityClassifier.Idle, resumable: true);
        host.Claude("claude", ActivityClassifier.Idle, resumable: true);
        await planner.TickAsync();
        Assert.Equal(ShutdownPlanner.StateProceeding, planner.Current()!.State);

        var next = new ShutdownLedger(path, "next", time) { AutoRestart = true, ExtraNoRerun = "" };
        var acp = next.Peek(LedgerKinds.ChatId(LedgerKinds.Acp, "busy"))!;
        Assert.False(acp.Continue);
        Assert.True(acp.Ready);
        var claude = next.Peek("claude")!;
        Assert.False(claude.Continue);
        Assert.True(claude.Ready);
        Assert.Contains("\"ready\":true", Json(claude.Wire()));
        // A chat with no way to resume is not "ready": it would start over, which is never done by itself.
        Assert.False(next.Peek(LedgerKinds.ChatId(LedgerKinds.Acp, "fresh"))!.Ready);
    }

    [Fact]
    public async Task AChatTheUserCutMidTurn_IsStillContinued()
    {
        var host = new Host();
        host.Acp("busy", ActivityClassifier.Working, resumable: true);
        var time = new FakeTimeProvider(T0);
        var path = Path.Combine(_dir, ShutdownLedger.FileName);
        var ledger = new ShutdownLedger(path, BeagleTerm.SessionServer.SessionServer.InstanceId, time) { AutoRestart = true, ExtraNoRerun = "" };
        using var planner = new ShutdownPlanner(host, time, startTimer: false, ledger);

        await planner.AnnounceAsync(DeferredUpgrade());
        // "Upgrade now": the plan proceeds while the chat still works.
        await planner.AnnounceAsync(new ShutdownRequest(ShutdownPlanner.ActionReplace, "upgrading", TimeSpan.Zero, false, true, null, "window",
            LiveUpgrade: true));
        Assert.Equal("immediately", planner.Current()!.Trigger);

        var decision = new ShutdownLedger(path, "next", time) { AutoRestart = true, ExtraNoRerun = "" }
            .Peek(LedgerKinds.ChatId(LedgerKinds.Acp, "busy"))!;
        Assert.True(decision.Continue);
        Assert.False(decision.Ready);
    }
}
