using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>Where a <c>/claude</c> chat handed over to a terminal is (design §4.5, D8).</summary>
internal enum ClaudeHandoverPhase
{
    /// <summary>The handover began: the turn is being settled and the chat's CLI ended.</summary>
    Stopping,
    /// <summary><c>claude --resume</c> runs in a terminal; the chat waits.</summary>
    InTerminal,
    /// <summary>The terminal has exited (or never started): Back to chat may resume the conversation.</summary>
    TerminalExited,
    /// <summary>Back to chat is starting the stream-json CLI again.</summary>
    Returning,
}

/// <summary>
/// One <c>/claude</c> chat that is continuing in a terminal. Keyed by the chat's own (pipes) process id, which stays the
/// chat's id on every surface until Back to chat replaces it. Mutated only under <see cref="ClaudeTerminalHandovers"/>'s lock.
/// </summary>
internal sealed class ClaudeHandoverRecord
{
    public required string ChatId { get; init; }
    /// <summary>The CLI's conversation id, from its init line: what both <c>--resume</c>s name.</summary>
    public required string SessionId { get; init; }
    public required string SessionManagerId { get; init; }
    /// <summary>Where the chat's CLI ran: the terminal and the chat's return start there.</summary>
    public required string? Cwd { get; init; }
    /// <summary>The chat's own argv (program first): its flags come back with Back to chat.</summary>
    public required IReadOnlyList<string> ChatArgv { get; init; }
    public ClaudeHandoverPhase Phase { get; set; } = ClaudeHandoverPhase.Stopping;
    public string? TerminalProcessId { get; set; }
    /// <summary>The client that asked for the handover (it may not be a window): it hears every change too.</summary>
    public string? RequesterClientId { get; set; }
    /// <summary>Why the terminal could not be opened (allowlisted text), when it could not.</summary>
    public string? TerminalError { get; set; }
    public DateTimeOffset Since { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// The handover as every window reads it. <c>canReturn</c> is the daemon's verdict on Back to chat, and
    /// <c>returnBlocked</c> says why not — the window never works it out for itself.
    /// </summary>
    public Dictionary<string, object?> ToWire() => new()
    {
        ["state"] = Phase switch
        {
            ClaudeHandoverPhase.Stopping => "stopping",
            ClaudeHandoverPhase.InTerminal => "terminal",
            ClaudeHandoverPhase.TerminalExited => "terminal-exited",
            _ => "returning",
        },
        ["sessionId"] = SessionId,
        ["sessionManagerId"] = SessionManagerId,
        ["cwd"] = Cwd,
        ["terminalProcessId"] = TerminalProcessId,
        ["terminalLive"] = Phase == ClaudeHandoverPhase.InTerminal,
        ["terminalError"] = TerminalError,
        ["canReturn"] = Phase == ClaudeHandoverPhase.TerminalExited,
        ["returnBlocked"] = Phase switch
        {
            ClaudeHandoverPhase.Stopping => "The chat is still handing over.",
            ClaudeHandoverPhase.InTerminal => "Claude is still running in the terminal. Exit it there (/exit) to come back.",
            ClaudeHandoverPhase.Returning => "The chat is already coming back.",
            _ => null,
        },
        ["since"] = Since.ToUnixTimeMilliseconds(),
    };
}

/// <summary>
/// The daemon's record of which <c>/claude</c> conversations are in a terminal (D8): the one place that decides
/// whether a handover may begin, whether Back to chat may run, and whether a <c>--resume</c> spawn of the same
/// conversation must wait. The chat and the terminal never run the same conversation at once.
/// </summary>
internal sealed class ClaudeTerminalHandovers
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ClaudeHandoverRecord> _byChat = new(StringComparer.Ordinal);

    /// <summary>Starts a handover for <paramref name="record"/>'s chat; false when one already runs for it or its conversation.</summary>
    public bool TryBegin(ClaudeHandoverRecord record)
    {
        lock (_lock)
        {
            if (_byChat.ContainsKey(record.ChatId)) return false;
            if (_byChat.Values.Any(r => string.Equals(r.SessionId, record.SessionId, StringComparison.OrdinalIgnoreCase)))
                return false;
            _byChat[record.ChatId] = record;
            return true;
        }
    }

    /// <summary>A copy of the chat's handover as the wire shows it, or null.</summary>
    public Dictionary<string, object?>? WireOf(string chatId)
    {
        lock (_lock) return _byChat.TryGetValue(chatId, out var r) ? r.ToWire() : null;
    }

