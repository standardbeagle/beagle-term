using System.Text.Json;
using BeagleTerm.Agents;
using BeagleTerm.App.Handlers;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// A finished thread the daemon stops and starts again (docs/design/chat-threads.md §4.3): who may move it on, and what
/// its queue does meanwhile. No CLI here; ClaudeChatQueueIntegrationTests.ThreadRest runs one.
/// </summary>
public sealed class ClaudeThreadRestTests : IAsyncLifetime
{
    private const string Chat = "thread-1";

    private readonly TestTempDir _dir = TestTempDir.Create("thread-rest");
    private readonly FakeAgent _agent = new();
    private readonly ClaudeThreadRests _rests = new();
    private TranscriptStore _store = null!;
    private ChatQueueService _svc = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_dir.Path);
        _svc = new ChatQueueService(_agent, new ChatQueueStore(_store), (_, _, _) => { }, new FakeTimeProvider())
        {
            ChatHold = _rests.HoldText,
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _svc.Dispose();
        await _store.DisposeAsync();
        _dir.Dispose();
    }

    private sealed class FakeAgent : IChatQueueAgent
    {
        public bool Running;
        public readonly List<string> Sent = [];
        public bool IsTurnRunning(string chatId) => Running;
        public bool HasPendingQuestion(string chatId) => false;
        public void StartTurn(string chatId, string text, Action accepted)
        {
            Running = true;
            accepted();
            Sent.Add(text);
        }
        public void Interrupt(string chatId) { }
    }

    private static ClaudeRestRecord Record(string chat = Chat, string session = "s-1") => new()
    {
        ChatId = chat,
        SessionId = session,
        SessionManagerId = "sm-1",
        Cwd = "/w",
        Argv = ["claude", "-p"],
        Settings = new ClaudeChatSettings(),
        HolderClientId = "window",
    };

    [Fact]
    public void AChatThatAsksForRoomAgain_StillSaysWhyItWaits()
    {
        Assert.True(_rests.TryBegin(Record()));
        Assert.True(_rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting));
        Assert.NotNull(_rests.TryBeginWake(Chat));
        Assert.True(_rests.TryWaitForRoom(Chat, "no room"));

        // It is said a moment later, when the chat already asks again.
        Assert.NotNull(_rests.TryBeginWake(Chat));
        Assert.Equal("no room", _rests.HoldText(Chat));

        Assert.False(_rests.TryWaitForRoom(Chat, "no room")); // no news, so nothing more is said
        Assert.Equal("no room", _rests.HoldText(Chat));
    }

    [Fact]
    public void AFailureOfAnEarlierStart_DoesNotEndTheNextOne()
    {
        Assert.True(_rests.TryBegin(Record()));
        Assert.Null(_rests.TryBeginWake(Chat)); // still stopping
        Assert.True(_rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting));

        var first = _rests.TryBeginWake(Chat)!.Value;
        Assert.Null(_rests.TryBeginWake(Chat)); // one start at a time
        Assert.True(_rests.TryFailWake(Chat, first, "failed"));

        var second = _rests.TryBeginWake(Chat)!.Value;
        Assert.False(_rests.TryFailWake(Chat, first, "failed")); // the first one's exit, heard late
        Assert.Equal(ClaudeRestPhase.Waking, _rests.PhaseOf(Chat));
        Assert.Null(_rests.Get(Chat)!.Error);
        Assert.True(_rests.TryFailWake(Chat, second, "failed"));
    }

    [Fact]
    public void AThreadIsStartedAgain_ByOneCallerOnly()
    {
        Assert.True(_rests.TryBegin(Record()));
        Assert.False(_rests.TryBegin(Record()));
        Assert.False(_rests.TryMove(Chat, ClaudeRestPhase.Resting, ClaudeRestPhase.Waking));
        Assert.True(_rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting));
        Assert.True(_rests.TryMove(Chat, ClaudeRestPhase.Resting, ClaudeRestPhase.Waking));
        Assert.False(_rests.TryMove(Chat, ClaudeRestPhase.Resting, ClaudeRestPhase.Waking));
        Assert.Null(_rests.Remove(Chat, ClaudeRestPhase.Resting));
        Assert.NotNull(_rests.Remove(Chat, ClaudeRestPhase.Waking));
        Assert.False(_rests.Holds(Chat));
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(ChatQueuePauses.WakeFailed, false, true)]
    [InlineData(ChatQueuePauses.WakeUnsure, false, false)]
    [InlineData(ChatQueuePauses.WakeUnsure, true, true)]
    public void AfterAStartNobodyCanBeSureOf_OnlyResumeStartsTheThreadAgain(string? error, bool resume, bool starts)
    {
        _rests.TryBegin(Record());
        Assert.Null(_rests.TryBeginWake(Chat, resume));
        _rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting, r => r.Error = error);
        Assert.Equal(starts, _rests.TryBeginWake(Chat, resume) is not null);
        Assert.Equal(starts ? ClaudeRestPhase.Waking : ClaudeRestPhase.Resting, _rests.PhaseOf(Chat));
        Assert.Equal(starts ? null : error, _rests.Get(Chat)!.Error);
    }

    [Fact]
    public void AStartThatFails_GivesItsSlotBack_BeforeTheNextOneCanBegin()
    {
        _rests.TryBegin(Record());
        _rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting);
        var first = _rests.TryBeginWake(Chat)!.Value;
        int? second = null;
        var next = new Thread(() => second = _rests.TryBeginWake(Chat)) { IsBackground = true };
        Assert.True(_rests.TryFailWake(Chat, first, ChatQueuePauses.WakeFailed, () =>
        {
            next.Start();
            Assert.True(SpinWait.SpinUntil(() => (next.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0, TestTimeouts.Hang));
            Assert.Null(second); // it waits for the slot to be back
        }));
        Assert.True(next.Join(TestTimeouts.Hang));
        Assert.Equal(first + 1, second);
        Assert.False(_rests.TryFailWake(Chat, first, "late", () => throw new InvalidOperationException("the next one's slot")));
    }

    [Fact]
    public void AResumeWhoseMessageWasTakenBack_BeforeThereWasRoom_AnswersTheDoubtNoMore()
    {
        _rests.TryBegin(Record());
        _rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting);
        Assert.False(_rests.NothingToSend(Chat));
        Assert.True(_rests.TryFailWake(Chat, _rests.TryBeginWake(Chat)!.Value, ChatQueuePauses.WakeUnsure));
        Assert.False(_rests.NothingToSend(Chat)); // nothing resumed yet

        void ResumeWithoutRoom()
        {
            Assert.NotNull(_rests.TryBeginWake(Chat, resume: true));
            Assert.True(_rests.TryWaitForRoom(Chat, "no room"));
        }
        ResumeWithoutRoom();
        Assert.Equal("no room", _rests.HoldText(Chat));
        var turn = 1;
        Assert.True(_rests.NothingToSend(Chat, () => turn--));
        Assert.Equal((0, ChatQueuePauses.WakeUnsure), (turn, _rests.HoldText(Chat)));
        Assert.Empty(_rests.WaitingForRoom());
        Assert.Null(_rests.TryBeginWake(Chat));

        ResumeWithoutRoom();
        Assert.NotNull(_rests.TryBeginWake(Chat)); // room now: the Resume still counts
        // It failed before a CLI could be made: the doubt is still the old one's.
        Assert.True(_rests.TryFailWake(Chat, _rests.Get(Chat)!.Wake, ChatQueuePauses.WakeFailed));
        Assert.Equal(ChatQueuePauses.WakeUnsure, _rests.HoldText(Chat));
    }

    [Fact]
    public void AResumeWhoseMessageWasTakenBack_WhileItAskedForRoom_DoesNotWaitForIt()
    {
        _rests.TryBegin(Record());
        _rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting);
        Assert.True(_rests.TryFailWake(Chat, _rests.TryBeginWake(Chat)!.Value, ChatQueuePauses.WakeUnsure));
        Assert.NotNull(_rests.TryBeginWake(Chat, resume: true));
        Assert.False(_rests.NothingToSend(Chat));
        var turn = 1;
        Assert.True(_rests.TryWaitForRoom(Chat, "no room", over => turn -= over ? 1 : 0));
        Assert.Equal(0, turn);
        Assert.Equal(ChatQueuePauses.WakeUnsure, _rests.HoldText(Chat));
        Assert.Null(_rests.TryBeginWake(Chat));
    }

    [Fact]
    public void AThreadWithNothingLeftToSend_WaitsForNoRoom_AndTheNextMessageStartsIt()
    {
        _rests.TryBegin(Record());
        _rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting);
        Assert.NotNull(_rests.TryBeginWake(Chat));
        Assert.True(_rests.TryWaitForRoom(Chat, "no room"));
        Assert.NotNull(_rests.TryBeginWake(Chat));
        Assert.False(_rests.TryWaitForRoom(Chat, "no room")); // said already
        Assert.True(_rests.NothingToSend(Chat));
        Assert.Empty(_rests.WaitingForRoom());
        Assert.NotNull(_rests.TryBeginWake(Chat));
        Assert.Null(_rests.TryWaitForRoom("another", "no room"));
    }

    [Fact]
    public void TheConversationIsFoundByItsId_AndOnlyAReloadedWindowNeedsAReplay()
    {
        _rests.TryBegin(Record());
        Assert.Equal((Chat, ClaudeRestPhase.Stopping), _rests.HolderOf("S-1"));
        Assert.Null(_rests.HolderOf("other"));
        Assert.Null(_rests.HolderOf(null));

        _rests.ReadAnew(Chat, "another window");
        Assert.True(_rests.Get(Chat)!.InPlace);
        _rests.ReadAnew(Chat, "window");
        Assert.False(_rests.Get(Chat)!.InPlace);
        // It is still told when the thread starts again: that is what makes it attach.
        Assert.Equal("window", _rests.Get(Chat)!.HolderClientId);
    }

    [Fact]
    public async Task AQueueWithSomethingToSend_IsNeverStopped()
    {
        _agent.Running = true;
        await _svc.ApplyAsync(Chat, "add", "a", null);
        Assert.False(await _svc.TryHoldEmptyAsync(Chat, () => throw new InvalidOperationException("must not be asked")));
    }

    [Fact]
    public async Task AMessageForAStoppedThread_Waits_AndIsSentOnce_WhenItIsBack()
    {
        Assert.True(await _svc.TryHoldEmptyAsync(Chat, () => _rests.TryBegin(Record())));
        await _svc.ApplyAsync(Chat, "add", "a", null);
        await _svc.ApplyAsync(Chat, "add", "b", null);
        Assert.Empty(_agent.Sent);
        Assert.True(_svc.HasQueued(Chat));
        Assert.Equal(ChatQueuePauses.Resting, _svc.Snapshot(Chat).Paused);

        _rests.Remove(Chat);
        await _svc.RestartedAsync(Chat);
        Assert.Equal(["a"], _agent.Sent);

        // The new CLI counts its turns from one again: its first end still moves the queue on.
        _agent.Running = false;
        await _svc.OnTurnEndedAsync(Chat, 1, AgentTurnOutcomes.Done);
        Assert.Equal(["a", "b"], _agent.Sent);
    }

    [Theory]
    [InlineData(ChatQueuePauses.WakeFailed)]
    [InlineData(ChatQueuePauses.WakeUnsure)]
    public async Task AStartThatFailed_KeepsTheMessage_AndSaysWhy(string why)
    {
        await _svc.TryHoldEmptyAsync(Chat, () => _rests.TryBegin(Record()));
        await _svc.ApplyAsync(Chat, "add", "a", null);
        _rests.TryMove(Chat, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting, r => r.Error = why);
        await _svc.HoldAsync(Chat, why);

        var q = _svc.Snapshot(Chat);
        Assert.Equal(why, q.Paused);
        Assert.Single(q.Items);
        Assert.Empty(_agent.Sent);

        _rests.Remove(Chat);
        await _svc.RestartedAsync(Chat);
        Assert.Equal(["a"], _agent.Sent);
    }

    /// <summary>The words come from whoever counts the agents. Such a wait is nobody's stop, also for the next daemon.</summary>
    [Fact]
    public async Task AWaitForRoom_InWordsOfItsOwn_IsNotAStop()
    {
        const string full = "1 of 1 agents running (1 in chat threads)";
        await _svc.TryHoldEmptyAsync(Chat, () => _rests.TryBegin(Record()));
        await _svc.ApplyAsync(Chat, "add", "a", null);
        await _svc.HoldAsync(Chat, full);
        Assert.Equal(full, _svc.Snapshot(Chat).Paused);
        Assert.Null(Assert.Single(new ChatQueueStore(_store).LoadAll()).Paused);

        await _svc.HoldAsync(Chat, ChatQueuePauses.Resting); // there is room, and it starts
        _rests.Remove(Chat);
        await _svc.RestartedAsync(Chat);
        Assert.Equal(["a"], _agent.Sent);
    }

    [Fact]
    public void TheWindowIsTold_ThatTheChatIsStopping()
    {
        static string? Code(string code) => BridgeRefusals.InputRefusalCode(
            new JsonRpcError(JsonRpcProtocol.InvalidParams, "x", JsonSerializer.SerializeToElement(new { code })));
        Assert.Equal(BridgeRefusals.ChatRestingCode, Code(InputOutcome.Resting));
        Assert.Null(Code("something-else"));
    }
}
