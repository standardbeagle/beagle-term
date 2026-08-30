using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>Caps for an agent chat's detached transcript.</summary>
internal static class AgentTranscriptLimits
{
    /// <summary>
    /// Byte budget for one session's buffered notifications. The primary bound, because it
    /// matches the failure mode: an agent left working overnight streaming deltas into a
    /// transcript nobody is reading. Env-tunable for ops; 4 MB of serialized JSON by default,
    /// which is a long conversation and a small fraction of a single PTY's detach buffer budget
    /// times the number of sessions a user realistically leaves running.
    /// </summary>
    internal static readonly long MaxBytes = ParseEnvLong("BEAGLE_AGENT_TRANSCRIPT_BYTES", 4L * 1024 * 1024);

    /// <summary>Slot ceiling, so a flood of tiny per-token deltas is bounded too.</summary>
    internal const int MaxEntries = 16384;

    private static long ParseEnvLong(string name, long fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return long.TryParse(raw, out var v) && v > 0 ? v : fallback;
    }
}

/// <summary>One agent chat session's public metadata, as reported by <c>*.list</c>.</summary>
/// <param name="SessionId">The id the GUI names this chat by.</param>
/// <param name="Command">Agent CLI as launched, when known.</param>
/// <param name="Cwd">Directory the agent runs in.</param>
/// <param name="Attached">True while a live client owns it.</param>
/// <param name="Exited">True once the agent process is gone; the entry lingers so a
/// reattaching client still learns of the exit.</param>
/// <param name="Created">When the session was registered (UTC).</param>
/// <param name="LastActivity">Last notification recorded for it (UTC).</param>
/// <param name="BufferedNotifications">Transcript entries held for replay.</param>
/// <param name="DroppedNotifications">Entries evicted by the caps, cumulative.</param>
internal readonly record struct AgentSessionSummary(
    string SessionId,
    string? Command,
    string? Cwd,
    bool Attached,
    bool Exited,
    DateTime Created,
    DateTime LastActivity,
    int BufferedNotifications,
    long DroppedNotifications);

/// <summary>
/// Detach/attach bookkeeping and transcript buffering for agent chat sessions — ACP, Claude
/// (<c>ai.*</c>) and Copilot alike.
///
/// <para>
/// It exists because those three surfaces had the opposite of the tmux contract
/// (<c>.claude/rules/tmux-architecture.md</c>): each one's <c>CleanupClient</c> KILLED every
/// session the disconnecting client owned. A VPN blip or a GUI reload therefore destroyed a
/// running agent — the single most expensive thing in the app to lose — while PTY sessions and
/// PTY processes beside them survived by design. The asymmetry was invisible because ownership
/// and lifetime were the same field: dropping the owner meant disposing the session.
/// </para>
/// <para>
/// The fix is to separate them. A client disconnect clears OWNERSHIP; the session's lifetime is
/// now bounded only by the agent process exiting or the user closing the chat. Notifications
/// raised while nobody owns it accumulate in a bounded ring so a returning GUI can be handed the
/// conversation it missed instead of an empty pane. Deliberately NOT swept on a timer, unlike
/// abandoned session managers: reaping a detached agent ten minutes into a VPN outage is the very
/// bug this removes, and the daemon's idle self-shutdown is the backstop against true orphans.
/// </para>
/// <para>
/// <b>How far each surface is actually wired.</b> All three get the survival half: a disconnect
/// detaches rather than kills, and that is covered by <c>AgentSessionJournalTests</c> and, for
/// ACP, end to end by <c>AcpReconnectSurvivalTests</c>. ACP and Copilot get the RESTORE half —
/// the GUI records the desktop linkage on created and sends <c>acp:list</c> / <c>acp:attach</c>
/// and <c>copilot:list</c> / <c>copilot:attach</c> on desktop restore, one verification per
/// surface because each has its own journal. <c>ai.*</c> has no production caller, so nothing
/// restores it — and nothing calls any <c>*.detach</c> from outside this project: a client
/// disconnect is what detaches. Do not read "the journal handles all three" as "all three
/// reconnect".
/// </para>
/// <para>
/// Thread-safety: each entry serializes its own transcript and owner under an internal lock. No
/// lock is held across an await — attach snapshots under the lock, sends outside it, and holds
/// live notifications behind a replay cursor so a reattaching client cannot see a newer message
/// before an older one.
/// </para>
/// </summary>
internal sealed class AgentSessionJournal
{
    private readonly string _kind;
    private readonly ConcurrentDictionary<string, AgentSessionEntry> _entries = new();

