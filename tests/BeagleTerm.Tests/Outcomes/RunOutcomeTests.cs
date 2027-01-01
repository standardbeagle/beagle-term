using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Checks;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Outcomes;

/// <summary>
/// The one outcome vocabulary a terminal, an operation, a check and the fleet share: a run that executed and
/// delivered a verdict (failing tests) is <c>failed-verdict</c> and never alerts; only the machinery's faults do.
/// The exit-code table is the fleet's (tman / fleet-run use the same one), so a run reads the same everywhere.
/// </summary>
public class RunOutcomeTests
{
    [Theory]
    [InlineData(0, null, "passed", null, null, false)]
    [InlineData(1, "dotnet test", "failed-verdict", "exit-1", null, false)]
    [InlineData(2, "npx vitest run", "failed-verdict", "exit-2", null, false)]
    [InlineData(75, "sh admit-test.sh", "failed-verdict", "exit-75", null, false)]
    [InlineData(124, "timeout 5 make", "failed-verdict", "exit-124", null, false)]
    [InlineData(126, "./not-executable", "failed-verdict", "exit-126", null, false)]
    [InlineData(127, "nosuchtool", "failed-verdict", "exit-127", null, false)]
    [InlineData(130, "npm test", "cancelled", "interrupted", "owner", false)]
    [InlineData(143, "npm test", "cancelled", "interrupted", "owner", false)]
    [InlineData(RunOutcome.WindowsControlCExit, "dotnet test", "cancelled", "interrupted", "owner", false)]
    [InlineData(137, "dotnet test", "unknown", "killed-sigkill", null, false)]
    [InlineData(134, "dotnet test", "failed-verdict", "crashed", null, false)]
    [InlineData(139, "testwalk", "failed-verdict", "crashed", null, false)]
    [InlineData(129, "npm test", "unknown", "signal-1", null, false)]
    [InlineData(-1073741819, "app.exe", "failed-verdict", "crashed", null, false)]
    [InlineData(-5, "app.exe", "unknown", "exit--5", null, false)]
    [InlineData(1, "testwalk --tier unit", "failed-verdict", "tests-failed", null, false)]
    [InlineData(4, "testwalk", "failed-verdict", "vacuous", null, false)]
    [InlineData(2, "testwalk", "infra-failed", "harness-unreadable", null, true)]
    [InlineData(3, "/usr/local/bin/testwalk --bad", "infra-failed", "usage", null, true)]
    [InlineData(5, "testwalk", "infra-failed", "missing", null, true)]
    [InlineData(6, "testwalk", "infra-failed", "host-busy", null, true)]
    [InlineData(7, @"C:\tools\testwalk.exe", "infra-failed", "report-unreadable", null, true)]
    public void FromExit_follows_the_fleet_table(int exit, string? program, string outcome, string? cause, string? by, bool alerts)
    {
        var o = RunOutcome.FromExit(exit, program);
        Assert.Equal((outcome, cause, by, alerts), (o.Outcome, o.Cause, o.CancelledBy, o.Alerts));
    }

    [Fact]
    public void No_exit_code_is_not_known_and_does_not_alert()
    {
        var o = RunOutcome.FromExit(null);
        Assert.Equal((RunOutcome.Unknown, "exit-unknown", false), (o.Outcome, o.Cause, o.Alerts));
    }

    [Fact]
    public void A_cancel_by_the_system_alerts_and_one_by_the_owner_or_a_relocation_does_not()
    {
        Assert.True(new RunOutcome(RunOutcome.Cancelled, "caller-gone", RunOutcome.BySystem).Alerts);
        Assert.False(new RunOutcome(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner).Alerts);
        Assert.False(new RunOutcome(RunOutcome.Cancelled, "moved", RunOutcome.ByRelocated).Alerts);
    }

