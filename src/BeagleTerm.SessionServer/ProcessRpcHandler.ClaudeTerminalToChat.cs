using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// "Open as chat panel" (<c>process.handover {processId: &lt;terminal&gt;, to: "chat"}</c>): the Claude Code CLI the user
/// runs in a terminal continues as a <c>/claude</c> chat in the same conversation. The rules are
/// <see cref="ClaudeTerminalToChat"/>'s; this is the sequence. The chat it starts can go back with the existing
/// "Open in terminal" (<see cref="HandOverToTerminalAsync"/>), so the switch works both ways.
///
/// <list type="number">
/// <item>The terminal's conversation is its resume record (the SessionStart hook's OSC 7577 report, or a
/// <c>claude --resume &lt;id&gt;</c> argv), and the process to end is the one that reported it — never a guess.</item>
/// <item>Refused mid-turn and while Claude waits on the user; background work is listed and needs <c>confirmStop</c>.</item>
/// <item>The CLI is ended with SIGTERM (Claude's own clean exit: its transcript is whole) and its exit awaited.</item>
/// <item>A stream-json CLI resumes the conversation, seeded with the transcript so the chat shows it from the top.</item>
/// </list>
/// The terminal itself stays: a shell that ran <c>claude</c> gets its prompt back.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Terminals with an "Open as chat panel" in flight: one at a time per terminal.</summary>
    private readonly ConcurrentDictionary<string, byte> _terminalsToChat = new(StringComparer.Ordinal);

    /// <summary>How long the terminal's CLI may take to exit after SIGTERM before the switch gives up.</summary>
    internal TimeSpan TerminalToChatExitTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Test seam: what is asked of the host about the CLI's process (exists, environment, signal).</summary>
    internal IResumeProcessInspector TerminalToChatInspector { get; set; } = ProcResumeInspector.Instance;

    /// <summary>Test seam: sends a signal to a process (SIGTERM).</summary>
    internal Func<int, int, bool> SendSignal { get; set; } = UnixSignal.Send;

    /// <summary>A PTY terminal (not a chat) running a Claude CLI whose conversation is known: the one Open as chat panel takes.</summary>
    private bool IsTerminalForChat(string processId) =>
        TryGetLiveProcess(processId, out var managed) && !IsClaudeChat(managed) && managed.HasScreenForSummary;

    private async Task TerminalToChatAsync(ServerClient client, JsonRpcRequest request, string terminalId, CancellationToken ct)
    {
        if (!TryGetLiveProcess(terminalId, out var terminal))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{terminalId}' is not running", ProcessNotFoundData(terminalId), ct);
            return;
        }
        // Ending the program in a terminal is its holder's decision, as process.input and process.kill are.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, terminal.AttachedClientId, ct, SubjectOf(terminal)))
            return;

        if (ClaudeTerminalToChat.HostCheck(TerminalToChatInspector) is { } unsupported)
        {
            await RefuseHandoverAsync(client, request, unsupported.Reason, unsupported.Message, ct);
            return;
        }

        var resume = terminal.CurrentResume;
        var sessionId = resume is { Kind: ResumeKinds.Argv } ? ClaudeTurnTail.FromArgv(resume.Argv)?.SessionId : null;
        // The process to end: the one whose report named the conversation, else the terminal's own claude.
        var owner = terminal.CurrentResumeOwner?.Pid
            ?? (ClaudeResumeArgv.IsClaude(terminal.Model.Command) ? terminal.Model.Pid : null);
        if (resume is null || !ClaudeTurnTail.IsUuid(sessionId) || owner is not { } ownerPid
            || ClaudeTerminalToChat.ChatArgv(resume.Argv, sessionId!) is not { } chatArgv
            || !_sessionManagers.TryGetValue(terminal.Model.SessionManagerId, out var sm))
        {
            await RefuseHandoverAsync(client, request, ClaudeTerminalToChat.Refusals.NoConversation,
                "BeagleTerm does not know which Claude conversation runs in this terminal, so it cannot open it as a chat.", ct);
            return;
        }
        if (_terminalHandovers.IsConversationBusy(sessionId) || !_terminalsToChat.TryAdd(terminalId, 0))
        {
            await RefuseHandoverAsync(client, request, ClaudeTerminalToChat.Refusals.Busy,
                "This conversation is already being handed over.", ct);
            return;
        }

        try
        {
            var confirmStop = request.GetParam("confirmStop") is { ValueKind: JsonValueKind.True };
            var activity = terminal.CurrentActivity(DateTime.UtcNow);
            if (ClaudeTerminalToChat.Check(activity?.State, activity?.InBackground ?? false, activity?.Background, confirmStop)
                is { } refusal)
            {
                await RefuseHandoverAsync(client, request, refusal.Reason, refusal.Message, ct);
                return;
            }

            // Read before the end: where this claude keeps its transcripts is in its own environment.
            var configDir = ClaudeTerminalToChat.ConfigDirOf(ClaudeTerminalToChat.EnvironmentOf(ownerPid),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            var cwd = resume.Cwd ?? terminal.LaunchCwd ?? sm.Cwd;

            if (!await EndTerminalClaudeAsync(ownerPid, ct))
            {
                await RefuseHandoverAsync(client, request, ClaudeTerminalToChat.Refusals.StopTimedOut,
                    "Claude did not exit in the terminal in time, so no chat was opened.", ct);
                return;
            }
            ServerLog.Log($"process.handover: claude {ownerPid} in terminal {terminalId} ended for a chat session={sessionId}");

            var seed = TerminalChatSeed(configDir, sessionId!);
            ManagedProcess? chat = null;
            try
            {
                chat = await sm.SpawnProcessAsync(chatArgv[0], chatArgv.Skip(1).ToArray(), 80, 24, OnProcessExited, ct,
                    usePty: false, cwdOverride: cwd);
                chat.LaunchCwd = cwd;
                if (seed.Count > 0) chat.SeedPipeTranscript(seed);
                _processIndex.TryAdd(chat.Id, chat);
                WireIndexed(chat);
                _operations?.Begin("process", chat.Id, sm.Id, chatArgv[0], cwd);
                if (IsClaudeChat(chat)) WireChatQueue(chat, midStream: false);
                // Unheld: the window attaches it, and the attach replays the whole conversation from the top.
                chat.AttachAndStartReading(null);
            }
            catch (Exception ex)
            {
                // The terminal's CLI is already gone and its conversation is intact on disk: say how to get it back.
                if (chat is not null)
                {
                    try { await chat.TerminateAsync(); }
                    catch (Exception kill) { RpcErrorScrub.LogFault("process.handover chat end", kill); }
                }
                RpcErrorScrub.LogFault("process.handover terminal-to-chat", ex);
                var (reason, message) = ex switch
                {
                    PtyHost.PtyHostSpawnUnsureException unsure => (PtyHost.PtyHostSpawnUnsureException.Reason,
                        $"{unsure.Message} The conversation is kept: once you are sure that it isn't running, claude --resume {sessionId} continues it."),
                    ExecutableNotFoundException notFound => ("chat-failed",
                        $"{notFound.Message} The conversation is kept: claude --resume {sessionId} continues it."),
                    _ => ("chat-failed",
                        $"Claude could not be started in a chat. The conversation is kept: claude --resume {sessionId} continues it."),
                };
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, message,
                    new { reason, processId = terminalId, sessionId }, ct);
                return;
            }

            ServerLog.Log($"process.handover: terminal {terminalId} continues as chat {chat.Id} session={sessionId}");
            await client.ReplyAsync(request, new
            {
                processId = terminalId,
                chatProcessId = chat.Id,
                sessionManagerId = sm.Id,
                sessionId,
                cwd,
                handover = (object?)null,
            }, ct);
        }
        finally
        {
            _terminalsToChat.TryRemove(terminalId, out _);
        }
    }

    /// <summary>SIGTERM to the terminal's claude, and its exit awaited. True once it is gone (or was already).</summary>
    private async Task<bool> EndTerminalClaudeAsync(int pid, CancellationToken ct)
    {
        ProcInfo? before;
        try { before = TerminalToChatInspector.Inspect(pid); }
        catch (InvalidOperationException) { return false; }
        if (before is null) return true;
        if (!SendSignal(pid, UnixSignal.SIGTERM)) return TerminalToChatInspector.Inspect(pid) is null;
        var deadline = DateTime.UtcNow + TerminalToChatExitTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, ct);
            ProcInfo? now;
            try { now = TerminalToChatInspector.Inspect(pid); }
            catch (InvalidOperationException) { continue; }
            // Gone, or the pid is another process now.
            if (now is null || now.Value.Identity != before.Value.Identity) return true;
        }
        return false;
    }

    /// <summary>
    /// The transcript the chat opens on: Claude's own record of the conversation, as stream lines, and the marker that
    /// tells the chat its next init must name this conversation (else it says the resume failed).
    /// </summary>
    private static List<byte[]> TerminalChatSeed(string configDir, string sessionId)
    {
        var seed = new List<byte[]>();
        try
        {
            if (ClaudeTerminalToChat.FindTranscript(configDir, sessionId) is { } path)
                seed = ClaudeTerminalToChat.SeedFrom(ClaudeTerminalToChat.ReadTail(path), sessionId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The chat opens without its history rather than not at all: the CLI still resumes the whole conversation.
            RpcErrorScrub.LogFault("process.handover transcript seed", ex);
            seed.Clear();
        }
        var marker = JsonSerializer.Serialize(new { type = "system", subtype = HandoverMarkerSubtype, session_id = sessionId });
        seed.Add(Encoding.UTF8.GetBytes(marker + "\n"));
        return seed;
    }
}
