using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.AcpMcp;

public sealed partial class AcpCardWaitTests
{
    private string Caller => AgentChatCallers.CallerIdOf(_session);

    private Action Begin(string thread, string question, Task? callerGone = null) =>
        _chats.BeginUserWait(Caller, thread, question, callerGone ?? Task.Delay(Timeout.Infinite))!;

    [Fact]
    public void SeveralWaits_EndOnlyThemselves()
    {
        var first = Begin("t1", "One?");
        var second = Begin("t2", "Two?");
        var secondAgain = Begin("t2", "Two?");
        Assert.Equal("Two?", _chats.WaitingOn(_session));

        second();
        second(); // its connection went and its reply came: one wait is over once
        Assert.Equal("Two?", _chats.WaitingOn(_session));
        secondAgain();
        Assert.Equal("One?", _chats.WaitingOn(_session));
        first();
        Assert.Null(_chats.WaitingOn(_session));
    }

    [Fact]
    public void ASettledQuestion_EndsEveryWaitOnIt_AndNoOther()
    {
        Begin("t1", "One?");
        Begin("t2", "Two?");
        Begin("t2", "Two?");

        _chats.SettleUserWait(Caller, "t2");
        Assert.Equal("One?", _chats.WaitingOn(_session));
        _chats.SettleUserWait("acp-another", "t1");
        Assert.Equal("One?", _chats.WaitingOn(_session));
    }

    [Fact]
    public void AnEndedChat_WaitsOnNobody()
    {
        Begin("t1", "One?");
        _chats.SimulateAgentExitedForTest(_session);

        Assert.Null(_chats.WaitingOn(_session));
        Assert.Null(_chats.BeginUserWait(Caller, "t1", "One?", Task.CompletedTask));
        Assert.Null(_chats.BeginUserWait("p-terminal", "t1", "One?", Task.CompletedTask));
    }
}
