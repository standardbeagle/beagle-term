using System.Collections.Concurrent;
using BeagleTerm.Terminal;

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
/// <param name="Recovered">True when the transcript was read back from a PREVIOUS daemon's
/// store: the agent is gone with that daemon, but the conversation is not.</param>
/// <param name="RecoveredFromDaemonInstanceId">The daemon that wrote it, when it said.</param>
internal readonly record struct AgentSessionSummary(
    string SessionId,
    string? Command,
    string? Cwd,
    bool Attached,
    bool Exited,
    DateTime Created,
    DateTime LastActivity,
    int BufferedNotifications,
    long DroppedNotifications,
    bool Recovered = false,
    string? RecoveredFromDaemonInstanceId = null,
    string? AgentSessionId = null);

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
    private readonly TranscriptStore? _store;
    private readonly ConcurrentDictionary<string, AgentSessionEntry> _entries = new();
    // Protected by _entries, together with replacement and ownership transitions.
    private readonly Dictionary<string, AgentSessionEntry?> _reservedCreates = new();

    /// <param name="kind">Surface name for logs, e.g. <c>acp</c>, <c>ai</c>, <c>copilot</c>.</param>
    /// <param name="store">
    /// Where transcripts are mirrored so they outlive this daemon; null keeps them memory-only.
    /// The kind doubles as the store's namespace.
    /// </param>
    public AgentSessionJournal(string kind, TranscriptStore? store = null)
    {
        _kind = kind;
        _store = store;
    }

    public string Kind => _kind;

    // ACP and Copilot reserve a memory-only entry until the handshake succeeds. A failed
    // create/resume must not reset the recovered transcript on disk or discard its original entry.
    // allowExited: an entry whose agent EXITED on this daemon (not only a recovered one) may be
    // replaced too — Copilot's contract, where reusing an exited chat's id is a restart. The
    // replaced entry is restored by RollbackCreate if the create fails, so a missing or
    // unauthenticated CLI no longer costs the user the conversation it was meant to continue.
    internal AgentSessionEntry? ReserveCreate(string sessionId, string ownerClientId,
        string? command, string? cwd, out AgentSessionEntry? previous, bool allowExited = false)
    {
        lock (_entries)
        {
            _entries.TryGetValue(sessionId, out previous);
            var replaceable = previous is not null
                && (previous.Recovered || allowExited && previous.ExitedAt is not null);
            if (previous is not null && (!replaceable
                || previous.OwnerClientId is { } owner && owner != ownerClientId)) return null;
            var entry = new AgentSessionEntry(sessionId, command, cwd) { OwnerClientId = ownerClientId };
            _reservedCreates.Add(sessionId, previous);
            _entries[sessionId] = entry;
            return entry;
        }
    }

    internal void CommitCreate(AgentSessionEntry entry, string? agentSessionId)
    {
        lock (_entries)
        {
            if (!_entries.TryGetValue(entry.SessionId, out var current) || !ReferenceEquals(current, entry))
                throw new InvalidOperationException("Agent session creation was superseded");
            entry.StartPersisting(_store, _kind, agentSessionId);
            _reservedCreates.Remove(entry.SessionId);
        }
    }

    internal void RollbackCreate(AgentSessionEntry entry, AgentSessionEntry? previous)
    {
        lock (_entries)
        {
            if (!_entries.TryGetValue(entry.SessionId, out var current) || !ReferenceEquals(current, entry)) return;
            if (previous is null) _entries.TryRemove(entry.SessionId, out _);
            else _entries[entry.SessionId] = previous;
            _reservedCreates.Remove(entry.SessionId);
        }
    }

    /// <summary>Registers a newly created session as owned by its creator.</summary>
    public AgentSessionEntry Register(string sessionId, string ownerClientId, string? command, string? cwd)
    {
        lock (_entries)
        {
            var entry = new AgentSessionEntry(sessionId, command, cwd) { OwnerClientId = ownerClientId };
            if (_store is { } store)
            {
                store.Begin(_kind, sessionId, new TranscriptHeader
                {
                    Command = command,
                    Cwd = cwd,
                    DaemonInstanceId = SessionServer.InstanceId,
                });
                entry.Persist = line => store.Append(_kind, sessionId, line);
            }
            _entries[sessionId] = entry;
            return entry;
        }
    }

    /// <summary>
    /// Loads every transcript a previous daemon left in the store as an exited, detached,
    /// <see cref="AgentSessionEntry.Recovered"/> session. Call once at daemon start, before any
    /// client can register a session under a recycled id.
    ///
    /// <para>
    /// A recovered session cannot be talked to — its agent died with the daemon that ran it —
    /// but it CAN be attached: the replay hands the client the conversation, and the attach's
    /// live-state notification says the agent is gone. That is the difference between a chat
    /// that comes back read-only and a toast that says "lost". It is not swept by the exited
    /// TTL (that window exists so a client learns of an exit it missed, and ten minutes is not
    /// long enough for someone to come back after a restart); it goes when the user closes it or
    /// when the store's retention does.
    /// </para>
    /// </summary>
    public int RecoverFromStore()
    {
        if (_store is null) return 0;
        var count = 0;
        foreach (var t in _store.LoadAll(_kind))
        {
            var sessionId = t.Header.Key;
            if (string.IsNullOrEmpty(sessionId) || _entries.ContainsKey(sessionId)) continue;
            // One malformed transcript costs only itself: this runs in the handler's constructor,
            // i.e. at daemon start, and a throw here used to stop the daemon starting at all.
            AgentSessionEntry entry;
            try { entry = AgentSessionEntry.FromTranscript(sessionId, t); }
            catch (Exception ex)
            {
                ServerLog.Log($"Skipping unreadable {_kind} transcript: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            if (_entries.TryAdd(sessionId, entry)) count++;
        }
        if (count > 0)
            ServerLog.Log($"Recovered {count} {_kind} transcript(s) from a previous session server");
        return count;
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
        lock (_entries)
            if (_reservedCreates.ContainsKey(sessionId))
                return "The agent session is still being created; retry after creation finishes";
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

    /// <summary>
    /// The JSON-RPC code an attach to a missing session answers with. Only an id this daemon has
    /// no record of is <see cref="BeagleTerm.Terminal.JsonRpcProtocol.SessionGone"/> — the one proof a client may act
    /// on by forgetting. A create still in flight, or a journal that disagrees with the live map,
    /// is transient or internal, so it stays <see cref="BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams"/>.
    /// </summary>
    public int MissingCode(string sessionId)
    {
        lock (_entries)
            if (_reservedCreates.ContainsKey(sessionId))
                return BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams;
        return _entries.ContainsKey(sessionId)
            ? BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams
            : BeagleTerm.Terminal.JsonRpcProtocol.SessionGone;
    }

    /// <summary>The client currently owning a session, or null when detached/unknown.</summary>
    public string? OwnerOf(string sessionId)
    {
        lock (_entries)
            return _entries.TryGetValue(sessionId, out var e) ? e.OwnerClientId : null;
    }

    /// <summary>
    /// Records the provider's own id for a session, once the provider has answered with one, and
    /// amends the persisted header so a recovered entry can offer a resume.
    /// </summary>
    public void SetAgentSessionId(string sessionId, string? agentSessionId)
    {
        if (string.IsNullOrEmpty(agentSessionId)) return;
        lock (_entries)
        {
            if (!_entries.TryGetValue(sessionId, out var entry)) return;
            _store?.UpdateHeader(_kind, sessionId, h => h with { AgentSessionId = agentSessionId });
            entry.AgentSessionId = agentSessionId;
        }
    }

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
        lock (_entries)
        {
            if (_reservedCreates.ContainsKey(sessionId)
                || !_entries.TryGetValue(sessionId, out var entry)) return null;
            entry.Attach(clientId);
            return entry;
        }
    }

    /// <summary>
    /// <see cref="Attach(string,string)"/> under the takeover contract PTY attach has
    /// (<see cref="AttachTakeover"/>): a session a DIFFERENT live client holds is not handed over
    /// unless the caller names that holder.
    ///
    /// <para>
    /// Attach used to transfer ownership unconditionally. On the shared default instance a second
    /// window restoring the same desktop took every agent chat from the first, whose panel went
    /// on showing a conversation it would never hear from again — no error, no notice, and the
    /// two windows traded the chat back and forth on every reload.
    /// </para>
    /// </summary>
    /// <param name="isLive">
    /// Whether a client id is still a live holder (<see cref="ServerClient.IsLiveHolder"/>). A
    /// holder that is not is no holder: its read loop has ended and its disconnect cleanup simply
    /// has not finished yet, and refusing on its behalf would strand the session.
    /// </param>
    public AgentAttachResult TryAttach(string sessionId, string clientId, string? takeover,
        Func<string, bool>? isLive = null)
    {
        lock (_entries)
        {
            if (_reservedCreates.ContainsKey(sessionId)
                || !_entries.TryGetValue(sessionId, out var entry)) return default;

            string? displaced = null;
            var holder = entry.OwnerClientId;
            if (holder is not null && holder != clientId && (isLive?.Invoke(holder) ?? true))
            {
                if (!string.Equals(takeover, holder, StringComparison.Ordinal))
                    return new AgentAttachResult(null, 0, holder, null);
                displaced = holder;
            }

            var window = entry.Attach(clientId);
            return new AgentAttachResult(entry, window, null, displaced);
        }
    }

    public void Detach(string sessionId, string clientId)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(sessionId, out var entry)) entry.DetachIf(clientId);
            if (_reservedCreates.TryGetValue(sessionId, out var previous)) previous?.DetachIf(clientId);
        }
    }

    /// <summary>Whether any session's agent is still running, attached or not.</summary>
    public bool HasRunningSessions()
    {
        foreach (var (_, entry) in _entries)
            if (entry.ExitedAt is null) return true;
        return false;
    }

    /// <summary>
    /// Releases every session <paramref name="clientId"/> owned, leaving them ALIVE and detached.
    /// Returns the ids released, for logging.
    /// </summary>
    public IReadOnlyList<string> DetachClient(string clientId)
    {
        lock (_entries)
        {
            List<string>? released = null;
            foreach (var (sessionId, entry) in _entries)
            {
                if (!entry.DetachIf(clientId)) continue;
                (released ??= []).Add(sessionId);
            }
            // A rollback must not restore ownership to a client that disconnected mid-handshake.
            foreach (var previous in _reservedCreates.Values) previous?.DetachIf(clientId);
            return released ?? (IReadOnlyList<string>)[];
        }
    }

    /// <summary>
    /// Drops a session from the journal AND its persisted transcript (the user closed the chat —
    /// the one act that means "I am done with this conversation").
    ///
    /// <para>
    /// The entry goes only once the transcript is actually gone. Queueing the delete and dropping
    /// the entry at once let the caller answer "closed" for a file the writer then failed to
    /// remove: nothing was left to retry with, and the next daemon start read the transcript back
    /// as a recovered conversation the user had closed. A rejected or failed delete throws and
    /// leaves the entry in place, so the same close can be sent again.
    /// </para>
    /// </summary>
    public async Task<bool> ForgetAsync(string sessionId, CancellationToken ct = default)
    {
        _entries.TryGetValue(sessionId, out var entry);
        if (_store is { } store) await store.DeleteAsync(_kind, sessionId, ct).ConfigureAwait(false);
        lock (_entries)
        {
            _reservedCreates.Remove(sessionId);
            // Only the entry whose transcript was deleted: an id can be registered again while
            // the delete is in flight, and that session is not the one being closed.
            return entry is not null
                && _entries.TryRemove(new KeyValuePair<string, AgentSessionEntry>(sessionId, entry));
        }
    }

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
            // A recovered transcript is not "an exit the client missed"; see RecoverFromStore.
            if (entry.Recovered) continue;
            if (entry.ExitedAt is not { } at || at >= cutoff) continue;
            try
            {
                lock (_entries)
                {
                    if (!_entries.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, entry)) continue;
                    if (_reservedCreates.ContainsKey(sessionId)) continue;
                    _store?.Delete(_kind, sessionId);
                    if (_entries.TryRemove(new KeyValuePair<string, AgentSessionEntry>(sessionId, entry)))
                        pruned++;
                }
            }
            catch (InvalidOperationException ex)
            {
                // Keep the entry so the next sweep can retry; one full queue must not stop it.
                ServerLog.Log($"Transcript prune deferred: {ex.GetType().Name}: {ex.Message}");
            }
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

