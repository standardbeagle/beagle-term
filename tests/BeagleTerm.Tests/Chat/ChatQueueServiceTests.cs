using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The daemon-owned prompt queue's decisions (design §6.1), against a fake agent: what drains it, what pauses
/// it, what holds it, and what survives a restart. No daemon, no sleeps — time is a <see cref="FakeTimeProvider"/>.
/// </summary>
public sealed class ChatQueueServiceTests : IAsyncLifetime
{
    private const string Chat = "chat-1";

    private readonly TestTempDir _dirTemp = TestTempDir.Create("chat-queue");
    private string _dir => _dirTemp.Path;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeAgent _agent = new();
    private readonly List<(string ChatId, ChatQueueSnapshot Queue, ChatQueueItem? Sent)> _published = [];
    private TranscriptStore? _store;
    private long _ordinal;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_store is not null) await _store.DisposeAsync();
        _dirTemp.Dispose();
    }

    private sealed class FakeAgent : IChatQueueAgent
    {
        public bool Running;
        public bool Question;
        public bool Gone;
        public readonly List<string> Sent = [];
        public int Interrupts;
        /// <summary>Called as a prompt is handed over.</summary>
        public Action? Starting;

        public bool IsTurnRunning(string chatId) => Running;
        public bool HasPendingQuestion(string chatId) => Question;

        public void StartTurn(string chatId, string text, Action accepted)
        {
            if (Gone) throw new KeyNotFoundException("gone");
            if (Running) throw new InvalidOperationException("still answering");
            Running = true;
            Starting?.Invoke();
            accepted();
            Sent.Add(text);
        }

        public void Interrupt(string chatId) => Interrupts++;
    }

    private ChatQueueService NewService(bool persistent = false, Func<bool>? holds = null)
    {
        ChatQueueStore? store = null;
        if (persistent)
        {
            _store ??= new TranscriptStore(_dir);
            store = new ChatQueueStore(_store);
        }
        var svc = new ChatQueueService(_agent, store, (id, q, sent) => { lock (_published) _published.Add((id, q, sent)); }, _time);
        if (holds is not null) svc.UpgradeHolds = holds;
        return svc;
    }

    private Task EndTurn(ChatQueueService svc, string outcome, string chat = Chat)
    {
        _agent.Running = false;
        return svc.OnTurnEndedAsync(chat, ++_ordinal, outcome);
    }

    private static List<string> Texts(ChatQueueSnapshot q) => q.Items.Select(i => (string)i["text"]!).ToList();
    private static List<string> States(ChatQueueSnapshot q) => q.Items.Select(i => (string)i["state"]!).ToList();
    private static string Id(ChatQueueSnapshot q, int index) => (string)q.Items[index]["id"]!;

    [Fact]
    public async Task Prompts_TypedDuringATurn_AreSentOnePerNormalTurnEnd_InOrder()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "first", null);
        await svc.ApplyAsync(Chat, "add", "second", null);
        Assert.Empty(_agent.Sent);
        Assert.Equal(["first", "second"], Texts(svc.Snapshot(Chat)));

        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(["first"], _agent.Sent);
        Assert.Equal(["second"], Texts(svc.Snapshot(Chat)));
        // The window is told which item went, so it can show it as the user's message.
        Assert.Contains(_published, p => p.Sent?.Text == "first");

        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(["first", "second"], _agent.Sent);
        Assert.Empty(svc.Snapshot(Chat).Items);
    }

    [Fact]
    public async Task A_PromptAddedWhenTheAgentIsIdle_IsSentAtOnce()
    {
        using var svc = NewService();
        var after = await svc.ApplyAsync(Chat, "add", "now", null);
        Assert.Equal(["now"], _agent.Sent);
        Assert.Empty(after.Items);
    }

    [Theory]
    [InlineData(AgentTurnOutcomes.Failed, ChatQueuePauses.Failed)]
    [InlineData(AgentTurnOutcomes.Cancelled, ChatQueuePauses.Stopped)]
    [InlineData(null, ChatQueuePauses.Failed)]
    public async Task A_TurnThatDidNotEndNormally_PausesTheQueue_UntilResume(string? outcome, string reason)
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "queued", null);

        _agent.Running = false;
        await svc.OnTurnEndedAsync(Chat, ++_ordinal, outcome);
        Assert.Empty(_agent.Sent);
        Assert.Equal(reason, svc.Snapshot(Chat).Paused);

        // A later normal end does not drain a paused queue.
        _agent.Running = true;
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Empty(_agent.Sent);

        await svc.ApplyAsync(Chat, "resume", null, null);
        Assert.Equal(["queued"], _agent.Sent);
        Assert.Null(svc.Snapshot(Chat).Paused);
    }

    [Fact]
    public async Task Stop_PausesTheQueue()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "queued", null);
        await svc.OnUserStopAsync(Chat);
        Assert.Equal(ChatQueuePauses.Stopped, svc.Snapshot(Chat).Paused);
        // Even if the agent finishes its turn anyway, nothing goes.
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Empty(_agent.Sent);
    }

    [Fact]
    public async Task A_PermissionQuestion_And_AnAgentExit_PauseTheQueue()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "queued", null);
        await svc.OnPermissionRequestedAsync(Chat);
        Assert.Equal(ChatQueuePauses.Permission, svc.Snapshot(Chat).Paused);
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Empty(_agent.Sent);

        await svc.OnAgentExitedAsync(Chat);
        Assert.Equal(ChatQueuePauses.Exited, svc.Snapshot(Chat).Paused);
    }

    [Fact]
    public async Task A_QuestionStillOpenAtTurnEnd_PausesInsteadOfSending()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "queued", null);
        _agent.Question = true;
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Empty(_agent.Sent);
        Assert.Equal(ChatQueuePauses.Permission, svc.Snapshot(Chat).Paused);
    }

    [Fact]
    public async Task A_PauseApplies_OnlyToAQueueWithSomethingInIt()
    {
        using var svc = NewService();
        await svc.OnUserStopAsync(Chat);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "after-stop", null);
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(["after-stop"], _agent.Sent);
    }

    [Fact]
    public async Task TheIdleA_ResumedLoadAnnounces_IsNotATurnEnd()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "queued", null);
        _agent.Running = false;
        // session/load announces idle without ending a turn: the completed count does not rise.
        await svc.OnTurnEndedAsync(Chat, completedOrdinal: 0, outcome: null);
        Assert.Empty(_agent.Sent);
        Assert.Null(svc.Snapshot(Chat).Paused);
    }

    [Fact]
    public async Task A_PendingUpgrade_HoldsTheQueueAtTurnEnd_AndItDrainsWhenThePlanIsGone()
    {
        var plan = true;
        using var svc = NewService(holds: () => plan);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "held", null);

        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Empty(_agent.Sent);
        var held = svc.Snapshot(Chat);
        Assert.True(held.HeldForUpgrade);
        Assert.Null(held.Paused);

        // Still pending at the recheck: still held.
        _time.Advance(svc.UpgradeRecheck);
        Assert.Empty(_agent.Sent);

        plan = false;
        _time.Advance(svc.UpgradeRecheck);
        await WaitFor(() => _agent.Sent.Count == 1);
        Assert.Equal(["held"], _agent.Sent);
        Assert.False(svc.Snapshot(Chat).HeldForUpgrade);
    }

    [Theory]
    [InlineData(AgentTurnOutcomes.Cancelled)]
    [InlineData(AgentTurnOutcomes.Done)]
    public async Task InterruptAndSend_CancelsTheTurn_AndSendsOnlyOnceTheTurnHasEnded(string outcome)
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "later", null);
        var q = await svc.ApplyAsync(Chat, "interrupt", "urgent", null);

        Assert.Equal(1, _agent.Interrupts);
        Assert.Empty(_agent.Sent);
        Assert.Equal(["urgent", "later"], Texts(q));
        Assert.Equal(Id(q, 0), q.Interrupting);

        await EndTurn(svc, outcome);
        Assert.Equal(["urgent"], _agent.Sent);
        Assert.Equal(["later"], Texts(svc.Snapshot(Chat)));
        Assert.Null(svc.Snapshot(Chat).Interrupting);
    }

    [Fact]
    public async Task InterruptAndSend_WithNoConfirmation_KeepsTheItemFirst_AndPauses()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "later", null);
        await svc.ApplyAsync(Chat, "interrupt", "urgent", null);

        _time.Advance(svc.InterruptTimeout - TimeSpan.FromMilliseconds(1));
        Assert.Null(svc.Snapshot(Chat).Paused);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitFor(() => svc.Snapshot(Chat).Paused is not null);

        var q = svc.Snapshot(Chat);
        Assert.Equal(ChatQueuePauses.InterruptTimedOut, q.Paused);
        Assert.Equal(["urgent", "later"], Texts(q));
        Assert.Equal(["queued", "queued"], States(q));
        Assert.Null(q.Interrupting);

        // The turn ending late does not send it: the queue is paused.
        await EndTurn(svc, AgentTurnOutcomes.Cancelled);
        Assert.Empty(_agent.Sent);
    }

    [Fact]
    public async Task InterruptAndSend_WithNoTurnRunning_SendsAtOnce_EvenWhenPaused()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "waiting", null);
        await EndTurn(svc, AgentTurnOutcomes.Failed);
        Assert.NotNull(svc.Snapshot(Chat).Paused);

        await svc.ApplyAsync(Chat, "interrupt", "go", null);
        Assert.Equal(0, _agent.Interrupts);
        Assert.Equal(["go"], _agent.Sent);
        Assert.Equal(["waiting"], Texts(svc.Snapshot(Chat)));
    }

    [Fact]
    public async Task SendNow_DuringATurn_IsAnInterruptForThatItem()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        var q = await svc.ApplyAsync(Chat, "add", "b", null);

        q = await svc.ApplyAsync(Chat, "sendNow", null, Id(q, 1));
        Assert.Equal(["b", "a"], Texts(q));
        Assert.Equal(1, _agent.Interrupts);

        await EndTurn(svc, AgentTurnOutcomes.Cancelled);
        Assert.Equal(["b"], _agent.Sent);
    }

    [Fact]
    public async Task Edit_And_Remove_ChangeOnlyWaitingItems()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        var q = await svc.ApplyAsync(Chat, "add", "b", null);

        q = await svc.ApplyAsync(Chat, "edit", "a2", Id(q, 0));
        Assert.Equal(["a2", "b"], Texts(q));
        q = await svc.ApplyAsync(Chat, "remove", null, Id(q, 1));
        Assert.Equal(["a2"], Texts(q));

        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => svc.ApplyAsync(Chat, "edit", "x", "missing"));
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => svc.ApplyAsync(Chat, "add", "   ", null));
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => svc.ApplyAsync(Chat, "explode", null, null));
    }

    [Fact]
    public async Task A_DispatchTheAgentRefuses_LeavesTheItemQueued()
    {
        using var svc = NewService();
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        _agent.Gone = true;
        await EndTurn(svc, AgentTurnOutcomes.Done);
        var q = svc.Snapshot(Chat);
        Assert.Equal(["queued"], States(q));
        Assert.Equal(ChatQueuePauses.Exited, q.Paused);
    }

    [Fact]
    public async Task TheQueue_SurvivesARestart_Paused_AndADeliveredItemLeavesTheFile()
    {
        using (var svc = NewService(persistent: true))
        {
            _agent.Running = true;
            await svc.ApplyAsync(Chat, "add", "one", null);
            await svc.ApplyAsync(Chat, "add", "two", null);
            await EndTurn(svc, AgentTurnOutcomes.Done);
            Assert.Equal(["one"], _agent.Sent);
        }
        await _store!.FlushAsync();

        using var next = NewService(persistent: true);
        Assert.Equal(1, next.LoadRecovered());
        var q = next.Snapshot(Chat);
        Assert.Equal(["two"], Texts(q));
        Assert.Equal(ChatQueuePauses.Restored, q.Paused);

        // Never replayed by itself: a turn end does not drain a restored queue.
        await EndTurn(next, AgentTurnOutcomes.Done);
        Assert.Equal(["one"], _agent.Sent);

        // Drained to empty, the file goes.
        await next.ApplyAsync(Chat, "resume", null, null);
        Assert.Equal(["one", "two"], _agent.Sent);
        await _store.FlushAsync();
        Assert.False(_store.Exists(ChatQueueStore.Kind, Chat));
    }

    /// <summary>
    /// The user stopped the queue; neither a live upgrade nor a restart that resumes the conversation makes it go on. A queue that was
    /// running goes on, as nobody stopped it.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AfterTheNextDaemon_OnlyAQueueNobodyStopped_GoesOnByItself(bool stopped, bool liveUpgrade)
    {
        using (var svc = NewService(persistent: true))
        {
            _agent.Running = true;
            await svc.ApplyAsync(Chat, "add", "next", null);
            if (stopped) await svc.OnUserStopAsync(Chat);
            svc.SaveBeforeStop(TestTimeouts.Hang);
            // The daemon ends its agents as it goes down: nobody stopped anything by that.
            await EndTurn(svc, AgentTurnOutcomes.Exited);
            await svc.OnAgentExitedAsync(Chat);
        }

        using var next = NewService(persistent: true);
        next.LoadRecovered();
        var chat = liveUpgrade ? Chat : "new-chat";
        if (liveUpgrade) await next.ContinueAfterHandoverAsync(Chat);
        else await next.AdoptAsync(chat, Chat, contextRestored: true);

        Assert.Equal(stopped ? "" : "next", string.Join(",", _agent.Sent));
        Assert.Equal(stopped ? ChatQueuePauses.Stopped : null, next.Snapshot(chat).Paused);
    }

    /// <summary>The agent ends while "Send now" interrupts it: nobody stopped the queue, so it goes on with the next daemon.</summary>
    [Fact]
    public async Task AnAgentThatEndsDuringAnInterrupt_DoesNotStopTheQueue()
    {
        using (var svc = NewService(persistent: true))
        {
            _agent.Running = true;
            var q = await svc.ApplyAsync(Chat, "add", "next", null);
            await svc.ApplyAsync(Chat, "sendNow", null, Id(q, 0));
            await EndTurn(svc, AgentTurnOutcomes.Exited);
            Assert.Equal(ChatQueuePauses.Exited, svc.Snapshot(Chat).Paused);
            await svc.OnAgentExitedAsync(Chat);
        }

        using var next = NewService(persistent: true);
        next.LoadRecovered();
        await next.AdoptAsync("new-chat", Chat, contextRestored: true);
        Assert.Equal(["next"], _agent.Sent);
    }

    /// <summary>A question that is open when the chat comes back pauses its queue; the next daemon knows of that pause too.</summary>
    [Fact]
    public async Task AQueuePausedAsItsChatComesBack_StaysPausedWithTheNextDaemon()
    {
        using (var svc = NewService(persistent: true))
        {
            _agent.Running = true;
            await svc.ApplyAsync(Chat, "add", "next", null);
        }
        _agent.Running = false;
        _agent.Question = true;
        using (var second = NewService(persistent: true))
        {
            second.LoadRecovered();
            await second.AdoptAsync("new-chat", Chat, contextRestored: true);
            Assert.Equal(ChatQueuePauses.Permission, second.Snapshot("new-chat").Paused);
        }
        _agent.Question = false;

        using var third = NewService(persistent: true);
        third.LoadRecovered();
        await third.AdoptAsync("newer-chat", "new-chat", contextRestored: true);
        Assert.Empty(_agent.Sent);
        Assert.Equal(ChatQueuePauses.Permission, third.Snapshot("newer-chat").Paused);
    }

    /// <summary>
    /// What the next daemon cannot tell, it asks: a file from a server that did not record a stop, and one that is behind because its last
    /// save failed (a prompt sent with "Send anyway" can still be in it).
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AfterTheNextDaemon_AQueueNobodyCanTellAbout_WaitsForContinue(bool lastSaveFailed, bool liveUpgrade)
    {
        using (var svc = NewService(persistent: true))
        {
            _agent.Running = true;
            await svc.ApplyAsync(Chat, "add", "a", null);
            await svc.ApplyAsync(Chat, "add", "b", null);
            if (lastSaveFailed)
            {
                var inTheWay = BlockWrites(Chat);
                await EndTurn(svc, AgentTurnOutcomes.Done);
                await svc.ApplyAsync(Chat, "sendUnsaved", null, null);
                Assert.Equal(["a"], _agent.Sent);
                Directory.Delete(inTheWay); // nothing wrote again before the end
            }
            else await _store!.ResetAsync(ChatQueueStore.Kind, Chat, new TranscriptHeader { Command = ChatQueueStore.AcpSurface },
                [new ChatQueueItem { Id = "a", Text = "a" }.ToLine()]);
        }
        _agent.Running = false;
        _agent.Sent.Clear();

        using var next = NewService(persistent: true);
        next.LoadRecovered();
        var chat = liveUpgrade ? Chat : "new-chat";
        if (liveUpgrade) await next.ContinueAfterHandoverAsync(Chat);
        else await next.AdoptAsync(chat, Chat, contextRestored: true);
        Assert.Empty(_agent.Sent);
        Assert.Equal(lastSaveFailed ? ChatQueuePauses.MaybeSent : ChatQueuePauses.Unknown, next.Snapshot(chat).Paused);

        // Asked once: what the user says then is recorded.
        await next.ApplyAsync(chat, "resume", null, null);
        Assert.Equal(["a"], _agent.Sent);
        Assert.All(new ChatQueueStore(_store!).LoadAll(), q => Assert.Null(q.Paused));
    }

    /// <summary>A stopped queue whose agent ends and starts again in the same daemon is still stopped; so is one that came back from a terminal.</summary>
    [Theory]
    [InlineData(ChatQueuePauses.Exited)]
    [InlineData(ChatQueuePauses.InTerminal)]
    public async Task AStoppedQueue_StaysStopped_WhenItsAgentComesBack(string away)
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        await svc.OnUserStopAsync(Chat);
        _agent.Running = false;
        await svc.OnAgentExitedAsync(Chat, away);
        Assert.Equal(away, svc.Snapshot(Chat).Paused);

        await svc.AdoptAsync("new-chat", Chat, contextRestored: true);
        Assert.Empty(_agent.Sent);
        Assert.Equal(ChatQueuePauses.Stopped, svc.Snapshot("new-chat").Paused);
    }

    [Fact]
    public async Task AnItemFoundDispatching_IsUncertain_WithResendAndDiscard()
    {
        _store = new TranscriptStore(_dir);
        var file = new ChatQueueStore(_store);
        await file.SaveAsync(Chat,
        [
            new ChatQueueItem { Id = "x1", Text = "maybe-sent", State = ChatQueueStates.Dispatching },
            new ChatQueueItem { Id = "x2", Text = "waiting" },
        ]);

        using var svc = NewService(persistent: true);
        svc.LoadRecovered();
        Assert.Equal(["uncertain", "queued"], States(svc.Snapshot(Chat)));

        // Resend puts it back first and, with the agent free, sends it.
        await svc.ApplyAsync(Chat, "resend", null, "x1");
        Assert.Equal(["maybe-sent"], _agent.Sent);

        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => svc.ApplyAsync(Chat, "resend", null, "x2"));
        var q = await svc.ApplyAsync(Chat, "discard", null, "x2");
        Assert.Empty(q.Items);
        Assert.Equal(["maybe-sent"], _agent.Sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARestartedChat_AdoptsTheRecoveredQueue(bool contextRestored)
    {
        _store = new TranscriptStore(_dir);
        await new ChatQueueStore(_store).SaveAsync("old-chat",
        [
            new ChatQueueItem { Id = "u", Text = "uncertain", State = ChatQueueStates.Dispatching },
            new ChatQueueItem { Id = "q", Text = "next" },
        ]);
        using var svc = NewService(persistent: true);
        svc.LoadRecovered();

        await svc.AdoptAsync("new-chat", "old-chat", contextRestored);
        var q = svc.Snapshot("new-chat");
        Assert.Empty(svc.Snapshot("old-chat").Items);
        await _store.FlushAsync();
        Assert.False(_store.Exists(ChatQueueStore.Kind, "old-chat"));

        if (contextRestored)
        {
            // A proven session/load, but one prompt may have been sent already: the user looks first. The uncertain item stays.
            Assert.Empty(_agent.Sent);
            Assert.Equal(ChatQueuePauses.MaybeSent, q.Paused);
            q = await svc.ApplyAsync("new-chat", "resume", null, null);
            Assert.Equal(["next"], _agent.Sent);
            Assert.Equal(["uncertain"], States(q));
            Assert.Null(q.Paused);
        }
        else
        {
            Assert.Empty(_agent.Sent);
            Assert.Equal(ChatQueuePauses.FreshSession, q.Paused);
        }
    }

    [Fact]
    public async Task Forget_DropsTheQueueAndItsFile()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        await _store!.FlushAsync();
        Assert.True(_store.Exists(ChatQueueStore.Kind, Chat));

        await svc.ForgetAsync(Chat);
        await _store.FlushAsync();
        Assert.False(_store.Exists(ChatQueueStore.Kind, Chat));
        Assert.Empty(svc.Snapshot(Chat).Items);
    }

    /// <summary>A daemon left "earlier" in the chat's queue, and the next one cannot read that file until the returned action is called.</summary>
    private async Task<(ChatQueueService Next, Action Release)> StartedWithAHeldFile()
    {
        var held = true;
        _store = new TranscriptStore(_dir, openRead: path =>
        {
            if (held && path.EndsWith(".jsonl", StringComparison.Ordinal)) throw new IOException("held by a scanner");
            Interlocked.Increment(ref _opened);
            return SharedFile.OpenRead(path);
        });
        await new ChatQueueStore(_store).SaveAsync(Chat, [new ChatQueueItem { Id = "e", Text = "earlier" }]);
        var next = NewService(persistent: true);
        Assert.Equal(0, next.LoadRecovered());
        return (next, () => held = false);
    }

    private int _opened;

    private Task ShownLater(ChatQueueService svc, string chat, params string[] texts) => WaitFor(() =>
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        return Texts(svc.Snapshot(chat)).SequenceEqual(texts) && !svc.IsBehindForTests(chat);
    });

    /// <summary>The next prompt used to be written over the prompts in a file that could not be read at start.</summary>
    [Fact]
    public async Task AQueueFileThatCannotBeReadAtStart_IsNotOverwritten_AndItsPromptsComeBack()
    {
        var (next, release) = await StartedWithAHeldFile();
        using var _ = next;
        _agent.Running = true;

        var q = await next.ApplyAsync(Chat, "add", "later", null);
        Assert.Equal(["later"], Texts(q));
        Assert.True(q.NotSaved);
        Assert.Equal(ChatQueueService.UnreadProblem, q.SaveProblem);

        release();
        Assert.Equal([Chat + ":earlier"], OnDisk());
        await ShownLater(next, Chat, "earlier", "later");
        Assert.Equal(ChatQueuePauses.ReadLate, next.Snapshot(Chat).Paused);
        Assert.Equal([Chat + ":earlier", Chat + ":later"], OnDisk());
        await EndTurn(next, AgentTurnOutcomes.Done);
        Assert.Empty(_agent.Sent); // the user looks first
    }

    [Fact]
    public async Task AQueueReadLate_ThatNobodyTouched_IsAsIfReadAtStart()
    {
        var (next, release) = await StartedWithAHeldFile();
        using var _ = next;
        release();
        await ShownLater(next, Chat, "earlier");
        Assert.Equal(ChatQueuePauses.Restored, next.Snapshot(Chat).Paused);

        await next.AdoptAsync("new-chat", Chat, contextRestored: true);
        Assert.Equal(["earlier"], _agent.Sent);
    }

    /// <summary>The chat is restarted before its file could be read, and the window closes the one it replaced.</summary>
    [Fact]
    public async Task ARestartedChat_GetsThePrompts_ThatCouldNotBeReadBefore()
    {
        var (next, release) = await StartedWithAHeldFile();
        using var _ = next;
        Assert.True(next.MayHave(Chat));
        await next.AdoptAsync("new-chat", Chat, contextRestored: true);
        await next.ForgetAsync(Chat);

        release();
        Assert.Equal([Chat + ":earlier"], OnDisk());
        await ShownLater(next, "new-chat", "earlier");
        Assert.Equal(ChatQueuePauses.ReadLate, next.Snapshot("new-chat").Paused);
        Assert.Equal(["new-chat:earlier"], OnDisk());
        Assert.Empty(_agent.Sent);
    }

    [SkippableFact]
    public async Task AClosedChat_WhoseFileCouldNotBeRead_StaysClosed()
    {
        Skip.If(!OperatingSystem.IsWindows() && Environment.UserName == "root", "root ignores directory permissions");
        var (next, release) = await StartedWithAHeldFile();
        using var _ = next;
        var letGo = KeepFromBeingDeleted(_store!.PathFor(ChatQueueStore.Kind, Chat));
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => next.ForgetAsync(Chat));
            release();
            var before = Volatile.Read(ref _opened);
            // Read a second time, so the first has done all it does.
            await WaitFor(() =>
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                return Volatile.Read(ref _opened) >= before + 2;
            });
            Assert.Empty(next.Snapshot(Chat).Items);
        }
        finally { letGo(); }
        await WaitFor(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return !_store.Exists(ChatQueueStore.Kind, Chat);
        });
        Assert.Empty(next.Snapshot(Chat).Items);
    }

    /// <summary>The file can be read and not deleted, until the returned action is called.</summary>
    private static Action KeepFromBeingDeleted(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return hold.Dispose;
        }
        var folder = Path.GetDirectoryName(path)!;
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return () => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, mode); };
    }

    /// <summary>Makes every write of this chat's queue file fail, on every system, until the folder is removed.</summary>
    private string BlockWrites(string chat)
    {
        var inTheWay = _store!.PathFor(ChatQueueStore.Kind, chat) + ".tmp";
        Directory.CreateDirectory(inTheWay);
        return inTheWay;
    }

    [Fact]
    public async Task APromptThatCouldNotBeSaved_IsKept_SaidToBeUnsaved_AndSavedLater()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var inTheWay = BlockWrites(Chat);

        var q = await svc.ApplyAsync(Chat, "add", "a", null);
        Assert.Equal(["a"], Texts(q));
        Assert.True(q.NotSaved);
        Assert.True((bool)q.ToWire()["notSaved"]!);

        Directory.Delete(inTheWay);
        await SavedLater(svc, Chat);
        await WaitFor(() => !LastPublished().NotSaved); // the window is told
        Assert.Equal("a", Assert.Single(Assert.Single(new ChatQueueStore(_store!).LoadAll()).Items).Text);
    }

    /// <summary>One failed retry is followed by another; an edit made meanwhile is what ends up on disk.</summary>
    [Fact]
    public async Task TheSaveIsTriedAgain_UntilItLands_WithTheQueueAsItIsThen()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var inTheWay = BlockWrites(Chat);
        var id = Id(await svc.ApplyAsync(Chat, "add", "a", null), 0);
        _time.Advance(TimeSpan.FromSeconds(2));
        await svc.ApplyAsync(Chat, "edit", "a, revised", id);
        Assert.True(svc.Snapshot(Chat).NotSaved);

        Directory.Delete(inTheWay);
        await WaitFor(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(60));
            return !svc.Snapshot(Chat).NotSaved;
        });
        Assert.Equal("a, revised", Assert.Single(Assert.Single(new ChatQueueStore(_store!).LoadAll()).Items).Text);
    }

    /// <summary>The recovered chat's file is the only copy on disk until the new chat's is written.</summary>
    [Fact]
    public async Task ARestartedChat_KeepsTheOldFile_UntilItsOwnIsWritten()
    {
        _store = new TranscriptStore(_dir);
        await new ChatQueueStore(_store).SaveAsync("old-chat", [new ChatQueueItem { Id = "q", Text = "next" }]);
        using var svc = NewService(persistent: true);
        svc.LoadRecovered();
        var inTheWay = BlockWrites("new-chat");

        await svc.AdoptAsync("new-chat", "old-chat", contextRestored: false);
        Assert.True(svc.IsBehindForTests("new-chat"));
        Assert.False(svc.Snapshot("new-chat").NotSaved); // a restart brings it back, under the old id
        Assert.True(_store.Exists(ChatQueueStore.Kind, "old-chat"));

        Directory.Delete(inTheWay);
        await SavedLater(svc, "new-chat");
        var (chat, items, _) = Assert.Single(new ChatQueueStore(_store).LoadAll());
        Assert.Equal(("new-chat", "next"), (chat, Assert.Single(items).Text));
    }

    /// <summary>A chat restarted under "new-chat" while the write under that id fails: "next" is on disk under "old-chat" only.</summary>
    private async Task<(ChatQueueService Svc, string InTheWay)> RestartedButNotSaved(bool contextRestored)
    {
        _store = new TranscriptStore(_dir);
        await new ChatQueueStore(_store).SaveAsync("old-chat", [new ChatQueueItem { Id = "q", Text = "next" }]);
        var svc = NewService(persistent: true);
        svc.LoadRecovered();
        var inTheWay = BlockWrites("new-chat");
        await svc.AdoptAsync("new-chat", "old-chat", contextRestored);
        return (svc, inTheWay);
    }

    private ChatQueueSnapshot LastPublished() { lock (_published) return _published[^1].Queue; }

    private Task SavedLater(ChatQueueService svc, string chat) => WaitFor(() =>
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        return !svc.IsBehindForTests(chat);
    });

    private List<string> OnDisk() => [.. new ChatQueueStore(_store!).LoadAll().SelectMany(c => c.Items.Select(i => c.ChatId + ":" + i.Text)).Order()];

    /// <summary>The window closes the chat it replaced; its file is the only copy of the prompts by then.</summary>
    [Fact]
    public async Task ClosingTheReplacedChat_KeepsItsFile_WhileTheNewOneIsNotWritten()
    {
        var (svc, inTheWay) = await RestartedButNotSaved(contextRestored: false);
        using var _ = svc;

        await svc.ForgetAsync("old-chat");
        Assert.Equal(["old-chat:next"], OnDisk());

        Directory.Delete(inTheWay);
        await SavedLater(svc, "new-chat");
        Assert.Equal(["new-chat:next"], OnDisk());
    }

    /// <summary>A chat restarted a second time: the file its first restart wrote is now the only copy.</summary>
    [Fact]
    public async Task ARestartedChat_RestartedAgain_KeepsTheFileOfTheLastRestart()
    {
        var (svc, inTheWay) = await RestartedButNotSaved(contextRestored: false);
        using var _ = svc;
        Directory.Delete(inTheWay);
        await SavedLater(svc, "new-chat");
        Assert.Equal(["new-chat:next"], OnDisk());

        inTheWay = BlockWrites("third-chat");
        await svc.AdoptAsync("third-chat", "new-chat", contextRestored: false);
        Assert.True(svc.IsBehindForTests("third-chat"));
        await svc.ForgetAsync("new-chat");
        Assert.Equal(["new-chat:next"], OnDisk());

        Directory.Delete(inTheWay);
        await SavedLater(svc, "third-chat");
        Assert.Equal(["third-chat:next"], OnDisk());
    }

    /// <summary>Closing the chat itself ends every file it has.</summary>
    [Fact]
    public async Task ClosingTheNewChat_EndsTheOldFileToo()
    {
        var (svc, _) = await RestartedButNotSaved(contextRestored: false);
        using var end = svc;
        await svc.ForgetAsync("new-chat");
        Assert.Empty(OnDisk());
        Assert.Empty(svc.Snapshot("new-chat").Items);
    }

    /// <summary>Sent while the old file still lists it, a restart would bring it back to be sent again.</summary>
    [Fact]
    public async Task ARestartedChat_SendsOnce_ByItself_AndOnlyWhenNoOldFileListsThePrompt()
    {
        var oldFile = true;
        _agent.Starting = () => oldFile = _store!.Exists(ChatQueueStore.Kind, "old-chat");
        var (svc, inTheWay) = await RestartedButNotSaved(contextRestored: true);
        using var _ = svc;
        Assert.Empty(_agent.Sent);
        Assert.Equal(ChatQueuePauses.NotSaved, svc.Snapshot("new-chat").Paused);

        // The new file can be written, the old one cannot be deleted yet.
        var heldOld = Path.ChangeExtension(_store!.PathFor(ChatQueueStore.Kind, "old-chat"), ".archive");
        Directory.CreateDirectory(heldOld);
        Directory.Delete(inTheWay);
        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitFor(() => _store.Exists(ChatQueueStore.Kind, "new-chat"));
        Assert.Empty(_agent.Sent);

        Directory.Delete(heldOld);
        await SavedLater(svc, "new-chat");
        await WaitFor(() => _agent.Sent.Count > 0);
        Assert.Equal(["next"], _agent.Sent);
        Assert.False(oldFile);
        Assert.Null(svc.Snapshot("new-chat").Paused);
    }

    /// <summary>The server ended after the new file was written and before the old one was deleted: the prompt used to be in both chats.</summary>
    [Fact]
    public async Task ACrashBetweenTheTwoFiles_LeavesThePromptInTheNewChatOnly()
    {
        var (svc, inTheWay) = await RestartedButNotSaved(contextRestored: false);
        Directory.Delete(inTheWay);
        await SavedLater(svc, "new-chat");
        svc.Dispose();
        // As if the server had ended before the delete, with something in the way of the next one's.
        await new ChatQueueStore(_store!).SaveAsync("old-chat", [new ChatQueueItem { Id = "q", Text = "next" }]);
        var heldOld = Path.ChangeExtension(_store!.PathFor(ChatQueueStore.Kind, "old-chat"), ".archive");
        Directory.CreateDirectory(heldOld);
        Assert.Equal(["new-chat:next", "old-chat:next"], OnDisk());

        using var next = NewService(persistent: true);
        Assert.Equal(1, next.LoadRecovered());
        Assert.Empty(next.Snapshot("old-chat").Items);
        Assert.Equal(["next"], Texts(next.Snapshot("new-chat")));
        // Closing the replaced chat ends nothing of the new one's.
        await next.ForgetAsync("old-chat");
        await next.ApplyAsync("new-chat", "resume", null, null);
        Assert.Empty(_agent.Sent); // not while the copy is there

        Directory.Delete(heldOld);
        await SavedLater(next, "new-chat");
        await WaitFor(() => _agent.Sent.Count > 0);
        Assert.Equal(["next"], _agent.Sent);
        Assert.False(_store.Exists(ChatQueueStore.Kind, "old-chat"));
    }

    private static ChatQueueItem Item(string id) => new() { Id = id, Text = id };

    /// <summary>The new file goes on naming the old id after that file is gone, and another chat can get the id.</summary>
    [Fact]
    public async Task AFormerId_ThatAnotherChatHasNow_KeepsThatChatsPrompts()
    {
        _store = new TranscriptStore(_dir);
        var files = new ChatQueueStore(_store);
        await files.SaveAsync("new-chat", [Item("next")], formerIds: ["old-chat"]);
        await files.SaveAsync("old-chat", [Item("other")]);

        using var svc = NewService(persistent: true);
        Assert.Equal(2, svc.LoadRecovered());
        await svc.AdoptAsync("newest-chat", "new-chat", contextRestored: true);
        Assert.Equal(["next"], _agent.Sent);
        Assert.Equal(["other"], Texts(svc.Snapshot("old-chat")));
        Assert.Equal(["old-chat:other"], OnDisk());
    }

    /// <summary>A chat that got its first id back: each file names the other.</summary>
    [Fact]
    public async Task OfTwoFilesThatNameEachOther_TheLaterIsTheQueue()
    {
        _store = new TranscriptStore(_dir);
        var files = new ChatQueueStore(_store);
        await files.SaveAsync("b", [Item("next")], formerIds: ["a"]);
        await Task.Delay(20); // the files' own clock is the computer's
        await files.SaveAsync("a", [Item("next")], formerIds: ["b"]);

        using var svc = NewService(persistent: true);
        Assert.Equal(1, svc.LoadRecovered());
        await SavedLater(svc, "a");
        Assert.Equal(["a:next"], OnDisk());
    }

    /// <summary>The new chat's file is read at start, and the one it names cannot be. Only its prompts say whose it is.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFormerIdsFile_ReadLate_IsACopy_OnlyWhenItListsTheSamePrompt(bool copy)
    {
        string? held = null;
        _store = new TranscriptStore(_dir, openRead: path => path == held ? throw new IOException("held by a scanner") : SharedFile.OpenRead(path));
        var files = new ChatQueueStore(_store);
        await files.SaveAsync("old-chat", [Item(copy ? "next" : "other")]);
        await files.SaveAsync("new-chat", [Item("next")], formerIds: ["old-chat"]);
        held = _store.PathFor(ChatQueueStore.Kind, "old-chat");

        using var svc = NewService(persistent: true);
        Assert.Equal(1, svc.LoadRecovered());
        await svc.AdoptAsync("newest-chat", "new-chat", contextRestored: true);
        Assert.Empty(_agent.Sent);

        held = null;
        await SavedLater(svc, "newest-chat");
        await WaitFor(() => _agent.Sent.Count > 0);
        Assert.Equal(["next"], _agent.Sent);
        string[] others = copy ? [] : ["other"];
        await ShownLater(svc, "old-chat", others);
        Assert.Equal(others.Select(o => "old-chat:" + o), OnDisk());
    }

    /// <summary>Closing the new chat meanwhile must not end what may be another chat's.</summary>
    [Fact]
    public async Task ClosingAChat_KeepsAFormerIdsFile_ThatCouldNotBeReadYet()
    {
        string? held = null;
        _store = new TranscriptStore(_dir, openRead: path => path == held ? throw new IOException("held by a scanner") : SharedFile.OpenRead(path));
        var files = new ChatQueueStore(_store);
        await files.SaveAsync("old-chat", [Item("other")]);
        await files.SaveAsync("new-chat", [Item("next")], formerIds: ["old-chat"]);
        held = _store.PathFor(ChatQueueStore.Kind, "old-chat");
        using var svc = NewService(persistent: true);
        svc.LoadRecovered();

        await svc.ForgetAsync("new-chat");
        held = null;
        await ShownLater(svc, "old-chat", "other");
        Assert.Equal(["old-chat:other"], OnDisk());
    }

    /// <summary>A store that cannot read the queue files of <paramref name="held"/>.</summary>
    private ChatQueueStore FilesHeld(HashSet<string> held)
    {
        _store = new TranscriptStore(_dir, openRead: path =>
        {
            lock (held) if (held.Any(id => _store!.PathFor(ChatQueueStore.Kind, id) == path)) throw new IOException("held by a scanner");
            return SharedFile.OpenRead(path);
        });
        return new ChatQueueStore(_store);
    }

    private static void Release(HashSet<string> held, string id) { lock (held) held.Remove(id); }

    /// <summary>The prompt leaves the new chat while the copy is unread, and the server ends: the next one must not send the copy by itself.</summary>
    [Fact]
    public async Task APromptThatLeftTheQueue_WhileItsCopyWasUnread_IsAskedAboutAfterTheNextRestart()
    {
        HashSet<string> held = ["old-chat"];
        var files = FilesHeld(held);
        await files.SaveAsync("old-chat", [Item("next")]);
        await files.SaveAsync("new-chat", [Item("next")], formerIds: ["old-chat"]);
        using (var svc = NewService(persistent: true))
        {
            Assert.Equal(1, svc.LoadRecovered());
            await svc.ApplyAsync("new-chat", "remove", null, "next");
        }

        Release(held, "old-chat");
        using var next = NewService(persistent: true);
        next.LoadRecovered();
        Assert.Equal(ChatQueuePauses.MaybeSent, next.Snapshot("old-chat").Paused);
        await next.AdoptAsync("newest-chat", "old-chat", contextRestored: true);
        Assert.Empty(_agent.Sent);
    }

    /// <summary>Neither file can be read at start, and the chat is restarted once more before the new one can.</summary>
    [Fact]
    public async Task ACopy_IsStillKnown_AfterTheChatWasRestartedBeforeItsFileWasRead()
    {
        HashSet<string> held = ["old-chat", "new-chat"];
        var files = FilesHeld(held);
        await files.SaveAsync("old-chat", [Item("next")]);
        await files.SaveAsync("new-chat", [Item("next")], formerIds: ["old-chat"]);
        using var svc = NewService(persistent: true);
        Assert.Equal(0, svc.LoadRecovered());
        await svc.AdoptAsync("newest-chat", "new-chat", contextRestored: true);

        Release(held, "new-chat");
        await WaitFor(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return Texts(svc.Snapshot("newest-chat")).SequenceEqual(["next"]);
        });
        await svc.ApplyAsync("newest-chat", "resume", null, null);
        Assert.Empty(_agent.Sent); // the copy is still there

        Release(held, "old-chat");
        await SavedLater(svc, "newest-chat");
        await WaitFor(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return _agent.Sent.Count > 0;
        });
        Assert.Equal(["next"], _agent.Sent);
        Assert.Empty(svc.Snapshot("old-chat").Items);
        await WaitFor(() => OnDisk().Count == 0); // the sent prompt leaves the file just after the send
    }

    /// <summary>A chat that got its first id back: the later file holds more than the one read first.</summary>
    [Fact]
    public async Task WhatOnlyTheCopyLists_IsKept_AndAskedAbout()
    {
        HashSet<string> held = ["b"];
        var files = FilesHeld(held);
        await files.SaveAsync("a", [Item("next")], formerIds: ["b"]);
        await files.SaveAsync("b", [Item("next"), Item("later")], formerIds: ["a"]);
        using var svc = NewService(persistent: true);
        Assert.Equal(1, svc.LoadRecovered());

        Release(held, "b");
        await ShownLater(svc, "a", "later", "next");
        Assert.Equal(ChatQueuePauses.MaybeSent, svc.Snapshot("a").Paused);
        Assert.Equal(["a:later", "a:next"], OnDisk());
    }

    /// <summary>The other way round: the old file was read and its prompt sent before the new one could be read.</summary>
    [Fact]
    public async Task AQueueReadLate_WhosePromptAnotherChatHadAndSent_AsksBeforeSendingItAgain()
    {
        string? held = null;
        _store = new TranscriptStore(_dir, openRead: path => path == held ? throw new IOException("held by a scanner") : SharedFile.OpenRead(path));
        var files = new ChatQueueStore(_store);
        await files.SaveAsync("old-chat", [Item("next")]);
        await files.SaveAsync("new-chat", [Item("next")], formerIds: ["old-chat"]);
        held = _store.PathFor(ChatQueueStore.Kind, "new-chat");
        using var svc = NewService(persistent: true);
        svc.LoadRecovered();
        await svc.AdoptAsync("newest-chat", "old-chat", contextRestored: true);
        Assert.Equal(["next"], _agent.Sent);

        held = null;
        await ShownLater(svc, "new-chat", "next");
        Assert.Equal([ChatQueueStates.Uncertain], States(svc.Snapshot("new-chat")));
        Assert.Equal(ChatQueuePauses.MaybeSent, svc.Snapshot("new-chat").Paused);
        Assert.Equal(["next"], _agent.Sent);
    }

    /// <summary>A new prompt under an id another chat still has its prompts under does not write over them.</summary>
    [Fact]
    public async Task AnOldIdUsedAgain_WaitsForTheChatThatStillNeedsItsFile()
    {
        _agent.Running = true;
        var (svc, inTheWay) = await RestartedButNotSaved(contextRestored: false);
        using var _ = svc;

        Assert.True((await svc.ApplyAsync("old-chat", "add", "other", null)).NotSaved);
        Assert.Equal(["old-chat:next"], OnDisk());

        Directory.Delete(inTheWay);
        await SavedLater(svc, "new-chat");
        await SavedLater(svc, "old-chat");
        Assert.Equal(["new-chat:next", "old-chat:other"], OnDisk());
    }

    /// <summary>Send now on a stopped queue that could not be saved: once it is, the queue is still the user's to resume.</summary>
    [Fact]
    public async Task AStoppedQueue_IsNotSentByTheLaterSave()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var id = Id(await svc.ApplyAsync(Chat, "add", "a", null), 0);
        await svc.OnUserStopAsync(Chat);
        _agent.Running = false;
        var inTheWay = BlockWrites(Chat);
        Assert.Equal(ChatQueuePauses.NotSaved, (await svc.ApplyAsync(Chat, "sendNow", null, id)).Paused);

        Directory.Delete(inTheWay);
        await SavedLater(svc, Chat);
        await WaitFor(() => LastPublished().SaveProblem is null); // said after it was decided what goes
        Assert.Empty(_agent.Sent);
        Assert.Equal(ChatQueuePauses.Stopped, svc.Snapshot(Chat).Paused);
        await svc.ApplyAsync(Chat, "resume", null, null);
        Assert.Equal(["a"], _agent.Sent);
    }

    /// <summary>"Send anyway" is about the prompt that was asked for: the rest of a queue the user stopped stays stopped.</summary>
    [Fact]
    public async Task SendAnyway_InAStoppedQueue_SendsOnlyThePromptAskedFor()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var id = Id(await svc.ApplyAsync(Chat, "add", "a", null), 0);
        await svc.ApplyAsync(Chat, "add", "b", null);
        await svc.OnUserStopAsync(Chat);
        _agent.Running = false;
        BlockWrites(Chat);
        Assert.Equal(ChatQueuePauses.NotSaved, (await svc.ApplyAsync(Chat, "sendNow", null, id)).Paused);

        // Not taken and then left lying: a stopped queue sends nothing when the turn ends.
        _agent.Running = true;
        await Assert.ThrowsAsync<ChatQueueRefusedException>(() => svc.ApplyAsync(Chat, "sendUnsaved", null, null));
        Assert.True(svc.Snapshot(Chat).CanSendUnsaved);
        _agent.Running = false;

        await svc.ApplyAsync(Chat, "sendUnsaved", null, null);
        Assert.Equal(["a"], _agent.Sent);
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(["a"], _agent.Sent);
        Assert.Equal(ChatQueuePauses.Stopped, svc.Snapshot(Chat).Paused);
    }

    /// <summary>The new file takes it, only the old one cannot go: pressing it works there too.</summary>
    [Fact]
    public async Task SendAnyway_WhileOnlyTheOldFileIsHeld_SendsThePrompt()
    {
        var (svc, inTheWay) = await RestartedButNotSaved(contextRestored: true);
        using var _ = svc;
        Directory.CreateDirectory(Path.ChangeExtension(_store!.PathFor(ChatQueueStore.Kind, "old-chat"), ".archive"));
        Directory.Delete(inTheWay);
        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitFor(() => _store.Exists(ChatQueueStore.Kind, "new-chat"));
        Assert.Empty(_agent.Sent);

        await svc.ApplyAsync("new-chat", "sendUnsaved", null, null);
        Assert.Equal(["next"], _agent.Sent);
    }

    [Fact]
    public async Task ARemovalThatCouldNotBeSaved_DoesNotSayTheOtherPromptsWouldBeLost()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var id = Id(await svc.ApplyAsync(Chat, "add", "a", null), 0);
        await svc.ApplyAsync(Chat, "add", "b", null);
        var inTheWay = BlockWrites(Chat);
        Assert.False((await svc.ApplyAsync(Chat, "remove", null, id)).NotSaved);
        Assert.True(svc.IsBehindForTests(Chat));
        Directory.Delete(inTheWay);
        await SavedLater(svc, Chat);
        Assert.Equal([Chat + ":b"], OnDisk());
    }

    /// <summary>The queue tries again itself; whoever waits for another transcript is not told that its own failed.</summary>
    [Fact]
    public async Task AQueueThatCouldNotBeSaved_DoesNotFailTheNextFlush()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        BlockWrites(Chat);
        await svc.ApplyAsync(Chat, "add", "a", null);
        await _store!.FlushAsync().WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>The next daemon reads the file: it is not handed over behind, and not written or sent from after that.</summary>
    [Fact]
    public async Task ALiveUpgrade_WaitsForTheSave_AndAfterItNothingIsWrittenOrSent()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var inTheWay = BlockWrites(Chat);
        await svc.ApplyAsync(Chat, "add", "a", null);

        Assert.False(svc.HoldWrites(TestTimeouts.Hang)); // refused: this daemon carries on
        svc.ResumeWrites();
        Assert.True(svc.Snapshot(Chat).NotSaved);

        Directory.Delete(inTheWay);
        Assert.True(svc.HoldWrites(TestTimeouts.Hang));
        Assert.Equal([Chat + ":a"], OnDisk());
        _time.Advance(TimeSpan.FromMinutes(5));
        await EndTurn(svc, AgentTurnOutcomes.Done);
        await svc.ApplyAsync(Chat, "add", "b", null);
        Assert.Empty(_agent.Sent);
        Assert.Equal([Chat + ":a"], OnDisk());

        svc.ResumeWrites();
        await WaitFor(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return _agent.Sent.Count > 0 && !svc.IsBehindForTests(Chat);
        });
        Assert.Equal(["a"], _agent.Sent);
        await WaitFor(() => OnDisk() is [Chat + ":b"]);
    }

    /// <summary>A disk that stays full must not end the conversation: the user is told why nothing goes and may send all the same.</summary>
    [Fact]
    public async Task WhileNothingCanBeSaved_TheUserMaySendAnyway_AndTheNextPromptsGoToo()
    {
        using var svc = NewService(persistent: true);
        var inTheWay = BlockWrites(Chat);
        var q = await svc.ApplyAsync(Chat, "add", "a", null);
        Assert.Empty(_agent.Sent);
        Assert.Equal(ChatQueuePauses.NotSaved, q.Paused);
        Assert.True((bool)q.ToWire()["canSendUnsaved"]!);
        Assert.False(string.IsNullOrEmpty((string?)q.ToWire()["saveProblem"]));

        await svc.ApplyAsync(Chat, "sendUnsaved", null, null);
        Assert.Equal(["a"], _agent.Sent);
        await svc.ApplyAsync(Chat, "add", "b", null);
        Assert.NotNull(svc.NotSaved(TimeSpan.Zero)); // a live upgrade still waits
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(["a", "b"], _agent.Sent);
        Assert.Null(svc.Snapshot(Chat).Paused);

        // Once a save has worked, the next failure is asked about again.
        Directory.Delete(inTheWay);
        await svc.ApplyAsync(Chat, "add", "c", null);
        Assert.Null(svc.NotSaved(TimeSpan.Zero));
        BlockWrites(Chat);
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(ChatQueuePauses.NotSaved, svc.Snapshot(Chat).Paused);
        Assert.Equal(["a", "b"], _agent.Sent);
    }

    /// <summary>Pressed just after the save landed: the prompt went by itself, once.</summary>
    [Fact]
    public async Task SendAnyway_AfterTheSave_SendsNothingTwice()
    {
        using var svc = NewService(persistent: true);
        var inTheWay = BlockWrites(Chat);
        await svc.ApplyAsync(Chat, "add", "a", null);
        Directory.Delete(inTheWay);
        await SavedLater(svc, Chat);
        await WaitFor(() => _agent.Sent.Count > 0);
        await svc.ApplyAsync(Chat, "sendUnsaved", null, null);
        await EndTurn(svc, AgentTurnOutcomes.Done);
        Assert.Equal(["a"], _agent.Sent);
    }

    /// <summary>"Send anyway" does not reach past a live upgrade: the next daemon reads the files.</summary>
    [Fact]
    public async Task SendAnyway_WhileTheNextDaemonTakesOver_SendsNothing()
    {
        using var svc = NewService(persistent: true);
        BlockWrites(Chat);
        await svc.ApplyAsync(Chat, "add", "a", null);
        Assert.False(svc.HoldWrites(TestTimeouts.Hang));
        await svc.ApplyAsync(Chat, "sendUnsaved", null, null);
        Assert.Empty(_agent.Sent);
    }

    /// <summary>Saved by the last try before a hand-over that then failed: this daemon still owes the prompt its sending.</summary>
    [Fact]
    public async Task APromptSavedDuringAFailedUpgrade_IsSentAfterIt()
    {
        using var svc = NewService(persistent: true);
        var inTheWay = BlockWrites(Chat);
        await svc.ApplyAsync(Chat, "add", "a", null);
        Directory.Delete(inTheWay);
        Assert.True(svc.HoldWrites(TestTimeouts.Hang));
        Assert.Empty(_agent.Sent);

        svc.ResumeWrites();
        await WaitFor(() => _agent.Sent.Count > 0);
        await WaitFor(() => LastPublished() is { Paused: null, NotSaved: false });
        Assert.Equal(["a"], _agent.Sent);
    }

    /// <summary>A closed chat whose file is held goes from the disk later, or the next daemon would bring its prompts back.</summary>
    [Fact]
    public async Task AClosedChat_WhoseFileIsHeld_IsDeletedLater()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        var held = Path.ChangeExtension(_store!.PathFor(ChatQueueStore.Kind, Chat), ".archive");
        Directory.CreateDirectory(held);
        await Assert.ThrowsAnyAsync<Exception>(() => svc.ForgetAsync(Chat));

        Directory.Delete(held);
        await File.WriteAllTextAsync(held, "older prompts"); // only another try takes it away
        await WaitFor(() =>
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            return !File.Exists(held) && !_store.Exists(ChatQueueStore.Kind, Chat);
        });
    }

    /// <summary>A later chat had the closed chat's id and was restarted: the file under that id is the only copy of its prompts.</summary>
    [Fact]
    public async Task AClosedChatsLateDelete_KeepsTheFileALaterChatStillNeeds()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        var held = Path.ChangeExtension(_store!.PathFor(ChatQueueStore.Kind, Chat), ".archive");
        Directory.CreateDirectory(held);
        await Assert.ThrowsAnyAsync<Exception>(() => svc.ForgetAsync(Chat));
        Directory.Delete(held);

        await svc.ApplyAsync(Chat, "add", "b", null);
        var inTheWay = BlockWrites("new-chat");
        await svc.AdoptAsync("new-chat", Chat, contextRestored: false);
        svc.SaveBeforeStop(TestTimeouts.Hang); // the late delete runs here
        Assert.Equal([Chat + ":b"], OnDisk());

        Directory.Delete(inTheWay);
        await SavedLater(svc, "new-chat");
        Assert.Equal(["new-chat:b"], OnDisk());
    }

    /// <summary>The next daemon would show the closed chat's prompts again, so its file is tried once more before that.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AClosedChat_WhoseFileWasHeld_IsDeletedBeforeTheNextDaemonReads(bool liveUpgrade)
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        await svc.ApplyAsync(Chat, "add", "a", null);
        var held = Path.ChangeExtension(_store!.PathFor(ChatQueueStore.Kind, Chat), ".archive");
        Directory.CreateDirectory(held);
        await Assert.ThrowsAnyAsync<Exception>(() => svc.ForgetAsync(Chat));

        Assert.Null(svc.NotSaved(TestTimeouts.Hang)); // still held: it keeps no upgrade waiting
        Directory.Delete(held);
        await File.WriteAllTextAsync(held, "older prompts");
        if (liveUpgrade) Assert.Null(svc.NotSaved(TestTimeouts.Hang));
        else svc.SaveBeforeStop(TestTimeouts.Hang);
        Assert.False(File.Exists(held));
        Assert.Empty(OnDisk());
    }

    [Fact]
    public void WhyASaveFailed_IsSaidInFixedWords()
    {
        Assert.Equal("BeagleTerm is not allowed to write in its data folder", ChatQueueService.ProblemOf(new UnauthorizedAccessException("/secret/path")));
        Assert.DoesNotContain("/secret", ChatQueueService.ProblemOf(new IOException("/secret/path")));
        var full = new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
        Assert.Equal("the disk is full", ChatQueueService.ProblemOf(full));
    }

    /// <summary>Both chat surfaces are asked before the next daemon reads their files.</summary>
    [Fact]
    public void BothSurfaces_TakePartInALiveUpgrade()
    {
        Assert.True(typeof(IHandoverParticipant).IsAssignableFrom(typeof(AcpRpcHandler)));
        Assert.True(typeof(IHandoverParticipant).IsAssignableFrom(typeof(ProcessRpcHandler)));
    }

    [Fact]
    public async Task AStop_TriesOnceMore()
    {
        using var svc = NewService(persistent: true);
        _agent.Running = true;
        var inTheWay = BlockWrites(Chat);
        await svc.ApplyAsync(Chat, "add", "a", null);
        Directory.Delete(inTheWay);
        svc.SaveBeforeStop(TestTimeouts.Hang);
        Assert.Equal([Chat + ":a"], OnDisk());
    }

    /// <summary>For work a timer started on the thread pool: polled, bounded, never a fixed sleep.</summary>
    private static async Task WaitFor(Func<bool> condition)
    {
        using var cts = TestTimeouts.HangToken();
        while (!condition())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(5, cts.Token);
        }
    }
}
