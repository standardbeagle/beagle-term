using System.Diagnostics.CodeAnalysis;
using BeagleTerm.Agents;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Who gets what waits for a chat that is started again: its queue and its continuation (chat-queue-retry.kdl).
///
/// <para>
/// The link can drop while the new agent starts, and Retry then asks for another. Whichever agent is up takes what waits only
/// while its own request is the latest (<see cref="ClaimRestart"/>). One that was up, and had taken it, before the next request
/// arrived gives it back and is stopped (<see cref="TakeBackAsync"/>): the old chat has everything again, as if the first had
/// never started, so a refused second start loses nothing either.
/// </para>
/// </summary>
internal sealed partial class AcpRpcHandler
{
    /// <summary>Guards the two maps below, and nothing that waits: no I/O under it.</summary>
    private readonly object _restartLock = new();

    /// <summary>The new chat of the latest <c>acp.create</c> under way, by the old chat's id and by the conversation's.</summary>
    private readonly Dictionary<string, string> _latestRestarts = new(StringComparer.Ordinal);

    /// <summary>The restart that took what waited, by the same ids, until its chat is closed or another takes over.</summary>
    private readonly Dictionary<string, Restart> _restarts = new(StringComparer.Ordinal);

    /// <summary>Continuations an agent was stopped in the middle of, by conversation. The ledger gives each out only once.</summary>
    private readonly Dictionary<string, string> _unfinishedContinuations = new(StringComparer.Ordinal);

    /// <summary>A new chat that took over from <paramref name="oldChat"/>, from <paramref name="conversation"/>, or from both.</summary>
    private sealed class Restart(string chatId, string? oldChat, string? conversation)
    {
        public string ChatId { get; } = chatId;
        /// <summary>The old chat whose queue is this one's; null when it named none.</summary>
        public string? OldChat { get; } = oldChat;
        /// <summary>The conversation whose continuation is this one's; null when it named none.</summary>
        public string? Conversation { get; } = conversation;
        /// <summary>Taken from the start, until its create is over: nothing is taken back from a chat that is still taking.</summary>
        public SemaphoreSlim Gate { get; } = new(0, 1);
        /// <summary>The continuation it was sent, until a turn ends. Under <see cref="_restartLock"/>.</summary>
        public string? Continuation { get; set; }
    }

    private void NoteLatestRestart(string sessionId, string?[] olds)
    {
        lock (_restartLock)
            foreach (var old in olds)
                if (!string.IsNullOrEmpty(old)) _latestRestarts[old] = sessionId;
    }

    /// <summary>A request that is over is nobody's latest.</summary>
    private void EndLatestRestart(string sessionId, string?[] olds)
    {
        lock (_restartLock)
            foreach (var old in olds)
                if (!string.IsNullOrEmpty(old) && _latestRestarts.GetValueOrDefault(old) == sessionId) _latestRestarts.Remove(old);
    }

    private bool IsBeingRestarted(string oldChat)
    {
        lock (_restartLock) return _latestRestarts.ContainsKey(oldChat);
    }

    /// <summary>
    /// The agent of <paramref name="sessionId"/> is up. It may take what waits for each old id its request is still the latest for;
    /// null when there is none. The caller releases the restart's gate once it has taken everything.
    /// </summary>
    private Restart? ClaimRestart(string sessionId, string? oldChat, string? conversation)
    {
        lock (_restartLock)
        {
            bool IsLatest([NotNullWhen(true)] string? old) =>
                !string.IsNullOrEmpty(old) && _latestRestarts.GetValueOrDefault(old) == sessionId;
            var restart = new Restart(sessionId, IsLatest(oldChat) && oldChat != sessionId ? oldChat : null, IsLatest(conversation) ? conversation : null);
            if (restart.OldChat is null && restart.Conversation is null) return null;
            if (restart.OldChat is not null) _restarts[restart.OldChat] = restart;
            if (restart.Conversation is not null) _restarts[restart.Conversation] = restart;
            return restart;
        }
    }