/// <summary>
/// The outcome of <see cref="AgentSessionJournal.TryAttach"/>. <see cref="Entry"/> null with
/// <see cref="HeldBy"/> null means the session is unknown; with <see cref="HeldBy"/> set, a live
/// client holds it and was not named. <see cref="Displaced"/> is the holder a takeover removed.
/// <see cref="ReplayWindow"/> is the replay window the claim opened (<see cref="AgentSessionEntry.Attach"/>).
/// </summary>
internal readonly record struct AgentAttachResult(
    AgentSessionEntry? Entry, long ReplayWindow, string? HeldBy, string? Displaced);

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
    public DateTime Created { get; private init; } = DateTime.UtcNow;
    public DateTime LastActivity { get; private set; } = DateTime.UtcNow;

    /// <summary>Mirrors each recorded notification to durable storage. Null keeps it memory-only.</summary>
    public Action<string>? Persist { get; set; }

    /// <summary>True when this entry was rebuilt from a previous daemon's transcript.</summary>
    public bool Recovered { get; private init; }

    /// <summary>The daemon whose transcript this is, when it said. Null for a live session.</summary>
    public string? RecoveredFromDaemonInstanceId { get; private init; }

    /// <summary>The provider's own id for the conversation, when it can be resumed by one.</summary>
    public string? AgentSessionId { get; set; }

    /// <summary>
    /// Rebuilds an entry from a persisted transcript: detached, exited as of the transcript's
    /// last write, and holding its lines (under the same caps a live one has) ready for replay.
    /// </summary>
    public static AgentSessionEntry FromTranscript(string sessionId, RecoveredTranscript transcript)
    {
        var entry = new AgentSessionEntry(sessionId, transcript.Header.Command, transcript.Header.Cwd)
        {
            Created = transcript.Header.Created,
            Recovered = true,
            RecoveredFromDaemonInstanceId = transcript.Header.DaemonInstanceId,
            AgentSessionId = transcript.Header.AgentSessionId,
        };
        foreach (var line in transcript.Lines) entry.Append(line);
        entry.LastActivity = transcript.LastWriteUtc;
        entry.DetachedAt = transcript.LastWriteUtc;
        entry.ExitedAt = transcript.LastWriteUtc;
        return entry;
    }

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

    internal void StartPersisting(TranscriptStore? store, string kind, string? agentSessionId)
    {
        lock (_lock)
        {
            if (store is not null)
            {
                store.Reset(kind, SessionId, new TranscriptHeader
                {
                    Command = Command, Cwd = Cwd, AgentSessionId = agentSessionId,
                    DaemonInstanceId = SessionServer.InstanceId,
                }, _transcript.Select(item => item.Json).ToArray());
                Persist = line => store.Append(kind, SessionId, line);
            }
            AgentSessionId = agentSessionId;
        }
    }

    /// <summary>
    /// Buffers <paramref name="notification"/> and returns the client to send it to live, or null
    /// when it must stay buffered.
    /// </summary>
    public string? Record(string notification)
    {
        string? owner;
        Action<string>? persist;
        lock (_lock)
        {
            LastActivity = DateTime.UtcNow;
            Append(notification);
            owner = _replayingFor is null ? OwnerClientId : null;
            persist = Persist;
        }
        // Outside the lock: the sink only enqueues, and nothing here should wait on it.
        try { persist?.Invoke(notification); }
        catch (Exception ex) { ServerLog.Log($"Agent transcript persist failed for {SessionId}: {ex.GetType().Name}: {ex.Message}"); }
        return owner;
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

    /// <summary>
    /// Claims the session for a client and opens a NEW replay window, returning its id. Every
    /// attach gets its own window: a drain holding an older id stops at its next batch.
    ///
    /// <para>
    /// This used to leave an open window alone when the same client attached again ("a retry while
    /// the first replay drains") and the caller skipped the replay. But attaches are serialised per
    /// (client, session) by the dispatcher, so a window still open for the same client is never a
    /// replay that is running — it is one an earlier attach opened and abandoned (its handler failed
    /// between the claim and the drain). Leaving it meant nobody would ever drain or close it: the
    /// retry got no transcript and no <c>*.created</c> under its own id, and every live notification
    /// from then on was buffered and never sent.
    /// </para>
    /// </summary>
    public long Attach(string clientId)
    {
        lock (_lock)
        {
            OwnerClientId = clientId;
            DetachedAt = null;
            _replayingFor = clientId;
            return ++_replayWindow;
        }
    }

    /// <summary>Id of the replay window most recently opened by <see cref="Attach"/>.</summary>
    private long _replayWindow;

    /// <summary>
    /// The next batch of the replay window <paramref name="window"/>, advancing
    /// <paramref name="cursor"/>. Null when that window is no longer the open one (a later attach
    /// superseded it, or its client detached) — the caller stops. Empty when everything recorded so
    /// far has been taken; the window stays OPEN (live sends stay held) until
    /// <see cref="TryEndReplay"/>, so the caller can still write its closing statement inside it.
    /// </summary>
    public IReadOnlyList<string>? TakeReplayBatch(long window, ref long cursor, int max = 256)
    {
        lock (_lock)
        {
            if (_replayWindow != window || _replayingFor is null) return null;
            List<string>? batch = null;
            foreach (var (seq, json, _) in _transcript)
            {
                if (seq < cursor) continue;
                (batch ??= []).Add(json);
                cursor = seq + 1;
                if (batch.Count >= max) break;
            }
            return batch ?? (IReadOnlyList<string>)[];
        }
    }

    /// <summary>
    /// Closes the replay window <paramref name="window"/> if nothing was recorded past
    /// <paramref name="cursor"/>; otherwise leaves it open and returns false, and the caller sends
    /// what arrived first. True too when the window is no longer the open one (nothing to close).
    /// </summary>
    public bool TryEndReplay(long window, long cursor)
    {
        lock (_lock)
        {
            if (_replayWindow != window || _replayingFor is null) return true;
            if (_seqCounter > cursor) return false;
            _replayingFor = null;
            return true;
        }
    }

    /// <summary>Abandons replay window <paramref name="window"/> if it is still the open one.</summary>
    public void CancelReplay(long window)
    {
        lock (_lock)
        {
            if (_replayWindow == window) _replayingFor = null;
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
                DroppedNotifications: _dropped,
                Recovered, RecoveredFromDaemonInstanceId, AgentSessionId);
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
    /// Claims <paramref name="sessionId"/> for <paramref name="client"/> under the takeover
    /// contract, writing the refusal when a live client holds it unnamed and telling a displaced
    /// holder it was displaced. The caller answers "not found" itself (each surface words that
    /// differently) when the returned entry is null and nothing is held.
    /// </summary>
    public static async Task<AgentAttachResult> ClaimAsync(
        AgentSessionJournal journal, System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient> clients,
        ServerClient client, BeagleTerm.Terminal.JsonRpcRequest request, string sessionId, string surface,
        CancellationToken ct)
    {
        var result = journal.TryAttach(sessionId, client.Id, AttachTakeover.Parse(request),
            id => ServerClient.IsLiveHolderId(clients, id));

        if (result.HeldBy is { } holder)
        {
            await client.WriteErrorAsync(request.Id, BeagleTerm.Terminal.JsonRpcProtocol.InternalError,
                AttachTakeover.RefusedMessage, new { holderClientId = holder }, ct).ConfigureAwait(false);
            return result;
        }

        // Not recorded in the transcript: it is about this moment and this client, and replaying
        // it to whoever attaches next would tell them they had lost a chat they hold.
        if (result.Displaced is { } displaced && clients.TryGetValue(displaced, out var previous))
        {
            ServerLog.Log($"{surface} session {sessionId} taken over from {displaced[..Math.Min(8, displaced.Length)]}");
            _ = previous.WriteLineAsync(BeagleTerm.Terminal.JsonRpcProtocol.SerializeNotification(
                $"{surface}.displaced", new { sessionId, byClientId = client.Id }), CancellationToken.None);
        }
        return result;
    }

    /// <summary>
    /// Hands <paramref name="client"/> the notifications it missed in replay window
    /// <paramref name="window"/> (the one its claim opened), oldest first, then closes it so live
    /// events resume. Stops when a later attach supersedes the window, and on a faulted transport
    /// rather than spinning through a backlog nobody is receiving.
    /// </summary>
    public static async Task ReplayAsync(
        AgentSessionEntry entry, ServerClient client, long window, CancellationToken ct)
    {
        long cursor = 0;
        try
        {
            while (true)
            {
                var batch = entry.TakeReplayBatch(window, ref cursor);
                if (batch is null) return;
                if (batch.Count == 0)
                {
                    if (entry.TryEndReplay(window, cursor)) return;
                    continue;
                }

                foreach (var json in batch)
                {
                    await client.WriteLineAsync(json, ct).ConfigureAwait(false);
                    if (client.IsFaulted)
                    {
                        entry.CancelReplay(window);
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            entry.CancelReplay(window);
            ServerLog.Log($"Agent transcript replay for {entry.SessionId} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The client-id form of <see cref="ReplayAsync(AgentSessionEntry,ServerClient,long,CancellationToken)"/>,
    /// for <c>ai.attach</c>, which has no production caller and was left on it.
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
