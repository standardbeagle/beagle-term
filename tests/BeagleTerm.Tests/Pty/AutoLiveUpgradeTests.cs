using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// "When you can live upgrade a server without impacting agents or tasks, just do it with a status indicator and no
/// messages." The rule (<see cref="LiveUpgradePolicy"/>, over the daemon's preview) and the one sequence every transport
/// runs (<see cref="AutoLiveUpgrade"/>): no impact → upgraded live, statuses only, no question; any impact → a question
/// naming what is cut off; a live upgrade refused at swap time → the old server kept and a question, never a silent
/// stop-and-restart.
/// </summary>
public sealed class AutoLiveUpgradeTests
{
    // ---- the rule ---------------------------------------------------------------------------------------------------

    [Fact]
    public void NoImpact_OnlyForALiveUpgrade_ThatCutsNothingOff()
    {
        Assert.True(LiveUpgradePolicy.IsNoImpact(live: true, 0, 0, 0, 0, 0));
        Assert.False(LiveUpgradePolicy.IsNoImpact(live: false, 0, 0, 0, 0, 0));        // a restart always cuts the shells' runspaces
        Assert.False(LiveUpgradePolicy.IsNoImpact(live: true, cutTerminals: 1, 0, 0, 0, 0)); // a pipes /claude
        Assert.False(LiveUpgradePolicy.IsNoImpact(live: true, 0, working: 1, 0, 0, 0));
        Assert.False(LiveUpgradePolicy.IsNoImpact(live: true, 0, 0, needsInput: 1, 0, 0));
        Assert.False(LiveUpgradePolicy.IsNoImpact(live: true, 0, 0, 0, commands: 1, 0));
        Assert.False(LiveUpgradePolicy.IsNoImpact(live: true, 0, 0, 0, 0, chats: 1));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("never", true)]
    [InlineData("always", false)]
    [InlineData(" ALWAYS ", false)]
    public void TheEscapeHatch_MakesEveryUpgradeAsk(string? value, bool auto)
        => Assert.Equal(auto, LiveUpgradePolicy.AutoUpgradeEnabledFor(value));

    [Fact]
    public void Impact_ReadsTheDaemonsStamp_AndFallsBackToTheSameRule_ForAnOlderDaemon()
    {
        Assert.True(Impact(new { total = 0, liveUpgrade = true, noImpact = true })!.NoImpact);
        // The daemon's verdict wins over the counts: it alone knows what it can hand over.
        Assert.False(Impact(new { total = 0, liveUpgrade = true, noImpact = false })!.NoImpact);
        // An older daemon: no stamp, the same rule over its counts.
        Assert.True(Impact(new { total = 0, liveUpgrade = true, shells = 3 })!.NoImpact);
        Assert.False(Impact(new { total = 0, liveUpgrade = true, commands = 1 })!.NoImpact);
        Assert.False(Impact(new { total = 0, liveUpgrade = false })!.NoImpact);
        Assert.Null(Impact(new { something = "else" }));
    }

    [Fact]
    public void Phrases_NameExactlyWhatIsCutOff()
    {
        var impact = Impact(new
        {
            total = 3, liveUpgrade = true, working = 1, needsInput = 1, commands = 1, chats = 2,
            cuts = new object[]
            {
                new { kind = "agent", agent = "claude", count = 2, working = 1, needsInput = 1 },
                new { kind = "terminal", count = 1 },
                new { kind = "command", count = 1, working = 1 },
                new { kind = "chat", count = 2 },
            },
        })!;

        Assert.Equal(
            [
                "2 /claude chats would restart with --resume (1 working, 1 waiting for you)",
                "1 terminal would restart",
                "1 running PowerShell command would stop",
                "2 agent chats would restart (the conversation resumes)",
            ],
            impact.Phrases());
        Assert.True(impact.RecommendLater);
    }

    [Fact]
    public void Phrases_OfAnOlderDaemon_StillCountTheTerminals()
    {
        var impact = Impact(new { total = 2, liveUpgrade = true, working = 0 })!;
        Assert.Equal(["2 terminals would restart"], impact.Phrases());
        Assert.False(impact.RecommendLater);
    }

