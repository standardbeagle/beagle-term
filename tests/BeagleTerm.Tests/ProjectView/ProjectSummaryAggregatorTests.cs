using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Checks;
using Xunit;

namespace BeagleTerm.Tests.ProjectView;

/// <summary>
/// Fixture records → project summary (<see cref="ProjectSummaryAggregator"/>): the one place the project view's
/// counts, states, timing, resources, check history, features and turn links are decided.
/// </summary>
public sealed class ProjectSummaryAggregatorTests
{
    private static readonly DateTime T0 = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ProjectRef Web = new("origin:github.com/acme/web", "web", "git");
    private static readonly ProjectRef Api = new("origin:github.com/acme/api", "api", "git");

    private static TerminalFact Term(string id, ProjectRef p, string state, string? agent = null, string root = "/w/web",
        string? branch = "main", double? cpu = null, long? rss = null, int[]? ports = null, ActivityLedger.Totals? time = null,
        DateTime? started = null, bool measured = true) =>
        new(id, id, agent, state, started ?? T0.AddMinutes(-30), p, root, branch, root.Contains("wt"), measured, cpu, rss,
            measured ? 2 : 0, ports ?? [], time);

    private static CheckRun Run(string id, string state, DateTime started, int durationS = 10, string kind = CheckKinds.Test,
        string tool = "vitest", int passed = 0, int failed = 0, params string[] failedTests) => new()
    {
        Id = id, Kind = kind, Tool = tool, StartedAt = started, State = state,
        EndedAt = state == CheckStates.Running ? null : started.AddSeconds(durationS),
        Counts = new CheckCounts(0, 0, passed, failed, 0),
        FailedTests = [.. failedTests.Select(n => new CheckFailedTest(n))],
        RepoRoot = "/w/web",
    };

    private static SummaryFacts Facts(IReadOnlyList<TerminalFact>? terminals = null, IReadOnlyList<OperationFact>? ops = null,
        IReadOnlyList<CheckFact>? checks = null, Func<string, int>? unread = null) =>
        new(T0, terminals ?? [], ops ?? [], checks ?? [], unread ?? (_ => 0));

    /// <summary>What a terminal waits on travels with it, as process.listActivity says it, so no view has to work it out.</summary>
    [Fact]
    public void ATerminalCarriesTheDaemonsWhyLine_AndOneWithNothingToSayCarriesNone()
    {
        var why = new ActivityWhy.Why(ActivityWhy.NeedsYou, "Waiting on you", "Trust this folder?", null, T0.AddMinutes(-2), null);
        var summary = Assert.Single(ProjectSummaryAggregator.Build(Facts(terminals:
        [
            Term("a1", Web, ActivityClassifier.NeedsInput, agent: "claude") with { Why = why },
            Term("sh", Web, ActivityClassifier.Idle),
        ])));

        var wire = JsonSerializer.SerializeToElement(summary.Terminals).EnumerateArray().ToDictionary(t => t.GetProperty("processId").GetString()!);
        Assert.Equal("Trust this folder?", wire["a1"].GetProperty("why").GetProperty("detail").GetString());
        Assert.Equal(JsonSerializer.Serialize(why.Wire(T0)), wire["a1"].GetProperty("why").GetRawText());
        Assert.Equal(JsonValueKind.Null, wire["sh"].GetProperty("why").ValueKind);
    }

