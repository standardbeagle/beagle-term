using BeagleTerm.SessionServer;
using Xunit;
using P = BeagleTerm.SessionServer.ProgramStatusProtocol;

namespace BeagleTerm.Tests.ProgramStatus;

/// <summary>
/// Stale state cannot persist: the record set's own guards (an agent's records for tasks that ended, the age bound)
/// and the naming rule's refusal of a mailbox notice as a terminal's name. Each was seen on a real terminal list: a
/// Claude terminal "working" for days on ten finished background shells, and one named "[beagleterm] 1 unread message
/// from …" long after the message was read.
/// </summary>
public class StatusHygieneTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlySet<string> Claude = AgentStatusApps.For(ClaudeHookScope.Agent)!;

    private static P.Report R(string body) => (P.Report)P.Parse(body, 256)!;

    private static ProgramStatusSet AgentWithTasks(params string[] ids)
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working:app=claude-code"), T0);
        foreach (var id in ids) set.Apply(R($"state=working:id={id}"), T0);
        return set;
    }

    private static IEnumerable<string?> Ids(ProgramStatusSet set) => set.Snapshot.Select(v => v.Record.Id);

    private static ProgramStatusSet.ReportedTaskState Running(string? id) => new(id, true);
    private static ProgramStatusSet.ReportedTaskState Ended(string id) => new(id, false);

    [Fact]
    public void ClaudeCodesRecords_AreTheClaudeHooksToClose()
    {
        Assert.Contains("claude-code", Claude);
        Assert.Null(AgentStatusApps.For("agy"));
        Assert.Null(AgentStatusApps.For(null));
    }

    [Fact]
    public void ATaskReportedEnded_ClosesItsRecord_ARunningOneStays()
    {
        var set = AgentWithTasks("a1", "b1");
        Assert.True(set.CloseEndedTasks([Running("a1"), Ended("b1")], Claude));
        Assert.Equal([null, "a1"], Ids(set));
    }

    [Fact]
    public void ATaskTheReportNoLongerLists_IsClosed_WhenTheReportSpeaksTheRecordsIds()
    {
        var set = AgentWithTasks("a1", "b-old", "b-older");
        Assert.True(set.CloseEndedTasks([Running("a1")], Claude));
        Assert.Equal([null, "a1"], Ids(set));
    }

    [Fact]
    public void AReportWhoseIdsMatchNoRecord_SaysNothingAboutTheRecords()
    {
        // Another id space (or an agent that opens records for only some tasks): no unlisted record is closed on it.
        var set = AgentWithTasks("b1", "b2");
        Assert.False(set.CloseEndedTasks([Running("x9")], Claude));
        Assert.Equal([null, "b1", "b2"], Ids(set));
    }

    [Fact]
    public void ARunningTaskWithNoId_KeepsUnlistedRecords_ButAnEndedIdStillCloses()
    {
        var set = AgentWithTasks("a1", "b1", "b2");
        Assert.True(set.CloseEndedTasks([Running(null), Running("a1"), Ended("b1")], Claude));
        Assert.Equal([null, "a1", "b2"], Ids(set));
    }

    [Fact]
    public void NothingRunning_ClosesEveryChildRecordTheAgentOpened()
    {
        var set = AgentWithTasks("a1", "b1");
        Assert.True(set.CloseEndedTasks([], Claude));
        Assert.Equal([null], Ids(set)); // the root is the agent itself, which its own reports and the lifecycle govern
    }

    [Fact]
    public void OnlyTheAgentsOwnWorkingAndBlockedRecordsAreTouched()
    {
        var set = AgentWithTasks("a1");
        set.Apply(R("state=working:id=build:app=cargo"), T0);   // a script's, under the same terminal
        set.Apply(R("state=done:id=d1"), T0);                    // a result, not work
        set.Apply(R("state=blocked:id=q1:kind=question"), T0);   // a question the agent put up as its turn ended
        Assert.True(set.CloseEndedTasks([], Claude));
        Assert.Equal([null, "build", "d1", "q1"], Ids(set));
        // A blocked record goes when its task is named ended.
        Assert.True(set.CloseEndedTasks([Ended("q1")], Claude));
        Assert.Equal([null, "build", "d1"], Ids(set));
    }

    [Fact]
    public void TheAgeBound_ExpiresWorking_KeepsVouchedFreshBlockedAndResults()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working"), T0);
        set.Apply(R("state=working:id=old"), T0);
        set.Apply(R("state=working:id=vouched"), T0);
        set.Apply(R("state=blocked:id=ask:kind=question"), T0);
        set.Apply(R("state=done:id=d"), T0);
        var later = T0 + ProgramStatusSet.StaleWorkingAge + TimeSpan.FromSeconds(1);
        set.Apply(R("state=working:id=fresh"), later);

        Assert.True(set.ExpireStaleWorking(later, ProgramStatusSet.StaleWorkingAge, new HashSet<string> { "vouched" }));
        Assert.Equal(["ask", "d", "fresh", "vouched"], Ids(set));
        Assert.False(set.ExpireStaleWorking(later, ProgramStatusSet.StaleWorkingAge, new HashSet<string> { "vouched" }));
    }

    [Fact]
    public void TheAgeBound_IsNotReachedByWorkThatIsMerelyLong()
    {
        var set = new ProgramStatusSet();
        set.Apply(R("state=working:id=build"), T0);
        Assert.False(set.ExpireStaleWorking(T0 + ProgramStatusSet.StaleWorkingAge, ProgramStatusSet.StaleWorkingAge));
        Assert.Single(set.Snapshot);
    }

    [Theory]
    [InlineData("[beagleterm] 1 unread message from beagleterm (m1): read it with message_read (or beaglectl msg recv)")]
    [InlineData("beagleterm] 2 unread messages from %9 claude, %4 lead (m1, m3): read them with message_read")]
    [InlineData("✳ [beagleterm] 1 unread message from %9 claude (m7): read it with message_read")]
    public void AMailboxNotice_IsNeverATerminalsName(string title)
    {
        Assert.True(MailboxPing.IsPingTitle(title));
        Assert.Null(TerminalNaming.CleanTitle(title, "claude", "claude"));

        // It falls back to what the terminal was called before the notice, else to the agent and project.
        var kept = TerminalNaming.Resolve(new TerminalNaming.Facts(null, title, "Fix the CDC dispatcher", "claude", "track", null, "claude", []));
        Assert.Equal(("Fix the CDC dispatcher", TerminalNaming.SourceTitle), (kept.Name, kept.Source));
        var plain = TerminalNaming.Resolve(new TerminalNaming.Facts(null, title, null, "claude", "track", null, "claude", []));
        Assert.Equal(("Claude Code · track", TerminalNaming.SourceAgent), (plain.Name, plain.Source));
    }

    [Theory]
    [InlineData("Reply to the beagleterm unread messages thread")]
    [InlineData("beagleterm messaging: unread counts")]
    public void ATitleThatOnlyMentionsMail_IsStillAName(string title)
    {
        Assert.False(MailboxPing.IsPingTitle(title));
        Assert.Equal(title, TerminalNaming.CleanTitle(title, "claude", "claude"));
    }

    [Fact]
    public void ThePingLineItself_IsRecognisedAsANotice()
    {
        var line = "[beagleterm] 1 unread message from %9 claude (m1): read it with message_read (or beaglectl msg recv)";
        Assert.True(MailboxPing.IsPingTitle(line));
    }
}
