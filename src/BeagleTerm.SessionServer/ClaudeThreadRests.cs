namespace BeagleTerm.SessionServer;

/// <summary>Where a finished thread's CLI is while the daemon keeps it stopped (docs/design/chat-threads.md §4.3).</summary>
internal enum ClaudeRestPhase
{
    /// <summary>The CLI is being ended.</summary>
    Stopping,
    /// <summary>Nothing runs; the next message starts the CLI again.</summary>
    Resting,
    /// <summary>The CLI is starting again under the same id and has not answered yet.</summary>
    Waking,
}

/// <summary>
/// One thread the daemon stopped because it had finished. Keyed by the chat's process id, which it keeps when it starts
/// again. The phase, the holder and the error change only under <see cref="ClaudeThreadRests"/>'s lock.
/// </summary>
internal sealed class ClaudeRestRecord
{
    public required string ChatId { get; init; }
    /// <summary>The conversation the CLI announced: what <c>--resume</c> names.</summary>
    public required string SessionId { get; init; }
    public required string SessionManagerId { get; init; }
    public required string? Cwd { get; init; }
    /// <summary>The CLI's own argv (program first): its flags come back with it.</summary>
    public required IReadOnlyList<string> Argv { get; init; }
    /// <summary>What the spawner added to its environment. In memory only.</summary>
    public IReadOnlyDictionary<string, string>? ExtraEnv { get; init; }
    /// <summary>What the user changed in the chat since its launch: set again before the next message.</summary>
    public required ClaudeChatSettings Settings { get; init; }
    public ClaudeRestPhase Phase { get; set; } = ClaudeRestPhase.Stopping;
    /// <summary>The connection that had the chat when it stopped: it is told what becomes of it.</summary>
    public string? HolderClientId { get; init; }
    /// <summary>Whether that connection still shows the conversation as it stopped: it then goes on without a replay.</summary>
    public bool InPlace { get; set; } = true;
    /// <summary>Which start this is, counted from 1: what is learned late about an earlier one says nothing about this one.</summary>
    public int Wake { get; set; }
    /// <summary>The CLI the current start made, or null before there is one.</summary>
    public ManagedProcess? Cli { get; set; }
    /// <summary>Why the last start failed, in words for the user.</summary>
    public string? Error { get; set; }
    /// <summary>A start nobody can say the outcome of may have left a CLI in the conversation, and no other start was made since.</summary>
    public bool Unsure { get; set; }
    /// <summary>What the Resume behind the start under way was to send is gone: that start may go on, another one needs a new Resume.</summary>
    public bool ResumeOver { get; set; }
    /// <summary>Why it is not starting although something waits for it: no room for one more agent.</summary>
    public string? Waiting { get; set; }
    /// <summary>Not started again before this: booking room for it failed, and asking at once would only fail again.</summary>
    public DateTime NotBefore { get; set; }

    public Dictionary<string, object?> ToWire() => new()
    {
        ["state"] = Phase switch
        {
            ClaudeRestPhase.Stopping => "stopping",
            ClaudeRestPhase.Resting => "resting",
            _ => "waking",
        },
        ["sessionId"] = SessionId,
        ["sessionManagerId"] = SessionManagerId,
        ["cwd"] = Cwd,
        ["argv"] = Argv,
        ["error"] = Error,
    };
}

