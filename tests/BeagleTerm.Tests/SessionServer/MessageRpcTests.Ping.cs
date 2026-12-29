using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// The idle mailbox ping (<see cref="MailboxPing"/>): an agent idle at its prompt is told it has mail with
/// one typed line, once per batch, never into a plain shell, never at needs-input, never over the user's line.
/// The teammate (<c>p-mate</c>) runs claude; the lead (<c>p-lead</c>) is a plain bash.
/// </summary>
public partial class MessageRpcTests
{
    private static Rig PingRig(bool mateHeldByWindow = false, bool windowDeclared = false)
    {
        var rig = NewRig(mateHeldByWindow, windowDeclared, ping: true);
        rig.Handler.Ping.Spacing = TimeSpan.Zero; // its own test sets it
        // Every terminal the daemon spawns gets one; the rig's processes are seeded, so they are issued here.
        ProcessTokens.Issue("p-mate");
        ProcessTokens.Issue("p-lead");
        return rig;
    }

    private static Task<JsonElement> MailAsync(Rig rig, string text = "please review src/x.go", bool noPing = false) =>
        noPing
            ? CallAsync(rig, "msg.send", new { to = rig.MatePane, text, from = rig.LeadPane, noPing = true })
            : CallAsync(rig, "msg.send", new { to = rig.MatePane, text, from = rig.LeadPane });

    private static Task SettledAsync(Rig rig, string processId = "p-mate") =>
        rig.Handler.Ping.WhenSettled(processId).WaitAsync(Bound);

    private static int Pings(QuietPty pty) => Regex.Matches(pty.Typed, @"\[beagleterm\] ").Count;

    private static string MessageId(JsonElement sendReply) => Result(sendReply).GetProperty("messageId").GetString()!;

    /// <summary>The teammate reports <paramref name="state"/>, then one activity tick runs (what the daemon's timer does).</summary>
    private static async Task TickAsync(ActivityPublisher publisher, Rig rig, string state)
    {
        rig.Mate.ReportActivity(state, null, DateTime.UtcNow);
        publisher.Poll(DateTime.UtcNow);
        await SettledAsync(rig);
    }

    [Fact]
    public async Task Ping_MailArrivingWhileTheAgentIsIdle_TypesOneLineNamingTheSenderAndId_AndPressesEnter()
    {
        var rig = PingRig();
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var sent = await MailAsync(rig);
        Assert.True(Delivery(sent, rig.MatePane).GetProperty("delivered").GetBoolean());
        await SettledAsync(rig);

        Assert.Equal($"[beagleterm] 1 unread message from {rig.LeadPane} lead ({MessageId(sent)}): " +
                     "read it with message_read (or bctl msg recv)\r", rig.MatePty.Typed);
        Assert.DoesNotContain("please review", rig.MatePty.Typed); // it announces, it never delivers
        Assert.Equal(1, rig.Handler.Mailboxes.Count(rig.MatePane));
    }

    [Fact]
    public async Task Ping_MailArrivingWhileTheAgentWorks_WaitsUntilItBecomesIdle()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        await TickAsync(publisher, rig, ActivityClassifier.Working);

        await MailAsync(rig);
        await SettledAsync(rig);
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        Assert.Equal("", rig.MatePty.Typed);

        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
        Assert.EndsWith("\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Ping_AnAgentNotYetClassified_IsPingedWhenItBecomesIdleLater_AndNotAgainWhileItStaysIdle()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);

        await MailAsync(rig); // nothing on its screen yet: unknown, not idle
        await SettledAsync(rig);
        Assert.Equal("", rig.MatePty.Typed);

        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
    }

    [Fact]
    public async Task Ping_IsNeverTypedAtNeedsInput_WhereEnterWouldAnswerThePrompt()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        await TickAsync(publisher, rig, ActivityClassifier.NeedsInput);

        await MailAsync(rig);
        await SettledAsync(rig);
        await TickAsync(publisher, rig, ActivityClassifier.NeedsInput);
        Assert.Equal("", rig.MatePty.Typed);

