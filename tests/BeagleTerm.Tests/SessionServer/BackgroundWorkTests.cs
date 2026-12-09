using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityClassification;

/// <summary>
/// A turn that ended with work still running behind it — background agents, shells, monitors — is
/// <c>working</c> <c>InBackground</c>, never "finished": each of them wakes the agent with a new turn when it
/// ends. The agent's own hook report (Claude Code's Stop <c>background_tasks</c>) is the authoritative
/// account; its footer is the fallback, and its wording has changed under us once already.
/// </summary>
public class BackgroundWorkTests
{
    /// <summary>
    /// Claude Code 2.1.335's chrome between turns with background work, captured from a live session on
    /// 2026-12-03 (the spinner line and the "esc to interrupt" marker removed; the right-aligned columns
    /// kept at their real width). Its footer says "9 background tasks · /tasks to see subagents", which
    /// matched none of the older "← 2 agents" / "7 shells" patterns, so this read as finished.
    /// </summary>
    private const string Claude2135IdleWithTasks = """
        ● Docker cleanup already runs by disk tier, and volumes stay untouched on purpose.

        ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
        ❯
        ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
          ⏵⏵ bypass permissions on · 9 background tasks · /tasks to see subagents · ↓ to manage

          ● main
          ◯ general-purpose       waiting on 2 shells · Fleet over-use checker in daemon · since 8:22 AM
          ◯ general-purpose       waiting on 1 shell, 1 monitor · Mini fleet panel: per-system sparklines · since 9:01 AM
          ◯ general-purpose       Reading Admission.cs in outside-load worktree                                    32m 19s · ↓ 291.6k tokens
          ◯ general-purpose       Surveying fleet runner Linux surfaces                                              1m 5s · ↓ 141.0k tokens
          ◯ general-purpose (+1)  Inspecting background-agents commit 86897f76                                       51s · ↓ 133.9k tokens
        """;

    private static ActivityClassifier.Verdict Screen(string screen, TimeSpan quiet, ActivityClassifier.BackgroundWork? reported = null,
        bool hasReport = false) =>
        ActivityClassifier.HoldForBackground(
            ActivityClassifier.Decide(ActivityClassifier.MatchPrompt("claude", screen.Replace("\r\n", "\n")), quiet),
            hasReport ? reported ?? new ActivityClassifier.BackgroundWork(0, 0, 0) : null);

    [Fact]
    public void TheCurrentFooter_NBackgroundTasks_HoldsTheTurnWorking()
    {
        var verdict = Screen(Claude2135IdleWithTasks, TimeSpan.FromMinutes(5));

        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.False(verdict.Busy);
        // Four agents still at work (three rows, one folding a second). The two "waiting on …" rows are subagents that
        // finished and only wait on shells they left: theirs is Left, and of the nine tasks one is unaccounted for.
        Assert.Equal(4, verdict.Background!.Agents);
        Assert.Equal(1, verdict.Background.Other);
        Assert.Equal(0, verdict.Background.Shells);
        Assert.Equal(new ActivityClassifier.BackgroundWork(2, 3, 1) { Subagents = verdict.Background.Left!.Subagents },
            verdict.Background.Left);
        Assert.Equal("waiting on 4 subagents, 1 other task", verdict.Evidence);
    }

