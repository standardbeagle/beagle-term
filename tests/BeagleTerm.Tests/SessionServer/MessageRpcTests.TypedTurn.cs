using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// A typed line that waits its turn behind another one is judged by the terminal as it is when its turn comes.
/// The tests hold the terminal's turn themselves, so what happens during the wait happens exactly then.
/// </summary>
public partial class MessageRpcTests
{
    public static TheoryData<string> ConfirmedPolicies => ["ping", "note", "typed", "auto-continue"];

    private static InputPolicy ConfirmedPolicy(string name) => name switch
    {
        "ping" => InputPolicy.MailboxPing,
        "note" => InputPolicy.DaemonNote,
        "typed" => InputPolicy.TypedMessage(interrupt: false),
        _ => InputPolicy.AutoContinue,
    };

    [Theory, MemberData(nameof(ConfirmedPolicies))]
    public async Task TypedTurn_AnAgentSetToWorkDuringTheWait_TakesNothing(string policy)
    {
        var rig = NewRig();
        var (agent, pty) = await ClaudeAtPromptAsync(rig, WriterClock(rig));
        ProcessTokens.Issue(agent.Id);
        var turn = TerminalInputWriter.InjectionLock(agent);
        await turn.WaitAsync(Bound);
        var made = 0;

        var write = rig.Processes.Input.WriteAsync(agent, () => { made++; return InputPayload.Line("next", submit: true); },
            ConfirmedPolicy(policy), null, CancellationToken.None);
        Assert.False(write.IsCompleted);
        agent.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        turn.Release();
        var o = await write.WaitAsync(Bound);

        Assert.Equal(InputOutcome.Busy, o.Reason);
        Assert.Equal("", pty.Typed);
        Assert.Equal(0, made); // the ping's line counts what is unread when it is typed, so it is not made for nothing
        Assert.Equal(1, turn.CurrentCount);
    }

    [Theory, MemberData(nameof(ConfirmedPolicies))]
    public async Task TypedTurn_ALineTheUserBeganDuringTheWait_IsNotTypedInto(string policy)
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);
        agent.UseDraftForTest(new UserDraft(time));
        ProcessTokens.Issue(agent.Id);
        var turn = TerminalInputWriter.InjectionLock(agent);
        await turn.WaitAsync(Bound);

        var write = rig.Processes.Input.WriteAsync(agent, () => InputPayload.Line("next", submit: true),
            ConfirmedPolicy(policy), null, CancellationToken.None);
        Assert.False(write.IsCompleted);
        agent.Draft.ObserveUser("rm -rf bui"u8);
        turn.Release();

        // It gives the turn back while it waits for the user, so an answer pressed on a phone is not held up behind it.
        await Until(() => turn.CurrentCount == 1, "the turn is given back");
        Assert.False(write.IsCompleted);
        Assert.Equal("", pty.Typed);

        agent.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow); // first: the Enter lets the write go on
        agent.Draft.ObserveUser("\r"u8);
        var o = await write.WaitAsync(Bound);
        Assert.False(o.Written);
        Assert.True(o.Draft.Held);
        Assert.Equal("", pty.Typed);
    }

    [Fact]
    public async Task TypedTurn_ATerminalTakenByAnotherWindowDuringTheWait_IsNotTypedInto()
    {
        var rig = NewRig(windowDeclared: true);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, WriterClock(rig));
        var turn = TerminalInputWriter.InjectionLock(agent);
        await turn.WaitAsync(Bound);

        var write = rig.Processes.Input.WriteAsync(agent, InputPayload.Line("next", submit: true),
            InputPolicy.TypedMessage(interrupt: false), CallerOf(rig.Cli, agent), CancellationToken.None);
        Assert.False(write.IsCompleted);
        Assert.True(agent.TryClaim(rig.Window.Client, 100, 30));
        turn.Release();

        Assert.Equal(InputOutcome.UserHeld, (await write.WaitAsync(Bound)).Reason);
        Assert.Equal("", pty.Typed);
    }

    /// <summary>"force: user" is a question to the window that holds the terminal, and this one was never asked.</summary>
    [Fact]
    public async Task TypedTurn_ForcedAtATerminalNobodyHeld_IsNotTypedIntoTheWindowThatTookItMeanwhile()
    {
        var rig = NewRig(windowDeclared: true);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, WriterClock(rig));
        var turn = TerminalInputWriter.InjectionLock(agent);
        await turn.WaitAsync(Bound);

        var write = rig.Processes.Input.WriteAsync(agent, InputPayload.Line("next", submit: true),
            InputPolicy.TypedMessage(interrupt: false), CallerOf(rig.Cli, agent, OwnershipGuard.ForceUser), CancellationToken.None);
        Assert.False(write.IsCompleted);
        Assert.True(agent.TryClaim(rig.Window.Client, 100, 30));
        turn.Release();

        Assert.Equal(InputOutcome.UserHeld, (await write.WaitAsync(Bound)).Reason);
        Assert.Equal("", pty.Typed);
    }

    [Fact]
    public async Task TypedTurn_AMessageForWhenReady_BehindAnother_WaitsForTheNextPrompt_AndIsTypedThen()
    {
        var rig = NewRig();
        var time = WriterClock(rig);
        var (agent, pty) = await ClaudeAtPromptAsync(rig, time);
        var turn = TerminalInputWriter.InjectionLock(agent);
        await turn.WaitAsync(Bound);

        var write = rig.Processes.Input.WriteAsync(agent, InputPayload.Line("next", submit: true),
            InputPolicy.TypedMessageWhenReady(TimeSpan.FromMinutes(5)), null, CancellationToken.None);
        agent.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        turn.Release();
        await Until(() => turn.CurrentCount == 1, "it stops waiting for its turn");
        Assert.Equal("", pty.Typed);

        agent.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        await AdvanceUntil(time, () => pty.Writes.Length >= 1, "the line is typed");
        Assert.Equal("next", pty.Writes[0].Text);
        await AdvanceUntil(time, () => write.IsCompleted, "its Enter is judged");
        Assert.True((await write.WaitAsync(Bound)).Written);
    }
}
