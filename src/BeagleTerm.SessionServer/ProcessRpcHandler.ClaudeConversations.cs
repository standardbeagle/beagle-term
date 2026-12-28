using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One Claude conversation has one CLI. Who has it now (<see cref="ConversationHolderOf"/>) and the start of a <c>/claude</c> chat that goes
/// on in one (<see cref="StartChatOnConversationAsync"/>) are asked here, whichever way the user came to it.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private enum ConversationHolderKind
    {
        /// <summary>It is in a terminal, or on its way there or back.</summary>
        Handover,
        /// <summary>A finished thread the daemon stopped: whoever resumes it takes it over.</summary>
        Resting,
        /// <summary>A thread that is being stopped or started again.</summary>
        Moving,
        /// <summary>A CLI is on its way up in it.</summary>
        Starting,
    }

    /// <summary>Who has a conversation: <paramref name="ChatId"/> is the chat it belongs to.</summary>
    private sealed record ConversationHolder(ConversationHolderKind Kind, string ChatId);

    /// <summary>Who has <paramref name="sessionId"/> now, or null. Changes nothing.</summary>
    private ConversationHolder? ConversationHolderOf(string? sessionId)
    {
        if (_terminalHandovers.HolderOf(sessionId) is { } handedOver) return new(ConversationHolderKind.Handover, handedOver);
        if (_rests.HolderOf(sessionId) is { } rest)
            return new(rest.Phase == ClaudeRestPhase.Resting ? ConversationHolderKind.Resting : ConversationHolderKind.Moving, rest.ChatId);
        return sessionId is not null && _startingOn.ContainsKey(sessionId) ? new(ConversationHolderKind.Starting, "") : null;
    }

    /// <summary>The conversations a CLI is being started on: from the check that it may until it is among the live processes.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _startingOn = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A conversation reserved for one start; disposed, it is free again.</summary>
    private sealed class ConversationStart(ProcessRpcHandler handler, string sessionId) : IDisposable
    {
        public void Dispose() => handler._startingOn.TryRemove(sessionId, out _);
    }

    /// <summary>The running chat or terminal whose Claude is in <paramref name="sessionId"/>, or null when none here is known to be.</summary>
    private ManagedProcess? LiveOn(string sessionId) => LiveProcesses().FirstOrDefault(p => !p.IsReadOnly
        && string.Equals(ConversationOf(p), sessionId, StringComparison.OrdinalIgnoreCase));

    private string? ConversationOf(ManagedProcess process) =>
        (IsClaudeChat(process) ? _claudeQueue.SessionIdOf(process.Id) ?? ClaudeResumeArgv.OwnSessionId([process.Model.Command, .. process.Model.Args]) : null)
        ?? (process.CurrentResume is { Kind: ResumeKinds.Argv, Argv: [{ } program, ..] argv } && ClaudeResumeArgv.IsClaude(program)
            ? ClaudeTurnTail.FromArgv(argv)?.SessionId : null);

    /// <summary>
    /// Reserves the conversation a <c>/claude</c> spawn resumes until <paramref name="start"/> is disposed; null when it names none.
    /// Returns why it may not go ahead, or null. One at rest goes to whoever resumes it: its chat is then an ended one.
    /// </summary>
    private string? ReserveForSpawn(string command, string[]? args, bool usePty, out IDisposable? start)
    {
        start = null;
        if (usePty || !ClaudeResumeArgv.IsClaude(command)) return null;
        return ClaudeTurnTail.FromArgv([command, .. args ?? []])?.SessionId is { } sessionId ? TakeConversation(sessionId, out start) : null;
    }

    /// <summary>
    /// Takes <paramref name="sessionId"/> for a CLI about to start on it: null, or why it may not. It stays taken until
    /// <paramref name="start"/> is disposed.
    /// </summary>
    private string? TakeConversation(string sessionId, out IDisposable? start)
    {
        start = null;
        var refusal = ConversationHolderOf(sessionId) switch
        {
            null => null,
            { Kind: ConversationHolderKind.Handover } => "This conversation is continuing in a terminal. Exit it there, then use Back to chat.",
            { Kind: ConversationHolderKind.Resting } at when TakeFromRest(at.ChatId) => null,
            _ => ConversationStarting,
        };
        if (refusal is not null) return refusal;
        if (!_startingOn.TryAdd(sessionId, 0)) return ConversationStarting;
        start = new ConversationStart(this, sessionId);
        return null;
    }

    private const string ConversationStarting = "This conversation is starting again in its own chat. Try once it is up.";

    /// <summary>
    /// Starts a <c>/claude</c> chat whose conversation has a past: <paramref name="seed"/> is what it shows of it. Unheld: the
    /// window attaches it, and the attach replays the whole conversation from the top. Whatever fails on the way, no CLI is
    /// left running behind the exception.
    /// </summary>
    /// <param name="adoptQueueOf">The chat whose prompt queue moves here once the CLI is up; null: none.</param>
    /// <param name="beforeReading">Told of the chat before its first byte is read.</param>
    private async Task<ManagedProcess> StartChatOnConversationAsync(SessionManagerInstance sm, IReadOnlyList<string> argv, string? cwd,
        List<byte[]> seed, string? adoptQueueOf, CancellationToken ct, Action<ManagedProcess>? beforeReading = null)
    {
        var command = argv[0];
        var args = argv.Skip(1).ToArray();
        var chat = await sm.SpawnProcessAsync(command, args, 80, 24, OnProcessExited, ct, usePty: false, cwdOverride: cwd);
        try
        {
            chat.LaunchCwd = cwd;
            if (seed.Count > 0) chat.SeedPipeTranscript(seed);
            _processIndex.TryAdd(chat.Id, chat);
            WireIndexed(chat);
            _operations?.Begin("process", chat.Id, sm.Id, command, cwd);
            if (IsClaudeChat(chat))
            {
                WireChatQueue(chat, midStream: false);
                // The queue moves on the new CLI's init: drained when its --resume is proven, paused ("fresh conversation") otherwise.
                ExpectQueueAdoption(chat, adoptQueueOf, command, args);
            }
            beforeReading?.Invoke(chat);
            chat.AttachAndStartReading(null);
            return chat;
        }
        catch
        {
            try { await chat.TerminateAsync(); }
            catch (Exception kill) { RpcErrorScrub.LogFault("claude conversation chat end", kill); }
            throw;
        }
    }
}
