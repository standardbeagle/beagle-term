using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// An <c>/acp</c> chat whose agent waits for the user's answer on a card (<c>notice_post</c> with a wait): what
/// <see cref="ManagedProcess.BeginUserWait"/> is for a terminal. To the chat the call is a tool that runs, so only the daemon
/// knows that nobody but the user can go on. Every window showing the chat hears it as <c>acp.waitingOn</c>, and one that
/// attaches meanwhile reads it in <c>acp.attached</c>; it is no history, so the transcript has neither.
/// </summary>
internal sealed partial class AcpRpcHandler
{
    /// <summary>One open wait. A class: two waits on one question are two, and each ends only itself.</summary>
    private sealed class UserWait(string thread, string question)
    {
        public string Thread { get; } = thread;
        public string Question { get; } = question;
    }

    private readonly object _userWaitsLock = new();

    /// <summary>The open waits by chat, oldest first. Under <see cref="_userWaitsLock"/>.</summary>
    private readonly Dictionary<string, List<UserWait>> _userWaits = new(StringComparer.Ordinal);

    /// <summary>The question each waiting chat waits on, its newest wait's. Written under the lock, read without it.</summary>
    private readonly ConcurrentDictionary<string, string> _waitingOn = new(StringComparer.Ordinal);

    /// <summary>The question the chat's agent waits for the user on, or null.</summary>
    internal string? WaitingOn(string sessionId) => _waitingOn.GetValueOrDefault(sessionId);

    /// <summary>The agent does nothing until the user answers: a question on a card, or a permission request.</summary>
    private bool NeedsUser(string sessionId) =>
        WaitingOn(sessionId) is not null || _acp.PendingPermissionRequestIds(sessionId).Count > 0;

    /// <summary>
    /// The chat <paramref name="callerId"/> begins waiting on the user. Returns what ends this wait, or null when that is no
    /// live chat. It also ends when its question is settled (<see cref="SettleUserWait"/>), when the connection that asked is
    /// gone (<paramref name="callerGone"/>; the request itself runs on, since an answer may still be mailed), and with the
    /// turn or the chat.
    /// </summary>
    internal Action? BeginUserWait(string callerId, string thread, string question, Task callerGone)
    {
        var wait = new UserWait(thread, question);
        string sessionId;
        lock (_userWaitsLock)
        {
            // Under the lock: EndChatCaller revokes the identity before it drops the waits, so none is left behind.
            if (AgentChatCallers.Of(callerId) is not { } chat) return null;
            sessionId = chat.SessionId;
            if (!_userWaits.TryGetValue(sessionId, out var waits)) _userWaits[sessionId] = waits = [];
            waits.Add(wait);
            SayWaitingOnLocked(sessionId);
        }
        var over = new CancellationTokenSource();
        _ = callerGone.ContinueWith(_ => EndUserWaits(sessionId, w => w == wait), over.Token,
            TaskContinuationOptions.None, TaskScheduler.Default);
        return () =>
        {
            over.Cancel();
            EndUserWaits(sessionId, w => w == wait);
        };
    }

    /// <summary>The chat's question in <paramref name="thread"/> is no longer the user's to answer now, or is put off.</summary>
    internal void SettleUserWait(string callerId, string thread)
    {
        if (AgentChatCallers.Of(callerId) is { } chat) EndUserWaits(chat.SessionId, w => w.Thread == thread);
    }

    private void EndUserWaits(string sessionId, Predicate<UserWait> which)
    {
        lock (_userWaitsLock)
        {
            if (!_userWaits.TryGetValue(sessionId, out var waits) || waits.RemoveAll(which) == 0) return;
            if (waits.Count == 0) _userWaits.Remove(sessionId);
            SayWaitingOnLocked(sessionId);
        }
    }

    /// <summary>Tells the windows when the question changed. Under the lock, so they hear the changes in their order.</summary>
    private void SayWaitingOnLocked(string sessionId)
    {
        var now = _userWaits.TryGetValue(sessionId, out var waits) ? waits[^1].Question : null;
        if (now == WaitingOn(sessionId)) return;
        if (now is null) _waitingOn.TryRemove(sessionId, out _);
        else _waitingOn[sessionId] = now;
        _surface.Announce(sessionId, "acp.waitingOn", new { sessionId, waitingOn = now });
    }
}
