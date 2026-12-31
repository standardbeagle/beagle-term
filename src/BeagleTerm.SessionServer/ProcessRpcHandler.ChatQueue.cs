using System.Collections.Concurrent;
using BeagleTerm.Agents;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The <c>/claude</c> half of the daemon-owned prompt queue (design §6.1, D2b): a pipes chat's prompts typed while
/// Claude is mid-turn wait in the daemon (<see cref="ChatQueueService"/>, the one owner of every queue decision) and
/// are written by the daemon itself at the turn's end (<see cref="ClaudeChatQueueAgent"/>). The window passes facts —
/// <c>process.queue {processId, op, text?, itemId?}</c> — and renders what it is sent: the queue rides
/// <c>process.attach</c>'s reply and <c>process.transcript</c>'s, and every change goes out unjournaled as a
/// <c>process.queue</c> notification to the chat's holder and every window.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private ChatQueueService _chatQueue = null!;
    private ClaudeChatQueueAgent _claudeQueue = null!;

    /// <summary>The <c>/claude</c> chats this daemon feeds a queue's facts from (live or exited, by process id).</summary>
    private readonly ConcurrentDictionary<string, byte> _queuedChats = new(StringComparer.Ordinal);

    /// <summary>The queue, for tests.</summary>
    internal ChatQueueService ChatQueueForTest => _chatQueue;

    /// <summary>The <c>/claude</c> adapter, for tests.</summary>
    internal ClaudeChatQueueAgent ClaudeQueueForTest => _claudeQueue;

    /// <summary>
    /// A shutdown or upgrade plan is in force: a <c>/claude</c> chat's queue holds at turn end instead of starting
    /// another turn, and drains once the plan is gone (as ACP's does).
    /// </summary>
    internal Func<bool> QueueUpgradeHolds
    {
        get => _chatQueue.UpgradeHolds;
        set => _chatQueue.UpgradeHolds = value;
    }

    /// <summary>Who marks waiting messages that look like separate work (<see cref="SessionServer.EnableThreadJudge"/>).</summary>
    internal void UseThreadJudge(ThreadJudge judge, ThreadJudgeCounts counts, ThreadJudgeModes modes, Func<string, string?> projectKeyOf)
    {
        // A chat never changes its folder, and finding the project of one can start git.
        var keys = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        string? KeyOf(string chatId)
        {
            if (!_processIndex.TryGetValue(chatId, out var chat) || chat.LaunchCwd is not { Length: > 0 } cwd) return null;
            return keys.GetOrAdd(cwd, static (folder, find) =>
            {
                try { return find(folder); }
                catch (Exception ex) { RpcErrorScrub.LogFault("thread judge project", ex); return null; }
            }, projectKeyOf);
        }
        string? SettingOf(string chatId) => _processIndex.TryGetValue(chatId, out var chat)
            && _sessionManagers.TryGetValue(chat.Model.SessionManagerId, out var sm) ? sm.ClaudeThreadsSetting : null;
        _chatQueue.JudgeModeOf = chatId => modes.Get(KeyOf(chatId), SettingOf(chatId));
        _chatQueue.SetJudgeMode = (chatId, mode) =>
        {
            if (!modes.Set(KeyOf(chatId), mode)) return false;
            // The project's other chats show the same choice.
            foreach (var other in _queuedChats.Keys)
                if (other != chatId) _chatQueue.AnnounceJudge(other);
            return true;
        };
        _chatQueue.JudgeCounts = counts;
        _chatQueue.Judge = judge;
        foreach (var chatId in _queuedChats.Keys) _chatQueue.AnnounceJudge(chatId);
    }

    /// <summary>What a thread's branch holds that is not on main (the server's branch ledger), in words for the user.</summary>
    internal Func<ChatThread, Task<string?>>? ThreadWorkLeft { get; set; }

    private void InitChatQueue()
    {
        InitClaudeResume();
        _claudeQueue = new ClaudeChatQueueAgent(new ClaudeChatProcesses(this));
        _chatQueue = new ChatQueueService(_claudeQueue,
            _transcripts is null ? null : new ChatQueueStore(_transcripts, ChatQueueStore.ClaudeSurface), PublishQueue,
            log: msg => ServerLog.Log(msg))
        {
            ThreadHost = _threadHost = new ClaudeThreadHost(this),
            ThreadStore = _transcripts is null ? null : new ChatThreadStore(_transcripts),
            WorkLeft = thread => ThreadWorkLeft?.Invoke(thread) ?? Task.FromResult<string?>(null),
        };
        _claudeQueue.Queue = _chatQueue;
        // A chat continuing in a terminal (D8) sends nothing until it is back.
        // One the daemon stopped (ThreadRest) sends nothing until its CLI is up again.
        _chatQueue.ChatHold = id => _terminalHandovers.Holds(id) ? ChatQueuePauses.InTerminal : _rests.HoldText(id);
        // As with the transcripts: a queue file that cannot be read costs that queue, never the daemon. Only this
        // surface's files are read (ChatQueueStore's surface); ACP's handler reads its own.
        try { _chatQueue.LoadRecovered(); }
        catch (Exception ex) { RpcErrorScrub.LogFault("claude queue recovery", ex); }
        Register("process.queue", RpcWork.Plumbing, HandleProcessQueue);
        Register("process.threadDiff", RpcWork.Plumbing, HandleThreadDiff);
        Register("process.threadHint", RpcWork.Plumbing, HandleThreadHint);
    }

    string? IHandoverParticipant.HoldWrites() => _chatQueue.HoldWrites(ChatQueueService.HandoverSaveTimeout) ? null : ChatQueueService.HandoverNotSaved;
    string? IHandoverParticipant.NotSaved(TimeSpan tryFor) => _chatQueue.NotSaved(tryFor);
    void IHandoverParticipant.ResumeWrites() => _chatQueue.ResumeWrites();
    void IHandoverParticipant.OnProcessesAdopted(IEnumerable<string> processIds) { }
    void IHandoverParticipant.OnProcessesHandedOver(IEnumerable<string> processIds) { }

    /// <summary>The daemon stops: queued prompts a held file kept off the disk are tried once more.</summary>
    internal void SaveQueuesBeforeStop(TimeSpan within) => _chatQueue.SaveBeforeStop(within);

    /// <summary>Ends the queue's timers. The daemon's dispose.</summary>
    internal void DisposeChatQueue()
    {
        EndRestTimer();
        _chatQueue.Dispose();
        _claudeQueue.Dispose();
    }

    /// <summary>A <c>/claude</c> chat: a pipes process running claude (a read-only feed never is).</summary>
    internal static bool IsClaudeChat(ManagedProcess managed) =>
        !managed.HasScreen && !managed.IsReadOnly
        && (ClaudeResumeArgv.IsClaude(managed.Model.Command) || ClaudeResumeArgv.IsClaude(managed.Model.Name));

    /// <summary>
    /// The config folder a <c>/claude</c> chat runs on; null for any other process. Where the program's own environment cannot be read, it is
    /// what the chat was started with. Of that environment only the folder is looked at.
    /// </summary>
    internal string? ClaudeChatFolder(string processId)
    {
        if (!_processIndex.TryGetValue(processId, out var chat) || !IsClaudeChat(chat)) return null;
        var environment = chat.IsRunning && chat.Model.Pid is { } pid and > 0 ? ClaudeTerminalToChat.EnvironmentOf(pid) : new Dictionary<string, string>();
        if (environment.Count == 0 && (chat.LaunchEnv?.GetValueOrDefault(ClaudeConversationAccount.Variable)
                ?? Environment.GetEnvironmentVariable(ClaudeConversationAccount.Variable)) is { Length: > 0 } given)
            environment = new Dictionary<string, string> { [ClaudeConversationAccount.Variable] = given };
        return ClaudeTerminalToChat.ConfigDirOf(environment, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    /// <summary>Somebody signed in to <paramref name="folder"/>: the chats on it that were refused for want of that go on.</summary>
    internal void ClaudeSignedIn(string folder) => _claudeQueue.Queue.Post(q => q.OnSignedInAsync(id => ClaudeChatFolder(id) is { } at
        && Capabilities.ClaudeAccounts.ClaudeHost.Paths.Equals(Capabilities.ClaudeAccounts.ClaudeHost.RealPath(at), folder)));

    /// <summary>
    /// Feeds <paramref name="managed"/>'s facts to the queue: its turn ends and its stream. Before its read loop
    /// starts; <paramref name="midStream"/> for one adopted mid-stream (a live upgrade), whose first bytes may be the
    /// middle of a line.
    /// </summary>
    private void WireChatQueue(ManagedProcess managed, bool midStream)
    {
        var id = managed.Id;
        _queuedChats[id] = 0;
        if (!midStream)
        {
            _claudeQueue.Started(id, _rests.Get(id)?.Settings);
            ForgetThreadRest(id); // of an earlier CLI under this id, whose end nobody saw
        }
        managed.TurnObserved = (_, announcement) => _claudeQueue.OnTurnAnnounced(id, announcement);
        managed.PromptTaken = (bytes, duringTurn) => _claudeQueue.OnClientPrompt(id, bytes, duringTurn);
        managed.StreamWatcher = new ClaudeStreamWatcher(fact =>
        {
            _claudeQueue.OnOutputFact(id, fact);
            OnRestFact(id, fact);
            OnResumeFact(id, fact);
            LinkThread(id, fact);
        }, midStream);
    }

    /// <summary>
    /// A spawn that restarts a recovered chat takes its queue (<c>process.spawn {adoptQueueOf}</c>). Only a chat whose
    /// CLI is gone gives its queue up; the move happens on the new CLI's init, which proves its <c>--resume</c> or not.
    /// </summary>
    private void ExpectQueueAdoption(ManagedProcess managed, string? adoptQueueOf, string command, string[]? args)
    {
        if (adoptQueueOf is not { Length: > 0 and <= 64 } donor || donor == managed.Id) return;
        if (TryGetLiveProcess(donor, out _) || (!_chatQueue.MayHave(donor) && !_chatQueue.IsThread(donor))) return;
        var argv = new List<string> { command };
        if (args is not null) argv.AddRange(args);
        _claudeQueue.ExpectAdoption(managed.Id, donor, ClaudeTurnTail.FromArgv(argv)?.SessionId);
    }

    /// <summary>
    /// A spawn that resumes the conversation of a chat whose CLI is gone (<c>process.spawn {adoptQueueOf}</c> with a <c>--resume</c>) takes its
    /// record along: Claude's CLI shows nothing of the past, and the window forgets the old chat once this one is up. Null when it
    /// resumes none. Not carried: the old record is the only copy, and stays.
    /// </summary>
    private async Task<(bool Carried, string? Before)?> CarryChatRecordAsync(ManagedProcess managed, string? donor, string command, string[]? args)
    {
        if (donor is not { Length: > 0 and <= 64 } || donor == managed.Id || TryGetLiveProcess(donor, out _)
            || ClaudeTurnTail.FromArgv([command, .. args ?? []]) is null) return null;
        try { return (true, await managed.CarryRecordAsync(donor).ConfigureAwait(false)); }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("claude chat record carry", ex);
            return (false, null);
        }
    }

    /// <summary>A client's write to a <c>/claude</c> chat, before it goes in: Stop and answers are the queue's facts.</summary>
    private void ObserveChatInput(string processId, string base64)
    {
        if (!_queuedChats.ContainsKey(processId)) return;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { return; }
        _claudeQueue.OnClientInput(processId, bytes);
    }

    /// <summary>The chat's CLI exited: its queue pauses (the queue and its file stay until the user closes the chat).</summary>
    private void OnChatExited(string processId, bool lostWithHost)
    {
        if (!_queuedChats.ContainsKey(processId)) return;
        _claudeQueue.OnExited(processId, _terminalHandovers.Holds(processId) ? ChatQueuePauses.InTerminal : _rests.HoldText(processId));
        // Lost with its host is not seen to end: it may run on, and the next server takes it over with its rest.
        if (!lostWithHost) ForgetThreadRest(processId);
    }

    /// <summary>The user ended the chat (kill, or the close of a recovered one): its queue and its file go.</summary>
    private async Task ForgetChatQueueAsync(string processId, CancellationToken ct)
    {
        _queuedChats.TryRemove(processId, out _);
        ForgetThreadRest(processId);
        try { await _chatQueue.ForgetAsync(processId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { RpcErrorScrub.LogFault("claude queue forget", ex); }
    }

    /// <summary>The queue as an attach or a transcript read carries it: always for a live chat, else only when one is kept.</summary>
    private Dictionary<string, object?>? QueueWireOf(string processId, bool live) =>
        live || _chatQueue.Has(processId) ? _chatQueue.Snapshot(processId).ToWire() : null;

    /// <summary>
    /// Every change to a chat's queue: unjournaled (a statement about now, which a replay would make stale), to the
    /// chat's holder and to every window. For a live chat it rides the process's ordered notification chain, and the
    /// chat's output waits for a prompt just sent (<c>sent</c>), so it reaches the holder ahead of the turn it begins and
    /// of the answer. It is published before the prompt is written (<see cref="ClaudeChatQueueAgent.StartTurn"/>).
    /// </summary>
    private void PublishQueue(string processId, ChatQueueSnapshot queue, ChatQueueItem? sent)
    {
        var line = JsonRpcProtocol.SerializeNotification("process.queue", new
        {
            processId,
            queue = queue.ToWire(),
            // The prompt the daemon just handed to Claude: the window shows it as the user's message.
            sent = sent?.ToWire(),
        });
        ServerClient? holder = null;
        if (TryGetOwnerClient(processId, out var owner)) holder = owner;
        // A thread at rest has no process to hold: its holder is the one it had when it stopped.
        else if (_rests.Get(processId)?.HolderClientId is { } heldBy && _clients.TryGetValue(heldBy, out var last)) holder = last;
        var onlookers = WindowClients().Where(window => window.Id != holder?.Id).ToList();
        if (_processIndex.TryGetValue(processId, out var managed))
        {
            managed.SendOrdered(line, holder, onlookers, aheadOfOutput: sent is not null);
            return;
        }
        if (holder is not null) _ = holder.WriteLineAsync(line, CancellationToken.None);
        foreach (var client in onlookers) _ = client.WriteLineAsync(line, CancellationToken.None);
    }

    /// <summary>
    /// <c>process.queue {processId, op, text?, itemId?}</c>: the user's op on a <c>/claude</c> chat's prompt queue —
    /// <c>add</c> (Enter while a turn runs), <c>interrupt</c> (Ctrl+Enter), <c>sendNow</c>, <c>remove</c>, <c>edit</c>,
    /// <c>resume</c>, <c>resend</c>, <c>discard</c>, <c>sendUnsaved</c>, as <c>acp.queue</c>, and the thread ops (<c>thread</c>, <c>threadUndo</c>,
    /// <c>threadBack</c>, <c>threadTell</c>, <c>threadHide</c>, <c>keepHere</c>, <c>judgeMode</c>). The window passes the fact; the daemon decides
    /// what is sent and when. Answers with the queue. A chat whose CLI is gone keeps its queue to be edited, discarded or
    /// adopted by a restart.
    /// </summary>
    private async Task HandleProcessQueue(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var processId = request.GetStringParam("processId");
        var op = request.GetStringParam("op");
        if (string.IsNullOrEmpty(processId) || string.IsNullOrEmpty(op))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' and/or 'op' parameter", ct);
            return;
        }

        if (_processIndex.TryGetValue(processId, out var managed))
        {
            if (!IsClaudeChat(managed))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "This process has no prompt queue", ct);
                return;
            }
            // What is sent into a conversation is the holding window's to decide, as process.input is.
            if (await OwnershipGuard.RefuseIfForeignAsync(client, request, managed.GuardedBy, ct, SubjectOf(managed)))
                return;
        }
        // A chat in a terminal (D8) has no process, and its queue still takes prompts for when it is back.
        else if (!_chatQueue.Has(processId) && !_terminalHandovers.Holds(processId) && !_rests.Holds(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), ct);
            return;
        }

        // In a terminal (D8) the conversation is the terminal's: the queue takes prompts for later, and acts on nothing.
        if (_terminalHandovers.Holds(processId) && op is "interrupt" or "sendNow" or "resend" or "sendUnsaved" or "threadBack")
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "The chat is continuing in a terminal. Come back to the chat to send.", ct);
            return;
        }

        try
        {
            var queue = await _chatQueue.ApplyAsync(processId, op, request.GetStringParam("text"), request.GetStringParam("itemId"));
            await client.ReplyAsync(request, new { processId, queue = queue.ToWire() }, ct);
            WakeIfWaiting(processId, resume: op == "resume");
        }
        catch (ChatQueueRefusedException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ex.Message, ct);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.queue", ex, ct);
        }
    }

    /// <summary>The daemon's processes as the <c>/claude</c> adapter sees them.</summary>
    private sealed class ClaudeChatProcesses(ProcessRpcHandler handler) : IClaudeChatProcesses
    {
        public AgentTurnSnapshot? TurnsOf(string processId)
        {
            if (!handler.TryGetLiveProcess(processId, out var managed) || managed.Turns is not { } turns
                || TerminalInputWriter.Precheck(managed, InputPolicy.ChatQueue) is not null) return null;
            return turns.Snapshot();
        }

        public void RecordPrompt(string processId, string text)
        {
            if (handler.TryGetLiveProcess(processId, out var managed)) managed.RecordPrompt(text);
        }

        public Task SavedAsync(string processId) =>
            handler.TryGetLiveProcess(processId, out var managed) ? managed.Saved : Task.CompletedTask;

        public void Write(string processId, byte[] bytes, bool turnStart)
        {
            if (!handler.TryGetLiveProcess(processId, out var managed))
                throw new KeyNotFoundException("The chat is not running.");
            // Every guard is the input writer's (InputPolicy.ChatQueue). Nothing in it waits — no draft, no holder
            // question, no activity gate — so it completes here, on the queue's own turn.
            var outcome = handler.Input.WriteAsync(managed, InputPayload.Raw(Convert.ToBase64String(bytes), turnStart) with { PromptRecorded = true },
                InputPolicy.ChatQueue, caller: null, CancellationToken.None).GetAwaiter().GetResult();
            if (!outcome.Written)
                throw new InvalidOperationException($"Not written: {outcome.Reason}", outcome.Fault);
        }
    }
}