    [Theory]
    [InlineData("testwalk", true)]
    [InlineData("  testwalk --tier unit", true)]
    [InlineData("\"/opt/my tools/testwalk\" run", true)]
    [InlineData(@"C:\bin\TestWalk.exe", true)]
    [InlineData("./test", false)]
    [InlineData("testwalker", false)]
    [InlineData("dotnet testwalk", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Testwalk_is_its_program_by_the_first_words_file_name(string? command, bool expected) =>
        Assert.Equal(expected, RunOutcome.IsTestwalk(command));

    [Fact]
    public void The_wire_says_outcome_cause_cancelledBy_and_alerts()
    {
        var json = JsonSerializer.Serialize(new RunOutcome(RunOutcome.InfraFailed, "tool-missing").Wire());
        Assert.Equal("""{"outcome":"infra-failed","cause":"tool-missing","cancelledBy":null,"alerts":true}""", json);
    }

    // ---- checks ----

    [Theory]
    [InlineData(CheckStates.Passed, 0, "dotnet", 0, 0, "passed", false)]
    [InlineData(CheckStates.Failed, 1, "dotnet", 2, 0, "failed-verdict", false)]
    [InlineData(CheckStates.Failed, null, "kw", 0, 3, "failed-verdict", false)]
    [InlineData(CheckStates.Failed, 127, "eslint", 0, 0, "failed-verdict", false)]
    [InlineData(CheckStates.Failed, 2, "testwalk", 0, 0, "infra-failed", true)]
    [InlineData(CheckStates.Failed, 134, "dotnet", 3, 0, "failed-verdict", false)]
    [InlineData(CheckStates.Failed, 134, "dotnet", 0, 0, "failed-verdict", false)]
    [InlineData(CheckStates.Failed, 0, "dotnet", 0, 1, "failed-verdict", false)]
    [InlineData(CheckStates.Cancelled, 130, "vitest", 0, 0, "cancelled", false)]
    [InlineData(CheckStates.Cancelled, 137, "vitest", 0, 0, "unknown", false)]
    [InlineData(CheckStates.Cancelled, null, "vitest", 0, 0, "cancelled", false)]
    public void A_checks_failing_tests_are_a_verdict_and_only_the_machinery_alerts(
        string state, int? exit, string tool, int failedTests, int errors, string outcome, bool alerts)
    {
        var o = CheckOutcomes.For(state, exit, tool, failedTests, errors)!;
        Assert.Equal((outcome, alerts), (o.Outcome, o.Alerts));
    }

    [Fact]
    public void A_check_stopped_on_request_is_cancelled_also_where_it_took_a_kill()
    {
        var o = CheckOutcomes.For(CheckStates.Cancelled, 137, "dotnet", stopped: true)!;
        Assert.Equal((RunOutcome.Cancelled, RunOutcome.ByOwner, false), (o.Outcome, o.CancelledBy, o.Alerts));
    }

    /// <summary>A test tool that broke before its first test must not pass as "tests failed".</summary>
    [Theory]
    [InlineData(1, "vitest", 0, 0, RunOutcome.Unknown, "no-test-seen")]
    [InlineData(1, "vitest", 0, 2, RunOutcome.FailedVerdict, "errors")]
    [InlineData(1, "vitest", 1, 0, RunOutcome.FailedVerdict, "tests-failed")]
    [InlineData(139, "vitest", 0, 0, RunOutcome.FailedVerdict, RunOutcome.Crashed)]
    [InlineData(1, "testwalk", 0, 0, RunOutcome.FailedVerdict, "tests-failed")]
    [InlineData(2, "testwalk", 0, 0, RunOutcome.InfraFailed, "harness-unreadable")]
    public void A_failed_test_run_that_named_no_test_is_not_known(int exit, string tool, int failed, int errors, string outcome, string cause)
    {
        var run = new CheckRun { Id = "c", Kind = CheckKinds.Test, Tool = tool, State = CheckStates.Failed, ExitCode = exit, Counts = new(errors, 0, 0, failed, 0) };
        Assert.Equal((outcome, cause), (run.Outcome!.Outcome, run.Outcome.Cause));
    }

    /// <summary>Real last lines of tools whose tests we do not read: no test seen says nothing there.</summary>
    [Theory]
    [InlineData("npx playwright test", "  3 failed\n    [chromium] › a.spec.ts:3:1 › adds\n  40 passed (12.3s)")]
    [InlineData("npx mocha", "  12 passing (34ms)\n  1 failing\n\n  1) adds:")]
    [InlineData("ctest", "95% tests passed, 1 tests failed out of 20")]
    [InlineData("gradle test", "20 tests completed, 1 failed")]
    [InlineData("mvn test", "[ERROR] Tests run: 20, Failures: 1, Errors: 0, Skipped: 0")]
    [InlineData("make test", "1 of 20 checks failed")]
    public async Task Where_we_cannot_read_the_tests_a_failing_exit_stays_a_verdict(string command, string output)
    {
        var store = new CheckStore();
        var tracker = new CheckTracker(store, _ => "/repo");
        var words = command.Split(' ');
        var live = tracker.Start("p1", null, words[0], words[1..], "/repo")!;
        live.Feed(System.Text.Encoding.UTF8.GetBytes(output + "\n"));
        await tracker.OnExited("p1", 1, null)!.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(RunOutcome.FailedVerdict, store.Get(live.RunId)!.Outcome!.Outcome);
    }

    [Theory]
    [InlineData(CheckSources.Reported, 1)]
    [InlineData(CheckSources.Adapter, 0)]
    [InlineData(CheckSources.Report, 1)]
    public void Who_says_that_it_failed_is_believed(string source, int exit)
    {
        var run = new CheckRun { Id = "c", Kind = CheckKinds.Test, Tool = "vitest", State = CheckStates.Failed, ExitCode = exit, Source = source };
        Assert.Equal(RunOutcome.FailedVerdict, run.Outcome!.Outcome);
        run.Source = CheckSources.Output;
        run.FailedTests = [new CheckFailedTest("adds", null, null)];
        Assert.Equal(RunOutcome.FailedVerdict, run.Outcome!.Outcome);
    }

    /// <summary>tman leaves with these itself where nothing ran or a limit ended it, and the program behind it can too: the number names neither.</summary>
    [Theory]
    [InlineData(75, RunOutcome.Unknown)]
    [InlineData(124, RunOutcome.Unknown)]
    [InlineData(126, RunOutcome.Unknown)]
    [InlineData(127, RunOutcome.Unknown)]
    [InlineData(1, RunOutcome.FailedVerdict)]
    public void Under_tman_its_own_exits_are_no_verdict_of_the_program(int code, string outcome)
    {
        Assert.Equal(outcome, ProcessRpcHandler.ExitOutcome(code, true, false, "/usr/local/bin/tman").Outcome);
        var store = new OperationStore();
        store.Begin("process", "p1", "sm", "npm test");
        store.Complete("p1", code, null, underTman: true);
        Assert.Equal(outcome, store.Get(OperationStore.IdForProcess("p1"))!.Outcome!.Outcome);
        Assert.Equal(RunOutcome.FailedVerdict, ProcessRpcHandler.ExitOutcome(code, true, false, "npm test").Outcome);
    }

    [Fact]
    public void A_running_check_has_no_outcome_and_a_finished_ones_wire_carries_it()
    {
        Assert.Null(CheckOutcomes.For(CheckStates.Running, null, "dotnet"));
        var run = new CheckRun
        {
            Id = "c1", Kind = CheckKinds.Test, Tool = "vitest", State = CheckStates.Failed, ExitCode = 1,
            Counts = new CheckCounts(0, 0, 9, 2, 0),
        };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(run.Wire()));
        var outcome = doc.RootElement.GetProperty("outcome");
        Assert.Equal("failed-verdict", outcome.GetProperty("outcome").GetString());
        Assert.Equal("tests-failed", outcome.GetProperty("cause").GetString());
        Assert.False(outcome.GetProperty("alerts").GetBoolean());
    }

    // ---- commands, terminals, operations, background jobs ----

    [Fact]
    public void A_commands_outcome_abandoned_is_unknown_cancelled_is_the_owners_else_its_exit()
    {
        Assert.Equal(RunOutcome.Unknown, SmRpcHandler.ExecOutcome(-1, "Start-Sleep 99", cancelled: true, abandoned: true).Outcome);
        Assert.Equal((RunOutcome.Cancelled, RunOutcome.ByOwner),
            SmRpcHandler.ExecOutcome(-1, "x", cancelled: true, abandoned: false) is var c ? (c.Outcome, c.CancelledBy) : default);
        Assert.Equal(RunOutcome.FailedVerdict, SmRpcHandler.ExecOutcome(1, "dotnet test", false, false).Outcome);
        Assert.Equal(RunOutcome.Passed, SmRpcHandler.ExecOutcome(0, "ls", false, false).Outcome);
    }

    [Fact]
    public void A_thrown_user_error_is_a_verdict_and_a_broken_link_or_internal_fault_alerts()
    {
        Assert.Equal(RunOutcome.FailedVerdict,
            PsRpcHandler.ExecFaultOutcome(new System.Management.Automation.RuntimeException("boom")).Outcome);
        Assert.True(PsRpcHandler.ExecFaultOutcome(
            new System.Management.Automation.Remoting.PSRemotingTransportException("link")).Alerts);
        Assert.True(PsRpcHandler.ExecFaultOutcome(new RunspaceBusyException()).Alerts);
        Assert.Equal("internal", PsRpcHandler.ExecFaultOutcome(new NullReferenceException()).Cause);
    }

    [Fact]
    public void A_terminals_exit_lost_with_its_host_alerts_an_adopted_one_is_unknown_else_its_code()
    {
        Assert.True(ProcessRpcHandler.ExitOutcome(-1, exitCodeKnown: true, lostWithHost: true, "bash").Alerts);
        var neverRan = ProcessRpcHandler.ExitOutcome(-1, exitCodeKnown: false, lostWithHost: false, "bash", neverRan: true);
        Assert.Equal((RunOutcome.InfraFailed, "never-ran", true), (neverRan.Outcome, neverRan.Cause, neverRan.Alerts));
        Assert.Equal(RunOutcome.Unknown, ProcessRpcHandler.ExitOutcome(-1, exitCodeKnown: false, lostWithHost: false, "bash").Outcome);
        Assert.Equal(RunOutcome.FailedVerdict, ProcessRpcHandler.ExitOutcome(1, true, false, "npm test").Outcome);
        Assert.Equal(RunOutcome.InfraFailed, ProcessRpcHandler.ExitOutcome(2, true, false, "testwalk").Outcome);
    }

    /// <summary>Closing a terminal that ignores the hang-up ends in a hard kill: somebody's wish, not a fault to alarm over.</summary>
    [Theory]
    [InlineData(129, true, RunOutcome.Cancelled, false)]
    [InlineData(137, true, RunOutcome.Cancelled, false)]
    [InlineData(137, false, RunOutcome.Unknown, false)]
    [InlineData(2, true, RunOutcome.FailedVerdict, false)]
    [InlineData(0, true, RunOutcome.Passed, false)]
    public void A_program_ended_on_request_is_cancelled_and_who_killed_another_is_not_known(int code, bool stopped, string outcome, bool alerts)
    {
        var exit = ProcessRpcHandler.ExitOutcome(code, true, false, "npm test", stopped: stopped);
        Assert.Equal((outcome, alerts), (exit.Outcome, exit.Alerts));
        Assert.Equal(exit, OperationStore.OutcomeOf(OperationStore.States.Exited, code, "npm test", stopped: stopped));
    }

    /// <summary>Not "-1", and not only "unknown": why, in words, wherever the run is asked about.</summary>
    [Fact]
    public void A_run_whose_result_an_update_lost_says_why_and_has_no_code()
    {
        var store = new OperationStore();
        store.Begin("process", "p1", "sm", "npm");
        store.Complete("p1", null, null, unknownExit: RunOutcome.UntoldAfterUpdate);
        var op = store.Get(OperationStore.IdForProcess("p1"))!;
        Assert.Null(op.ExitCode);
        Assert.Equal((RunOutcome.Unknown, false), (op.Outcome!.Outcome, op.Outcome.Alerts));
        Assert.Contains("this system can't report it after an update", op.Outcome.Reason);
        Assert.Equal(op.Outcome, ProcessRpcHandler.ExitOutcome(-1, exitCodeKnown: false, lostWithHost: false, "npm", unknownExit: RunOutcome.UntoldAfterUpdate));
        Assert.NotNull(RunOutcome.FromExit(null).Reason);
        Assert.Null(RunOutcome.FromExit(1).Reason);
    }

    [Fact]
    public void An_operations_outcome_follows_its_state_and_exit()
    {
        Assert.Null(OperationStore.OutcomeOf(OperationStore.States.Running, null, "x"));
        Assert.Equal(RunOutcome.Cancelled, OperationStore.OutcomeOf(OperationStore.States.Cancelled, null, "x")!.Outcome);
        Assert.Equal(RunOutcome.Unknown, OperationStore.OutcomeOf(OperationStore.States.Lost, null, "x")!.Outcome);
        Assert.Equal(RunOutcome.FailedVerdict, OperationStore.OutcomeOf(OperationStore.States.Exited, 1, "dotnet test")!.Outcome);
        Assert.True(OperationStore.OutcomeOf(OperationStore.States.Exited, null, "nope", neverRan: true)!.Alerts);
        Assert.False(OperationStore.OutcomeOf(OperationStore.States.Exited, 127, "nope")!.Alerts);
    }
}
