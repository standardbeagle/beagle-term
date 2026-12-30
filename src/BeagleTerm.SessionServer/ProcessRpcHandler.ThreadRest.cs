using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A finished thread gives its memory back (docs/design/chat-threads.md §4.3). Its CLI is stopped once the agent has said
/// itself that it is done and nothing it started or asked is open; the transcript, the resume record and the queue stay.
/// The next message starts the CLI again with <c>--resume</c>, under the same process id, and is sent once the CLI answers.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private readonly ClaudeThreadRests _rests = new();
    private readonly Lock _restTimerGate = new();
    // Both under _restTimerGate.
    private ITimer? _restTimer;
    private bool _restTimerOver;
    private int _restTicking;

    /// <summary>How long a thread stays finished before it is stopped.</summary>
    internal TimeSpan ThreadRestAfter { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a started CLI may stay silent before the start counts as failed.</summary>
    internal TimeSpan ThreadWakeTimeout { get; set; } = TimeSpan.FromSeconds(60);

    internal static readonly TimeSpan ThreadRestTick = TimeSpan.FromSeconds(15);

    /// <summary>What the timer of the looks runs on. Apart from <see cref="ActivityClock"/>: a test that moves that one makes its looks itself.</summary>
    internal TimeProvider ThreadRestClock { get; set; } = TimeProvider.System;

    /// <summary>Whether something the terminal posted still waits for the user (the notice and surface stores know).</summary>
    internal Func<string, bool> HasOpenQuestion { get; set; } = _ => false;

    internal ClaudeThreadRests ThreadRestsForTest => _rests;

    /// <summary>The threads that rest, or are on their way into it or out: each runs again under the same id.</summary>
    internal IReadOnlyCollection<string> RestingThreads() => _rests.ChatIds();

    /// <summary>Runs where a thread's CLI is about to be started again; what it throws is that start's failure.</summary>
    internal Action? BeforeWakeSpawnForTest { get; set; }

    /// <summary>The one count of agents running at once (§3.8). Unset: threads have no limit, and none is stopped when it is finished.</summary>
    internal IThreadSlots? ThreadSlots
    {
        get => _chatQueue.Slots;
        set
        {
            lock (_restTimerGate)
            {
                _chatQueue.Slots = value;
                if (value is null) StopRestTimer();
                else if (!_restTimerOver) _restTimer ??= StartRestTimer();
            }
        }
    }

    /// <summary>A slot may be free: messages waiting to become a thread, and threads waiting to start again, ask for it.</summary>
    internal void RetryWaitingThreads()
    {
        _chatQueue.RetryWaitingThreads();
        foreach (var chatId in _rests.WaitingForRoom()) WakeIfWaiting(chatId);
    }

    private Dictionary<string, object?>? RestWireOf(string processId) => _rests.WireOf(processId);

    /// <summary>Only while there are slots: a running timer holds this handler, and with it every terminal and screen it knows.</summary>
    private ITimer StartRestTimer() =>
        ThreadRestClock.CreateTimer(_ => _ = TickThreadRestsAsync(), null, ThreadRestTick, ThreadRestTick);

    private void StopRestTimer()
    {
        _restTimer?.Dispose();
        _restTimer = null;
    }

    /// <summary>Stops the timer for good: slots set later start none.</summary>
    private void EndRestTimer()
    {
        lock (_restTimerGate)
        {
            _restTimerOver = true;
            StopRestTimer();
        }
    }

    /// <summary>One look at every live thread: stops those that have been finished for <see cref="ThreadRestAfter"/>.</summary>
    internal async Task TickThreadRestsAsync()
    {
        if (Interlocked.Exchange(ref _restTicking, 1) == 1) return;
        try
        {
            if (ThreadSlots is not { } slots) return;
            // Taking over: what the last server kept of the threads' rest is not read yet, and without it each would count again.
            await slots.ServingAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var managed in LiveThreads())
            {
                var chatId = managed.Id;
                if (LookAtThread(chatId, slots) is not { Free: true, Finished: true }) continue;
                // As with the backlog's items, a finished one that has to stay up does not hold the next one back. Looked at again: it may have gone on.
                if (!_chatQueue.IsThread(chatId) || !await RestThreadAsync(managed).ConfigureAwait(false)) LookAtThread(chatId, slots, staysUp: true);
            }
            slots.KeepLive(id => TryGetLiveProcess(id, out _));
            RetryWaitingThreads();
        }
        catch (Exception ex) { RpcErrorScrub.LogFault("thread rest", ex); }
        finally { Volatile.Write(ref _restTicking, 0); }
    }

    /// <summary>A copy, or a thread that was resumed: it counts while it works, and is never stopped, for no chat lists it.</summary>
    private bool CameFromAnother(ManagedProcess chat) => _links.Get(ConversationOf(chat) ?? "")?.Parent is not null;

    /// <summary>The threads and copies whose CLI runs here. One on its way into its rest or out of it sees to its slot itself.</summary>
    private List<ManagedProcess> LiveThreads()
    {
        var threads = new List<ManagedProcess>();
        foreach (var chatId in _queuedChats.Keys)
            if (_rests.PhaseOf(chatId) is not (ClaudeRestPhase.Stopping or ClaudeRestPhase.Waking)
                && TryGetLiveProcess(chatId, out var managed) && (_chatQueue.IsThread(chatId) || CameFromAnother(managed))) threads.Add(managed);
        return threads;
    }

    /// <summary>One look at a time: what an older one saw is never written over a newer one. Taken before the slots' own lock.</summary>
    private readonly Lock _threadLooks = new();

    /// <summary>
    /// Moves a thread's kept slot on (<see cref="IThreadSlots.RestOf"/>), whichever server saw it rest first, and counts the thread unless
    /// its slot is free now, also one the user started again by hand. One that only waits gives its slot back at once: its CLI stays, and it
    /// counts again when it goes on. A finished one is to be stopped first, unless it <paramref name="staysUp"/>.
    /// </summary>
    private BacklogSlot? LookAtThread(string chatId, IThreadSlots slots, bool staysUp = false)
    {
        lock (_threadLooks)
        {
            BacklogSlot? slot = null;
            try
            {
                if (BacklogFactsOf(chatId) is not { } facts) return null; // it has ended meanwhile, and its slot went with it
                slot = BacklogSlot.Next(slots.RestOf(chatId), facts with { OpenQuestion = HasOpenQuestion(chatId) },
                    ActivityClock.GetUtcNow().UtcDateTime, ThreadRestAfter);
            }
            // Unread is not idle: it keeps its slot.
            catch (Exception ex) { RpcErrorScrub.LogFault("thread look", ex); }
            slots.KeepRest(chatId, slot);
            // Under the same lock as the look: a newer one that saw the thread go on is not undone.
            if (slot is not { Free: true }) slots.Hold(chatId);
            else if (staysUp || !slot.Finished) slots.Free(chatId);
            return slot;
        }
    }

    /// <summary>Nothing is known of the thread's rest any more: it ended, started, or was in the hands of a server that kept none.</summary>
    private void ForgetThreadRest(string chatId)
    {
        lock (_threadLooks) ThreadSlots?.KeepRest(chatId, null);
    }

    /// <summary>
    /// Counts every thread that needs its slot: right after a takeover, and before a start opens its terminal, when the slot of a
    /// thread that has gone on must not be taken for free any more.
    /// </summary>
    internal void LookAtThreads()
    {
        if (ThreadSlots is not { } slots) return;
        foreach (var managed in LiveThreads()) LookAtThread(managed.Id, slots);
    }

    /// <summary>Stops one finished thread's CLI. False when it could not be: then the thread simply runs on.</summary>
    internal async Task<bool> RestThreadAsync(ManagedProcess managed)
    {
        var chatId = managed.Id;
        if (_terminalHandovers.Holds(chatId) || _claudeQueue.AdoptionPendingFor(chatId) || _claudeQueue.HasPendingQuestion(chatId)
            || _claudeQueue.SessionIdOf(chatId) is not { } sessionId
            || _claudeQueue.SettingsOf(chatId) is not { } settings
            || !_sessionManagers.TryGetValue(managed.Model.SessionManagerId, out var sm)) return false;

        IReadOnlyList<string> argv = [managed.Model.Command, .. managed.Model.Args];
        if (ClaudeHandoverArgv.ForChat(argv, sessionId) is null) return false;
        var record = new ClaudeRestRecord
        {
            ChatId = chatId,
            SessionId = sessionId,
            SessionManagerId = sm.Id,
            Cwd = managed.LaunchCwd ?? sm.Cwd,
            Argv = argv,
            ExtraEnv = managed.LaunchEnv,
            Settings = settings,
            HolderClientId = managed.AttachedClientId,
        };

        // Under the queue's own gate, so no prompt of the queue is on its way; TryBeginRest does the same for a prompt a
        // window writes itself.
        var began = await _chatQueue.TryHoldEmptyAsync(chatId, () =>
        {
            if (!_rests.TryBegin(record)) return false;
            if (managed.TryBeginRest()) return true;
            _rests.Remove(chatId);
            return false;
        }).ConfigureAwait(false);
        if (!began) return false;

        managed.KeepsResumeOnExit = true;
        sm.SetResting(chatId, true);
        var ended = false;
        try
        {
            await managed.TerminateAsync().ConfigureAwait(false);
            await managed.ExitSettled.WaitAsync(HandoverExitTimeout, ActivityClock).ConfigureAwait(false);
            ended = true;
        }
        catch (Exception ex) { RpcErrorScrub.LogFault("thread rest stop", ex); }

        if (!ended)
        {
            // Its exit was never seen: what still runs keeps its input and its queue. An exit that comes later is an
            // ordinary one, with the resume record kept.
            _rests.Remove(chatId);
            sm.SetResting(chatId, false);
            managed.EndRest();
            await _chatQueue.ReleaseHoldAsync(chatId, ChatQueuePauses.Resting).ConfigureAwait(false);
            return false;
        }

        // The slot goes back before anyone can start the thread again: later, it would be the slot of that start.
        if (!_rests.TryMove(chatId, ClaudeRestPhase.Stopping, ClaudeRestPhase.Resting, _ => ThreadSlots?.Free(chatId))) return false;
        ServerLog.Log($"thread rest: {chatId} finished and was stopped");
        PublishRest(chatId, "resting", record.HolderClientId);
        // Something typed while it stopped.
        WakeIfWaiting(chatId);
        return true;
    }

    /// <summary>
    /// Starts a resting thread again when its queue holds something to send. <paramref name="resume"/>: the user pressed
    /// Resume (<see cref="ClaudeThreadRests.TryBeginWake"/>).
    /// </summary>
    private void WakeIfWaiting(string chatId, bool resume = false)
    {
        if (_rests.Get(chatId) is not { } rest) return;
        if (!_chatQueue.HasQueued(chatId))
        {
            if (_rests.NothingToSend(chatId, () => ThreadSlots?.Free(chatId))) SayWhyAtRest(chatId);
            return;
        }
        if (_rests.TryBeginWake(chatId, resume) is not { } wake) return;
        // Too early after a booking that failed: it waits, and the timer asks again.
        if (ActivityClock.GetUtcNow().UtcDateTime < rest.NotBefore) WaitForRoom(chatId, ChatQueuePauses.NoRoom);
        else if (ThreadSlots?.TryTake(chatId) is { } wait) WaitForRoom(chatId, wait);
        else _ = WakeThreadAsync(chatId, wake);
    }

    /// <summary>
    /// No room to start it: it stays stopped, its message stays in its queue, and the chat says why.
    /// <paramref name="hasSlot"/>: it has a slot it cannot use, and gives it back.
    /// </summary>
    private void WaitForRoom(string chatId, string wait, bool hasSlot = false)
    {
        if (_rests.TryWaitForRoom(chatId, wait, over => { if (hasSlot || over) ThreadSlots?.Free(chatId); }) is not { } news)
        {
            ThreadSlots?.Free(chatId); // closed meanwhile
            return;
        }
        if (news) SayWhyAtRest(chatId);
        // Removed while it asked for room.
        if (!_chatQueue.HasQueued(chatId)) WakeIfWaiting(chatId);
    }

    private void SayWhyAtRest(string chatId)
    {
        _chatQueue.Post(q => q.HoldAsync(chatId, () => _rests.HoldText(chatId)));
        PublishRest(chatId, "resting", _rests.Get(chatId)?.HolderClientId);
    }

    private async Task WakeThreadAsync(string chatId, int wake)
    {
        if (_rests.Get(chatId) is not { } record)
        {
            ThreadSlots?.Free(chatId); // closed before it had its slot
            return;
        }
        ManagedProcess? chat = null;
        IBacklogGrant? grant = null;
        try
        {
            _rests.TryMove(chatId, ClaudeRestPhase.Waking, ClaudeRestPhase.Waking, r => r.Waiting = null);
            PublishRest(chatId, "waking", record.HolderClientId);
            await _chatQueue.HoldAsync(chatId, ChatQueuePauses.Resting).ConfigureAwait(false);
            if (!_sessionManagers.TryGetValue(record.SessionManagerId, out var sm))
            {
                // Nothing here can start it any more: it becomes an ordinary ended chat, which offers its own restart.
                _rests.Remove(chatId);
                ThreadSlots?.Free(chatId);
                await _chatQueue.HoldAsync(chatId, ChatQueuePauses.Exited).ConfigureAwait(false);
                PublishRest(chatId, "gone", record.HolderClientId);
                return;
            }
            var argv = ClaudeHandoverArgv.ForChat(record.Argv, record.SessionId)
                ?? throw new InvalidOperationException("the chat's argv cannot resume");

            // A window's own start of an agent asks the capacity provider on its way in; this one does not pass there.
            if (ThreadSlots is { } slots)
            {
                try { grant = await slots.BookAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    ServerLog.Log($"thread rest: no room booked for {chatId} ({ex.GetType().Name})");
                    record.NotBefore = ActivityClock.GetUtcNow().UtcDateTime + ThreadRestTick;
                    WaitForRoom(chatId, ChatQueuePauses.NoRoom, hasSlot: true);
                    return;
                }
            }

            var seed = await ChatTranscriptAsync(chatId, CancellationToken.None).ConfigureAwait(false);
            // Told to end since it took its slot: the CLI would be killed at its start, perhaps with the message in it. The
            // message stays in the queue, and the next server offers the chat with its Resume (tests/Statewalk/models/checked/thread-wake.kdl).
            if (ThreadSlots?.NothingStarts is { } ends)
            {
                grant?.Release("the session server is stopping");
                WaitForRoom(chatId, ends, hasSlot: true);
                return;
            }
            // The old process goes first: what is kept under its id is dropped with it, not with the new one.
            if (sm.GetProcess(chatId) is { } old && !sm.ReleaseExited(old))
                throw new InvalidOperationException("the old CLI has not ended");

            var command = argv[0];
            var args = argv.Skip(1).ToArray();
            BeforeWakeSpawnForTest?.Invoke();
            chat = await sm.SpawnProcessAsync(command, args, 80, 24, OnProcessExited, CancellationToken.None, usePty: false,
                cwdOverride: record.Cwd, extraEnv: record.ExtraEnv, processId: chatId, continueChat: true).ConfigureAwait(false);
            grant?.Bind(chatId);
            grant = null;
            chat.LaunchCwd = record.Cwd;
            chat.LaunchEnv = record.ExtraEnv;
            chat.ContinuePipeTranscript(seed);
            ServerClient? holder = null;
            if (record is { InPlace: true, HolderClientId: { } holderId } && _clients.TryGetValue(holderId, out var connected) && !connected.IsFaulted)
                holder = connected;
            _rests.SetCli(chatId, wake, chat);
            _processIndex[chatId] = chat;
            if (holder is not null) _processOwners[chatId] = holder.Id;
            WireIndexed(chat);
            // The user closed the chat while its CLI was being made: ForgetRest saw no process to end yet.
            if (!ReferenceEquals(_rests.Get(chatId), record))
            {
                await EndForgottenWakeAsync(chatId, chat).ConfigureAwait(false);
                return;
            }
            _operations?.Begin("process", chatId, sm.Id, command, record.Cwd);
            WireChatQueue(chat, midStream: false);
            // Ahead of the CLI's first answer, so the window has made room for this run's output.
            PublishRest(chatId, "started", record.HolderClientId, held: holder is not null);
            chat.AttachAndStartReading(holder, holdsSeed: holder is not null);
            // The CLI says nothing before it is spoken to; its answer to this is what proves that the conversation is back.
            new ClaudeChatProcesses(this).Write(chatId, ClaudeChatQueueAgent.StartAgainRequests(record.Settings), turnStart: false);
            ArmWakeTimeout(chatId, chat);
        }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("thread wake", ex);
            grant?.Release("the chat did not start");
            if (chat is not null)
            {
                try { await chat.TerminateAsync().ConfigureAwait(false); }
                catch (Exception kill) { RpcErrorScrub.LogFault("thread wake end", kill); }
            }
            await WakeFailedAsync(chatId, wake, chat, ex is PtyHost.PtyHostSpawnUnsureException ? ChatQueuePauses.WakeUnsure : ChatQueuePauses.WakeFailed)
                .ConfigureAwait(false);
        }
    }

    private void ArmWakeTimeout(string chatId, ManagedProcess chat) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(ThreadWakeTimeout, ActivityClock).ConfigureAwait(false);
            // Its exit is what reports the failure (OnRestingChatExited).
            if (_rests.PhaseOf(chatId) == ClaudeRestPhase.Waking && TryGetLiveProcess(chatId, out var now) && ReferenceEquals(now, chat))
                await chat.TerminateAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { RpcErrorScrub.LogFault("thread wake timeout", ex); }
    });

    /// <summary>
    /// Start <paramref name="wake"/> failed. Said only once its CLI is gone: the words ask the user to press Continue, and
    /// a Resume that finds the failed CLI still ending would be refused, or be ended by that exit.
    /// </summary>
    private async Task WakeFailedAsync(string chatId, int wake, ManagedProcess? cli, string why = ChatQueuePauses.WakeFailed)
    {
        if (cli is not null)
        {
            try { await cli.ExitSettled.WaitAsync(HandoverExitTimeout, ActivityClock).ConfigureAwait(false); }
            catch (Exception ex) { RpcErrorScrub.LogFault("thread wake exit", ex); }
        }
        if (!_rests.TryFailWake(chatId, wake, why, () => ThreadSlots?.Free(chatId))) return;
        await _chatQueue.HoldAsync(chatId, () => _rests.HoldText(chatId)).ConfigureAwait(false);
        PublishRest(chatId, "resting", _rests.Get(chatId)?.HolderClientId);
    }

    /// <summary>A fact of the chat's stream. The first answer of a CLI that was started again: the conversation is back.</summary>
    private void OnRestFact(string chatId, ClaudeFact fact)
    {
        if (fact.Kind is not (ClaudeFactKind.Answered or ClaudeFactKind.Init)) return;
        if (_rests.Remove(chatId, ClaudeRestPhase.Waking) is not { } record) return;
        _claudeQueue.Resumed(chatId, record.SessionId);
        if (_sessionManagers.TryGetValue(record.SessionManagerId, out var sm)) sm.SetResting(chatId, false);
        if (_processIndex.TryGetValue(chatId, out var chat)) chat.KeepsResumeOnExit = false;
        ThreadSlots?.Hold(chatId);
        ServerLog.Log($"thread rest: {chatId} is back");
        PublishRest(chatId, "awake", record.HolderClientId);
        _chatQueue.Post(q => q.RestartedAsync(chatId));
    }

    /// <summary>
    /// The CLI of a chat held here exited: stopped by the daemon, or gone before it answered. True when that exit is not
    /// the chat's end, so the window is told of the rest instead of an exit.
    /// </summary>
    private bool OnRestingChatExited(string chatId, ManagedProcess? exiting)
    {
        switch (_rests.PhaseOf(chatId))
        {
            case null: return false;
            case ClaudeRestPhase.Waking:
                if (_rests.WakeOf(chatId, exiting) is { } wake) _ = WakeFailedAsync(chatId, wake, exiting);
                return true;
            default: return true;
        }
    }

    /// <summary>The user closed the chat, undid the thread or resumed the conversation elsewhere: nothing starts it here.</summary>
    private void ForgetRest(string chatId)
    {
        var waking = _rests.PhaseOf(chatId) == ClaudeRestPhase.Waking;
        if (_rests.Remove(chatId) is not { } record) return;
        ThreadSlots?.Free(chatId);
        if (_sessionManagers.TryGetValue(record.SessionManagerId, out var sm)) sm.SetResting(chatId, false);
        // Closed in the middle of its start: the CLI that was started for it goes too.
        if (waking && TryGetLiveProcess(chatId, out var chat)) _ = EndForgottenWakeAsync(chatId, chat);
    }

    /// <summary>Ends a CLI started for a chat that was closed meanwhile, and what it kept under the closed chat's id.</summary>
    private async Task EndForgottenWakeAsync(string chatId, ManagedProcess chat)
    {
        try
        {
            await chat.TerminateAsync().ConfigureAwait(false);
            await chat.ExitSettled.WaitAsync(HandoverExitTimeout, ActivityClock).ConfigureAwait(false);
            if (_transcripts is not { } store) return;
            await store.DeleteAsync(ManagedProcess.TranscriptKind, chatId, CancellationToken.None).ConfigureAwait(false);
            ProgramResumeStore.Forget(store, chatId);
        }
        catch (Exception ex) { RpcErrorScrub.LogFault("thread wake forgotten", ex); }
    }

    /// <summary>The conversation of a chat at rest goes to a CLI started elsewhere: its chat is an ended one. False: it no longer rests.</summary>
    private bool TakeFromRest(string chatId)
    {
        if (_rests.Remove(chatId, ClaudeRestPhase.Resting) is not { } record) return false;
        ThreadSlots?.Free(chatId);
        if (_sessionManagers.TryGetValue(record.SessionManagerId, out var sm)) sm.SetResting(chatId, false);
        PublishRest(chatId, "gone", record.HolderClientId);
        return true;
    }

    /// <summary>
    /// An attach to a chat at rest: there is no process, and "not found" would make the window forget the chat. Its
    /// conversation is read with <c>process.transcript</c>.
    /// </summary>
    private async Task<bool> RefuseRestingAttachAsync(ServerClient client, JsonRpcRequest request, string processId, CancellationToken ct)
    {
        if (_rests.PhaseOf(processId) is null) return false;
        if (!request.IsNotification)
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "This thread is finished and was stopped.",
                new { processId, code = InputOutcome.Resting, reason = InputOutcome.Resting }, ct);
        return true;
    }

    /// <summary>
    /// <c>process.rest {processId, state, held, rest}</c>, unjournaled, to the chat's holder and every window. States:
    /// <c>resting</c>, <c>waking</c>, <c>started</c> (its output follows; <c>held</c> to the client that goes on in place),
    /// <c>awake</c>, <c>gone</c>.
    /// </summary>
    private void PublishRest(string chatId, string state, string? holderId, bool held = false)
    {
        var rest = RestWireOf(chatId);
        var targets = new List<ServerClient>(WindowClients());
        if (holderId is not null && targets.All(t => t.Id != holderId) && _clients.TryGetValue(holderId, out var holder))
            targets.Add(holder);
        foreach (var target in targets)
        {
            var line = JsonRpcProtocol.SerializeNotification("process.rest",
                new { processId = chatId, state, held = held && target.Id == holderId, rest });
            _ = target.WriteLineAsync(line, CancellationToken.None);
        }
    }

    /// <summary>
    /// The chat's stream so far, flushed first so what is read back is all of it. A transcript that cannot be read throws:
    /// starting over it would leave the window without the conversation.
    /// </summary>
    private async Task<List<byte[]>> ChatTranscriptAsync(string chatId, CancellationToken ct)
    {
        var chunks = new List<byte[]>();
        if (_transcripts is not { } store) return chunks;
        await store.FlushAsync(ct).ConfigureAwait(false);
        if (await store.LoadAsync(ManagedProcess.TranscriptKind, chatId, ct).ConfigureAwait(false) is not { } transcript) return chunks;
        foreach (var line in transcript.Lines)
        {
            try { chunks.Add(Convert.FromBase64String(line)); }
            catch (FormatException) { /* one bad line does not cost the conversation */ }
        }
        return chunks;
    }
}