    [Fact]
    public void CutsOf_GroupsTheTerminalsByAgent_AndCountsCommandsAndChats()
    {
        var cuts = ShutdownPlanner.CutsOf(
            [
                new ShutdownTerminal("1", null, "a", ActivityClassifier.Working, Agent: "claude"),
                new ShutdownTerminal("2", null, "b", ActivityClassifier.Idle, Agent: "claude"),
                new ShutdownTerminal("3", null, "c", ActivityClassifier.NeedsInput),
            ], commands: 1, chats: 2);

        Assert.Equal(
            [
                new UpgradeCut("agent", "claude", 2, Working: 1),
                new UpgradeCut("terminal", null, 1, NeedsInput: 1),
                new UpgradeCut("command", null, 1, Working: 1),
                new UpgradeCut("chat", null, 2),
            ],
            cuts);
    }

    // ---- the sequence -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task NoImpact_UpgradesLive_WithAStatus_AndAsksNothing()
    {
        var run = new Run(Preview(new { total = 0, liveUpgrade = true, noImpact = true, shells = 2, moving = 4 }));

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Empty(run.Confirmer.Asked);
        Assert.Equal(1, run.Upgrades);
        Assert.Empty(run.Replaces);
        Assert.Equal([LiveUpgradePhase.Upgrading, LiveUpgradePhase.Upgraded], run.Statuses);
    }

    public static TheoryData<string, object> EachImpactKind => new()
    {
        { "a /claude pipes chat", new { total = 1, liveUpgrade = true, cuts = new[] { new { kind = "agent", agent = "claude", count = 1 } } } },
        { "a terminal that cannot move", new { total = 1, liveUpgrade = true } },
        { "a running command", new { total = 0, liveUpgrade = true, commands = 1 } },
        { "an agent chat", new { total = 0, liveUpgrade = true, chats = 1 } },
        { "something working", new { total = 0, liveUpgrade = true, working = 1 } },
        { "something waiting for the user", new { total = 0, liveUpgrade = true, needsInput = 1 } },
        { "a daemon that cannot upgrade live", new { total = 0, liveUpgrade = false, liveUpgradeUnavailable = "too old" } },
    };

    [Theory]
    [MemberData(nameof(EachImpactKind))]
    public async Task AnyImpact_IsAQuestion_AndLaterKeepsTheServer(string what, object preview)
    {
        var run = new Run(Preview(preview)) { Answer = ServerReplacementAnswer.Declined };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Equal(ServerReplacementQuestion.UpgradeImpact, context.Question);
        Assert.NotEmpty(context.Impact!);
        Assert.Equal(0, run.Upgrades);
        Assert.Empty(run.Replaces);
        Assert.Equal(1, run.Laters);
        Assert.Empty(run.Statuses); // nothing was upgraded, so the badge says nothing
        _ = what;
    }

    [Fact]
    public async Task UpgradeNow_AfterAQuestionAboutALiveUpgrade_IsTheWarnedReplace_LiveOnly()
    {
        var run = new Run(Preview(new { total = 1, liveUpgrade = true, working = 1,
            cuts = new[] { new { kind = "agent", agent = "claude", count = 1, working = 1 } } }))
        { Answer = ServerReplacementAnswer.Approved };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Equal(["1 /claude chat would restart with --resume (1 working)"], context.Impact);
        Assert.True(context.RecommendLater);
        Assert.Equal([(ServerReplaceMode.Warned, true)], run.Replaces);
    }

    [Fact]
    public async Task AQuestionAboutARestart_IsNotLiveOnly_AndSaysWhy()
    {
        var run = new Run(Preview(new { total = 0, liveUpgrade = false, liveUpgradeUnavailable = "a terminal was started outside the PTY host" }))
        { Answer = ServerReplacementAnswer.Approved };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Contains("a terminal was started outside the PTY host", context.Detail);
        Assert.Equal([(ServerReplaceMode.Warned, false)], run.Replaces);
    }