    /// <param name="kind">Surface name for logs, e.g. <c>acp</c>, <c>ai</c>, <c>copilot</c>.</param>
    public AgentSessionJournal(string kind) => _kind = kind;

    public string Kind => _kind;

    /// <summary>Registers a newly created session as owned by its creator.</summary>
    public AgentSessionEntry Register(string sessionId, string ownerClientId, string? command, string? cwd)
    {
        var entry = new AgentSessionEntry(sessionId, command, cwd) { OwnerClientId = ownerClientId };
        _entries[sessionId] = entry;
        return entry;
    }

    public bool TryGet(string sessionId, out AgentSessionEntry entry)
        => _entries.TryGetValue(sessionId, out entry!);

    /// <summary>
    /// Why a session the live map no longer holds is missing, phrased for the user.
    ///
    /// <para>
    /// The journal outlives the agent: an entry stays, with <c>ExitedAt</c> set, after the child
    /// process is gone. So "this daemon is not running that session" has three quite different
    /// causes, and reporting all of them as <c>session '&lt;id&gt;' not found</c> told the user
    /// their conversation had never existed — when the truth was usually that the agent had
    /// exited minutes ago, which is recoverable and worth saying. An unknown id, by contrast,
    /// means either a stale client or a session lost with a previous daemon, and the client can
    /// tell those apart from its own records (see the daemonInstanceId the PTY path stamps).
    /// </para>
    /// </summary>
    public string DescribeMissing(string sessionId)
    {
        if (!_entries.TryGetValue(sessionId, out var entry))
            return $"{_kind} session '{sessionId}' not found on this session server — it belongs "
                 + "to an earlier one, or it was already closed";

        var summary = entry.Summarize();
        if (summary.Exited)
            return $"the {_kind} agent for session '{sessionId}' exited; start a new one to continue";

        // The journal believes it is alive while the live map disagrees: a genuine internal
        // inconsistency, and worth saying so rather than blaming the caller's id.
        return $"{_kind} session '{sessionId}' is recorded but not running on this session server";
    }

    /// <summary>The client currently owning a session, or null when detached/unknown.</summary>
    public string? OwnerOf(string sessionId)
        => _entries.TryGetValue(sessionId, out var e) ? e.OwnerClientId : null;

    /// <summary>
    /// Records a notification against a session and reports the client it should be sent to
    /// live, or null when it must only be buffered (nobody attached, or a replay in flight).
    /// </summary>
    public string? RecordAndResolveOwner(string sessionId, string notification)
    {
        if (!_entries.TryGetValue(sessionId, out var entry)) return null;
        return entry.Record(notification);
    }

    /// <summary>
    /// Transfers ownership of a session to <paramref name="clientId"/>. Returns null when the
    /// session is unknown — a caller must answer "not found" rather than inventing one.
    /// </summary>
    public AgentSessionEntry? Attach(string sessionId, string clientId)
    {
        if (!_entries.TryGetValue(sessionId, out var entry)) return null;
        entry.Attach(clientId);
        return entry;
    }

    /// <summary>
    /// Releases every session <paramref name="clientId"/> owned, leaving them ALIVE and detached.
    /// Returns the ids released, for logging.
    /// </summary>
    public IReadOnlyList<string> DetachClient(string clientId)
    {
        List<string>? released = null;
        foreach (var (sessionId, entry) in _entries)
        {
            if (!entry.DetachIf(clientId)) continue;
            (released ??= []).Add(sessionId);
        }
        return released ?? (IReadOnlyList<string>)[];
    }

