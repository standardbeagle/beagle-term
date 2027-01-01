using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using P = BeagleTerm.SessionServer.ProgramStatusProtocol;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The notification (OSC 9, 777, 99) or bell of an agent CLI that does not report its state: it needs the user, never "done". The
/// agent's own report outranks it. Which of the two holds, step after step, is the model <c>program-status</c>; here is what the
/// sequences are, and when such a record ends by itself.
/// </summary>
public class AgentNotificationTests
{
    private const string Bell = "\a";
    private static string Osc(string payload) => $"\u001b]{payload}\u001b\\";

    private static string? State(FedTerminal term) => term.Process.CurrentActivity(DateTime.UtcNow.AddSeconds(30))?.State;
    private static ProgramStatusRecord? Notification(FedTerminal term) =>
        term.Process.ProgramStatus.SingleOrDefault(v => v.Record.Id == ProgramStatusSet.NotificationId)?.Record;

    [Theory]
    [InlineData("\u001b]9;Approve the command?\u001b\\", P.SourceNotification, null, "Approve the command?")]
    [InlineData("\u001b]777;notify;Gemini;Action required\u0007", P.SourceNotification, "Gemini", "Action required")]
    [InlineData("\u001b]99;;Session complete\u001b\\", P.SourceNotification, "Session complete", null)] // text with no part named is the title
    [InlineData("\u001b]9;All tasks are done\u001b\\", P.SourceNotification, null, "All tasks are done")]
    [InlineData(Bell, P.SourceBell, null, null)]
    public async Task ASilentAgentsNotification_NeedsYou_AndIsNeverDone(string printed, string source, string? title, string? words)
    {
        using var term = new FedTerminal("gemini");
        await term.FeedAsync(printed);
        Assert.Equal(ActivityClassifier.NeedsInput, State(term));
        var record = Notification(term);
        Assert.Equal((P.Blocked, source, title, words, "gemini"), (record?.State, record?.Source, record?.Title, record?.Msg, record?.App));
    }

    [Theory]
    [InlineData("bash", Bell)]
    [InlineData("bash", "\u001b]9;Build finished\u001b\\")]
    [InlineData("pi 1000", Bell)] // another program of an agent's name
    [InlineData("gemini", "\u001b]0;a title that ends in BEL\u0007")]
    public async Task WhatIsNoAgentsNotification_MakesNoRecord(string command, string printed)
    {
        using var term = new FedTerminal(command);
        await term.FeedAsync(printed);
        Assert.Empty(term.Process.ProgramStatus);
    }

    [Fact]
    public async Task AProgramThatOnlySharesAnAgentsName_IsReadLikeAnyOther()
    {
        using var term = new FedTerminal("pi");
        await term.FeedAsync("3.14159\r\n");
        Assert.Null(term.Process.DetectedAgent);
        Assert.Equal(ActivityClassifier.Unknown, State(term));
        await term.FeedAsync("Overwrite pi.txt? [y/N] ");
        Assert.Equal(ActivityClassifier.NeedsInput, State(term));
    }

    [Fact]
    public async Task ABellBesideANotification_KeepsItsWords_AndProgressLeavesBoth()
    {
        using var term = new FedTerminal("gemini");
        await term.FeedAsync(Osc("9;Approve the command?") + Bell + Osc("9;4;1;40") + Osc("9;4;0"));
        Assert.Equal("Approve the command?", Notification(term)?.Msg);
        Assert.Equal(ActivityClassifier.NeedsInput, State(term));
    }

    [Fact]
    public async Task AnAgentThatReports_IsBelievedOverItsBell_BeforeAndAfter()
    {
        using var term = new FedTerminal("codex");
        await term.FeedAsync(Bell);
        Assert.Equal(ActivityClassifier.NeedsInput, State(term));
        await term.FeedAsync(Osc("7501;state=working:app=codex"));
        Assert.Null(Notification(term));
        Assert.Equal(ActivityClassifier.Working, State(term));
        await term.FeedAsync(Osc("7501;state=done:app=codex") + Osc("9;Turn complete") + Bell);
        Assert.Null(Notification(term));
        Assert.Equal(ActivityClassifier.Idle, State(term));
    }

    [Fact]
    public async Task AnotherProgramsReport_IsNotTheAgentsWord()
    {
        using var term = new FedTerminal("gemini");
        await term.FeedAsync(Osc("7501;state=done:id=build:app=some-build") + Bell);
        Assert.NotNull(Notification(term));
        // An agent whose app nobody knows: any report under it is taken for its own.
        using var droid = new FedTerminal("droid");
        await droid.FeedAsync(Osc("7501;state=idle:app=whatever-it-says") + Bell);
        Assert.Null(Notification(droid));
    }

    [Fact]
    public async Task AKeyThatAnswers_EndsIt_AndABellRightAfterAKeyAsksNothing()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var term = new FedTerminal("gemini", clock);
        await term.FeedAsync(Bell);
        Assert.NotNull(Notification(term));
        term.Type("\r");
        Assert.NotEqual(ActivityClassifier.NeedsInput, State(term));
        Assert.Null(Notification(term));

        term.Type("\u007f");
        await term.FeedAsync(Bell); // nothing left to delete
        Assert.Null(Notification(term));
        clock.Advance(TimeSpan.FromSeconds(2));
        await term.FeedAsync(Bell);
        Assert.NotNull(Notification(term));
    }

    [Fact]
    public async Task WorkThatGoesOnAfterIt_EndsIt()
    {
        // The record is a minute old when the agent prints again.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-1));
        using var term = new FedTerminal("gemini", clock);
        await term.FeedAsync(Bell);
        Assert.NotNull(Notification(term));
        clock.Advance(TimeSpan.FromMinutes(1));
        await term.FeedAsync("Reading files\r\n");
        Assert.NotEqual(ActivityClassifier.NeedsInput, State(term));
        Assert.Null(Notification(term));
    }

    [Fact]
    public async Task ALiveUpgrade_KeepsIt_AndKeepsThatAnAgentReports()
    {
        using var asking = new FedTerminal("gemini");
        await asking.FeedAsync(Osc("9;Approve the command?"));
        using var adopted = new FedTerminal("gemini");
        adopted.Process.RestoreProgramState(asking.Process.DescribeProgramState());
        Assert.Equal("Approve the command?", Notification(adopted)?.Msg);
        Assert.Equal(ActivityClassifier.NeedsInput, State(adopted));

        using var reporting = new FedTerminal("codex");
        await reporting.FeedAsync(Osc("7501;state=idle:app=codex") + Osc("7501;state=clear"));
        using var next = new FedTerminal("codex");
        next.Process.RestoreProgramState(reporting.Process.DescribeProgramState());
        await next.FeedAsync(Bell);
        Assert.Null(Notification(next));
    }
}