    [Fact]
    public void Counts_AgentsByState_Notices_AndOperations()
    {
        var summary = Assert.Single(ProjectSummaryAggregator.Build(Facts(
            terminals:
            [
                Term("a1", Web, ActivityClassifier.Working, agent: "claude"),
                Term("a2", Web, ActivityClassifier.NeedsInput, agent: "codex"),
                Term("a3", Web, ActivityClassifier.Idle, agent: "claude"),
                Term("sh", Web, ActivityClassifier.Idle),
            ],
            ops:
            [
                new OperationFact("op-1", Web, OperationStore.States.Running, null, T0.AddMinutes(-1), null),
                new OperationFact("op-2", Web, OperationStore.States.Exited, 0, T0.AddMinutes(-9), T0.AddMinutes(-8)),
                new OperationFact("op-3", Web, OperationStore.States.Exited, 2, T0.AddMinutes(-7), T0.AddMinutes(-6)),
                new OperationFact("op-4", Web, OperationStore.States.Lost, null, T0.AddMinutes(-7), T0.AddMinutes(-6)),
                new OperationFact("op-5", Web, OperationStore.States.Cancelled, null, T0.AddMinutes(-7), T0.AddMinutes(-6)),
            ],
            unread: k => k == Web.Key ? 3 : 0)));

        var c = summary.Counts;
        Assert.Equal((4, 3, 1, 1, 1, 0), (c.Terminals, c.Agents, c.AgentsWorking, c.AgentsNeedsInput, c.AgentsIdle, c.AgentsUnknown));
        Assert.Equal(3, c.UnreadNotices);
        // op-3 exited 2: it ran and gave its verdict, a finding and not a failure. op-4's record was evicted while it
        // may still run: not known, so not a failure either. Failed counts only the machinery's faults.
        Assert.Equal((1, 1, 0, 1), (c.OperationsRunning, c.OperationsDone, c.OperationsFailed, c.OperationsCancelled));
        Assert.Equal(1, c.OperationsWithFindings);
        // A question anywhere outranks work: the project needs the user.
        Assert.Equal(ActivityClassifier.NeedsInput, summary.State);
        // And its rows lead with what needs the user.
        Assert.Equal("a2", summary.Terminals[0].ProcessId);
    }

    [Fact]
    public void An_operation_the_machinery_failed_counts_as_failed_and_one_that_gave_a_verdict_does_not()
    {
        var summary = Assert.Single(ProjectSummaryAggregator.Build(
            Facts(
                terminals: [Term("sh", Web, ActivityClassifier.Idle)],
                ops:
                [
                    new OperationFact("tests-failed", Web, OperationStore.States.Exited, 1, T0.AddMinutes(-9), T0.AddMinutes(-8), "dotnet test"),
                    new OperationFact("script-says-127", Web, OperationStore.States.Exited, 127, T0.AddMinutes(-9), T0.AddMinutes(-8), "nosuchtool"),
                    new OperationFact("harness", Web, OperationStore.States.Exited, 2, T0.AddMinutes(-9), T0.AddMinutes(-8), "testwalk --tier unit"),
                    new OperationFact("verdict", Web, OperationStore.States.Exited, 1, T0.AddMinutes(-9), T0.AddMinutes(-8), "testwalk --tier unit"),
                ])));

        Assert.Equal(1, summary.Counts.OperationsFailed);
        Assert.Equal(3, summary.Counts.OperationsWithFindings);
    }

    [Fact]
    public void State_IsWorking_WhenOnlyACheckRuns_AndUnknown_WhenNothingIsClassified()
    {
        var running = Assert.Single(ProjectSummaryAggregator.Build(Facts(
            terminals: [Term("sh", Web, ActivityClassifier.Unknown)],
            checks: [new CheckFact(Web, Run("c1", CheckStates.Running, T0.AddMinutes(-1)))])));
        Assert.Equal(ActivityClassifier.Working, running.State);
        Assert.Equal(1, running.Counts.ChecksRunning);

        var quiet = Assert.Single(ProjectSummaryAggregator.Build(Facts(terminals: [Term("sh", Web, ActivityClassifier.Unknown)])));
        Assert.Equal(ActivityClassifier.Unknown, quiet.State);
    }

