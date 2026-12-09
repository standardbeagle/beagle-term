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

        public readonly Confirmer Confirmer = new();
        public ServerReplacementAnswer Answer { set => Confirmer.Answer = value; }
        public LiveUpgradeAttempt Attempt = new(LiveUpgradeAttemptOutcome.Upgraded);
        public bool AlwaysAsk;
        public int Upgrades;
        public int Laters;
        public readonly List<(ServerReplaceMode Mode, bool LiveOnly)> Replaces = [];
        public readonly List<LiveUpgradePhase> Statuses = [];

        public AutoLiveUpgradeSteps Steps() => new(
            "user@devbox:22", "devbox", "1.0.0", "1.1.0",
            Preview: (live, _) => Task.FromResult(preview(live)),
            UpgradeLiveOnly: _ => { Upgrades++; return Task.FromResult(Attempt); },
            Replace: (mode, liveOnly) => { Replaces.Add((mode, liveOnly)); return true; },
            Later: () => Laters++,
            Confirmer: Confirmer,
            Status: (phase, _) => Statuses.Add(phase),
            Log: _ => { },
            AlwaysAsk: AlwaysAsk);
    }
}