        // Still owed: the question answered and the agent back at its prompt, it is told.
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
    }

    private static void LeaveAJobRunning(Rig rig) =>
        rig.Mate.ReportBackground(new ActivityClassifier.BackgroundWork(0, 1, 0));

    [Fact]
    public async Task Ping_ATurnThatIsOverWithABackgroundJobRunning_IsPingedOnce_WhenMailArrives()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        LeaveAJobRunning(rig);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.True(rig.Mate.CurrentActivity(DateTime.UtcNow) is { State: ActivityClassifier.Working, InBackground: true });

        var sent = Delivery(await MailAsync(rig), rig.MatePane);
        await SettledAsync(rig);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
        Assert.Equal("idle", sent.GetProperty("state").GetString());
        Assert.Contains("starts a turn", sent.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Ping_ATurnThatEndsWithABackgroundJobRunning_IsPingedThen_AndNotAgainWhenTheJobEnds()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        LeaveAJobRunning(rig);
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        var sent = Delivery(await MailAsync(rig), rig.MatePane);
        await SettledAsync(rig);
        Assert.Equal("", rig.MatePty.Typed);
        Assert.False(sent.TryGetProperty("note", out var note) && note.ValueKind != JsonValueKind.Null);

        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
        rig.Mate.ReportBackground(null);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
    }

    [Fact]
    public async Task Ping_WithABackgroundJobRunning_IsStillNeverTypedAtAQuestion_NorOverUnsentText()
    {
        var rig = PingRig();
        var time = DraftClock(rig);
        using var publisher = new ActivityPublisher(rig.Processes);
        LeaveAJobRunning(rig);
        await TickAsync(publisher, rig, ActivityClassifier.NeedsInput);
        var asked = Delivery(await MailAsync(rig), rig.MatePane);
        await SettledAsync(rig);
        Assert.Equal("", rig.MatePty.Typed);
        Assert.Equal("needs-input", asked.GetProperty("state").GetString());

        rig.Mate.Draft.ObserveUser("half a thou"u8);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        publisher.Poll(DateTime.UtcNow);
        var drafting = Delivery(await MailAsync(rig, "two"), rig.MatePane);
        time.Advance(UserDraft.DefaultWait + TimeSpan.FromSeconds(1));
        await SettledAsync(rig);
        Assert.Equal("", rig.MatePty.Typed);
        Assert.Contains("unsent line", drafting.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Ping_ABurstToManyAgents_StartsThemOneAfterAnother()
    {
        var rig = PingRig();
        var time = WriterClock(rig);
        rig.Handler.Ping.Spacing = TimeSpan.FromSeconds(2);
        var agents = new List<(ManagedProcess Agent, ChunkPty Pty)>();
        for (var i = 0; i < 3; i++)
        {
            agents.Add(await ClaudeAtPromptAsync(rig, time));
            ProcessTokens.Issue(agents[i].Agent.Id);
        }
        var start = time.GetUtcNow();
        foreach (var (agent, _) in agents)
            await CallAsync(rig, "msg.send", new { to = agent.Id, text = "hi", from = rig.LeadPane });

        await AdvanceUntil(time, () => agents.All(a => a.Pty.Writes.Length > 0), "every agent is pinged");
        var at = agents.Select(a => a.Pty.Writes[0].At).Order().ToList();
        Assert.True(at[1] - at[0] >= TimeSpan.FromSeconds(2) && at[2] - at[1] >= TimeSpan.FromSeconds(2),
            string.Join(", ", at.Select(t => t - start)));
    }

    [Fact]
    public async Task Ping_WaitsForTheUsersUnfinishedLine_AndGoesInWhenTheySubmitIt()
    {
        var rig = PingRig();
        var time = DraftClock(rig);
        rig.Mate.Draft.ObserveUser("half a thou"u8);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        await MailAsync(rig);
        var pending = rig.Handler.Ping.WhenSettled("p-mate");
        Assert.False(pending.IsCompleted);
        Assert.Equal("", rig.MatePty.Typed);

        time.Advance(TimeSpan.FromSeconds(5));
        rig.Mate.Draft.ObserveUser("ght\r"u8); // the user's Enter; the agent stays at its prompt
        await pending.WaitAsync(Bound);
        Assert.StartsWith("[beagleterm] 1 unread message", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Ping_AWalkedAwayDraft_IsNeverTypedInto_AndThePingWaitsForTheNextIdle()
    {
        var rig = PingRig();
        var time = DraftClock(rig);
        using var publisher = new ActivityPublisher(rig.Processes);
        rig.Mate.Draft.ObserveUser("half a thou"u8);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);

        await MailAsync(rig);
        time.Advance(UserDraft.DefaultWait + TimeSpan.FromSeconds(1)); // a typed send would go in now; a ping does not
        await SettledAsync(rig);
        Assert.Equal("", rig.MatePty.Typed);

        rig.Mate.Draft.ObserveUser("\u0015"u8); // Ctrl-U: the user cleared their line
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));
    }

    [Fact]
    public async Task Ping_IsNeverTypedIntoAPlainShell_WhereTheLineWouldRunAsACommand()
    {
        var rig = PingRig();
        rig.Lead.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var sent = await CallAsync(rig, "msg.send", new { to = rig.LeadPane, text = "hi", from = rig.MatePane });
        Assert.True(Delivery(sent, rig.LeadPane).GetProperty("delivered").GetBoolean());
        await SettledAsync(rig, "p-lead");

        Assert.Equal("", rig.LeadPty.Typed);
        Assert.Equal(MailboxPing.Outcome.NotAnAgent,
            await rig.Handler.Ping.Trigger(rig.Handler.Resolve("p-lead")!, "test").WaitAsync(Bound));
        Assert.Equal(1, rig.Handler.Mailboxes.Count(rig.LeadPane));
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("aider")]
    public async Task Ping_IsNeverTypedIntoAnAgentKnownOnlyByName_WhoseQuestionWouldReadAsIdle(string agent)
    {
        var rig = PingRig();
        var pty = new QuietPty();
        var id = "p-" + agent + "-" + Guid.NewGuid().ToString("N");
        var process = NewProcess(id, agent, pty);
        process.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(process);
        ProcessTokens.Issue(id);
        Assert.Equal(agent, process.DetectedAgent); // an agent the daemon recognises…
        Assert.False(ActivityClassifier.HasPromptRules(agent)); // …with no rule to tell a question from idle
        process.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var sent = await CallAsync(rig, "msg.send", new { to = id, text = "hi", from = rig.LeadPane });
        Assert.True(Delivery(sent, id).GetProperty("delivered").GetBoolean());
        await SettledAsync(rig, id);
        using var publisher = new ActivityPublisher(rig.Processes);
        process.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        publisher.Poll(DateTime.UtcNow);
        process.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        publisher.Poll(DateTime.UtcNow);
        await SettledAsync(rig, id);

        Assert.Equal("", pty.Typed);
        Assert.Equal(MailboxPing.Outcome.NoPromptRules,
            await rig.Handler.Ping.Trigger(rig.Handler.Resolve(id)!, "test").WaitAsync(Bound));
        Assert.Equal(1, rig.Handler.Mailboxes.Count(id));
        pty.Kill();
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void Ping_TheAgentsItGoesTo_HavePromptRules(string agent) =>
        Assert.True(ActivityClassifier.HasPromptRules(agent));

    [Fact]
    public async Task Ping_ComesOncePerBatch_AndAgainOnlyForNewMail()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);

        var first = MessageId(await MailAsync(rig));
        await SettledAsync(rig);
        Assert.Equal(1, Pings(rig.MatePty));

        // The ping starts a turn that does not read the mail: no ping loop.
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));

        var second = MessageId(await MailAsync(rig, "and this"));
        await SettledAsync(rig);
        Assert.Equal(2, Pings(rig.MatePty));
        Assert.EndsWith($"[beagleterm] 2 unread messages from {rig.LeadPane} lead ({first}, {second}): " +
                        "read them with message_read (or bctl msg recv)\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Ping_MailReadBeforeTheAgentGoesIdle_IsNeverPinged()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        await TickAsync(publisher, rig, ActivityClassifier.Working);

        await MailAsync(rig);
        var read = Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane }));
        Assert.Single(read.GetProperty("messages").EnumerateArray());

        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal("", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Ping_AReadThatLeavesMailUnread_ReArmsIt_ForWhatIsLeft()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await MailAsync(rig, "one");
        await MailAsync(rig, "two");
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(1, Pings(rig.MatePty));

        Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane, max = 1 }));
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);
        Assert.Equal(2, Pings(rig.MatePty));
        Assert.Contains("[beagleterm] 1 unread message from", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Ping_ASenderAskingForNoPing_LeavesTheMessageUnannounced()
    {
        var rig = PingRig();
        using var publisher = new ActivityPublisher(rig.Processes);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);

        await MailAsync(rig, noPing: true);
        await SettledAsync(rig);
        await TickAsync(publisher, rig, ActivityClassifier.Working);
        await TickAsync(publisher, rig, ActivityClassifier.Idle);

        Assert.Equal("", rig.MatePty.Typed);
        Assert.Equal(1, rig.Handler.Mailboxes.Count(rig.MatePane));
    }

    [Fact]
    public async Task Ping_SwitchedOffForTheDaemon_NeverTypes()
    {
        var rig = PingRig();
        rig.Handler.Ping.Enabled = false;
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        await MailAsync(rig);
        await SettledAsync(rig);
        Assert.Equal("", rig.MatePty.Typed);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData(" OFF ", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    public void Ping_IsOnUnlessTheSettingSaysOff(string? setting, bool on) =>
        Assert.Equal(on, MailboxPing.IsEnabled(setting));

    [Fact]
    public async Task Ping_GoesIntoAnIdleAgentTheUsersWindowHolds_WithoutAskingForConsent()
    {
        var rig = PingRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        await MailAsync(rig);
        await SettledAsync(rig);
        Assert.Equal(1, Pings(rig.MatePty));
    }

    [Fact]
    public void PingLine_NamesTheCount_AFewSendersAndIds_AndNoBody()
    {
        ProcessMailboxes.Message M(int i, string pane, string name) =>
            new($"m{i}", $"m{i}", null, new ProcessMailboxes.Sender(pane, "p" + i, pane, name, "c"), "%1", "p1",
                "secret body\u001b[0m", "mailbox", DateTime.UtcNow);
        var line = MailboxPing.PingLine(
            [M(1, "%2", "a"), M(2, "%3", "b"), M(3, "%4", "c\nd"), M(4, "%5", "e"), M(5, "%2", "a"), M(6, "%2", "a")]);

        Assert.Equal("[beagleterm] 6 unread messages from %2 a, %3 b, %4 c d and 1 more (m1, m2, m3, m4, m5, …): " +
                     "read them with message_read (or bctl msg recv)", line);
        Assert.DoesNotContain(line, char.IsControl);
    }

    [Fact]
    public void PingGate_FollowsAMailboxThatMovesToItsPaneAddress()
    {
        var boxes = new ProcessMailboxes();
        var sender = new ProcessMailboxes.Sender("%2", "p2", "%2", "lead", "c");
        Assert.Equal(ProcessMailboxes.EnqueueResult.Ok,
            boxes.Enqueue(new("m1", "m1", null, sender, "p-x", "p-x", "t", "mailbox", DateTime.UtcNow)));
        Assert.True(boxes.PingDue("p-x"));

        boxes.Prune(a => a == "p-x" ? "%7" : a); // the process became pane %7
        Assert.True(boxes.PingDue("%7"));
        Assert.Single(boxes.TakePing("%7")!);
        Assert.False(boxes.PingDue("%7"));
        Assert.Null(boxes.TakePing("%7"));

        boxes.Rearm("%7");
        Assert.True(boxes.PingDue("%7"));
    }
}