    [Fact]
    public void APanelRow_WithAFoldedCount_AndATimingColumn_SaysOnlyWhatTheAgentDoes()
    {
        var background = Screen(Claude2135IdleWithTasks, TimeSpan.FromMinutes(5)).Background!;
        var live = background.Subagents;
        var parked = background.Left!.Subagents;

        Assert.Equal(3, live.Count);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Reading Admission.cs in outside-load worktree", null), live[0]);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Inspecting background-agents commit 86897f76", null), live[2]);
        Assert.Equal(2, parked.Count);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Fleet over-use checker in daemon", "2 shells"), parked[0]);
    }

    /// <summary>
    /// The 2026-12-09 report, as the panel drew it: five subagents that had delivered their reports (their PRs merged),
    /// each still listed "waiting on N shells" for the CI watcher it left, and a footer counting those shells. Nothing
    /// the main agent waits on is running: the turn is done, and the shells are named as left behind.
    /// </summary>
    private const string FiveParkedSubagents = """
        ● All five PRs are merged; nothing is left to do.

        ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
        ❯
        ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
          ⏵⏵ bypass permissions on · 9 shells · ↓ to manage

          ● main
          ◯ general-purpose       waiting on 2 shells · Rework #134: questions still raise attention · since Tuesday 8:10 AM
          ◯ general-purpose       waiting on 2 shells · Project backlog with pause + fleet gating · since Tuesday 8:10 AM
          ◯ general-purpose       waiting on 2 shells · Over-use: agent-first escalation · since Tuesday 8:10 AM
          ◯ general-purpose       waiting on 2 shells · beaglectl backlog CLI + MCP + skill · since Tuesday 8:10 AM
          ◯ general-purpose       waiting on 1 shell · Finish orphaned-manager fixes · since Tuesday 8:10 AM
        """;

    [Fact]
    public void ParkedSubagents_OnTheScreen_AreFinishedWork_NotWorkInProgress()
    {
        var verdict = Screen(FiveParkedSubagents, TimeSpan.FromMinutes(30));

        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.False(verdict.InBackground);
        Assert.Null(verdict.Background);
        Assert.Equal(new ActivityClassifier.BackgroundWork(5, 9, 0) { Subagents = verdict.Leftover!.Subagents }, verdict.Leftover);
        // The finished turn keeps the agent's last words for its "finished" row.
        Assert.Equal("All five PRs are merged; nothing is left to do.", verdict.Evidence);
    }

    [Fact]
    public void ParkedSubagents_DoNotHide_AShellTheMainAgentStarted()
    {
        // Ten shells, nine of them the parked agents': one is the main agent's own, and it holds the turn.
        var verdict = Screen(FiveParkedSubagents.Replace("· 9 shells ·", "· 10 shells ·"), TimeSpan.FromMinutes(30));

        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal(1, verdict.Background!.Shells);
        Assert.Equal("waiting on 1 shell", verdict.Evidence);
    }

    // ---- the hook's own account: who launched each shell ------------------------------------------

    private static ActivityClassifier.Verdict FromHook(ActivityClassifier.ReportedTask[] tasks) =>
        ActivityClassifier.HoldForBackground(new ActivityClassifier.Verdict(ActivityClassifier.Idle, "Done.", Marked: true),
            ActivityClassifier.FromReportedTasks(tasks) ?? new ActivityClassifier.BackgroundWork(0, 0, 0));

    [Fact]
    public void ABuildTheMainAgentStarted_StillHoldsItsTurn()
    {
        // The protection this rule must never lose: a main agent waiting on its own build is not finished.
        var verdict = FromHook([new("shell", "running", "dotnet build", null, Id: "b1", LaunchedBy: ActivityClassifier.LaunchedByMain)]);

        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
        Assert.Equal("waiting on 1 shell", verdict.Evidence);
        Assert.Null(verdict.Leftover);
    }

    [Fact]
    public void AShellNobodyCouldAttribute_IsTheMainAgentsOwn()
    {
        // No transcript, an older relay, an id found nowhere: the safe side is to hold.
        var verdict = FromHook([new("shell", "running", "npm run dev", null, Id: "b2")]);

        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.InBackground);
    }

    [Fact]
    public void ShellsAFinishedSubagentLeft_DoNotHoldTheTurn()
    {
        // Claude Code 2.1.340's main Stop after its subagent reported: the agent is gone from the list, its shell is
        // not, and the relay found the shell's launch line in that agent's transcript.
        var verdict = FromHook([
            new("shell", "running", "Watch CI for #158", null, Id: "bvm18kyu9", LaunchedBy: "ae39b8105cfc135b7"),
            new("shell", "running", "Watch CI for #159", null, Id: "bq2", LaunchedBy: "a2")]);

        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.False(verdict.InBackground);
        Assert.Equal(new ActivityClassifier.BackgroundWork(0, 2, 0), verdict.Leftover);
        Assert.Equal("Done.", verdict.Evidence);
    }

    [Fact]
    public void AShellOfASubagentStillRunning_IsLiveWork()
    {
        var verdict = FromHook([
            new("subagent", "running", "Fix the flake", "general-purpose", Id: "a1"),
            new("shell", "running", "dotnet test", null, Id: "b1", LaunchedBy: "a1")]);

        Assert.True(verdict.InBackground);
        Assert.Equal(1, verdict.Background!.Agents);
        Assert.Equal(1, verdict.Background.Shells);
        Assert.Null(verdict.Leftover);
    }

    [Fact]
    public void AMixOfOwnAndLeftShells_HoldsForTheOwnOnly_AndNamesTheRest()
    {
        var verdict = FromHook([
            new("shell", "running", "build", null, Id: "b1", LaunchedBy: ActivityClassifier.LaunchedByMain),
            new("shell", "running", "ci watch", null, Id: "b2", LaunchedBy: "a-gone")]);

        Assert.True(verdict.InBackground);
        Assert.Equal("waiting on 1 shell", verdict.Evidence);
        Assert.Equal(new ActivityClassifier.BackgroundWork(0, 1, 0), verdict.Leftover);
    }

    [Fact]
    public void ASubagentStop_DoesNotCountTheStoppingAgent_AndItsShellsAreLeft()
    {
        // Claude Code lists the agent whose SubagentStop this is as still running in it (captured 2026-12-09).
        var work = ActivityClassifier.FromReportedTasks(
        [
            new("subagent", "running", "Background sleep task report", "general-purpose", Id: "ae39b8105cfc135b7"),
            new("shell", "running", "sleep 200", null, Id: "bvm18kyu9", LaunchedBy: "ae39b8105cfc135b7"),
        ], stoppingAgent: "ae39b8105cfc135b7");

        Assert.NotNull(work);
        Assert.False(work!.Any);
        Assert.Equal(new ActivityClassifier.BackgroundWork(0, 1, 0), work.Left);
    }

    [Fact]
    public void OnlyTheLiveShells_OutputFiles_AreKeptForTheStaleRule()
    {
        var work = ActivityClassifier.FromReportedTasks(
        [
            new("shell", "running", "build", null, Id: "b1", LaunchedBy: ActivityClassifier.LaunchedByMain, OutputFile: "/tmp/t/tasks/b1.output"),
            new("shell", "running", "watch", null, Id: "b2", LaunchedBy: "gone", OutputFile: "/tmp/t/tasks/b2.output"),
        ]);

        Assert.Equal(new[] { "/tmp/t/tasks/b1.output" }, work!.OutputFiles);
    }

    // ---- stale background work ---------------------------------------------------------------------

    [Fact]
    public void BackgroundWork_IsStale_OnlyAfterHalfAnHourWithNoWakeAndNoOutput()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var after = ActivityClassifier.StaleBackgroundAfter;

        // Waiting a short while: not stale, whatever its output.
        Assert.False(ActivityClassifier.IsStaleBackground(now - TimeSpan.FromMinutes(5), null, now));
        // Waiting long, output unknown: the wait alone decides.
        Assert.True(ActivityClassifier.IsStaleBackground(now - after, null, now));
        // Waiting long, but the build wrote a minute ago: a quiet turn over a live build is not stale.
        Assert.False(ActivityClassifier.IsStaleBackground(now - TimeSpan.FromHours(2), now - TimeSpan.FromMinutes(1), now));
        // Waiting long, and nothing written for as long: a watcher left behind.
        Assert.True(ActivityClassifier.IsStaleBackground(now - TimeSpan.FromHours(2), now - TimeSpan.FromMinutes(45), now));
    }

    [Theory]
    [InlineData("{root}claude-1000/x/s1/tasks/b1.output", true)]
    [InlineData("{root}claude-1000/x/s1/tasks/../tasks/b1.output", false)]
    [InlineData("tasks/b1.output", false)]
    [InlineData("{root}etc/passwd", false)]
    [InlineData("{root}x/b1.output", false)]
    [InlineData(null, false)]
    public void OnlyATaskOutputPath_IsLookedAt(string? path, bool looked)
    {
        // Rooted the way this OS roots a path (a Windows daemon's are C:\…).
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Equal(looked, ManagedProcess.IsTaskOutputPath(path?.Replace("{root}", root)));
    }

    [Fact]
    public void ALongAgentPanel_DoesNotPushTheBusyMarkerOutOfView()
    {
        // Twelve agents under the footer: the last 14 rows are all panel. The marker must still be read.
        var rows = string.Join('\n', Enumerable.Range(1, 12).Select(i => $"  ◯ general-purpose  Task {i}"));
        var screen = $"""
            ● Working on it.

            ✢ Puttering… (1m 2s · ↓ 1.8k tokens)

            ────────────────────────────────────────
            ❯
            ────────────────────────────────────────
              ⏵⏵ bypass permissions on · 12 background tasks · esc to interrupt · ↓ to manage

              ● main
            {rows}
            """;

        var verdict = Screen(screen, TimeSpan.FromSeconds(30));
        Assert.Equal(ActivityClassifier.Working, verdict.State);
        Assert.True(verdict.Busy);
        Assert.False(verdict.InBackground);
        Assert.Equal(12, verdict.Background!.Agents);
    }

    [Fact]
    public void TheAgentsOwnReport_OutranksItsFooter()
    {
        // The Stop hook said nothing runs: whatever the footer still draws, the turn is over.
        var verdict = Screen(Claude2135IdleWithTasks, TimeSpan.FromMinutes(5), hasReport: true);
        Assert.Equal(ActivityClassifier.Idle, verdict.State);
        Assert.False(verdict.InBackground);

        // And the hook's account is what the row shows when it says something does.
        var reported = new ActivityClassifier.BackgroundWork(1, 2, 0);
        var held = Screen(Claude2135IdleWithTasks, TimeSpan.FromMinutes(5), reported, hasReport: true);
        Assert.True(held.InBackground);
        Assert.Equal(reported, held.Background);
        Assert.Equal("waiting on 1 subagent, 2 shells", held.Evidence);
    }

    [Fact]
    public void ABusyTurn_IsNotInBackground_ButCarriesTheWork()
    {
        var busy = new ActivityClassifier.Verdict(ActivityClassifier.Working, Busy: true);
        var held = ActivityClassifier.HoldForBackground(busy, new ActivityClassifier.BackgroundWork(2, 0, 0));

        Assert.False(held.InBackground);
        Assert.Equal(2, held.Background!.Agents);
    }

    [Fact]
    public void AQuestion_IsStillAQuestion_WhateverRunsBehindIt()
    {
        var asking = new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Do you want to proceed?");
        var held = ActivityClassifier.HoldForBackground(asking, new ActivityClassifier.BackgroundWork(0, 3, 0));

        Assert.Equal(ActivityClassifier.NeedsInput, held.State);
        Assert.False(held.InBackground);
    }

    [Fact]
    public void WorkThatJustEnded_HoldsTheTurnForTheWake()
    {
        var idle = new ActivityClassifier.Verdict(ActivityClassifier.Idle, "Done.");
        var held = ActivityClassifier.HoldForBackground(idle, reported: null, ending: new ActivityClassifier.BackgroundWork(1, 0, 0));

        Assert.Equal(ActivityClassifier.Working, held.State);
        Assert.True(held.InBackground);
        Assert.Equal(ActivityClassifier.Idle, ActivityClassifier.HoldForBackground(idle, reported: null).State);
    }

    // ---- the hook's task list ---------------------------------------------------------------------

    [Fact]
    public void ReportedTasks_AreCountedByType_AndEndedOnesAreNot()
    {
        var work = ActivityClassifier.FromReportedTasks(
        [
            new("subagent", "running", "Fix the flaky test", "general-purpose"),
            new("subagent", "completed", "Old one", "Explore"),
            new("shell", "running", "npm run dev", null),
            new("shell", "failed", "make", null),
            new("monitor", "running", "tail the log", null),
            new("MCP task", "pending", "index", null),
            new("workflow", null, null, null),
        ]);

        Assert.Equal(new ActivityClassifier.BackgroundWork(1, 1, 1, 2)
        {
            Subagents = [new ActivityClassifier.Subagent("general-purpose", "Fix the flaky test", null)],
        }, work);
    }

    [Fact]
    public void ReportedTasks_AllEnded_IsNothingRunning()
    {
        Assert.Null(ActivityClassifier.FromReportedTasks([new("shell", "completed", "x", null), new("subagent", "killed", null, null)]));
        Assert.Null(ActivityClassifier.FromReportedTasks([]));
    }

    [Fact]
    public void AnUnknownStatus_CountsAsRunning()
    {
        // Wrongly holding shows "working in background" until the next Stop; wrongly releasing is the false
        // "finished" this exists to stop.
        Assert.Equal(1, ActivityClassifier.FromReportedTasks([new("shell", "warming-up", null, null)])!.Shells);
    }

    [Fact]
    public void ThePhrase_NamesEachKind()
    {
        Assert.Equal("1 subagent, 2 shells, 1 monitor, 3 other tasks", new ActivityClassifier.BackgroundWork(1, 2, 1, 3).Phrase());
        Assert.Equal("9 background tasks", new ActivityClassifier.BackgroundWork(0, 0, 0, 9).Phrase());
    }
}