    [Fact]
    public async Task ARefusedLiveUpgrade_KeepsTheServer_AndAsksAboutARestart_NeverRestartsSilently()
    {
        var run = new Run(live => live
            ? Preview(new { total = 0, liveUpgrade = true, noImpact = true })
            : Preview(new { total = 2, liveUpgrade = false, shells = 1 }))
        {
            Attempt = new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Refused, "the session server could not be upgraded live, so it was kept running"),
            Answer = ServerReplacementAnswer.Declined,
        };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(1, run.Upgrades);
        Assert.Equal([LiveUpgradePhase.Upgrading, LiveUpgradePhase.Failed], run.Statuses);
        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Equal(["2 terminals would restart"], context.Impact);
        Assert.Contains("kept running", context.Detail);
        Assert.Empty(run.Replaces);
        Assert.Equal(1, run.Laters);
    }

    [Fact]
    public async Task AFailedLiveUpgrade_EndsTheStatus_AndAsksNothing()
    {
        var run = new Run(Preview(new { total = 0, liveUpgrade = true, noImpact = true }))
        { Attempt = new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Failed, "staging failed") };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal([LiveUpgradePhase.Upgrading, LiveUpgradePhase.Failed], run.Statuses);
        Assert.Empty(run.Confirmer.Asked);
        Assert.Empty(run.Replaces);
    }

    [Fact]
    public async Task AlwaysAsk_MakesEvenANoImpactUpgradeAQuestion()
    {
        var run = new Run(Preview(new { total = 0, liveUpgrade = true, noImpact = true })) { AlwaysAsk = true, Answer = ServerReplacementAnswer.Approved };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Equal(["Nothing is running there that would stop"], context.Impact);
        Assert.False(context.RecommendLater);
        Assert.Equal(0, run.Upgrades);
        Assert.Equal([(ServerReplaceMode.Warned, true)], run.Replaces);
    }

    [Fact]
    public async Task APreviewThatCannotBeRead_IsAQuestion_ThatRecommendsLater()
    {
        var run = new Run(_ => throw new InvalidOperationException("bridge gone")) { Answer = ServerReplacementAnswer.Unanswered };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.True(context.RecommendLater);
        Assert.Equal(0, run.Upgrades);
        Assert.Equal(1, run.Laters);
    }

    // ---- chats are sorted, not counted -------------------------------------------------------------------------------

    [Theory]
    [InlineData(true, true, true, ChatUpgradeClass.Moves)]      // a /claude in the PTY host: moves even mid-turn
    [InlineData(true, false, false, ChatUpgradeClass.Moves)]
    [InlineData(false, true, true, ChatUpgradeClass.Defers)]    // mid-turn and does not move: wait for the turn
    [InlineData(false, true, false, ChatUpgradeClass.Defers)]
    [InlineData(false, false, true, ChatUpgradeClass.Resumes)]  // idle with a resume identity: silent, back ready
    [InlineData(false, false, false, ChatUpgradeClass.Asks)]    // idle, would start over: a question
    public void EachChat_HasOneClass_TheFirstThatApplies(bool moves, bool busy, bool resumable, ChatUpgradeClass expected)
        => Assert.Equal(expected, LiveUpgradePolicy.ClassifyChat(moves, busy, resumable));

    [Fact]
    public void AChatThatResumes_IsNoImpact_OneThatDefersOrAsks_Is()
    {
        Assert.True(LiveUpgradePolicy.IsNoImpact(true, 0, 0, 0, 0, new ChatClassCounts(Defers: 0, Resumes: 3, Asks: 0)));
        Assert.False(LiveUpgradePolicy.IsNoImpact(true, 0, 0, 0, 0, new ChatClassCounts(1, 0, 0)));
        Assert.False(LiveUpgradePolicy.IsNoImpact(true, 0, 0, 0, 0, new ChatClassCounts(0, 0, 1)));
    }

    [Fact]
    public void AnUpgradeDefers_OnlyWhenWorkingChatsAreAllThatStandsInTheWay()
    {
        Assert.True(LiveUpgradePolicy.Defers(live: true, 0, 0, new ChatClassCounts(Defers: 2, Resumes: 1, Asks: 0)));
        Assert.False(LiveUpgradePolicy.Defers(live: true, 0, 0, new ChatClassCounts(0, 2, 0)));           // nothing to wait for
        Assert.False(LiveUpgradePolicy.Defers(live: true, 0, 0, new ChatClassCounts(1, 0, Asks: 1)));     // one would start over: ask
        Assert.False(LiveUpgradePolicy.Defers(live: true, cutTerminals: 1, 0, new ChatClassCounts(1, 0, 0)));
        Assert.False(LiveUpgradePolicy.Defers(live: true, 0, commands: 1, new ChatClassCounts(1, 0, 0)));
        Assert.False(LiveUpgradePolicy.Defers(live: false, 0, 0, new ChatClassCounts(1, 0, 0)));
    }

    [Fact]
    public void ClassesOf_SortsTheCutChats()
    {
        var classes = ShutdownPlanner.ClassesOf(
        [
            (ActivityClassifier.Working, true), (ActivityClassifier.NeedsInput, false), (ActivityClassifier.Idle, true),
            (ActivityClassifier.Idle, false), (ActivityClassifier.Unknown, true),
        ]);
        Assert.Equal(new ChatClassCounts(Defers: 2, Resumes: 2, Asks: 1), classes);
    }

    [Fact]
    public void Impact_ReadsTheSortedChats_AndPhrasesOnlyTheOnesThatAreNews()
    {
        var impact = Impact(new
        {
            total = 0, liveUpgrade = true, chats = 4, defer = false,
            chatClasses = new { defers = 1, resumes = 2, asks = 1 },
            cuts = new object[] { new { kind = "chat", count = 4 } },
        })!;
        Assert.Equal(new ChatClassCounts(1, 2, 1), impact.ChatClasses);
        Assert.False(impact.Defer);
        Assert.Equal(
            [
                "1 working agent chat would be cut off (the conversation resumes and continues)",
                "1 agent chat would restart with a fresh conversation (its transcript is kept)",
            ],
            impact.Phrases());
        Assert.True(Impact(new { total = 0, liveUpgrade = true, defer = true, chatClasses = new { defers = 1 } })!.Defer);
        // An older daemon never says defer, so nothing waits on it.
        Assert.False(Impact(new { total = 0, liveUpgrade = true, chats = 1 })!.Defer);
    }

    [Fact]
    public async Task WorkingChats_DeferTheUpgrade_WithOnlyAStatus_ThenItRunsLive()
    {
        var run = new Run(Defer(1), Preview(new { total = 0, liveUpgrade = true, noImpact = true }))
        { WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Replace };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Empty(run.Confirmer.Asked);
        Assert.Equal([LiveUpgradeAutoAskAfter], run.Waits);
        Assert.Equal([LiveUpgradePhase.Pending, LiveUpgradePhase.Upgrading, LiveUpgradePhase.Upgraded], run.Statuses);
        Assert.Equal("waiting for 1 chat", run.Details[0]);
        Assert.Equal(1, run.Upgrades);
        Assert.Equal(0, run.Cancels);
    }

    [Fact]
    public async Task UpgradeNow_OverAChatStillWorking_IsTheUsersChoice_AndRunsLive()
    {
        // The daemon's plan proceeded on the user's word while the chat still works: the second preview still defers.
        var run = new Run(Defer(2), Defer(2)) { WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Replace };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Empty(run.Confirmer.Asked);
        Assert.Equal(1, run.Upgrades);
    }

    [Fact]
    public async Task WhatStartedDuringTheWait_IsCheckedAgain_AndAChatThatWouldStartOver_IsAQuestion()
    {
        var run = new Run(Defer(1), Preview(new { total = 0, liveUpgrade = true, noImpact = false, chats = 1,
            chatClasses = new { defers = 0, resumes = 0, asks = 1 } }))
        { WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Replace, Answer = ServerReplacementAnswer.Declined };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(0, run.Upgrades);
        Assert.Equal(1, run.Cancels);
        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Equal(["1 agent chat would restart with a fresh conversation (its transcript is kept)"], context.Impact);
        Assert.Equal(1, run.Laters);
    }

    [Fact]
    public async Task AWaitTheDaemonCallsOverdue_IsTakenBack_AndAsked()
    {
        var run = new Run(Defer(1), Defer(1))
        { WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Overdue, Answer = ServerReplacementAnswer.Approved };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(1, run.Cancels);
        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Contains("30 minutes", context.Detail);
        Assert.Contains("would have to ask again", context.Detail);
        Assert.Equal([(ServerReplaceMode.Warned, true)], run.Replaces);
        Assert.Equal(0, run.Upgrades);
    }

    [Fact]
    public async Task AWaitCancelledFromTheWindow_EndsTheStatus_AndAsksNothing()
    {
        var run = new Run(Defer(1)) { WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Abandoned };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Empty(run.Confirmer.Asked);
        Assert.Equal([LiveUpgradePhase.Pending, LiveUpgradePhase.Failed], run.Statuses);
        Assert.Equal(0, run.Upgrades);
    }

    [Fact]
    public async Task ATransportThatCannotWait_AsksAsBefore()
    {
        var run = new Run(Defer(1)) { CanWait = false, Answer = ServerReplacementAnswer.Declined };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        var (_, context) = Assert.Single(run.Confirmer.Asked);
        Assert.Equal(["1 working agent chat would be cut off (the conversation resumes and continues)"], context.Impact);
        Assert.Empty(run.Waits);
    }

    [Fact]
    public async Task AlwaysAsk_AsksInsteadOfWaiting()
    {
        var run = new Run(Defer(1)) { AlwaysAsk = true };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Single(run.Confirmer.Asked);
        Assert.Empty(run.Waits);
    }

    // ---- something that could not be saved ----------------------------------------------------------------------------

    private static JsonElement Free() => Preview(new { total = 0, liveUpgrade = true, noImpact = true });
    private static JsonElement NotSaved(string why = "the disk is full") => Preview(new { total = 0, liveUpgrade = true, noImpact = true, notSaved = why });

    /// <summary>A disk that is full for a day: said all along, never a question, and the upgrade runs by itself once it can.</summary>
    [Fact]
    public async Task WhatIsNotSaved_IsSaidUntilItIs_ThenTheUpgradeRuns()
    {
        const int looks = 24 * 60;
        var run = new Run([.. Enumerable.Repeat(NotSaved(), looks + 1), Free()]);

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(looks, run.Statuses.Count(s => s == LiveUpgradePhase.WaitingForSave));
        Assert.All(run.Details.Take(looks), d => Assert.Equal("the disk is full", d));
        Assert.All(run.Delays, d => Assert.Equal(AutoLiveUpgrade.SavePoll, d));
        Assert.Equal([LiveUpgradePhase.Upgrading, LiveUpgradePhase.Upgraded], run.Statuses[^2..]);
        Assert.Equal(1, run.Upgrades);
        Assert.Empty(run.Confirmer.Asked);
    }

    /// <summary>Refused at the swap: tried again, not turned into a question about a restart that would lose what is not saved.</summary>
    [Fact]
    public async Task ARefusalOverASave_IsTriedAgain_AndAsksNothing()
    {
        var run = new Run(Free(), NotSaved(), NotSaved(), Free())
        { Attempts = new([new(LiveUpgradeAttemptOutcome.Refused, "refused"), new(LiveUpgradeAttemptOutcome.Upgraded)]) };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal([LiveUpgradePhase.Upgrading, LiveUpgradePhase.WaitingForSave, LiveUpgradePhase.Upgrading, LiveUpgradePhase.Upgraded], run.Statuses);
        Assert.Equal(2, run.Upgrades);
        Assert.Empty(run.Confirmer.Asked);
        Assert.Equal(0, run.Laters);
    }

    /// <summary>The plan that waited for the chats is taken back, or it would hold their queues for as long as the disk is full.</summary>
    [Fact]
    public async Task AfterTheWaitForChats_ASaveThatFails_TakesThePlanBack()
    {
        var run = new Run(Defer(1), NotSaved(), NotSaved(), Free()) { WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Replace };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(1, run.Cancels);
        Assert.Equal([LiveUpgradePhase.Pending, LiveUpgradePhase.WaitingForSave, LiveUpgradePhase.Upgrading, LiveUpgradePhase.Upgraded], run.Statuses);
    }

    /// <summary>Disconnected or upgraded by someone else meanwhile: the wait ends, and the next connection's check goes on.</summary>
    [Fact]
    public async Task TheWaitForASave_EndsWithTheConnection()
    {
        var run = new Run(NotSaved()) { StillOlderFor = 3 };

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(3, run.Delays.Count);
        Assert.Equal(LiveUpgradePhase.Failed, run.Statuses[^1]);
        Assert.Equal(0, run.Upgrades);
        Assert.Empty(run.Confirmer.Asked);
    }

    /// <summary>An upgrade the user agreed to, refused: only one over a save goes on by itself.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterTheUsersUpgradeWasRefused_ItIsTriedAgain_OnlyWhenASaveWasWhy(bool overASave)
    {
        var run = overASave ? new Run(NotSaved(), NotSaved(), NotSaved(), Free()) : new Run(Free());

        await AutoLiveUpgrade.RetryAfterRefusalAsync(run.Steps(), CancellationToken.None);

        Assert.Equal(overASave ? 1 : 0, run.Upgrades);
        Assert.Equal(overASave ? 0 : 1, run.Laters); // else offered, as any older server
        Assert.Equal(1, run.Cancels);
        Assert.Empty(run.Confirmer.Asked);
    }

    /// <summary>A plan this window made before a restart is ended before the question, or it would hold the queues after a "Later".</summary>
    [Fact]
    public async Task AQuestion_FirstTakesBackAPlanLeftFromBefore()
    {
        var run = new Run(Preview(new { total = 1, liveUpgrade = true, noImpact = false, chats = 1, chatClasses = new { defers = 0, resumes = 0, asks = 1 } }));

        await AutoLiveUpgrade.RunAsync(run.Steps(), CancellationToken.None);

        Assert.Single(run.Confirmer.Asked);
        Assert.Equal(1, run.Cancels);
        Assert.Equal(1, run.Laters);
    }

    private static readonly TimeSpan LiveUpgradeAutoAskAfter = LiveUpgradePolicy.DeferAskAfter;

    private static JsonElement Defer(int chats) => Preview(new
    {
        total = 0, liveUpgrade = true, noImpact = false, defer = true, chats,
        chatClasses = new { defers = chats, resumes = 0, asks = 0 },
        cuts = new object[] { new { kind = "chat", count = chats } },
    });

    // ---- fixtures ---------------------------------------------------------------------------------------------------

    private static JsonElement Preview(object o) => JsonSerializer.SerializeToElement(o);

    private static UpgradeImpact? Impact(object o) => UpgradeImpact.FromPreview(Preview(o));

    private sealed class Confirmer : IServerReplacementConfirmer
    {
        public readonly List<(string Key, ServerReplacementContext Context)> Asked = [];
        public ServerReplacementAnswer Answer = ServerReplacementAnswer.Declined;
        public bool AutoUpgradesLive => true;

        public Task<bool> ConfirmReplaceAsync(string connectionKey, ServerReplacementContext context, CancellationToken ct)
            => throw new InvalidOperationException("the upgrade asks with AskReplaceAsync");

        public Task<ServerReplacementAnswer> AskReplaceAsync(string connectionKey, ServerReplacementContext context, CancellationToken ct)
        {
            Asked.Add((connectionKey, context));
            return Task.FromResult(Answer);
        }
    }

    private sealed class Run(Func<bool, JsonElement?> preview)
    {
        public Run(JsonElement preview) : this(_ => preview) { }

        /// <summary>Each read of the preview answers the next of these; the last repeats.</summary>
        public Run(params JsonElement[] previews) : this(Sequence(previews)) { }

        private static Func<bool, JsonElement?> Sequence(JsonElement[] previews)
        {
            var i = 0;
            return _ => previews[Math.Min(i++, previews.Length - 1)];
        }

        public ShutdownNegotiation.IdleWaitOutcome WaitOutcome = ShutdownNegotiation.IdleWaitOutcome.Replace;
        public bool CanWait = true;
        public readonly List<TimeSpan> Waits = [];
        public readonly List<string?> Details = [];
        public int Cancels;

        public readonly Confirmer Confirmer = new();
        public ServerReplacementAnswer Answer { set => Confirmer.Answer = value; }
        public LiveUpgradeAttempt Attempt = new(LiveUpgradeAttemptOutcome.Upgraded);
        /// <summary>How each attempt ends, in turn, before <see cref="Attempt"/>.</summary>
        public Queue<LiveUpgradeAttempt> Attempts = new();
        public int StillOlderFor = int.MaxValue;
        public readonly List<TimeSpan> Delays = [];
        public bool AlwaysAsk;
        public int Upgrades;
        public int Laters;
        public readonly List<(ServerReplaceMode Mode, bool LiveOnly)> Replaces = [];
        public readonly List<LiveUpgradePhase> Statuses = [];

        public AutoLiveUpgradeSteps Steps() => new(
            "user@devbox:22", "devbox", "1.0.0", "1.1.0",
            Preview: (live, _) => Task.FromResult(preview(live)),
            UpgradeLiveOnly: _ => { Upgrades++; return Task.FromResult(Attempts.TryDequeue(out var next) ? next : Attempt); },
            Replace: (mode, liveOnly) => { Replaces.Add((mode, liveOnly)); return true; },
            Later: () => Laters++,
            Confirmer: Confirmer,
            Status: (phase, detail) => { Statuses.Add(phase); Details.Add(detail); },
            Log: _ => { },
            AlwaysAsk: AlwaysAsk)
        {
            WaitForChats = CanWait ? (after, _) => { Waits.Add(after); return Task.FromResult(WaitOutcome); } : null,
            CancelPlan = _ => { Cancels++; return Task.CompletedTask; },
            StillOlder = () => Delays.Count < StillOlderFor,
            Delay = (time, _) => { Delays.Add(time); return Task.CompletedTask; },
        };
    }
}