    [Fact]
    public void Timing_SumsAgentsTimeInEachState_AndSaysSinceWhenOneWaits()
    {
        var waitingSince = T0.AddMinutes(-4);
        var summary = Assert.Single(ProjectSummaryAggregator.Build(Facts(terminals:
        [
            Term("a1", Web, ActivityClassifier.Working, agent: "claude", started: T0.AddHours(-2),
                time: new ActivityLedger.Totals(ActivityClassifier.Working, T0.AddMinutes(-1), 60_000, 10_000, 5_000, 0, T0.AddMinutes(-20), "claude")),
            Term("a2", Web, ActivityClassifier.NeedsInput, agent: "claude",
                time: new ActivityLedger.Totals(ActivityClassifier.NeedsInput, waitingSince, 30_000, 240_000, 0, 0, T0, "claude")),
            // A shell's time is not an agent's: it does not count toward the agent totals.
            Term("sh", Web, ActivityClassifier.Working,
                time: new ActivityLedger.Totals(ActivityClassifier.Working, T0, 999_000, 0, 0, 0, null, null)),
        ])));

        var t = summary.Timing;
        Assert.Equal(90_000, t.WorkingMs);
        Assert.Equal(250_000, t.NeedsInputMs);
        Assert.Equal(5_000, t.IdleMs);
        Assert.Equal(ProjectSummaryAggregator.Ms(T0), t.LastNeedsInputAtMs);
        Assert.Equal(ProjectSummaryAggregator.Ms(waitingSince), t.NeedsInputSinceMs);
        Assert.Equal(ProjectSummaryAggregator.Ms(T0.AddHours(-2)), t.ActiveSinceMs);
    }

    [Fact]
    public void Resources_SumMeasuredTerminals_PortsOnce_AndAreNullWhenNothingWasMeasured()
    {
        var summary = Assert.Single(ProjectSummaryAggregator.Build(Facts(terminals:
        [
            Term("a", Web, ActivityClassifier.Idle, cpu: 12.5, rss: 100, ports: [5173, 3000]),
            Term("b", Web, ActivityClassifier.Idle, cpu: 7.5, rss: 50, ports: [3000]),
        ])));
        Assert.True(summary.Resources.Measured);
        Assert.Equal(20.0, summary.Resources.CpuPercent);
        Assert.Equal(150, summary.Resources.RssBytes);
        Assert.Equal([3000, 5173], summary.Resources.Ports);

        var unmeasured = Assert.Single(ProjectSummaryAggregator.Build(Facts(terminals: [Term("a", Web, ActivityClassifier.Idle, measured: false)])));
        Assert.False(unmeasured.Resources.Measured);
        Assert.Null(unmeasured.Resources.CpuPercent);
        Assert.Null(unmeasured.Resources.RssBytes);
    }

    [Fact]
    public void Features_AreTheWorkingTreesWithTerminals_AgentsCounted_CommitWhenAsked()
    {
        var facts = Facts(terminals:
        [
            Term("a1", Web, ActivityClassifier.Working, agent: "claude", root: "/w/web-wt-login", branch: "feat/login"),
            Term("a2", Web, ActivityClassifier.Idle, agent: "claude", root: "/w/web-wt-login", branch: "feat/login"),
            Term("sh", Web, ActivityClassifier.Idle, root: "/w/web", branch: "main"),
        ]) with { CommitOf = root => root == "/w/web-wt-login" ? new ProjectCommit("abc1234", "fix login", 1) : null };

        var features = Assert.Single(ProjectSummaryAggregator.Build(facts)).Features;
        Assert.Equal(2, features.Count);
        Assert.Equal(("feat/login", 2, 2, true), (features[0].Branch, features[0].Agents, features[0].Terminals, features[0].IsLinkedWorktree));
        Assert.Equal("fix login", features[0].LastCommit?.Subject);
        Assert.Equal(("main", 0), (features[1].Branch, features[1].Agents));
        Assert.Null(features[1].LastCommit);
    }

    [Fact]
    public void Listing_KeepsProjectsWithTerminals_OrRecentWork_AndDropsStaleOnes()
    {
        var stale = new CheckFact(Api, Run("old", CheckStates.Passed, T0.AddHours(-10)));
        var fresh = new CheckFact(Api, Run("new", CheckStates.Passed, T0.AddHours(-1)));
        Assert.Empty(ProjectSummaryAggregator.Build(Facts(checks: [stale])));
        var api = Assert.Single(ProjectSummaryAggregator.Build(Facts(checks: [stale, fresh])));
        Assert.Equal("api", api.Name);
        Assert.Equal(0, api.Counts.Terminals);

        // A detail ask answers for the named project however quiet it is.
        var detail = ProjectSummaryAggregator.Build(Facts(terminals: [Term("sh", Web, ActivityClassifier.Idle)], checks: [stale])
            with { OnlyKey = Api.Key });
        Assert.Equal(Api.Key, Assert.Single(detail).Key);
    }

