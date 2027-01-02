using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// No line is typed while an agent's terminal shows something else than its input box: the Enter would answer whatever choice is
/// preselected, and at "This session belongs to another account" that is "Exit Claude Code". The message lies in the mailbox
/// meanwhile and is typed once the box is back.
/// </summary>
public partial class MessageRpcTests
{
    private const string DialogEdge = "▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔";

    /// <summary>As captured from Claude Code 2.1.358, with a made-up account.</summary>
    internal const string AccountDialog = "❯ Reply with the word ok.\n\n● ok\n\n\n" + DialogEdge + """

          This session belongs to another account

          Started as    another account
          Logged in as  dev@example.com

          ❯ Exit Claude Code
            Change login
            Copy to dev@example.com and continue

          enter to confirm · esc to exit
        """;

    private const string PermissionDialog = "● Bash(make release)\n\n" + Rule + "\n Bash command\n\n   make release\n\n Do you want to proceed?\n ❯ 1. Yes\n   2. No\n\n Esc to cancel · Tab to amend\n";

    private const string QuestionDialog = "● Two ways are open.\n\n" + Rule + "\n ☐ Storage\n\nWhich store should it use?\n\n❯ 1. SQLite\n     One file\n  2. Postgres\n     A server\n" + Rule
        + "\n  3. Chat about this\n\nEnter to select · ↑/↓ to navigate · Esc to cancel\n";

    /// <summary>What is on the screen, and what it asks.</summary>
    public static TheoryData<string, string> Dialogs => new()
    {
        { AccountDialog, "This session belongs to another account" },
        { PermissionDialog, "Do you want to proceed?" },
        { QuestionDialog, "Which store should it use?" },
    };