    /// <summary>Drops a session from the journal (the user closed the chat).</summary>
    public bool Forget(string sessionId) => _entries.TryRemove(sessionId, out _);

    /// <summary>
    /// Marks a session's agent as gone WITHOUT dropping it, so a client that was disconnected at
    /// the moment the agent exited still learns of the exit on reattach instead of finding
    /// nothing. Mirrors the exited-PTY retention window in <c>SessionServer.SweepExitedProcesses</c>.
    /// </summary>
    public void MarkExited(string sessionId)
    {
        if (_entries.TryGetValue(sessionId, out var entry)) entry.MarkExited();
    }

    /// <summary>
    /// Drops sessions whose agent exited before <paramref name="cutoff"/>. Without this the
    /// journal would hold every finished conversation for the daemon's lifetime.
    /// </summary>
    public int PruneExited(DateTime cutoff)
    {
        var pruned = 0;
        foreach (var (sessionId, entry) in _entries)
        {
            if (entry.ExitedAt is not { } at || at >= cutoff) continue;
            if (_entries.TryRemove(new KeyValuePair<string, AgentSessionEntry>(sessionId, entry)))
                pruned++;
        }
        return pruned;
    }

    /// <summary>Every live session, attached or not.</summary>
    public IReadOnlyList<AgentSessionSummary> List()
    {
        var list = new List<AgentSessionSummary>(_entries.Count);
        foreach (var (_, entry) in _entries)
            list.Add(entry.Summarize());
        return list;
    }

    public int Count => _entries.Count;
}

/// <summary>One agent chat session's ownership and buffered transcript.</summary>
internal sealed class AgentSessionEntry
{
    private readonly object _lock = new();
    private readonly Queue<(long Seq, string Json, int Bytes)> _transcript = new();
    private long _seqCounter;
    private long _bufferedBytes;
    private long _dropped;

    /// <summary>
    /// Non-null while an <see cref="Attach"/> replay is draining. Live notifications are buffered
    /// rather than sent during that window, so a reattaching client cannot receive a message
    /// raised now before the backlog it is still being handed.
    /// </summary>
    private string? _replayingFor;

    public string SessionId { get; }
    public string? Command { get; }
    public string? Cwd { get; }
    public DateTime Created { get; } = DateTime.UtcNow;
    public DateTime LastActivity { get; private set; } = DateTime.UtcNow;

    /// <summary>The attached client, or null when detached. Ownership, never lifetime.</summary>
    public string? OwnerClientId { get; set; }

    /// <summary>When the last owner went away; null while attached.</summary>
    public DateTime? DetachedAt { get; private set; }

    /// <summary>When the agent process exited; null while it is running.</summary>
    public DateTime? ExitedAt { get; private set; }

    /// <summary>Records that the agent is gone. The transcript is kept for the retention window.</summary>
    public void MarkExited()
    {
        lock (_lock) { ExitedAt ??= DateTime.UtcNow; }
    }

    public AgentSessionEntry(string sessionId, string? command, string? cwd)
    {
        SessionId = sessionId;
        Command = command;
        Cwd = cwd;
    }

    /// <summary>
    /// Buffers <paramref name="notification"/> and returns the client to send it to live, or null
    /// when it must stay buffered.
    /// </summary>
    public string? Record(string notification)
    {
        lock (_lock)
        {
            LastActivity = DateTime.UtcNow;
            Append(notification);
            return _replayingFor is null ? OwnerClientId : null;
        }
    }