    [Fact]
    public void Runs_do_not_list_a_throwaway_copy_but_a_terminal_or_its_key_does()
    {
        var copy = new ProjectRef("repo:/home/dev/work/scratch/web/.shared.git", ".shared.git", "git", ListedByRuns: false);
        var check = new CheckFact(copy, Run("c", CheckStates.Running, T0.AddMinutes(-1)));
        var op = new OperationFact("o", copy, OperationStore.States.Running, null, T0.AddMinutes(-1), null);
        var facts = Facts(ops: [op], checks: [check, new CheckFact(Api, Run("real", CheckStates.Passed, T0.AddHours(-1)))]);

        Assert.Equal([Api.Key], ProjectSummaryAggregator.Build(facts).Select(p => p.Key));
        Assert.Equal(1, Assert.Single(ProjectSummaryAggregator.Build(facts with { OnlyKey = copy.Key })).Counts.ChecksRunning);
        var withTerminal = ProjectSummaryAggregator.Build(facts with { Terminals = [Term("sh", copy, ActivityClassifier.Idle)] });
        Assert.Contains(withTerminal, p => p.Key == copy.Key && p.Counts.ChecksRunning == 1);
    }

    [Fact]
    public void A_run_in_a_real_folder_lists_a_project_that_also_ran_in_a_copy()
    {
        var inCopy = new CheckFact(Web with { ListedByRuns = false }, Run("a", CheckStates.Passed, T0.AddHours(-1)));
        var inPlace = new CheckFact(Web, Run("b", CheckStates.Passed, T0.AddHours(-1)));

        Assert.Single(ProjectSummaryAggregator.Build(Facts(checks: [inCopy, inPlace])));
        Assert.Single(ProjectSummaryAggregator.Build(Facts(checks: [inPlace, inCopy])));
    }

    [Fact]
    public void Checks_RecentNewestFirst_TrendPerCheck_WithDirectionAndMedian()
    {
        var runs = new[]
        {
            Run("t1", CheckStates.Failed, T0.AddMinutes(-50), durationS: 30, failed: 2),
            Run("t2", CheckStates.Failed, T0.AddMinutes(-40), durationS: 20, failed: 1),
            Run("t3", CheckStates.Passed, T0.AddMinutes(-30), durationS: 10, passed: 40),
            Run("t4", CheckStates.Passed, T0.AddMinutes(-20), durationS: 12, passed: 40),
            Run("b1", CheckStates.Passed, T0.AddMinutes(-10), durationS: 60, kind: CheckKinds.Build, tool: "dotnet"),
        };
        var checks = ProjectSummaryAggregator.Checks(runs);

        Assert.Equal(["b1", "t4", "t3", "t2", "t1"], checks.Recent.Select(r => r.Id));
        Assert.Equal(40, checks.Recent[1].Passed);
        var test = Assert.Single(checks.Trends, t => t.Kind == CheckKinds.Test);
        Assert.Equal([CheckStates.Failed, CheckStates.Failed, CheckStates.Passed, CheckStates.Passed], test.Outcomes);
        Assert.Equal([30_000L, 20_000L, 10_000L, 12_000L], test.DurationsMs.Select(d => d!.Value));
        Assert.Equal("improving", test.Direction);
        Assert.Equal(20_000, test.MedianDurationMs);
        Assert.Equal((4, 2, 2), (test.Runs, test.PassedRuns, test.FailedRuns));
        Assert.Equal("unknown", Assert.Single(checks.Trends, t => t.Kind == CheckKinds.Build).Direction);
    }

    [Fact]
    public void Direction_Worsening_Steady()
    {
        Assert.Equal("worsening", ProjectSummaryAggregator.Direction(
            [Run("1", CheckStates.Passed, T0), Run("2", CheckStates.Passed, T0), Run("3", CheckStates.Failed, T0), Run("4", CheckStates.Failed, T0)]));
        Assert.Equal("steady", ProjectSummaryAggregator.Direction(
            [Run("1", CheckStates.Passed, T0), Run("2", CheckStates.Cancelled, T0), Run("3", CheckStates.Passed, T0)]));
    }

