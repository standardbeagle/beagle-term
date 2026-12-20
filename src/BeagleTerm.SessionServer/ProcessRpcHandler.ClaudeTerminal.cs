using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A <c>/claude</c> chat hands over to a terminal and comes back (design §4.5, D8). What a chat cannot render —
/// <c>/rewind</c>, <c>/login</c>, the <c>/mcp</c> UI — runs in the same conversation in <c>claude --resume</c> in a
/// terminal, and "Back to chat" resumes it over stream-json. The daemon owns the whole sequence: the window passes
/// the user's intent (<c>process.handover {processId, to, confirmStop?}</c>) and renders what it is told.
///
/// <list type="bullet">
/// <item>To the terminal: refused mid-turn unless the user confirmed a Stop (then the turn is interrupted and its end
/// awaited — nothing is cancelled silently); the chat's CLI is ended; the terminal is started in the chat's directory on
/// the chat's host. The chat's queue is held throughout.</item>
/// <item>Back to chat: only once the terminal has exited; a new stream-json CLI with <c>--resume</c>, seeded with the
/// chat's transcript so far, which takes the queue over on its init (proven or "fresh conversation").</item>
/// <item>The two never run the same conversation at once: one handover per chat and per conversation, Back to chat
/// refused while the terminal lives, and any other <c>/claude --resume</c> of that conversation refused meanwhile.</item>
/// </list>
/// Every change goes out as an unjournaled <c>process.handover</c> notification to every window; the state rides
/// <c>process.transcript</c> and <c>process.attach</c>, so a reload in any phase shows it.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private readonly ClaudeTerminalHandovers _terminalHandovers = new();

    /// <summary>For tests.</summary>
    internal ClaudeTerminalHandovers TerminalHandoversForTest => _terminalHandovers;

    /// <summary>For tests: the conversation a chat's CLI has announced, which a handover needs.</summary>
    internal string? ClaudeConversationForTest(string chatId) => _claudeQueue.SessionIdOf(chatId);

    /// <summary>How long a confirmed Stop may take before the handover gives up (and changes nothing).</summary>
    internal TimeSpan HandoverStopTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the ended chat may take to be finished with: its last output read and kept, its exit reported, its entry
    /// gone from the index. Usually milliseconds; a reader that sees no end of its stream drains for up to 2s.
    /// </summary>
    internal TimeSpan HandoverExitTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The refusal reasons a window acts on (<c>data.reason</c>).</summary>
    internal static class HandoverRefusals
    {
        public const string TurnRunning = "turn-running";
        public const string NoConversation = "no-conversation";
        public const string Busy = "handover-busy";
        public const string TerminalRunning = "terminal-running";
        public const string NotHandedOver = "not-handed-over";
        public const string StopTimedOut = "stop-timed-out";
        public const string ConversationInTerminal = "conversation-in-terminal";
    }

    private void RegisterClaudeTerminalMethods()
    {
        Register("process.handover", RpcWork.NewWork, HandleProcessHandover);
    }

    /// <summary>The handover of <paramref name="chatId"/> as the wire carries it, or null.</summary>
    private Dictionary<string, object?>? HandoverWireOf(string chatId) => _terminalHandovers.WireOf(chatId);

    private async Task HandleProcessHandover(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var processId = request.GetStringParam("processId");
        var to = request.GetStringParam("to");
        if (string.IsNullOrEmpty(processId) || processId.Length > 64 || to is not ("terminal" or "chat"))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "process.handover needs a processId and to: \"terminal\" or \"chat\"", ct);
            return;
        }
        try
        {
            if (to == "terminal") await HandOverToTerminalAsync(client, request, processId, ct);
            // A terminal running Claude (not a handed-over chat): "Open as chat panel".
            else if (!_terminalHandovers.Holds(processId) && IsTerminalForChat(processId))
                await TerminalToChatAsync(client, request, processId, ct);
            else await BackToChatAsync(client, request, processId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "process.handover", ex, ct);
        }
    }

    private Task RefuseHandoverAsync(ServerClient client, JsonRpcRequest request, string reason, string message, CancellationToken ct)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason, processId = request.GetStringParam("processId") }, ct);

    private async Task HandOverToTerminalAsync(ServerClient client, JsonRpcRequest request, string chatId, CancellationToken ct)
    {
        if (!TryGetLiveProcess(chatId, out var managed) || !IsClaudeChat(managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{chatId}' is not a running Claude chat", ProcessNotFoundData(chatId), ct);
            return;
        }
        // Ending the chat's CLI is the holding window's to decide, as process.input and process.kill are.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, managed.AttachedClientId, ct, SubjectOf(managed)))
            return;
        if (_terminalHandovers.Holds(chatId))
        {
            await RefuseHandoverAsync(client, request, HandoverRefusals.Busy, "This chat is already continuing in a terminal.", ct);
            return;
        }
        if (_claudeQueue.SessionIdOf(chatId) is not { } sessionId || !ClaudeTurnTail.IsUuid(sessionId))
        {
            await RefuseHandoverAsync(client, request, HandoverRefusals.NoConversation,
                "Claude has not started its conversation yet, so there is nothing to continue in a terminal.", ct);
            return;
        }
        var chatArgv = new List<string> { managed.Model.Command };
        chatArgv.AddRange(managed.Model.Args);
        var terminalArgv = ClaudeHandoverArgv.ForTerminal(chatArgv, sessionId);
        if (terminalArgv is null || !_sessionManagers.TryGetValue(managed.Model.SessionManagerId, out var sm))
        {
            await RefuseHandoverAsync(client, request, HandoverRefusals.NoConversation,
                "This chat cannot be continued in a terminal.", ct);
            return;
        }
        var confirmStop = request.GetParam("confirmStop") is { ValueKind: JsonValueKind.True };
        if (managed.Turns?.Snapshot() is { Running: true } && !confirmStop)
        {
            await RefuseHandoverAsync(client, request, HandoverRefusals.TurnRunning,
                "Claude is answering. Stop the turn to continue in a terminal.", ct);
            return;
        }

        var record = new ClaudeHandoverRecord
        {
            ChatId = chatId,
            SessionId = sessionId,
            SessionManagerId = managed.Model.SessionManagerId,
            Cwd = managed.LaunchCwd ?? sm.Cwd,
            ChatArgv = chatArgv,
            RequesterClientId = client.Id,
        };
        // From here the chat's queue is held (ChatHold), so nothing it sends can start a turn behind the handover.
        if (!_terminalHandovers.TryBegin(record))
        {
            await RefuseHandoverAsync(client, request, HandoverRefusals.Busy,
                "This conversation is already continuing in a terminal.", ct);
            return;
        }

        try
        {
            // The user confirmed the Stop: the turn is interrupted (the same control request Stop writes) and its end
            // awaited. A turn that will not end leaves everything as it was — nothing was cancelled behind the user.
            if (managed.Turns?.Snapshot() is { Running: true })
            {
                try { _claudeQueue.Interrupt(chatId); }
                catch (Exception ex) { RpcErrorScrub.LogFault("process.handover interrupt", ex); }
                if (!await WaitForTurnEndAsync(managed, ct))
                {
                    _terminalHandovers.Remove(chatId);
                    _chatQueue.Post(q => q.ReleaseHoldAsync(chatId, ChatQueuePauses.InTerminal));
                    await RefuseHandoverAsync(client, request, HandoverRefusals.StopTimedOut,
                        "Claude did not stop in time, so the chat was not handed over.", ct);
                    return;
                }
            }

            // The chat's CLI ends; its transcript, resume record and queue stay (an exit, not the user's close).
            var outcome = await managed.TerminateAsync();
            ServerLog.Log($"process.handover: chat {chatId} ended for a terminal ({outcome}) session={sessionId}");

            // Gone is not finished with: until its exit is reported the old process is still in the index, where
            // process.transcript, process.attach and the process list answer for it as live, and its last output may not
            // be in the transcript. Nothing says "in a terminal" before that. Past the bound (a CLI that will not die, or
            // whose exit never arrives) no terminal is opened: two CLIs would run one conversation. The chat's exit, when
            // it comes, is then an ordinary one, and its queue stays paused until that exit says why.
            try { await managed.ExitSettled.WaitAsync(HandoverExitTimeout, ActivityClock, ct); }
            catch (TimeoutException)
            {
                _terminalHandovers.Remove(chatId);
                ServerLog.Log($"process.handover: chat {chatId} did not finish exiting in {HandoverExitTimeout.TotalSeconds:0.#}s; no terminal opened");
                await RefuseHandoverAsync(client, request, HandoverRefusals.StopTimedOut,
                    "Claude did not finish exiting in time, so no terminal was opened.", ct);
                return;
            }
        }
        catch
        {
            _terminalHandovers.Remove(chatId);
            throw;
        }

        // The terminal, in the chat's directory and on the chat's host (its session manager is the chat's own).
        var cols = GetIntParam(request, "cols") is int c and > 0 ? c : 120;
        var rows = GetIntParam(request, "rows") is int r and > 0 ? r : 30;
        if (!TerminalGeometry.IsValid(cols, rows)) (cols, rows) = (120, 30);
        try
        {
            var terminal = await StartHandoverTerminalAsync(sm, terminalArgv, record.Cwd, cols, rows, ct);
            _terminalHandovers.TryMove(chatId, ClaudeHandoverPhase.Stopping, ClaudeHandoverPhase.InTerminal,
                rec => rec.TerminalProcessId = terminal.Id);
            // A claude that ended at once may have been reported before the record named its terminal, and is never
            // reported again: without this look the chat would say "in a terminal" for good.
            if (!TryGetLiveProcess(terminal.Id, out _)) _terminalHandovers.OnTerminalExited(terminal.Id);
            ServerLog.Log($"process.handover: chat {chatId} continues in terminal {terminal.Id}");
        }
        catch (Exception ex)
        {
            // The chat is already ended: say so, and let Back to chat bring it straight back. Never strand the conversation.
            RpcErrorScrub.LogFault("process.handover terminal", ex);
            var why = ex is ExecutableNotFoundException notFound ? notFound.Message : "The terminal could not be started.";
            _terminalHandovers.TryMove(chatId, ClaudeHandoverPhase.Stopping, ClaudeHandoverPhase.TerminalExited,
                rec => rec.TerminalError = why);
        }

        var wire = HandoverWireOf(chatId);
        await client.ReplyAsync(request, new { processId = chatId, handover = wire }, ct);
        PublishHandover(chatId, wire, client);
    }

    /// <summary>Waits for the chat's running turn to end (or its CLI to exit); false when <see cref="HandoverStopTimeout"/> passes first.</summary>
    private async Task<bool> WaitForTurnEndAsync(ManagedProcess managed, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + HandoverStopTimeout;
        while (true)
        {
            if (managed.Model.State == ProcessModelState.Exited || managed.Turns?.Snapshot() is not { Running: true }) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(50, ct);
        }
    }

    /// <summary>Starts the handover's terminal unheld (the window attaches it as an inline terminal), as a pane spawn does.</summary>
    private async Task<ManagedProcess> StartHandoverTerminalAsync(SessionManagerInstance sm, IReadOnlyList<string> argv,
        string? cwd, int cols, int rows, CancellationToken ct)
    {
        var pane = _panes.Allocate();
        var terminal = await sm.SpawnProcessAsync(argv[0], argv.Skip(1).ToArray(), cols, rows, OnProcessExited, ct,
            usePty: true, cwdOverride: cwd, tmuxPane: PaneRegistry.PaneId(pane));
        _panes.Bind(terminal.Id, pane, window: pane, title: "claude", cwd: cwd);
        terminal.LaunchCwd = cwd;
        _processIndex.TryAdd(terminal.Id, terminal);
        WireIndexed(terminal);
        _operations?.Begin("process", terminal.Id, sm.Id, argv[0], cwd);
        terminal.AttachAndStartReading(null);
        return terminal;
    }

    private async Task BackToChatAsync(ServerClient client, JsonRpcRequest request, string chatId, CancellationToken ct)
    {
        // Nobody holds a handed-over chat (its CLI is gone): whoever shows it may bring it back, as anyone may
        // reattach a detached process.
        if (_terminalHandovers.Get(chatId) is not { } current)
        {
            await RefuseHandoverAsync(client, request, HandoverRefusals.NotHandedOver, "This chat is not in a terminal.", ct);
            return;
        }
        if (current.Phase == ClaudeHandoverPhase.InTerminal
            && current.TerminalId is { } liveId && !TryGetLiveProcess(liveId, out _))
        {
            // Its exit was missed (it was never indexed, or went without a report): the process is gone, so it has exited.
            _terminalHandovers.OnTerminalExited(liveId);
        }
        if (!_terminalHandovers.TryMove(chatId, ClaudeHandoverPhase.TerminalExited, ClaudeHandoverPhase.Returning))
        {
            var phase = _terminalHandovers.Get(chatId)?.Phase;
            await RefuseHandoverAsync(client, request,
                phase == ClaudeHandoverPhase.InTerminal ? HandoverRefusals.TerminalRunning : HandoverRefusals.Busy,
                phase == ClaudeHandoverPhase.InTerminal
                    ? "Claude is still running in the terminal. Exit it there (/exit) to come back to the chat."
                    : "The chat is already handing over.", ct);
            return;
        }

        var record = current.Record;
        ManagedProcess? chat = null;
        try
        {
            if (!_sessionManagers.TryGetValue(record.SessionManagerId, out var sm))
                throw new HandoverRefusedException("The chat's session has ended, so it cannot come back here.");
            if (ClaudeHandoverArgv.ForChat(record.ChatArgv, record.SessionId) is not { } argv)
                throw new HandoverRefusedException("This chat cannot be resumed.");

            // The conversation so far, flushed first so the stream read back is all of it.
            var seed = await HandoverSeedAsync(chatId, record.SessionId, ct);

            var command = argv[0];
            var args = argv.Skip(1).ToArray();
            chat = await sm.SpawnProcessAsync(command, args, 80, 24, OnProcessExited, ct, usePty: false, cwdOverride: record.Cwd);
            chat.LaunchCwd = record.Cwd;
            if (seed.Count > 0) chat.SeedPipeTranscript(seed);
            _processIndex.TryAdd(chat.Id, chat);
            WireIndexed(chat);
            _operations?.Begin("process", chat.Id, sm.Id, command, record.Cwd);
            // The queue moves on the new CLI's init: drained when its --resume is proven, paused ("fresh conversation") otherwise.
            if (IsClaudeChat(chat))
            {
                WireChatQueue(chat, midStream: false);
                ExpectQueueAdoption(chat, chatId, command, args);
            }
            // Unheld: the window attaches it, and the attach replays the whole chat from the top.
            chat.AttachAndStartReading(null);
        }
        catch (Exception ex)
        {
            // Nothing may run the conversation behind a refusal: a CLI started before the failure is ended, and Back to
            // chat may be tried again.
            if (chat is not null)
            {
                try { await chat.TerminateAsync(); }
                catch (Exception kill) { RpcErrorScrub.LogFault("process.handover chat end", kill); }
            }
            _terminalHandovers.TryMove(chatId, ClaudeHandoverPhase.Returning, ClaudeHandoverPhase.TerminalExited);
            var message = ex switch
            {
                HandoverRefusedException refused => refused.Message,
                ExecutableNotFoundException notFound => notFound.Message,
                _ => "Claude could not be started again.",
            };
            if (ex is not HandoverRefusedException) RpcErrorScrub.LogFault("process.handover back", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, message,
                new { reason = "back-failed", processId = chatId }, ct);
            PublishHandover(chatId, HandoverWireOf(chatId), client);
            return;
        }

        // The handover is over: the conversation is the new chat's. The old chat's record (its transcript, its desktop row)
        // is the window's to retire, as for any restart; its queue is the new chat's once the init arrives.
        _terminalHandovers.Remove(chatId);
        ServerLog.Log($"process.handover: chat {chatId} back as {chat.Id} session={record.SessionId}");
        await client.ReplyAsync(request, new
        {
            processId = chatId,
            chatProcessId = chat.Id,
            sessionManagerId = record.SessionManagerId,
            sessionId = record.SessionId,
            cwd = record.Cwd,
            handover = (object?)null,
        }, ct);
        PublishHandover(chatId, new Dictionary<string, object?> { ["state"] = "chat", ["chatProcessId"] = chat.Id }, client);
    }

    /// <summary>
    /// The chat's stream so far, and a closing line that marks the handover: the window shows "continued in a
    /// terminal" there and knows which conversation the next init must name.
    /// </summary>
    private async Task<List<byte[]>> HandoverSeedAsync(string chatId, string sessionId, CancellationToken ct)
    {
        var seed = new List<byte[]>();
        if (_transcripts is not { } store) return seed;
        try
        {
            await store.FlushAsync(ct);
            if (await store.LoadAsync(ManagedProcess.TranscriptKind, chatId, ct) is { } transcript)
            {
                foreach (var line in transcript.Lines)
                {
                    try { seed.Add(Convert.FromBase64String(line)); }
                    catch (FormatException) { /* one bad line does not cost the conversation */ }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The chat comes back without its history rather than not at all; the old transcript is still on disk.
            RpcErrorScrub.LogFault("process.handover transcript", ex);
            seed.Clear();
        }
        var lead = seed.Count > 0 && seed[^1] is { Length: > 0 } last && last[^1] != (byte)'\n' ? "\n" : "";
        var marker = JsonSerializer.Serialize(new { type = "system", subtype = HandoverMarkerSubtype, session_id = sessionId });
        seed.Add(Encoding.UTF8.GetBytes(lead + marker + "\n"));
        return seed;
    }

    /// <summary>The stream-json <c>system</c> subtype of the line that marks where a chat came back from a terminal.</summary>
    internal const string HandoverMarkerSubtype = "beagleterm_handover";

    /// <summary>A process ended: when it was a handover's terminal, the chat may come back now.</summary>
    private void OnHandoverProcessExited(string processId)
    {
        if (_terminalHandovers.OnTerminalExited(processId) is { } chatId)
        {
            ServerLog.Log($"process.handover: terminal {processId} of chat {chatId} exited");
            PublishHandover(chatId, HandoverWireOf(chatId), null);
        }
    }

    /// <summary>
    /// The user closed a handed-over chat (<c>process.transcript {forget}</c>): the handover ends with it. A terminal still
    /// running keeps running — it is the user's terminal now — and nothing waits to come back.
    /// </summary>
    private void ForgetHandoverOnClose(string chatId)
    {
        if (!_terminalHandovers.Holds(chatId)) return;
        _terminalHandovers.Remove(chatId);
        PublishHandover(chatId, null, null);
    }

    /// <summary>
    /// A <c>/claude</c> spawn that would resume a conversation now in a terminal (or on its way there or back): refused,
    /// so the chat and the terminal never run it together. Null when it may go ahead.
    /// </summary>
    private string? HandoverRefusesSpawn(string command, string[]? args, bool usePty)
    {
        if (usePty || !ClaudeResumeArgv.IsClaude(command)) return null;
        var argv = new List<string> { command };
        if (args is not null) argv.AddRange(args);
        return _terminalHandovers.IsConversationBusy(ClaudeTurnTail.FromArgv(argv)?.SessionId)
            ? "This conversation is continuing in a terminal. Exit it there, then use Back to chat."
            : null;
    }

    /// <summary>
    /// Every change to a handover: unjournaled (a statement about now), to every window and to the client that asked.
    /// </summary>
    private void PublishHandover(string chatId, Dictionary<string, object?>? handover, ServerClient? requester)
    {
        var line = JsonRpcProtocol.SerializeNotification("process.handover", new { processId = chatId, handover });
        var targets = WindowClients().ToList();
        void Add(ServerClient? c)
        {
            if (c is not null && !c.IsFaulted && targets.All(t => t.Id != c.Id)) targets.Add(c);
        }
        Add(requester);
        // The client that handed it over, and whoever holds its terminal, hear it too (either may be no window).
        if (_terminalHandovers.Get(chatId) is { } held)
        {
            if (held.Record.RequesterClientId is { } asker && _clients.TryGetValue(asker, out var askerClient)) Add(askerClient);
            if (held.TerminalId is { } term && TryGetOwnerClient(term, out var holder)) Add(holder);
        }
        foreach (var target in targets) _ = target.WriteLineAsync(line, CancellationToken.None);
    }

    /// <summary>A Back to chat that cannot run, with a message composed for the user.</summary>
    private sealed class HandoverRefusedException(string message) : Exception(message);
}