    /// <summary>The words that tell the agent to go on, or null: from the ledger, or from an agent that was stopped before it finished.</summary>
    private string? TakeContinuation(string conversation)
    {
        var recorded = Shutdown.ChatContinuation.Take(Ledger, Shutdown.LedgerKinds.Acp, conversation);
        lock (_restartLock)
            return _unfinishedContinuations.Remove(conversation, out var unfinished) ? recorded ?? unfinished : recorded;
    }

    private void NoteContinuationSent(Restart restart, string continuation)
    {
        lock (_restartLock) restart.Continuation = continuation;
    }

    /// <summary>A turn of the chat ended. One that failed, or that its agent did not survive, did not finish the continuation.</summary>
    private void OnRestartTurnEnded(string sessionId, string? outcome)
    {
        if (outcome is not (AgentTurnOutcomes.Done or AgentTurnOutcomes.Cancelled)) return;
        lock (_restartLock)
            foreach (var restart in _restarts.Values)
                if (restart.ChatId == sessionId) restart.Continuation = null;
    }

    private void ForgetRestartsOf(string sessionId)
    {
        lock (_restartLock)
            foreach (var old in _restarts.Where(r => r.Value.ChatId == sessionId).Select(r => r.Key).ToList())
                _restarts.Remove(old);
    }

    /// <summary>
    /// Before the agent of a new request loads the conversation: an earlier agent that took over from the same old chat gives back
    /// what it took and is stopped, so two never write one conversation. An agent another client holds is left alone with what it
    /// has; so is one the asking client holds when only the conversation is the same, since that can be another open chat of its.
    /// </summary>
    /// <returns>The chats whose agent was stopped here. Their transcripts are kept: <see cref="ForgetReplacedAsync"/>.</returns>
    private async Task<IReadOnlyList<string>> TakeBackAsync(string sessionId, string? oldChat, string? conversation, string clientId, CancellationToken ct)
    {
        List<Restart> earlier;
        lock (_restartLock)
            earlier = [.. new[] { oldChat, conversation }.Where(old => !string.IsNullOrEmpty(old))
                .Select(old => _restarts.GetValueOrDefault(old!)).OfType<Restart>().Where(r => r.ChatId != sessionId).Distinct()];

        var stopped = new List<string>();
        foreach (var restart in earlier)
        {
            await restart.Gate.WaitAsync(ct);
            try
            {
                lock (_restartLock)
                    if (!_restarts.ContainsValue(restart)) continue; // closed, or taken back by another request, while this waited
                if (_journal.OwnerOf(restart.ChatId) is { } holder
                    && !(holder == clientId && restart.OldChat is not null && restart.OldChat == oldChat))
                {
                    ServerLog.Log($"ACP restart: {restart.ChatId} keeps what it took over: a client holds it");
                    continue;
                }

                // The queue first: with none left, the end of the agent's turn neither sends a prompt nor pauses the queue.
                if (AgentIsGone(restart.OldChat)) await _queue.GiveBackAsync(restart.OldChat, restart.ChatId);
                string? unfinished;
                lock (_restartLock) unfinished = restart.Continuation;
                await StopAgentAsync(restart.ChatId, ct);
                lock (_restartLock)
                    if (unfinished is not null && restart.Conversation is not null) _unfinishedContinuations[restart.Conversation] = unfinished;
                ForgetRestartsOf(restart.ChatId);
                stopped.Add(restart.ChatId);
                ServerLog.Log($"ACP restart: {sessionId} takes over from {restart.ChatId}");
            }
            finally { restart.Gate.Release(); }
        }
        return stopped;
    }

    /// <summary>Only a chat whose agent is gone gives its queue up, or gets one back: a live one's queue is its own.</summary>
    private bool AgentIsGone([NotNullWhen(true)] string? chatId) => !string.IsNullOrEmpty(chatId)
        && (!_journal.TryGet(chatId, out var chat) || chat.Recovered || chat.Summarize().Exited);

    /// <summary>
    /// The new agent has the conversation, so it holds what the stopped ones' transcripts say. A chat that still has prompts of its
    /// own is kept.
    /// </summary>
    private async Task ForgetReplacedAsync(IReadOnlyList<string> stopped)
    {
        foreach (var chatId in stopped)
            if (!_queue.MayHave(chatId)) await CloseCoreAsync(chatId, CancellationToken.None);
    }
}
