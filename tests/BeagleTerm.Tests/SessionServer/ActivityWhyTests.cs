using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// The one answer to "is it stuck, and on what?" (<see cref="ActivityWhy"/>): one case per line the hover, the Agents
/// list and <c>bctl</c> show, plus the age buckets, the resend rule and the window's wait reports.
/// </summary>
public class ActivityWhyTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
    private static readonly ActivityClassifier.Verdict Working = new(ActivityClassifier.Working);

    private static ActivityWhy.Wait Queued(string where, int position, string? reason = null) =>
        new("fleet run", ActivityWhy.Queued, where, position, reason);

    [Fact]
    public void WorkingWithQueuedRuns_SaysWhereTheyWait_WhyAndPlaceInLine()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0.AddMinutes(-3),
            Waits: [Queued("build-a", 4, "memory full"), Queued("build-a", 6, "memory full")], Now: T0))!;
        Assert.Equal(ActivityWhy.Waiting, why.Level);
        Assert.Null(why.QuietAfterMs); // waiting on a queue is silence by design
        Assert.Equal("Working · waiting on 2 fleet runs queued on build-a (memory full, #4 in line) · last activity 3m ago", why.Text(T0));
    }

    [Fact]
    public void QueuedAndRunning_QueuedFirst()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0,
            Waits: [new("fleet run", ActivityWhy.Running, "build-b"), Queued("build-a", 2)], Now: T0))!;
        Assert.Equal("Working · waiting on 1 fleet run queued on build-a (#2 in line) and 1 fleet run running on build-b · active now", why.Text(T0));
    }

    [Fact]
    public void NeedsInput_SaysWhatItAsks_AndHowLongItHasWaited()
    {
        var verdict = new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "permission prompt", ReportedAt: T0.AddMinutes(-2));
        var why = ActivityWhy.Decide(new(verdict, null, T0.AddMinutes(-2)))!;
        Assert.Equal(ActivityWhy.NeedsYou, why.Level);
        Assert.Equal("Waiting on you 2m · permission prompt", why.Text(T0));
    }

    [Fact]
    public void IdleOrNoStatus_WithAQuestionReadOffItsScreen_SaysSoAsAGuess()
    {
        var idle = ActivityWhy.Decide(new(new ActivityClassifier.Verdict(ActivityClassifier.Idle), null, T0.AddMinutes(-15), Now: T0,
            Agent: true, Asks: "Asks to approve the deploy"))!;
        Assert.Equal(ActivityWhy.Idle, idle.Level);
        Assert.Equal("Idle · may be waiting on you, by its screen: Asks to approve the deploy · last activity 15m ago", idle.Text(T0));
        var unknown = ActivityWhy.Decide(new(null, null, T0.AddMinutes(-15), Now: T0, Agent: true, Asks: "Asks to approve the deploy"))!;
        Assert.Equal("No status · may be waiting on you, by its screen: Asks to approve the deploy · last activity 15m ago", unknown.Text(T0));
        // Any program, not only an agent: the Needs you list shows both.
        var installer = ActivityWhy.Decide(new(ActivityClassifier.Verdict.UnknownVerdict, null, T0.AddMinutes(-15), Now: T0, Asks: "Asks where to install"))!;
        Assert.Equal("No status · may be waiting on you, by its screen: Asks where to install · last activity 15m ago", installer.Text(T0));
        var quiet = ActivityWhy.Decide(new(Working, new ActivityQuiet.Quiet(T0.AddMinutes(-12), ""), T0.AddMinutes(-12), Now: T0,
            Agent: true, Asks: "Asks to approve the deploy"))!;
        Assert.Equal((ActivityWhy.Stuck, "Quiet 12m · may be waiting on you, by its screen: Asks to approve the deploy"), (quiet.Level, quiet.Text(T0)));
        // The program's own word that it works is not second-guessed.
        var working = ActivityWhy.Decide(new(Working, null, T0, Now: T0, Agent: true, Asks: "Asks to approve the deploy"))!;
        Assert.Equal("Working · active now", working.Text(T0));
    }

    [Fact]
    public void NeedsInput_LongQuestion_IsCutToOneBoundedLine()
    {
        var verdict = new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Do you want\nto " + new string('x', 200));
        var why = ActivityWhy.Decide(new(verdict, null, T0))!;
        Assert.DoesNotContain('\n', why.Detail!);
        Assert.True(why.Detail!.Length <= ActivityWhy.MaxEvidenceChars);
    }

    [Fact]
    public void InBackground_WithSubagents_SaysSo()
    {
        var verdict = Working with { InBackground = true, Background = new ActivityClassifier.BackgroundWork(2, 0, 0) };
        var why = ActivityWhy.Decide(new(verdict, null, T0.AddSeconds(-40), Now: T0))!;
        Assert.Equal(ActivityWhy.Working, why.Level);
        Assert.Null(why.QuietAfterMs);
        Assert.Equal("Working · 2 subagents running · last activity 40s ago", why.Text(T0));
    }

    [Fact]
    public void SubagentsReportedByHooks_SaySo()
    {
        // Silent, its subagents are what accounts for it.
        Assert.Equal("Working · 2 subagents running · last activity 1m ago",
            ActivityWhy.Decide(new(Working, null, T0.AddMinutes(-1), SubagentCount: 2, Now: T0))!.Text(T0));
        // Active, a subagent starting or stopping is no news.
        var why = ActivityWhy.Decide(new(Working, null, T0, SubagentCount: 2, Now: T0))!;
        Assert.Equal("Working · active now", why.Text(T0));
        Assert.Null(why.QuietAfterMs);
        // Active: no time is sent, so output flowing never moves the decision.
        Assert.Equal(ActivityWhy.AgeActive, why.AgeStyle);
        Assert.Null(why.AgeFrom);
        Assert.Equal(why, ActivityWhy.Decide(new(Working, null, T0.AddSeconds(5), SubagentCount: 2, Now: T0.AddSeconds(6))));
    }

    [Fact]
    public void Quiet_WithNothingRunning_MayBeStuck_AndIsAlreadyPastTheThreshold()
    {
        var quiet = new ActivityQuiet.Quiet(T0.AddMinutes(-12), "no tool or subagent is running");
        var why = ActivityWhy.Decide(new(Working, quiet, T0.AddMinutes(-12)))!;
        Assert.Equal(ActivityWhy.Stuck, why.Level);
        Assert.Equal(0, why.QuietAfterMs);
        Assert.Equal("Quiet 12m · no tools running, no busy processes, nothing queued, so it may be stuck", why.Text(T0));
    }

    [Fact]
    public void Quiet_ButWaitingOnAQueue_IsWaiting_NotStuck()
    {
        var quiet = new ActivityQuiet.Quiet(T0.AddMinutes(-12), "");
        var why = ActivityWhy.Decide(new(Working, quiet, T0.AddMinutes(-12), Waits: [Queued("build-a", 1)]))!;
        Assert.Equal(ActivityWhy.Waiting, why.Level);
    }

    [Fact]
    public void PlainWorking_WithNothingAccountingForSilence_CarriesTheQuietThreshold()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0.AddSeconds(-30), Now: T0))!;
        Assert.Equal(ActivityWhy.Working, why.Level);
        Assert.Equal((long)ActivityQuiet.After.TotalMilliseconds, why.QuietAfterMs);
    }

    [Fact]
    public void Working_ARunningToolOrABusyChild_ExplainsSilence()
    {
        var tool = ActivityWhy.Decide(new(Working, null, T0.AddMinutes(-1), RunningTool: "Bash", ToolCount: 1, Now: T0))!;
        Assert.Equal("Working · running Bash · last activity 1m ago", tool.Text(T0));
        // While it is active, which tool runs is no news: it would be a frame per tool call.
        Assert.Equal("Working · active now", ActivityWhy.Decide(new(Working, null, T0, RunningTool: "Bash", ToolCount: 1, Now: T0))!.Text(T0));
        Assert.Null(tool.QuietAfterMs);
        var busy = ActivityWhy.Decide(new(Working, null, T0.AddMinutes(-1), ChildBusy: true, Now: T0))!;
        Assert.Contains("a process under it is busy", busy.Text(T0));
        Assert.Null(busy.QuietAfterMs);
    }

    [Fact]
    public void Idle_SaysWhenItLastDidAnything()
    {
        var why = ActivityWhy.Decide(new(new ActivityClassifier.Verdict(ActivityClassifier.Idle, "All done, want me to commit?"), null, T0.AddMinutes(-65), Now: T0))!;
        Assert.Equal(ActivityWhy.Idle, why.Level);
        Assert.Equal("Idle · last activity 1h 5m ago", why.Text(T0)); // its own words are not repeated here
    }

    [Fact]
    public void Suspended_IsNotStuck()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0, Suspended: true))!;
        Assert.Equal("Suspended", why.Headline);
        Assert.Null(why.QuietAfterMs);
    }

    [Fact]
    public void OverUse_IsNamedBesideTheLine()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0,
            Waits: [new("fleet run", ActivityWhy.Running, "build-a", Flag: "using more than it booked")]))!;
        Assert.Contains("a fleet run is using more than it booked", why.Text(T0));
    }

    [Fact]
    public void APlainShell_SaysNothing() => Assert.Null(ActivityWhy.Decide(new(null, null, T0)));

    /// <summary>An agent nothing has reported on: every view used to fill the silence with its own word.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAgentTheDaemonKnowsNothingOf_HasNoStatus(bool unknownVerdict)
    {
        var verdict = unknownVerdict ? new ActivityClassifier.Verdict(ActivityClassifier.Unknown, null) : null;
        var why = ActivityWhy.Decide(new(verdict, null, T0, Agent: true))!;
        Assert.Equal(ActivityWhy.Unknown, why.Level);
        Assert.Equal("No status · last activity 3m ago", why.Text(T0.AddMinutes(3)));
    }

    [Fact]
    public void AnAgentWithNoStatus_StillSaysWhatItWaitsOn()
    {
        var why = ActivityWhy.Decide(new(null, null, T0, Agent: true,
            Waits: [new("fleet run", ActivityWhy.Queued, "build-a")]))!;
        Assert.Equal(ActivityWhy.Waiting, why.Level);
        Assert.Equal("No status", why.Headline);
        Assert.Contains("fleet run", why.Detail);
    }

    [Fact]
    public void LevelsSort_NeedsYouThenStuckThenWaiting()
    {
        Assert.True(ActivityWhy.RankOf(ActivityWhy.NeedsYou) < ActivityWhy.RankOf(ActivityWhy.Stuck));
        Assert.True(ActivityWhy.RankOf(ActivityWhy.Stuck) < ActivityWhy.RankOf(ActivityWhy.Waiting));
        Assert.True(ActivityWhy.RankOf(ActivityWhy.Waiting) < ActivityWhy.RankOf(ActivityWhy.Working));
        Assert.True(ActivityWhy.RankOf(ActivityWhy.Working) < ActivityWhy.RankOf(ActivityWhy.Idle));
    }

    [Theory]
    [InlineData(0, "now")]
    [InlineData(9, "now")]
    [InlineData(10, "10s")]
    [InlineData(49, "40s")]
    [InlineData(60, "1m")]
    [InlineData(3599, "59m")]
    [InlineData(3600, "1h")]
    [InlineData(3600 + 5 * 60 + 59, "1h 5m")]
    [InlineData(3600 + 9 * 60, "1h 5m")]
    [InlineData(2 * 3600 + 30 * 60, "2h 30m")]
    public void AgeBuckets_AreHumanScale(int seconds, string expected) =>
        Assert.Equal(expected, ActivityWhy.AgeText(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void AMovingLastActivity_IsResentOnlyWhenTheShownAgeWouldBeWrong()
    {
        var sent = ActivityWhy.Decide(new(Working, null, T0))!;
        // New output 3 s later: the window still shows "now", correctly.
        Assert.True(ActivityWhy.SameShown(sent, sent with { AgeFrom = T0.AddSeconds(3) }, T0.AddSeconds(4)));
        // 12 s later with continuous output: the window would show "10s" for a terminal active now.
        Assert.False(ActivityWhy.SameShown(sent, sent with { AgeFrom = T0.AddSeconds(12) }, T0.AddSeconds(12)));
        // A different decision is always news.
        Assert.False(ActivityWhy.SameShown(sent, sent with { Level = ActivityWhy.Stuck }, T0));
    }

    [Fact]
    public void WaitReports_AreBounded_Parsed_AndLapse()
    {
        var waits = new ProcessWaits();
        using var doc = JsonDocument.Parse("""
            [{"noun":"fleet run","state":"queued","where":"build-a","position":4,"reason":"memory full"},
             {"noun":"fleet run","state":"exploded"},
             {"state":"queued"}]
            """);
        var parsed = doc.RootElement.EnumerateArray().Select(ProcessWaits.Parse).Where(w => w is not null).Select(w => w!).ToList();
        Assert.Single(parsed);
        waits.Report("fleet", "p1", parsed, TimeSpan.FromMinutes(2), T0);
        Assert.Single(waits.Of("p1", T0.AddMinutes(1)));
        Assert.Empty(waits.Of("p1", T0.AddMinutes(3)));

        waits.Report("fleet", "p1", parsed, TimeSpan.FromMinutes(2), T0);
        waits.Report("fleet", "p1", [], TimeSpan.FromMinutes(2), T0);
        Assert.Empty(waits.Of("p1", T0));

        waits.Report("fleet", "p2", parsed, TimeSpan.FromMinutes(2), T0);
        waits.Retain(new HashSet<string> { "p1" });
        Assert.Empty(waits.Of("p2", T0));
    }

    [Fact]
    public void AQueuedRunWithAStartEstimate_SaysWhenTheNextOneStarts()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0,
            Waits: [Queued("build-a", 4, "memory full") with { StartsAt = T0.AddMinutes(15), Basis = "p90 of 32 runs" }]))!;
        Assert.Equal(ActivityWhy.EstimateStarts, why.Eta!.Kind);
        Assert.Equal("Working · waiting on 1 fleet run queued on build-a (memory full, #4 in line) · next run starts in ~15m · active now", why.Text(T0));
        // A spent estimate says nothing.
        Assert.DoesNotContain("starts in", why.Text(T0.AddMinutes(16)));
    }

    [Fact]
    public void RunningRuns_AllWithAnEnd_SayWhenTheyAreDone_AndOneWithoutAnEndSaysNothing()
    {
        var a = new ActivityWhy.Wait("fleet run", ActivityWhy.Running, "build-a", EndsAt: T0.AddMinutes(6));
        var b = new ActivityWhy.Wait("fleet run", ActivityWhy.Running, "build-b", EndsAt: T0.AddMinutes(2));
        Assert.Contains("runs done in ~6m", ActivityWhy.Decide(new(Working, null, T0, Waits: [a, b]))!.Text(T0));
        var unknown = new ActivityWhy.Wait("fleet run", ActivityWhy.Running, "build-c");
        Assert.Null(ActivityWhy.Decide(new(Working, null, T0, Waits: [a, unknown]))!.Eta);
    }

    [Fact]
    public void NoHistory_NoEstimate() =>
        Assert.Null(ActivityWhy.Decide(new(Working, null, T0, Waits: [Queued("build-a", 2)]))!.Eta);

    [Fact]
    public void TheAgentsTaskList_IsProgress_NotATimeGuess()
    {
        var why = ActivityWhy.Decide(new(Working, null, T0, RunningTool: "Edit", ToolCount: 1, Steps: (3, 7)))!;
        Assert.Equal("Working · running Edit · 3 of 7 steps · active now", why.Text(T0));
        Assert.Null(why.Eta);
    }

    [Fact]
    public void AReportedWait_CarriesItsEstimate()
    {
        using var doc = JsonDocument.Parse($$"""{"noun":"fleet run","state":"queued","position":2,"startsAt":{{new DateTimeOffset(T0.AddMinutes(5)).ToUnixTimeMilliseconds()}},"basis":"p90 of 9 runs"}""");
        var w = ProcessWaits.Parse(doc.RootElement)!;
        Assert.Equal(T0.AddMinutes(5), w.StartsAt);
        Assert.Equal("p90 of 9 runs", w.Basis);
    }
}
