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
        // Six agents (five rows, one folding a second), and the rest of the nine as other tasks.
        Assert.Equal(new ActivityClassifier.BackgroundWork(6, 0, 0, 3) { Subagents = verdict.Background!.Subagents },
            verdict.Background);
        Assert.Equal("waiting on 6 subagents, 3 other tasks", verdict.Evidence);
    }

    [Fact]
    public void APanelRow_WithAFoldedCount_AndATimingColumn_SaysOnlyWhatTheAgentDoes()
    {
        var subs = Screen(Claude2135IdleWithTasks, TimeSpan.FromMinutes(5)).Background!.Subagents;

        Assert.Equal(5, subs.Count);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Fleet over-use checker in daemon", "2 shells"), subs[0]);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Reading Admission.cs in outside-load worktree", null), subs[2]);
        Assert.Equal(new ActivityClassifier.Subagent("general-purpose", "Inspecting background-agents commit 86897f76", null), subs[4]);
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
            // The MCP task runs elsewhere; the shell, the monitor and it are the jobs that are no agent.
            Apart = 1,
            Waits = "“npm run dev” and 2 more jobs",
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