/// <summary>
/// Which threads the daemon has stopped, and the one place that decides who may start one again. Kept in memory: after a
/// daemon restart such a chat is an ordinary recovered one, with its transcript and its Resume.
/// </summary>
internal sealed class ClaudeThreadRests
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ClaudeRestRecord> _byChat = new(StringComparer.Ordinal);

    public bool TryBegin(ClaudeRestRecord record)
    {
        lock (_lock) return _byChat.TryAdd(record.ChatId, record);
    }

    public bool Holds(string chatId)
    {
        lock (_lock) return _byChat.ContainsKey(chatId);
    }

    /// <summary>All it holds, in any phase.</summary>
    public IReadOnlyCollection<string> ChatIds()
    {
        lock (_lock) return [.. _byChat.Keys];
    }

    public ClaudeRestPhase? PhaseOf(string chatId)
    {
        lock (_lock) return _byChat.TryGetValue(chatId, out var r) ? r.Phase : null;
    }

    public ClaudeRestRecord? Get(string chatId)
    {
        lock (_lock) return _byChat.GetValueOrDefault(chatId);
    }

    public Dictionary<string, object?>? WireOf(string chatId)
    {
        lock (_lock) return _byChat.TryGetValue(chatId, out var r) ? r.ToWire() : null;
    }

    /// <summary>
    /// What the chat's queue says while it is held here, or null when it is not. A chat that waits for room says so while it asks for
    /// some again, too: that it still has none is no news (<see cref="TryWaitForRoom"/>), so nobody would say it afterwards.
    /// tests/Statewalk/models/checked/thread-says-why.kdl.
    /// </summary>
    public string? HoldText(string chatId)
    {
        lock (_lock)
            return !_byChat.TryGetValue(chatId, out var r) ? null
                : r.Phase != ClaudeRestPhase.Resting ? r.Waiting ?? ChatQueuePauses.Resting
                : r.Error ?? r.Waiting ?? ChatQueuePauses.Resting;
    }

    /// <summary>The chats that would start again if there were room.</summary>
    public string[] WaitingForRoom()
    {
        lock (_lock) return _byChat.Values.Where(r => r is { Phase: ClaudeRestPhase.Resting, Waiting: not null }).Select(r => r.ChatId).ToArray();
    }

    public bool TryMove(string chatId, ClaudeRestPhase from, ClaudeRestPhase to, Action<ClaudeRestRecord>? also = null)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r) || r.Phase != from) return false;
            r.Phase = to;
            also?.Invoke(r);
            return true;
        }
    }

    /// <summary>
    /// Begins the next start of a resting chat and says which one it is; null when it is not to be started. A start that
    /// nobody can say the outcome of may have left a CLI in the same conversation: only the user's Resume
    /// (<paramref name="resume"/>) starts another, not a message or an edit of the queue.
    /// </summary>
    public int? TryBeginWake(string chatId, bool resume = false)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r) || r.Phase != ClaudeRestPhase.Resting) return null;
            if (r.Error == ChatQueuePauses.WakeUnsure && !resume) return null;
            r.Phase = ClaudeRestPhase.Waking;
            r.Error = null;
            r.Cli = null;
            r.ResumeOver = false;
            return ++r.Wake;
        }
    }

    /// <summary>The CLI that start <paramref name="wake"/> made.</summary>
    public void SetCli(string chatId, int wake, ManagedProcess cli)
    {
        lock (_lock)
            // The user asked for this one knowing of the doubt, which is settled only now that it exists.
            if (_byChat.TryGetValue(chatId, out var r) && r.Wake == wake) (r.Cli, r.Unsure) = (cli, false);
    }

    /// <summary>The start under way whose CLI is <paramref name="cli"/>; null when it is no start's, or an earlier one's.</summary>
    public int? WakeOf(string chatId, ManagedProcess? cli)
    {
        lock (_lock)
            return cli is not null && _byChat.TryGetValue(chatId, out var r) && r.Phase == ClaudeRestPhase.Waking
                && ReferenceEquals(r.Cli, cli) ? r.Wake : null;
    }

    /// <summary>
    /// Nothing is left to send. A chat that waits for room waits no more, and a Resume that answered a doubt is over: the
    /// next message does not start the thread by it. False when neither was so. <paramref name="also"/> gives up its turn.
    /// </summary>
    public bool NothingToSend(string chatId, Action? also = null)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r)) return false;
            // What has begun goes on; should it end up waiting for room, it does so without that Resume.
            if (r.Phase == ClaudeRestPhase.Waking) r.ResumeOver = r.Unsure;
            if (r.Phase != ClaudeRestPhase.Resting || r.Error is not null || (r.Waiting is null && !r.Unsure)) return false;
            r.Waiting = null;
            if (r.Unsure) r.Error = ChatQueuePauses.WakeUnsure;
            also?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// The start under way has no room: back to rest, to begin once there is. Null when it is no longer under way, else
    /// whether what the chat says changed. <paramref name="also"/> runs before anyone can begin the next start, and is told
    /// whether the chat does not wait after all: the Resume behind it is over.
    /// </summary>
    public bool? TryWaitForRoom(string chatId, string wait, Action<bool>? also = null)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r) || r.Phase != ClaudeRestPhase.Waking) return null;
            var was = r.Waiting;
            r.Phase = ClaudeRestPhase.Resting;
            (r.Waiting, r.Error) = r.ResumeOver ? (null, ChatQueuePauses.WakeUnsure) : (wait, r.Error);
            also?.Invoke(r.ResumeOver);
            return r.ResumeOver || wait != was;
        }
    }

    /// <summary>
    /// Start <paramref name="wake"/> failed: back to rest. False when that start is no longer the one under way.
    /// <paramref name="also"/> runs before anyone can begin the next one.
    /// </summary>
    public bool TryFailWake(string chatId, int wake, string error, Action? also = null)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r) || r.Phase != ClaudeRestPhase.Waking || r.Wake != wake) return false;
            r.Phase = ClaudeRestPhase.Resting;
            // A start that failed before it made anything says nothing about the unsure one before it.
            r.Unsure |= error == ChatQueuePauses.WakeUnsure;
            r.Error = r.Unsure ? ChatQueuePauses.WakeUnsure : error;
            also?.Invoke();
            return true;
        }
    }

    /// <summary>Takes the record away if it is in <paramref name="phase"/> (any, when null).</summary>
    public ClaudeRestRecord? Remove(string chatId, ClaudeRestPhase? phase = null)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r) || (phase is { } p && r.Phase != p)) return null;
            _byChat.Remove(chatId);
            return r;
        }
    }

    /// <summary>The page <paramref name="clientId"/> showed the chat in was reloaded: it has no conversation left to go on in.</summary>
    public void ReadAnew(string chatId, string clientId)
    {
        lock (_lock) if (_byChat.TryGetValue(chatId, out var r) && r.HolderClientId == clientId) r.InPlace = false;
    }

    /// <summary>The chat that holds a conversation, and where it is; null when none does.</summary>
    public (string ChatId, ClaudeRestPhase Phase)? HolderOf(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return null;
        lock (_lock)
        {
            foreach (var r in _byChat.Values)
                if (string.Equals(r.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)) return (r.ChatId, r.Phase);
            return null;
        }
    }
}