    private void Append(string notification)
    {
        var bytes = notification.Length * sizeof(char);
        while (_transcript.Count > 0
               && (_transcript.Count >= AgentTranscriptLimits.MaxEntries
                   || _bufferedBytes + bytes > AgentTranscriptLimits.MaxBytes))
        {
            var evicted = _transcript.Dequeue();
            _bufferedBytes -= evicted.Bytes;
            _dropped++;
        }

        _transcript.Enqueue((unchecked(_seqCounter++), notification, bytes));
        _bufferedBytes += bytes;
    }

    /// <summary>Claims the session for a client and opens a replay window.</summary>
    public void Attach(string clientId)
    {
        lock (_lock)
        {
            OwnerClientId = clientId;
            DetachedAt = null;
            _replayingFor = clientId;
        }
    }

    /// <summary>
    /// Takes the next batch of buffered notifications for the replay opened by
    /// <see cref="Attach"/>, advancing <paramref name="cursor"/>. Returns an empty batch and
    /// closes the replay window when the backlog is exhausted, so the caller's drain loop ends
    /// and live sends resume.
    /// </summary>
    public IReadOnlyList<string> TakeReplayBatch(string clientId, ref long cursor, int max = 256)
    {
        lock (_lock)
        {
            // A second client attached while we were sending: that replay owns the session now.
            if (_replayingFor != clientId) return [];

            List<string>? batch = null;
            foreach (var (seq, json, _) in _transcript)
            {
                if (seq < cursor) continue;
                (batch ??= []).Add(json);
                cursor = seq + 1;
                if (batch.Count >= max) break;
            }

            if (batch is null)
            {
                _replayingFor = null;
                return [];
            }
            return batch;
        }
    }

    /// <summary>Abandons an in-flight replay (the attaching client's transport died).</summary>
    public void CancelReplay(string clientId)
    {
        lock (_lock)
        {
            if (_replayingFor == clientId) _replayingFor = null;
        }
    }

    /// <summary>
    /// Releases ownership iff <paramref name="clientId"/> still holds it. Id-checked, because a
    /// plain owner-equals-then-clear races a concurrent <see cref="Attach"/> and would strip a
    /// freshly attached client — the same hazard <c>ManagedSession.DetachIf</c> guards.
    /// </summary>
    public bool DetachIf(string clientId)
    {
        lock (_lock)
        {
            if (OwnerClientId != clientId) return false;
            OwnerClientId = null;
            DetachedAt = DateTime.UtcNow;
            if (_replayingFor == clientId) _replayingFor = null;
            return true;
        }
    }

    public AgentSessionSummary Summarize()
    {
        lock (_lock)
        {
            return new AgentSessionSummary(
                SessionId, Command, Cwd,
                Attached: OwnerClientId is not null,
                Exited: ExitedAt is not null,
                Created, LastActivity,
                BufferedNotifications: _transcript.Count,
                DroppedNotifications: _dropped);
        }
    }
}

/// <summary>
/// The attach half of the tmux contract for agent chats, shared by every agent RPC surface so
/// <c>acp.attach</c>, <c>ai.attach</c> and <c>copilot.attach</c> cannot drift in ordering or in
/// how they treat a client that dies mid-replay.
/// </summary>
internal static class AgentSessionAttach
{
    /// <summary>
    /// Hands <paramref name="client"/> the notifications it missed, oldest first, then closes the
    /// replay window so live events resume. Stops on a faulted transport rather than spinning
    /// through a backlog nobody is receiving.
    /// </summary>
    public static async Task ReplayAsync(
        AgentSessionEntry entry, ServerClient client, CancellationToken ct)
    {
        long cursor = 0;
        try
        {
            while (true)
            {
                var batch = entry.TakeReplayBatch(client.Id, ref cursor);
                if (batch.Count == 0) return;

                foreach (var json in batch)
                {
                    await client.WriteLineAsync(json, ct).ConfigureAwait(false);
                    if (client.IsFaulted)
                    {
                        entry.CancelReplay(client.Id);
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            entry.CancelReplay(client.Id);
            ServerLog.Log($"Agent transcript replay for {entry.SessionId} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
