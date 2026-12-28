using System.Runtime.CompilerServices;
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
/// <param name="Recovered">True when the transcript was read back from a PREVIOUS daemon's
/// store: the agent is gone with that daemon, but the conversation is not.</param>
/// <param name="RecoveredFromDaemonInstanceId">The daemon that wrote it, when it said.</param>
/// <param name="TranscriptKept">The journal's verdict on an ended chat: true when the agent is gone
/// and its conversation is kept on disk (recovered, or exited with a persisting store). Such a chat
/// reopens read-only; an exit never forgets it — only the user's Close (<c>acp.close</c>) does. The GUI restores on this rather than deciding per surface.</param>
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
    string? AgentSessionId = null,
    bool TranscriptKept = false);

/// <summary>
/// Detach/attach bookkeeping and transcript buffering for agent chat sessions — ACP, Claude
/// (<c>ai.*</c>) alike.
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
/// ACP, end to end by <c>AcpReconnectSurvivalTests</c>. ACP gets the RESTORE half —
/// the GUI records the desktop linkage on created and sends <c>acp:list</c> / <c>acp:attach</c>
/// on desktop restore. <c>ai.*</c> has no production caller, so nothing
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

    /// <param name="kind">Surface name for logs, e.g. <c>acp</c>, <c>ai</c>.</param>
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

    /// <summary>Where this journal's transcripts and its chats' resume records are kept, or null.</summary>
    internal TranscriptStore? Store => _store;

    /// <summary>The clock the resume record's exit grace runs on (tests).</summary>
    internal TimeProvider ResumeTime { get; set; } = TimeProvider.System;

    /// <summary>
    /// This surface's resume record for a chat (<see cref="ProgramResumeStore"/>): the provider's own
    /// conversation id, which its create RPC resumes. Only the agent kinds that can resume by id have one.
    /// </summary>
    private ResumeCommand? ResumeRecordFor(AgentSessionEntry entry, string? agentSessionId) =>
        string.IsNullOrEmpty(agentSessionId) || !ResumeKinds.IsAgent(_kind) || !ResumePolicy.Allowed ? null
            : ResumeCommand.Agent(_kind, agentSessionId, entry.Cwd, command: entry.Command);

    // ACP reserves a memory-only entry until the handshake succeeds. A failed
    // create/resume must not reset the recovered transcript on disk or discard its original entry.
    // allowExited: an entry whose agent EXITED on this daemon (not only a recovered one) may be
    // replaced too — reusing an exited chat's id is a restart. The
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
            // The chat's resume record: from here a daemon restart offers Resume for it.
            if (_store is { } store && ResumeRecordFor(entry, agentSessionId) is { } resume)
                ProgramResumeStore.Save(store, entry.SessionId, resume);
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
    /// long enough for someone to come back after a restart); it goes only when the user closes it.
    /// </para>
    /// </summary>
    /// <param name="timeout">How long the read may take before what it has is used (tests).</param>
    public int RecoverFromStore(TimeSpan? timeout = null)
    {
        if (_store is null) return 0;
        var count = AddRecovered(_store.LoadAll(_kind, out var remainder, timeout));
        if (count > 0)
            ServerLog.Log($"Recovered {count} {_kind} transcript(s) from a previous session server");
        if (remainder is not null)
        {
            lock (_entries) _recoveryIncomplete = true;
            ServerLog.Log($"{_kind} transcript recovery is incomplete; unknown ids are unverified until it finishes");
            _ = FinishRecoveryAsync(remainder);
        }
        return count;
    }

    /// <summary>
    /// Adds what a read of the store found, skipping ids this daemon already holds and ids whose
    /// fate was settled while the read was still running (see <see cref="_settledDuringRecovery"/>).
    /// </summary>
    private int AddRecovered(IEnumerable<RecoveredTranscript> transcripts)
    {
        var count = 0;
        foreach (var t in transcripts)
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
            lock (_entries)
            {
                // Abandoned: the settled ids are no longer tracked, so a bulk result cannot be
                // told apart from a resurrection — nothing from it is applied.
                if (_recoveryAbandoned) return count;
                if (_settledDuringRecovery.Contains(sessionId) || _reservedCreates.ContainsKey(sessionId)) continue;
                if (_entries.TryAdd(sessionId, entry)) count++;
            }
        }
        return count;
    }

    private async Task FinishRecoveryAsync(Task<IReadOnlyList<RecoveredTranscript>> remainder)
    {
        IReadOnlyList<RecoveredTranscript>? all = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                all = await remainder.ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"{_kind} transcript recovery read failed (attempt {attempt + 1}): {ex.GetType().Name}: {ex.Message}");
            }

            // A failed read used to end recovery right here, with _settledDuringRecovery and
            // _provenAbsent still growing — every close and every individual read for the rest of
            // the daemon's life added an id that nothing would ever clear. Read again a few times
            // (a transient failure should still end in a complete inventory), then give up the
            // bulk read for good.
            if (attempt >= RecoveryRetryDelays.Count || RecoveryAbandoned) break;
            try { await Task.Delay(RecoveryRetryDelays[attempt]).ConfigureAwait(false); }
            catch { break; }
            remainder = RereadAll();
        }

        if (all is null)
        {
            // Stays incomplete: unknown ids remain unverified, and an attach reads its own.
            AbandonRecovery("its read did not finish");
            return;
        }

        var late = AddRecovered(all);
        lock (_entries)
        {
            // Abandoned while this read ran: AddRecovered skipped it, and incomplete is the
            // honest state — the settled ids it would have needed are no longer known.
            if (_recoveryAbandoned) return;
            _recoveryIncomplete = false;
            _settledDuringRecovery.Clear();
            _provenAbsent.Clear();
            _provenAbsentOrder.Clear();
        }
        ServerLog.Log($"{_kind} transcript recovery finished late; {late} more recovered");
    }

    /// <summary>
    /// Ends the bulk recovery read for good. Unknown ids stay unverified (an attach reads its own
    /// transcript, and an individual read that finds none still proves it gone), but nothing is
    /// recorded for a bulk read any more: no bulk result will ever be applied, so
    /// <see cref="_settledDuringRecovery"/> has no reader and is cleared and no longer fed.
    /// </summary>
    private void AbandonRecovery(string why)
    {
        lock (_entries)
        {
            if (_recoveryAbandoned) return;
            _recoveryAbandoned = true;
            _settledDuringRecovery.Clear();
        }
        ServerLog.Log($"{_kind} transcript recovery abandoned ({why}); unknown ids stay unverified and are read one at a time");
    }

    /// <summary>
    /// A fresh full read of the store, for a retry. Waits for the whole read (the startup bound
    /// was for daemon start, which this is not).
    /// </summary>
    private Task<IReadOnlyList<RecoveredTranscript>> RereadAll()
    {
        if (RereadAllForTest is { } reread) return reread();
        var store = _store!;
        return Task.Run(() =>
        {
            var list = store.LoadAll(_kind, out var rest);
            return rest ?? Task.FromResult(list);
        });
    }

    /// <summary>Delays before each retry of a failed recovery read. Instance-settable for tests.</summary>
    internal IReadOnlyList<TimeSpan> RecoveryRetryDelays { get; set; } =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    /// <summary>Test seam: replaces the retry's store read.</summary>
    internal Func<Task<IReadOnlyList<RecoveredTranscript>>>? RereadAllForTest { get; set; }

    /// <summary>
    /// Hard cap on each of the recovery bookkeeping sets. <see cref="_settledDuringRecovery"/>
    /// at the cap abandons the bulk read (a read that slow is not coming back usefully, and a
    /// set it would consult cannot grow without bound while it hangs); <see cref="_provenAbsent"/>
    /// at the cap forgets its oldest id, which costs only a re-read if that id is asked again.
    /// </summary>
    internal int MaxRecoverySetEntries { get; set; } = 4096;

    /// <summary>Test seam: starts a late recovery from <paramref name="remainder"/> as RecoverFromStore does.</summary>
    internal Task StartLateRecoveryForTest(Task<IReadOnlyList<RecoveredTranscript>> remainder)
    {
        lock (_entries) _recoveryIncomplete = true;
        return FinishRecoveryAsync(remainder);
    }

    /// <summary>Sizes of the recovery bookkeeping sets (tests, health).</summary>
    internal (int Settled, int ProvenAbsent) RecoverySetCounts
    {
        get { lock (_entries) return (_settledDuringRecovery.Count, _provenAbsent.Count); }
    }

    internal bool RecoveryAbandoned
    {
        get { lock (_entries) return _recoveryAbandoned; }
    }

    /// <summary>Records a settled id for a still-pending bulk read. Caller holds <c>_entries</c>.</summary>
    private void NoteSettledLocked(string sessionId)
    {
        if (!_recoveryIncomplete || _recoveryAbandoned) return;
        _settledDuringRecovery.Add(sessionId);
        if (_settledDuringRecovery.Count > MaxRecoverySetEntries)
        {
            _recoveryAbandoned = true;
            _settledDuringRecovery.Clear();
            ServerLog.Log($"{_kind} transcript recovery abandoned (over {MaxRecoverySetEntries} ids settled while it ran)");
        }
    }

    /// <summary>Records an id an individual read proved absent, FIFO-capped. Caller holds <c>_entries</c>.</summary>
    private void NoteProvenAbsentLocked(string sessionId)
    {
        if (!_recoveryIncomplete || !_provenAbsent.Add(sessionId)) return;
        _provenAbsentOrder.Enqueue(sessionId);
        while (_provenAbsent.Count > MaxRecoverySetEntries && _provenAbsentOrder.TryDequeue(out var oldest))
            _provenAbsent.Remove(oldest);
    }

    /// <summary>
    /// True once the startup read of the store is known to be complete (or there is no store).
    ///
    /// <para>
    /// The read is bounded, and one that outlasts the bound returns what it had. An id missing
    /// from a partial read is not missing from the store, so until the rest arrives an unknown id
    /// is unverified rather than gone (<see cref="MissingCode"/>): answering the typed
    /// <c>SessionGone</c> for it made the frontend forget that chat's desktop record for good.
    /// </para>
    /// </summary>
    public bool RecoveryComplete
    {
        get { lock (_entries) return !_recoveryIncomplete; }
    }

    // All guarded by _entries.
    private bool _recoveryIncomplete;
    private bool _recoveryAbandoned;
    private readonly Queue<string> _provenAbsentOrder = new();

    /// <summary>
    /// Ids decided while an incomplete recovery was still reading — forgotten (their file is
    /// deleted, so the stale read must not resurrect them) or read individually. Cleared when it
    /// completes.
    /// </summary>
    private readonly HashSet<string> _settledDuringRecovery = new(StringComparer.Ordinal);

    /// <summary>Ids an individual read found no transcript for: gone, recovery or not.</summary>
    private readonly HashSet<string> _provenAbsent = new(StringComparer.Ordinal);

    /// <summary>
    /// While recovery is incomplete, reads the one transcript <paramref name="sessionId"/> would
    /// have, so an attach is answered from the store rather than from a partial inventory. True
    /// when the id now has an entry it did not have before. A store that cannot answer leaves the
    /// id unverified — a failed read is not evidence the transcript is gone.
    /// </summary>
    public async Task<bool> TryRecoverAsync(string sessionId, CancellationToken ct = default)
    {
        if (_store is null) return false;
        lock (_entries)
        {
            if (!_recoveryIncomplete || _entries.ContainsKey(sessionId)
                || _reservedCreates.ContainsKey(sessionId) || _provenAbsent.Contains(sessionId)) return false;
        }

        RecoveredTranscript? transcript;
        try { transcript = await _store.LoadAsync(_kind, sessionId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"Reading the {_kind} transcript of {sessionId} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        AgentSessionEntry? entry = null;
        if (transcript is not null)
        {
            try { entry = AgentSessionEntry.FromTranscript(sessionId, transcript); }
            catch (Exception ex)
            {
                ServerLog.Log($"Skipping unreadable {_kind} transcript: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        lock (_entries)
        {
            if (entry is null)
            {
                // Read in queue order after every earlier write: there is no such transcript.
                NoteProvenAbsentLocked(sessionId);
                return false;
            }
            if (_entries.ContainsKey(sessionId) || _reservedCreates.ContainsKey(sessionId)) return false;
            NoteSettledLocked(sessionId);
            return _entries.TryAdd(sessionId, entry);
        }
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
        {
            if (_reservedCreates.ContainsKey(sessionId))
                return "The agent session is still being created; retry after creation finishes";
            if (IsUnverifiedLocked(sessionId))
                return "This session server is still reading the conversations a previous one saved; retry shortly";
        }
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
        {
            if (_reservedCreates.ContainsKey(sessionId) || _entries.ContainsKey(sessionId)
                || IsUnverifiedLocked(sessionId))
                return BeagleTerm.Terminal.JsonRpcProtocol.InvalidParams;
        }
        return BeagleTerm.Terminal.JsonRpcProtocol.SessionGone;
    }

    /// <summary>
    /// An id the startup recovery may simply not have read yet (see <see cref="RecoveryComplete"/>).
    /// Caller holds the <c>_entries</c> lock.
    /// </summary>
    private bool IsUnverifiedLocked(string sessionId)
        => _recoveryIncomplete && !_entries.ContainsKey(sessionId) && !_provenAbsent.Contains(sessionId);

    /// <summary>The client currently owning a session, or null when detached/unknown.</summary>
    public string? OwnerOf(string sessionId)
    {
        lock (_entries)
            return _entries.TryGetValue(sessionId, out var e) ? e.OwnerClientId : null;
    }

    /// <summary>
    /// The client a notification that is NOT recorded goes to now, or null: nobody attached, or a replay in flight,
    /// which it must not overtake (<see cref="AgentSessionEntry.OwnerOrHold"/>).
    /// </summary>
    public string? OwnerOrHold(string sessionId, string notification)
        => _entries.TryGetValue(sessionId, out var entry) ? entry.OwnerOrHold(notification) : null;

    /// <summary>
    /// Records a notification against a session and reports the client it should be sent to
    /// live, or null when it must only be buffered (nobody attached, or a replay in flight).
    /// </summary>
    public string? RecordAndResolveOwner(string sessionId, string notification)
        => RecordAndResolveOwner(sessionId, notification, out _);

    /// <summary>
    /// <see cref="RecordAndResolveOwner(string,string)"/>, reporting the sequence number the notification was recorded
    /// under (-1 when the session is unknown), which is how a chat's watchers tell a live notification from one their
    /// snapshot already held (<see cref="AgentSessionEntry.SnapshotAndObserve"/>).
    /// </summary>
    /// <param name="live">What the holder is sent in the line's place, when that differs.</param>
    public string? RecordAndResolveOwner(string sessionId, string notification, out long seq, string? live = null)
    {
        seq = -1;
        if (!_entries.TryGetValue(sessionId, out var entry)) return null;
        return entry.Record(notification, out seq, live);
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
        if (_store is { } store)
        {
            await store.DeleteAsync(_kind, sessionId, ct).ConfigureAwait(false);
            // The user closed the chat: nothing is left to resume.
            if (ResumeKinds.IsAgent(_kind)) ProgramResumeStore.Forget(store, sessionId);
        }
        lock (_entries)
        {
            _reservedCreates.Remove(sessionId);
            // Its file is gone: a recovery read still running must not bring it back.
            NoteSettledLocked(sessionId);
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
        if (!_entries.TryGetValue(sessionId, out var entry)) return;
        var first = entry.ExitedAt is null;
        entry.MarkExited();
        // The agent exited on its own: per the resume spec its record goes (after the grace, and not
        // when the daemon is stopping — that is the daemon taking it down, which a restart must find).
        // A create that never committed (a refused resume under a recovered id) leaves the recovered
        // chat's record alone.
        bool reserved;
        lock (_entries) reserved = _reservedCreates.ContainsKey(sessionId);
        if (first && !reserved && !entry.Recovered && ResumeKinds.IsAgent(_kind) && _store is { } store)
            ProgramResumeStore.ForgetAfterGrace(store, sessionId, ResumeTime);
    }

    /// <summary>
    /// Retires sessions whose agent exited before <paramref name="cutoff"/> from the LIVE journal.
    /// Returns how many were retired.
    ///
    /// <para>
    /// A retired session is never deleted. With a store, its live entry is replaced by the
    /// <see cref="AgentSessionEntry.Recovered"/> entry a daemon restart would have read back from
    /// its transcript (<see cref="AgentSessionEntry.ToRecovered"/>): <c>*.list</c> reports it
    /// <c>recovered</c>, <c>*.attach</c> replays it and opens the chat read-only, a restart of it
    /// resumes — exactly as after a restart, without one. The transcript file is not touched.
    /// This sweep used to delete it about ten minutes after the exit, so an agent that finished
    /// while the GUI was away lost its conversation: transcripts are core data, and nothing
    /// deletes one by age. The only delete is the user's close (<see cref="ForgetAsync"/>).
    /// </para>
    /// <para>
    /// Without a store there is no transcript to come back from — the entry was memory-only, as a
    /// restart would also lose it — so it is dropped as before. A recovered entry is never retired
    /// again (see <see cref="RecoverFromStore"/>), so a session is retired at most once.
    /// </para>
    /// </summary>
    public int PruneExited(DateTime cutoff)
    {
        var pruned = 0;
        foreach (var (sessionId, entry) in _entries)
        {
            // A recovered transcript is not "an exit the client missed"; see RecoverFromStore.
            if (entry.Recovered) continue;
            if (entry.ExitedAt is not { } at || at >= cutoff) continue;
            lock (_entries)
            {
                if (!_entries.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, entry)) continue;
                if (_reservedCreates.ContainsKey(sessionId)) continue;
                // An attach is being answered from this entry, and what comes meanwhile is held in it: the next sweep.
                if (entry.IsReplaying) continue;
                var retired = _store is null
                    ? _entries.TryRemove(new KeyValuePair<string, AgentSessionEntry>(sessionId, entry))
                    : _entries.TryUpdate(sessionId, entry.ToRecovered(), entry);
                if (retired) pruned++;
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

    /// <summary>
    /// The attach is past its replay and writing the closing statement (<see cref="TakeReplayBatch(long, ref long, int)"/>). What arrives
    /// from here on is live for the client, only later: it follows the statement, in the form a live client gets.
    /// </summary>
    private bool _stating;

    /// <summary>
    /// Unrecorded notifications that came while the statement went out, each with the number of the recorded one it
    /// precedes. They leave with the replay's next batch and never outlive the window.
    /// </summary>
    private readonly Queue<(long Before, string Json, int Bytes)> _held = new();
    private long _heldBytes;
    private long _heldDropped;

    /// <summary>By number: the live form of a line recorded since the statement began, where it has one.</summary>
    private readonly Dictionary<long, string> _liveForms = [];

    private const int MaxStartedPrompts = 256;
    private readonly object _promptGate = new();
    private readonly Queue<string> _startedPrompts = new();

    /// <summary>
    /// Starts a prompt's turn unless this prompt id started one already. A sender whose reply was lost sends the prompt
    /// again under its id, and only here is it known whether the agent has it: the sender cannot tell from the
    /// transcript, which drops its oldest lines. A start that throws is not remembered, so it can be tried again.
    /// </summary>
    public bool StartPromptOnce(string promptId, Action start)
    {
        lock (_promptGate)
        {
            if (_startedPrompts.Contains(promptId)) return false;
            start();
            _startedPrompts.Enqueue(promptId);
            if (_startedPrompts.Count > MaxStartedPrompts) _startedPrompts.Dequeue();
            return true;
        }
    }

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

    /// <summary>
    /// The entry a restart would rebuild from this session's transcript: <see cref="Recovered"/>,
    /// exited, holding the same lines and the provider's id for a resume. What the exited sweep
    /// leaves in place of a live entry, so a sweep and a restart are indistinguishable to
    /// <c>*.list</c> and <c>*.attach</c>. The holder, if any, keeps holding it: a recovered entry
    /// is attachable, and a window looking at the chat must not lose it to a timer.
    /// </summary>
    public AgentSessionEntry ToRecovered()
    {
        lock (_lock)
        {
            var recovered = new AgentSessionEntry(SessionId, Command, Cwd)
            {
                Created = Created,
                Recovered = true,
                // The transcript header names this daemon, and a restart would report it.
                RecoveredFromDaemonInstanceId = SessionServer.InstanceId,
                AgentSessionId = AgentSessionId,
            };
            foreach (var (_, json, _) in _transcript) recovered.Append(json);
            recovered._dropped += _dropped;
            recovered.LastActivity = LastActivity;
            recovered.OwnerClientId = OwnerClientId;
            recovered._attaches = _attaches;
            recovered.DetachedAt = DetachedAt;
            recovered.ExitedAt = ExitedAt;
            return recovered;
        }
    }

    /// <summary>The attached client, or null when detached. Ownership, never lifetime.</summary>
    public string? OwnerClientId { get; set; }

    /// <summary>When the last owner went away; null while attached.</summary>
    public DateTime? DetachedAt { get; private set; }

    /// <summary>When the agent process exited; null while it is running.</summary>
    public DateTime? ExitedAt { get; private set; }

    /// <summary>Records that the agent is gone. The transcript is kept until the user closes the chat.</summary>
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
                // Continue, never Reset: a create under a recovered or exited chat's id (a restart,
                // a reuse of an exited id) is the same conversation carried on, and a
                // reset replaced the recorded transcript with this entry's few new lines.
                store.Continue(kind, SessionId, new TranscriptHeader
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
    public string? Record(string notification) => Record(notification, out _);

    /// <summary>
    /// <see cref="Record(string)"/>, reporting the sequence number the notification took. <paramref name="live"/>:
    /// what the holder is sent in its place, when that differs. The caller sends it when an owner is returned; a
    /// line recorded behind a closing statement goes out in that form with the rest of the window.
    /// </summary>
    public string? Record(string notification, out long seq, string? live = null)
    {
        string? owner;
        Action<string>? persist;
        lock (_lock)
        {
            LastActivity = DateTime.UtcNow;
            seq = _seqCounter;
            Append(notification);
            if (_stating && live is not null) _liveForms[seq] = live;
            owner = _replayingFor is null ? OwnerClientId : null;
            persist = Persist;
        }
        // Outside the lock: the sink only enqueues, and nothing here should wait on it.
        try { persist?.Invoke(notification); }
        catch (Exception ex) { ServerLog.Log($"Agent transcript persist failed for {SessionId}: {ex.GetType().Name}: {ex.Message}"); }
        return owner;
    }

    /// <summary>
    /// The client a notification that is NOT recorded goes to now. Null when there is none, and while a replay window
    /// is open. Sent then, it overtook the replay: a turn's fold arrived ahead of the <c>*.created</c> that binds the
    /// chat, or a queue change behind which the older queue was then stated.
    ///
    /// <para>
    /// In the window it is dropped until the closing statement is composed, because it describes a state that has
    /// already changed, and the statement tells how things stand. From then on it is held and follows the statement.
    /// </para>
    /// </summary>
    public string? OwnerOrHold(string notification)
    {
        lock (_lock)
        {
            if (_replayingFor is null) return OwnerClientId;
            if (!_stating) return null;
            // Bounded like the transcript it leaves with, and never silently.
            var bytes = notification.Length * sizeof(char);
            while (_held.Count > 0 && (_held.Count >= AgentTranscriptLimits.MaxEntries
                                       || _heldBytes + bytes > AgentTranscriptLimits.MaxBytes))
            {
                _heldBytes -= _held.Dequeue().Bytes;
                if (_heldDropped++ == 0)
                    ServerLog.Log($"Agent session {SessionId}: too many notifications while its attach was being stated; the oldest are dropped");
            }
            _held.Enqueue((_seqCounter, notification, bytes));
            _heldBytes += bytes;
            return null;
        }
    }

    /// <summary>Caller holds the lock. What was held is dropped: the next attach states how things stand.</summary>
    private void CloseWindowLocked()
    {
        _replayingFor = null;
        ForgetHeldLocked();
    }

    private void ForgetHeldLocked()
    {
        _stating = false;
        _held.Clear();
        _heldBytes = _heldDropped = 0;
        _liveForms.Clear();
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
            _liveForms.Remove(evicted.Seq);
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
            ForgetHeldLocked();
            _replayingFor = clientId;
            return Interlocked.Increment(ref _attaches.Value);
        }
    }

    /// <summary>
    /// The transcript as it stands, and the sequence number the next notification will take, read together with
    /// <paramref name="observe"/> run under the same lock: a watcher registered there hears every notification from
    /// that number on, and its snapshot holds every one before it — none missed, none twice.
    /// </summary>
    public IReadOnlyList<string> SnapshotAndObserve(Action<long> observe)
    {
        lock (_lock)
        {
            observe(_seqCounter);
            return _transcript.Select(item => item.Json).ToList();
        }
    }

    /// <summary>
    /// How often the chat has been attached; the latest number is also the id of its replay window. One counter for the
    /// entry and the recovered one the exited sweep leaves in its place: a line queued under either is recognised as
    /// older than an attach of the other, whichever the journal still holds.
    /// </summary>
    private StrongBox<long> _attaches = new();

    /// <summary>The number of the latest attach, 0 before the first. A line queued under an earlier one is not sent any more.</summary>
    public long LastAttach => Interlocked.Read(ref _attaches.Value);

    /// <summary>An attach is still being answered: its replay window is open.</summary>
    public bool IsReplaying { get { lock (_lock) return _replayingFor is not null; } }

    /// <summary>
    /// The next batch of the replay window <paramref name="window"/>, advancing
    /// <paramref name="cursor"/>. Null when that window is no longer the open one (a later attach
    /// superseded it, or its client detached) — the caller stops. Empty when everything recorded so
    /// far has been taken; the window stays OPEN (live sends stay held) until
    /// <see cref="TryEndReplay"/>, so the caller can still write its closing statement inside it. That statement
    /// begins with the empty batch, under the same lock: whatever is raised from then on follows it. In two steps, a
    /// question recorded between them came through and its answer, which is not recorded, did not.
    /// </summary>
    public IReadOnlyList<string>? TakeReplayBatch(long window, ref long cursor, int max = 256)
    {
        lock (_lock)
        {
            if (LastAttach != window || _replayingFor is null) return null;
            List<string> batch = [];
            foreach (var (seq, json, _) in _transcript)
            {
                if (seq < cursor) continue;
                if (batch.Count >= max) return batch;
                TakeHeldLocked(batch, seq);
                batch.Add(_liveForms.Remove(seq, out var live) ? live : json);
                cursor = seq + 1;
            }
            TakeHeldLocked(batch, _seqCounter);
            if (batch.Count == 0) _stating = true;
            return batch;
        }
    }

    /// <summary>Caller holds the lock. Moves what was held before recorded number <paramref name="seq"/> to the batch.</summary>
    private void TakeHeldLocked(List<string> batch, long seq)
    {
        while (_held.TryPeek(out var next) && next.Before <= seq)
        {
            _held.Dequeue();
            _heldBytes -= next.Bytes;
            batch.Add(next.Json);
        }
    }

    /// <summary>
    /// Closes the replay window <paramref name="window"/> if nothing was recorded past
    /// <paramref name="cursor"/> and nothing is held; otherwise leaves it open and returns false, and the caller sends
    /// what arrived first. True too when the window is no longer the open one (nothing to close).
    /// </summary>
    public bool TryEndReplay(long window, long cursor)
    {
        lock (_lock)
        {
            if (LastAttach != window || _replayingFor is null) return true;
            if (_seqCounter > cursor || _held.Count > 0) return false;
            CloseWindowLocked();
            return true;
        }
    }

    /// <summary>Abandons replay window <paramref name="window"/> if it is still the open one.</summary>
    public void CancelReplay(long window)
    {
        lock (_lock)
        {
            if (LastAttach == window) CloseWindowLocked();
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
            if (_replayingFor == clientId) CloseWindowLocked();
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
                Recovered, RecoveredFromDaemonInstanceId, AgentSessionId,
                TranscriptKept: Recovered || (ExitedAt is not null && Persist is not null));
        }
    }
}

/// <summary>
/// The attach half of the tmux contract for agent chats, shared by every agent RPC surface so
/// <c>acp.attach</c> and <c>ai.attach</c> cannot drift in ordering or in
/// how they treat a client that dies mid-replay.
/// </summary>
internal static class AgentSessionAttach
{
    /// <summary>
    /// <c>*.detach</c> for every surface: gives up ownership without closing the agent. Goes through
    /// <see cref="AgentSessionJournal.Detach"/>, which also releases a create still reserved under
    /// the id. The per-surface copies detached the entry alone, outside the journal's lock.
    /// </summary>
    public static Task DetachAsync(AgentSessionJournal journal, ServerClient client,
        BeagleTerm.Terminal.JsonRpcRequest request, CancellationToken ct)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (!string.IsNullOrEmpty(sessionId)) journal.Detach(sessionId, client.Id);
        return client.ReplyAsync(request, new { sessionId, detached = true }, ct);
    }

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
        await ServerClient.SettleIfClosedAsync(clients, journal.OwnerOf(sessionId), client, request, ct).ConfigureAwait(false);
        // Only a window takes over a chat the user's window holds (OwnershipGuard): by id it is a consent bypass.
        var takeover = OwnershipGuard.IsUserHeld(journal.OwnerOf(sessionId), client) ? null : AttachTakeover.Parse(request);
        var result = journal.TryAttach(sessionId, client.Id, takeover,
            id => ServerClient.IsLiveHolderId(clients, id));

        if (result.HeldBy is { } holder)
        {
            await client.WriteErrorAsync(request.Id, BeagleTerm.Terminal.JsonRpcProtocol.InternalError,
                AttachTakeover.RefusedMessage, OwnershipGuard.HolderData(holder, client), ct).ConfigureAwait(false);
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
    /// Hands <paramref name="client"/> the notifications it missed, oldest first, then closes the
    /// replay window so live events resume. The client-id form, for <c>ai.attach</c> (no production
    /// caller, left as it was); <c>acp.attach</c> replays through
    /// <see cref="AgentSurface.AttachAsync"/>, which keeps the window open for its closing statement.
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