    private static async Task DrawAsync(ManagedProcess agent, ScreenPty pty, string screen)
    {
        pty.Feed("\u001b[2J\u001b[H" + screen.ReplaceLineEndings("\r\n"));
        var last = screen.TrimEnd().Split('\n')[^1].Trim();
        await Until(() => agent.Pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead)
            .Tail is { } tail && tail.TrimEnd().EndsWith(last, StringComparison.Ordinal), "the dialog is drawn");
    }

    /// <summary>Claude Code with <paramref name="dialog"/> up, which it says itself as no more than "dialog open".</summary>
    private static async Task<(ManagedProcess Agent, ScreenPty Pty)> ClaudeAtDialogAsync(Rig rig, string dialog, string state = ActivityClassifier.NeedsInput)
    {
        var pty = new ScreenPty();
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "p-agent-" + Guid.NewGuid().ToString("N"), SessionManagerId = "sm-7", Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null) { ProcessTable = () => [] };
        agent.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(agent);
        await DrawAsync(agent, pty, dialog);
        agent.ReportActivity(state, state == ActivityClassifier.NeedsInput ? "dialog open" : null, DateTime.UtcNow);
        return (agent, pty);
    }

    /// <summary>The dialog goes, and the agent takes the line into its box and lets go of it at the Enter.</summary>
    private static async Task TakesTheLineAsync(Rig rig, ManagedProcess agent, ScreenPty pty, FakeTimeProvider time)
    {
        await ShowAsync(agent, pty, "");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await AdvanceUntil(time, () => pty.Typed.Length > 0, "the line is typed");
        Assert.Equal(0, rig.Handler.Mailboxes.Count(agent.Model.Id)); // before its Enter: a daemon that takes over now must not give it again
        await ShowAsync(agent, pty, pty.Typed);
        await AdvanceUntil(time, () => pty.Typed.EndsWith('\r'), "its Enter");
        await ShowAsync(agent, pty, "");
    }

    [Theory, MemberData(nameof(Dialogs))]
    public async Task InputBox_AWhenReadyMessage_IsNotTypedIntoADialog_AndArrivesOnce_WhenTheBoxIsBack(string dialog, string asks)
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var bus = new EventBus();
        rig.Handler.Bus = bus;
        var (agent, pty) = await ClaudeAtDialogAsync(rig, dialog);

        var send = CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = agent.Model.Id, text = "rebase please", mode = "typed", whenReady = true });
        await AdvanceUntil(time, () => send.IsCompleted || pty.Typed.Length > 0, "it is queued, or typed");
        Assert.Equal("", pty.Typed);
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("queued").GetBoolean());
        Assert.Equal(asks, d.GetProperty("inTheWay").GetString());
        Assert.Contains(asks, d.GetProperty("note").GetString());
        Assert.Contains("in its mailbox", d.GetProperty("note").GetString());
        Assert.Equal(1, rig.Handler.Mailboxes.Count(agent.Model.Id));

        // Long after: still nothing.
        for (var i = 0; i < 100; i++) time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("", pty.Typed);

        var run = rig.Handler.WhenReadySettled(agent.Model.Id);
        await TakesTheLineAsync(rig, agent, pty, time);
        await AdvanceUntil(time, () => run.IsCompleted, "the message settles");
        await run.WaitAsync(Bound);
        Assert.Matches(@"^\[from .*\] rebase please\r$", pty.Typed);
        Assert.Equal(0, rig.Handler.Mailboxes.Count(agent.Model.Id)); // typed: not unread as well
        Assert.Equal("typed", TypedEvent(bus).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputBox_APlainTypedMessage_WaitsInTheMailboxToo_AlsoWithInterrupt(bool interrupt)
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, AccountDialog);

        var d = Delivery(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = agent.Model.Id, text = "hello", mode = "typed", interrupt }), agent.Model.Id);
        Assert.Equal("", pty.Typed);
        Assert.True(d.GetProperty("queued").GetBoolean());
        Assert.Equal(1, rig.Handler.Mailboxes.Count(agent.Model.Id));

        var run = rig.Handler.WhenReadySettled(agent.Model.Id);
        await TakesTheLineAsync(rig, agent, pty, time);
        await AdvanceUntil(time, () => run.IsCompleted, "the message settles");
        Assert.EndsWith("] hello\r", pty.Typed);
        Assert.Equal(0, rig.Handler.Mailboxes.Count(agent.Model.Id));
    }

    /// <summary>A screen with no input box that the daemon takes for idle: blank, or a dialog it does not know.</summary>
    [Fact]
    public async Task InputBox_NoBoxOnTheScreen_IsEnoughToWait_WhateverTheState()
    {
        var rig = NewRig();
        WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, "Pick a theme\n\n  Dark\n  Light", ActivityClassifier.Idle);

        var d = Delivery(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = agent.Model.Id, text = "hello", mode = "typed" }), agent.Model.Id);
        Assert.Equal("", pty.Typed);
        Assert.Contains("it shows no input box", "it " + d.GetProperty("note").GetString()!.Split(' ', 3)[2]);
    }

    /// <summary>The dialog comes up after the line was typed: no Enter, and the sender is not told to send it again.</summary>
    [Fact]
    public async Task InputBox_ADialogThatComesUpAfterTheLine_GetsNoEnter()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, ClaudeScreen("").Replace("\u001b[2J\u001b[H", ""), ActivityClassifier.Idle);

        var send = CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "hello", mode = "typed" });
        await Until(() => pty.Typed.Length > 0, "the line is typed");
        await DrawAsync(agent, pty, AccountDialog);
        await AdvanceUntil(time, () => send.IsCompleted, "the submit is judged");

        Assert.DoesNotContain("\r", pty.Typed);
        var d = Delivery(await send.WaitAsync(Bound), agent.Model.Id);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.Equal(InputOutcome.NotSubmitted, d.GetProperty("reason").GetString());
        Assert.False(d.GetProperty("submitted").GetBoolean());
        Assert.Contains("do not resend", d.GetProperty("note").GetString());

        // The question is answered, and the line is still in the box: now it gets its Enter, once.
        var line = pty.Typed;
        for (var i = 0; i < 30; i++) time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(line, pty.Typed);
        await ShowAsync(agent, pty, line);
        await AdvanceUntil(time, () => pty.Typed.Length > line.Length, "its Enter");
        await ShowAsync(agent, pty, "");
        for (var i = 0; i < 30; i++) time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(line + "\r", pty.Typed);
    }

    /// <summary>A terminal that is being handed to another daemon stands still on the screen here: nothing is typed by what it shows.</summary>
    [Fact]
    public async Task InputBox_ATerminalBeingHandedOver_TakesNoLine()
    {
        var rig = NewRig();
        WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, ClaudeScreen("").Replace("\u001b[2J\u001b[H", ""), ActivityClassifier.Idle);
        Assert.True(await agent.FreezeAsync(TestTimeouts.Hang), "the read did not stop");

        var d = Delivery(await CallAsync(rig, "msg.send", new { to = agent.Model.Id, text = "hello", mode = "typed" }), agent.Model.Id);
        Assert.Equal("busy", d.GetProperty("reason").GetString());
        Assert.Equal("", pty.Typed);
    }

    [Fact]
    public async Task InputBox_AMessageReadFromTheMailboxMeanwhile_IsNotTypedAsWell()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var bus = new EventBus();
        rig.Handler.Bus = bus;
        var (agent, pty) = await ClaudeAtDialogAsync(rig, PermissionDialog);
        await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = agent.Model.Id, text = "hello", mode = "typed" });
        var run = rig.Handler.WhenReadySettled(agent.Model.Id);

        Assert.Equal("hello", await MailOf(rig, agent.Model.Id));
        await ShowAsync(agent, pty, "");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await AdvanceUntil(time, () => run.IsCompleted, "the message settles");

        Assert.Equal("", pty.Typed);
        Assert.Equal("read", TypedEvent(bus).GetProperty("outcome").GetString());
        Assert.Equal(0, rig.Handler.Mailboxes.Count(rig.LeadPane)); // read: nothing to tell the sender
    }

    [Fact]
    public async Task InputBox_AWaitThatRunsOut_LeavesTheMessageInTheMailbox_AndTheAgentIsPingedLater()
    {
        var rig = PingRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, AccountDialog);
        ProcessTokens.Issue(agent.Id);
        using var publisher = new ActivityPublisher(rig.Processes);
        var address = agent.Model.Id;
        await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = address, text = "hello", mode = "typed", whenReady = true, timeoutMs = 3000 });
        Assert.False(rig.Handler.Mailboxes.PingDue(address)); // the daemon types it itself: no ping tells of it
        var run = rig.Handler.WhenReadySettled(address);
        await AdvanceUntil(time, () => run.IsCompleted, "the wait runs out");

        Assert.Equal(1, rig.Handler.Mailboxes.Count(address));
        Assert.True(rig.Handler.Mailboxes.PingDue(address));
        var note = await MailOf(rig, rig.LeadPane);
        Assert.Contains("This session belongs to another account", note);
        Assert.Contains("in their mailbox", note);

        publisher.Poll(DateTime.UtcNow);
        await SettledAsync(rig, address);
        Assert.Equal("", pty.Typed);
        await ShowAsync(agent, pty, "");
        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        publisher.Poll(DateTime.UtcNow);
        await AdvanceUntil(time, () => pty.Typed.Contains("1 unread message"), "the ping is typed");
    }

    /// <summary>The state stays idle throughout: only the screen says that the box was away and is back.</summary>
    [Fact]
    public async Task InputBox_APingThatFoundNoBox_IsTypedWhenTheBoxIsBack()
    {
        var rig = PingRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, "Pick a theme\n\n  Dark\n  Light", ActivityClassifier.Idle);
        ProcessTokens.Issue(agent.Id);
        using var publisher = new ActivityPublisher(rig.Processes);
        publisher.Poll(DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = agent.Model.Id, text = "hello" }), agent.Model.Id);
        Assert.Contains("when the box is back", d.GetProperty("note").GetString());
        publisher.Poll(DateTime.UtcNow);
        await SettledAsync(rig, agent.Id);
        Assert.Equal("", pty.Typed);

        await ShowAsync(agent, pty, "");
        publisher.Poll(DateTime.UtcNow);
        await AdvanceUntil(time, () => pty.Typed.Contains("1 unread message"), "the ping is typed");
    }

    [Fact]
    public async Task InputBox_ADaemonsOwnLine_WaitsAsAnyOther()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, PermissionDialog);

        var d = await rig.Handler.SendFromDaemonAsync(agent.Model.Id, "BeagleTerm backlog", "bring it to main", typed: true, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal("", pty.Typed);
        Assert.True(d.Queued);
        Assert.Equal(1, rig.Handler.Mailboxes.Count(agent.Model.Id));

        var run = rig.Handler.WhenReadySettled(agent.Model.Id);
        await TakesTheLineAsync(rig, agent, pty, time);
        await AdvanceUntil(time, () => run.IsCompleted, "the note settles");
        Assert.Matches(@"^\[BeagleTerm backlog \| [\w-]+\] bring it to main\r$", pty.Typed);
        Assert.Equal(0, rig.Handler.Mailboxes.Count(agent.Model.Id));
    }

    /// <summary>A terminal at work, or opened a moment ago, takes what must reach it once it is idle; until then it is its mail.</summary>
    [Fact]
    public async Task InputBox_ALineThatMustArrive_IsHeldWhileTheAgentTakesNone()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtDialogAsync(rig, PermissionDialog, ActivityClassifier.Working);
        await ShowAsync(agent, pty, "");

        var d = await rig.Handler.SendFromDaemonAsync(agent.Model.Id, "BeagleTerm backlog", "say who it is for", typed: true, CancellationToken.None, whenReady: true).WaitAsync(Bound);
        Assert.True(d.Taken);
        Assert.Equal("", pty.Typed);
        Assert.Equal(1, rig.Handler.Mailboxes.Count(agent.Model.Id));

        var run = rig.Handler.WhenReadySettled(agent.Model.Id);
        await TakesTheLineAsync(rig, agent, pty, time);
        await AdvanceUntil(time, () => run.IsCompleted, "the note settles");
        Assert.Matches(@"^\[BeagleTerm backlog \| [\w-]+\] say who it is for\r$", pty.Typed);
        Assert.Equal(0, rig.Handler.Mailboxes.Count(agent.Model.Id));
    }

    /// <summary>The window hears which terminals stand at the account question, and with which choices; of a permission it hears none here.</summary>
    [Fact]
    public async Task InputBox_TheAccountQuestion_IsPublishedWithItsChoices_AndNoOtherQuestionIs()
    {
        var rig = NewRig(windowDeclared: true);
        var (account, pty) = await ClaudeAtDialogAsync(rig, AccountDialog);
        var (permission, _) = await ClaudeAtDialogAsync(rig, PermissionDialog);
        using var publisher = new ActivityPublisher(rig.Processes);
        publisher.Poll(DateTime.UtcNow);

        var prompt = PromptOf(account);
        Assert.Equal("This session belongs to another account", prompt.GetProperty("question").GetString());
        Assert.Equal(["Exit Claude Code", "Change login", "Copy to dev@example.com and continue"],
            prompt.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("label").GetString()));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, PromptOf(permission).ValueKind);

        await ShowAsync(account, pty, "");
        account.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        publisher.Poll(DateTime.UtcNow);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, PromptOf(account).ValueKind);

        System.Text.Json.JsonElement PromptOf(ManagedProcess p) => Frames(rig.Window)
            .Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "process.activity").Select(f => f.GetProperty("params"))
            .Last(f => f.GetProperty("processId").GetString() == p.Id) is var last && last.TryGetProperty("prompt", out var said) ? said
            : System.Text.Json.JsonDocument.Parse("null").RootElement;
    }

    [Theory]
    [InlineData("────────\n❯ \n────────\n  ? for shortcuts", true)]
    [InlineData("────────\n❯\u00a0[from %3 | m1] hello\n────────", true)] // as Claude Code draws it
    [InlineData("────────\n❯ half a line\n  and more\n────────", true)]
    [InlineData("────────\n> \n────────", true)]
    [InlineData("────────\n! ls\n────────", false)] // its Enter runs the line as a command
    [InlineData("────────\n ☐ Storage\n❯ 1. SQLite\n────────\n  3. Chat", false)]
    [InlineData("────────\n❯ \n────────\n▔▔▔▔▔▔▔▔▔▔\n  Rewind\n  ❯ Yes", false)]
    [InlineData("────────\n❯ \n────────\n  ❯ reviewer  waiting", false)] // the keys go to the list of its agents
    [InlineData("● ok\n────────\n", false)]
    [InlineData("", false)]
    public void InputBox_IsSeenOnlyWhereItTakesTheLine(string screen, bool ready) =>
        Assert.Equal(ready, ActivityClassifier.ShowsInputBox(screen));
}