    /// <summary>The chat is handed over (any phase): its queue is held and its conversation is not the chat's to run.</summary>
    public bool Holds(string chatId)
    {
        lock (_lock) return _byChat.ContainsKey(chatId);
    }

    /// <summary>A snapshot of the record (its immutable half and the phase now), or null.</summary>
    public (ClaudeHandoverRecord Record, ClaudeHandoverPhase Phase, string? TerminalId)? Get(string chatId)
    {
        lock (_lock) return _byChat.TryGetValue(chatId, out var r) ? (r, r.Phase, r.TerminalProcessId) : null;
    }

    /// <summary>Moves the chat's handover from <paramref name="from"/> to <paramref name="to"/>; false if it was not in <paramref name="from"/>.</summary>
    public bool TryMove(string chatId, ClaudeHandoverPhase from, ClaudeHandoverPhase to, Action<ClaudeHandoverRecord>? also = null)
    {
        lock (_lock)
        {
            if (!_byChat.TryGetValue(chatId, out var r) || r.Phase != from) return false;
            r.Phase = to;
            also?.Invoke(r);
            return true;
        }
    }

    /// <summary>The terminal <paramref name="terminalId"/> of a handover exited: the chat may come back. Returns that chat's id.</summary>
    public string? OnTerminalExited(string terminalId)
    {
        lock (_lock)
        {
            foreach (var r in _byChat.Values)
            {
                if (r.TerminalProcessId != terminalId || r.Phase != ClaudeHandoverPhase.InTerminal) continue;
                r.Phase = ClaudeHandoverPhase.TerminalExited;
                return r.ChatId;
            }
            return null;
        }
    }

    /// <summary>
    /// A conversation a <c>/claude</c> spawn may not resume now: one that is in a terminal, or on its way there or
    /// back. Back to chat's own spawn passes <paramref name="exceptChat"/>.
    /// </summary>
    public bool IsConversationBusy(string? sessionId, string? exceptChat = null)
    {
        if (string.IsNullOrEmpty(sessionId)) return false;
        lock (_lock)
            return _byChat.Values.Any(r => r.ChatId != exceptChat
                && string.Equals(r.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The handover is over (the chat came back, or was closed).</summary>
    public void Remove(string chatId)
    {
        lock (_lock) _byChat.Remove(chatId);
    }

    /// <summary>For tests.</summary>
    public int Count
    {
        get { lock (_lock) return _byChat.Count; }
    }
}

/// <summary>The two command lines of a handover, both built from the chat's own argv.</summary>
internal static class ClaudeHandoverArgv
{
    /// <summary>The stream-json protocol a chat speaks; an interactive terminal must not be given it.</summary>
    private static readonly HashSet<string> ProtocolValueOptions = new(StringComparer.Ordinal)
    {
        "--input-format", "--output-format", "--permission-prompt-tool",
    };

    private static readonly HashSet<string> ProtocolFlags = new(StringComparer.Ordinal)
    {
        "--verbose", "--replay-user-messages", "--include-partial-messages",
    };

    /// <summary>
    /// <c>claude &lt;the user's flags&gt; --resume &lt;id&gt;</c> for a terminal: <see cref="ClaudeResumeArgv.Build"/>
    /// without <c>-p</c>, and without the stream-json protocol, which an interactive CLI would read as a request to
    /// speak JSON. Null when the chat is not claude or the id is not a conversation id.
    /// </summary>
    public static IReadOnlyList<string>? ForTerminal(IReadOnlyList<string> chatArgv, string sessionId)
    {
        if (ClaudeResumeArgv.Build(chatArgv, sessionId, keepPrint: false) is not { } resume) return null;
        var result = new List<string> { resume[0] };
        for (var i = 1; i < resume.Count; i++)
        {
            var a = resume[i];
            if (ProtocolFlags.Contains(a)) continue;
            if (ProtocolValueOptions.Contains(a))
            {
                if (i + 1 < resume.Count) i++;
                continue;
            }
            var eq = a.IndexOf('=');
            if (eq > 0 && ProtocolValueOptions.Contains(a[..eq])) continue;
            result.Add(a);
        }
        return result;
    }

    /// <summary>The chat again: its own argv, stream-json and <c>-p</c> kept, with <c>--resume &lt;id&gt;</c>.</summary>
    public static IReadOnlyList<string>? ForChat(IReadOnlyList<string> chatArgv, string sessionId) =>
        ClaudeResumeArgv.Build(chatArgv, sessionId, keepPrint: true);
}