    [Fact]
    public void Flaky_IsATestThatFailed_ThenItsCheckPassedLater()
    {
        var runs = new[]
        {
            Run("1", CheckStates.Failed, T0.AddMinutes(-40), failedTests: ["Login.retries", "Cart.total"]),
            Run("2", CheckStates.Passed, T0.AddMinutes(-30)),
            Run("3", CheckStates.Failed, T0.AddMinutes(-20), failedTests: ["Login.retries", "Search.broken"]),
            // Search.broken failed in the last run and nothing passed after it: broken, not flaky (yet).
        };
        var flaky = ProjectSummaryAggregator.Flaky(runs);
        Assert.Equal(["Login.retries", "Cart.total"], flaky.Select(f => f.Name));
        Assert.Equal(2, flaky[0].Failures);
        Assert.Equal(3, flaky[0].Runs);
        Assert.DoesNotContain(flaky, f => f.Name == "Search.broken");
    }

    [Fact]
    public void Turns_LinkTheChecksAndOperationsThatStartedWhileTheyRan_AndWithholdPromptsFromNonWindows()
    {
        var turns = new List<TurnLedger.Turn>
        {
            new("turn-2", "a1", Web.Key, "claude", T0.AddMinutes(-5), "now the tests", null, TurnLedger.Outcomes.Running, [], 0),
            new("turn-1", "a1", Web.Key, "claude", T0.AddMinutes(-20), "fix the login bug", T0.AddMinutes(-10), TurnLedger.Outcomes.Finished,
                ["/w/web/login.ts"], 1),
        };
        var facts = Facts(
            terminals: [Term("a1", Web, ActivityClassifier.Working, agent: "claude")],
            ops: [new OperationFact("op-x", Web, OperationStore.States.Exited, 0, T0.AddMinutes(-15), T0.AddMinutes(-14))],
            checks:
            [
                new CheckFact(Web, Run("before", CheckStates.Passed, T0.AddMinutes(-30))),
                new CheckFact(Web, Run("during1", CheckStates.Failed, T0.AddMinutes(-12))),
                new CheckFact(Web, Run("during2", CheckStates.Running, T0.AddMinutes(-2))),
            ]) with { OnlyKey = Web.Key, TurnsOf = _ => turns };

        var hidden = Assert.Single(ProjectSummaryAggregator.Build(facts)).Turns;
        Assert.All(hidden, t => Assert.Null(t.Prompt));
        Assert.Equal(["during2"], hidden[0].CheckIds);
        Assert.Equal(["during1"], hidden[1].CheckIds);
        Assert.Equal(["op-x"], hidden[1].OperationIds);
        Assert.Empty(hidden[0].OperationIds);
        Assert.True(hidden[0].Live);
        Assert.Equal(["/w/web/login.ts"], hidden[1].Files);

        var shown = Assert.Single(ProjectSummaryAggregator.Build(facts with { ShowPrompts = true })).Turns;
        Assert.Equal("fix the login bug", shown[1].Prompt);

        // A listing carries no turns: they are the detail panel's.
        Assert.Empty(Assert.Single(ProjectSummaryAggregator.Build(facts with { OnlyKey = null, TurnsOf = null })).Turns);
    }

    [Fact]
    public void Projects_NeedingTheUser_ComeFirst()
    {
        var list = ProjectSummaryAggregator.Build(Facts(terminals:
        [
            Term("w", Web, ActivityClassifier.Working, agent: "claude"),
            Term("q", Api, ActivityClassifier.NeedsInput, agent: "claude"),
        ]));
        Assert.Equal(["api", "web"], list.Select(p => p.Name));
    }

    [Fact]
    public void ABrokenSource_DoesNotFailTheSummary()
    {
        var facts = Facts(terminals: [Term("a", Web, ActivityClassifier.Idle)], unread: _ => throw new InvalidOperationException())
            with { OnlyKey = Web.Key, TurnsOf = _ => throw new IOException(), CommitOf = _ => throw new IOException() };
        var s = Assert.Single(ProjectSummaryAggregator.Build(facts));
        Assert.Equal(0, s.Counts.UnreadNotices);
        Assert.Empty(s.Turns);
        Assert.Null(s.Features[0].LastCommit);
    }
}
