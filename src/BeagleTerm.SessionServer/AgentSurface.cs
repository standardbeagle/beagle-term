using System.Collections.Concurrent;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What an agent chat attach hands its provider to describe the session: the id, THIS attach's
/// correlation id, and the journal's summary (read when the description is written).
/// </summary>
internal readonly record struct AgentAttachView(string SessionId, string? CorrelationId, AgentSessionSummary Summary,
    string? Before = null);

/// <summary>
/// The daemon side of one agent chat surface — <c>acp.*</c> — everything the
/// two had each written for themselves and that is not about the agent: the journal, the ordered
/// per-session send chain, the created-gate, and the attach sequence. A provider keeps only its
/// name, its live state (busy, a pending permission or input request) and how it creates and
/// kills an agent.
///
/// <para>
/// It was written when a second surface (the since-removed Copilot SDK) had its own copies, and they had
/// drifted in exactly the places a chat can least afford: unordered live writes (<c>ServerClient</c>'s write
/// lock does not release in FIFO order, so deltas could land out of sequence), no created-gate, and a
/// hand-written attach sequence that answered a retried attach differently.
/// </para>
/// </summary>
internal sealed partial class AgentSurface
{
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    private readonly string _exitedMethod;

    /// <summary>
    /// Notifications raised before a session's <c>*.created</c> has gone out, held until it has.
    ///
    /// <para>
    /// The frontend binds its sessionId on <c>*.created</c> and drops messages for sessions it has
    /// not heard of, so anything overtaking it is lost silently. That is not hypothetical: an ACP
    /// agent reports its model/mode options from inside <c>session/new</c>, and a resumed one
    /// replays its whole history as deltas BEFORE <c>session/load</c> returns.
    /// </para>
    /// <para>
    /// Held generically rather than per message type: a gate that lists the affected types is a
    /// gate that misses the next one. The exit always passes (it may precede created when the
    /// agent dies in its handshake, and carries the create's correlation id for that case).
    /// </para>
    /// </summary>
    private readonly Dictionary<string, List<(string Method, object Payload, LiveForm? Live)>> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _announced = new(StringComparer.Ordinal);
    private readonly HashSet<string> _draining = new(StringComparer.Ordinal);
    private readonly object _gateLock = new();

    /// <summary>
    /// The correlation id of a create still in flight, so an exit raised BEFORE <c>*.created</c>
    /// (the agent died during the handshake) can still name the chat that is waiting on it.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _creatingCorrelation = new(StringComparer.Ordinal);

    /// <summary>
    /// One outbound chain per session. Live notifications are raised on the agent's own event
    /// thread, which must not wait on a client's socket, so they are written without being awaited
    /// — but <c>ServerClient</c>'s write lock is a <c>SemaphoreSlim</c>, which does not release in
    /// FIFO order, and N discarded writes racing for it can land out of sequence. Deltas are
    /// ordered text; chaining each session's writes keeps them in arrival order.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _sendChains = new(StringComparer.Ordinal);
    private readonly object _sendChainLock = new();

    /// <summary>By session: the write of its chain that was started last, and the client it goes to. Under <see cref="_sendChainLock"/>.</summary>
    private readonly Dictionary<string, (string ClientId, Task Write)> _writing = new(StringComparer.Ordinal);

    public AgentSurface(string name, AgentSessionJournal journal, ConcurrentDictionary<string, ServerClient> clients)
    {
        Name = name;
        Journal = journal;
        _clients = clients;
        _exitedMethod = name + ".exited";
    }

    /// <summary>Method prefix and log name: <c>acp</c>.</summary>
    public string Name { get; }

    public AgentSessionJournal Journal { get; }

    // ---- sending ------------------------------------------------------------------------------

    /// <summary>
    /// Records a notification in the session's transcript and delivers it to the attached client,
    /// if any, on the session's ordered chain. NOT gated: for what is sent once the session is
    /// announced, or is itself the announcement.
    /// </summary>
    public void Send(string sessionId, string method, object payload) => Send(sessionId, method, payload, live: null);

    /// <summary>
    /// <paramref name="live"/>, when given, is what the windows showing the chat are sent in place of the recorded
    /// line. It IS that line as far as delivery goes — sent under its sequence number, to the owner the recording
    /// resolved — so a window attaching or starting a watch at that moment has it from its replay or live, never both
    /// and never neither.
    /// </summary>
    private void Send(string sessionId, string method, object payload, LiveForm? live)
    {
        // One stamp for the record and for the windows: a reload shows the entry with the id and the time it had live.
        var stamp = ChatStamp.New(TimeProvider.System);
        var notification = stamp.Into(JsonRpcProtocol.SerializeNotification(method, payload));
        var shown = live is { } l ? stamp.Into(JsonRpcProtocol.SerializeNotification(l.Method, l.Payload)) : null;
        var recorded = notification;
        notification = shown ?? notification;
        ToHolder(sessionId, notification, () =>
        {
            var holder = Journal.RecordAndResolveOwner(sessionId, recorded, out var seq, live is { BehindAttach: true } ? shown : null);
            // A chat's watchers (acp.watch) hear what its holder hears, each on its own ordered chain. Queued before the
            // holder can have it: the holder's answer to a question is told them at once, and must not overtake the question.
            DeliverToWatchers(sessionId, notification, seq);
            return holder;
        });
    }

    /// <summary>
    /// <see cref="Send"/> WITHOUT recording it in the transcript: a statement about this moment (the prompt queue's
    /// state), which a replay later would make a stale claim. Nobody attached: dropped — the next attach states the
    /// current value itself. On the same per-session chain, so it keeps its place among the session's notifications.
    /// An attach still being answered comes first (<see cref="AgentSessionEntry.OwnerOrHold"/>).
    /// </summary>
    public void SendUnjournaled(string sessionId, string method, object payload)
    {
        NoticeToHolder(sessionId, JsonRpcProtocol.SerializeNotification(method, payload));
    }

    /// <summary>The one way of every unrecorded notification to the chat's holder: now, behind the attach being answered, or not at all.</summary>
    private void NoticeToHolder(string sessionId, string notification)
    {
#if STATEWALK_SEAMS
        StatewalkSeams.At("agent.notice.raised");
#endif
        ToHolder(sessionId, notification, () => Journal.OwnerOrHold(sessionId, notification));
    }

    /// <summary>
    /// Asks the journal who holds the chat and queues the write for that attach, as one step: an attach passes
    /// <see cref="WriteInProgressAsync"/> before it replays, so it cannot both begin and finish in between.
    /// </summary>
    private void ToHolder(string sessionId, string notification, Func<string?> holder)
    {
        lock (_sendChainLock)
        {
            if (!Journal.TryGet(sessionId, out var entry)) { holder(); return; }
            var attach = entry.LastAttach;
            if (holder() is { } ownerId && _clients.TryGetValue(ownerId, out var client))
                EnqueueWrite(sessionId, client, notification, entry, attach);
        }
    }

    /// <summary>
    /// The line being written to <paramref name="client"/> as its attach begins, or nothing. Lines still queued for an
    /// earlier attach are not written any more (<see cref="StartWrite"/>), whoever that was; one already on the wire
    /// cannot be taken back, and behind this attach's <c>*.created</c> it would show in the chat, and once more from the
    /// transcript. A line on its way to another client is not waited for: that client may take its whole send timeout.
    /// </summary>
    private Task WriteInProgressAsync(string sessionId, ServerClient client)
    {
        lock (_sendChainLock)
            return _writing.TryGetValue(sessionId, out var last) && last.ClientId == client.Id ? last.Write : Task.CompletedTask;
    }

    private void EnqueueWrite(string sessionId, ServerClient client, string notification, AgentSessionEntry entry, long attach)
    {
        // Under a lock, not AddOrUpdate: ConcurrentDictionary may run an AddOrUpdate factory more
        // than once under contention and keep only one result, and both factories here have a
        // side effect — starting a write, or scheduling one as a continuation of the previous
        // link. A losing attempt still wrote, so the notification reached the client twice.
        lock (_sendChainLock)
        {
            _sendChains[sessionId] = _sendChains.TryGetValue(sessionId, out var previous)
                ? previous.ContinueWith(
                    _ => StartWrite(sessionId, client, notification, entry, attach),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap()
                : StartWrite(sessionId, client, notification, entry, attach);
        }
    }

    /// <summary>
    /// Writes a queued line, unless the chat has been attached again since it was queued: that attach replays what was
    /// recorded before it and states the rest. Checked and noted in one step, so an attach finds the write here or stops it.
    /// </summary>
    private Task StartWrite(string sessionId, ServerClient client, string notification, AgentSessionEntry entry, long attach)
    {
        lock (_sendChainLock)
        {
            if (entry.LastAttach != attach) return Task.CompletedTask;
            var write = WriteQuietlyAsync(client, notification);
            _writing[sessionId] = (client.Id, write);
            return write;
        }
    }

    /// <summary>
    /// Delivers a notification that describes THIS moment — not history — to the session's holder and its watchers,
    /// in order with everything else on its chain, without recording it in the transcript (a later attach would replay
    /// it as if it were happening again): a prompt another client sent, a permission request answered elsewhere.
    /// </summary>
    public void Announce(string sessionId, string method, object payload)
    {
        var notification = JsonRpcProtocol.SerializeNotification(method, payload);
        DeliverToWatchers(sessionId, notification, seq: null);
        NoticeToHolder(sessionId, notification);
    }

    private async Task WriteQuietlyAsync(ServerClient client, string notification)
    {
        try { await client.WriteLineAsync(notification, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"{Name} notification write failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// <see cref="Send"/>, or holds the notification when the session's <c>*.created</c> has not
    /// gone out yet (see <see cref="_pending"/>). Dropped for an unknown or recovered session —
    /// late output of an agent nobody can reach any more.
    /// </summary>
    public void SendGated(string sessionId, string method, object payload) => Gate(sessionId, method, payload, live: null);

    /// <summary>
    /// <see cref="SendGated"/> for a line whose live form differs from its recorded one: the user's prompt, which the
    /// transcript keeps as a <c>user_message_chunk</c> and the windows hear as <c>acp.prompted</c> (its sender knows
    /// its own by the id). <paramref name="behindAttach"/>: whether a window whose attach this falls into gets the live
    /// form too, behind its closing statement; otherwise it gets the line as recorded.
    /// </summary>
    public void SendGated(string sessionId, string method, object payload, string liveMethod, object livePayload, bool behindAttach)
        => Gate(sessionId, method, payload, new LiveForm(liveMethod, livePayload, behindAttach));

    /// <summary>What the holder is sent in place of a line's recorded form.</summary>
    private readonly record struct LiveForm(string Method, object Payload, bool BehindAttach);

    private void Gate(string sessionId, string method, object payload, LiveForm? live)
    {
        lock (_gateLock)
        {
            if (!Journal.TryGet(sessionId, out var entry) || entry.Recovered) return;
            if (!_pending.TryGetValue(sessionId, out var held)) _pending[sessionId] = held = [];
            held.Add((method, payload, live));
            // Process exit can precede the stdout reader's final buffered notifications.
            // Only this entry's exit opens that path; a new reservation starts gated again.
            if ((method != _exitedMethod && !_announced.Contains(sessionId) && !entry.Summarize().Exited)
                || !_draining.Add(sessionId)) return;
        }
        Drain(sessionId);
    }

    /// <summary>A create is starting: the session is gated afresh, and its correlation id kept.</summary>
    public void BeginCreate(string sessionId, string? correlationId)
    {
        ForgetPending(sessionId);
        if (correlationId is not null) _creatingCorrelation[sessionId] = correlationId;
    }

    /// <summary>The correlation id of a create still in flight for the session, if any.</summary>
    public string? CreatingCorrelationOf(string sessionId)
        => _creatingCorrelation.TryGetValue(sessionId, out var c) ? c : null;

    /// <summary>
    /// Marks a session announced and starts its single drain. New arrivals queue behind the backlog.
    /// </summary>
    public void MarkCreated(string sessionId)
    {
        lock (_gateLock)
        {
            _announced.Add(sessionId);
            _creatingCorrelation.TryRemove(sessionId, out _);
            if (!_draining.Add(sessionId)) return;
        }
        Drain(sessionId);
    }

    private void Drain(string sessionId)
    {
        var exited = Journal.TryGet(sessionId, out var entry) && entry.Summarize().Exited;
        while (true)
        {
            List<(string Method, object Payload, LiveForm? Live)>? held;
            lock (_gateLock)
            {
                if (!_pending.Remove(sessionId, out held))
                {
                    _draining.Remove(sessionId);
                    if (exited)
                    {
                        _announced.Remove(sessionId);
                        _creatingCorrelation.TryRemove(sessionId, out _);
                    }
                    break;
                }
            }
            // No lock across journal callbacks or socket writes. Reentrant producers enqueue
            // behind this entire batch, and only this drainer may deliver them.
            foreach (var (method, payload, live) in held)
            {
                Send(sessionId, method, payload, live);
                exited |= method == _exitedMethod;
            }
        }
        if (exited) ForgetSendChainWhenComplete(sessionId);
    }

    /// <summary>Drops the gate state for a session that failed or closed.</summary>
    public void ForgetPending(string sessionId)
    {
        lock (_gateLock)
        {
            _announced.Remove(sessionId);
            _pending.Remove(sessionId);
        }
        _creatingCorrelation.TryRemove(sessionId, out _);
        ForgetSendChainWhenComplete(sessionId);
    }

    private void ForgetSendChainWhenComplete(string sessionId)
    {
        if (!_sendChains.TryGetValue(sessionId, out var chain)) return;
        _ = chain.ContinueWith(_ =>
            {
                lock (_sendChainLock)
                    if (_sendChains.TryRemove(new KeyValuePair<string, Task>(sessionId, chain))) _writing.Remove(sessionId);
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // ---- attach -------------------------------------------------------------------------------

    /// <summary>
    /// Reclaims a surviving session for <paramref name="client"/> and hands it the conversation:
    /// the response, a synthesized <c>*.created</c> under THIS attach's correlation id, the
    /// transcript, and a closing <c>*.attached</c> stating what is live now.
    ///
    /// <para>
    /// The order is load bearing. The GUI binds its sessionId on the created and drops
    /// notifications for sessions it has not heard of, so nothing may overtake it. The replay is
    /// history, and history contains things that LOOK live — a permission request answered an hour
    /// ago, an idle that ended a turn now in progress — so what is actually live is stated once,
    /// after it. A provider supplies the two descriptions; the sequence is the surface's.
    /// </para>
    /// </summary>
    /// <param name="response">The attach's result object.</param>
    /// <param name="attached">The closing <c>*.attached</c> payload. Read when it is written.</param>
    public async Task AttachAsync(ServerClient client, JsonRpcRequest request, string sessionId,
        Func<AgentAttachView, object> response, Func<AgentAttachView, object> attached, CancellationToken ct)
    {
        var claim = await AgentSessionAttach.ClaimAsync(Journal, _clients, client, request, sessionId, Name, ct)
            .ConfigureAwait(false);
        // Unknown while the startup recovery is still reading: read this one transcript rather
        // than answer from a partial inventory (see AgentSessionJournal.RecoveryComplete).
        // Claim again whenever the entry exists afterwards, not only when this read added it:
        // the late recovery can land between the first claim and this read, and TryRecoverAsync
        // then reports "nothing new" for an entry that is now there — answered from the stale
        // miss, a recovered chat was refused as "exited; start a new one".
        if (claim.Entry is null && claim.HeldBy is null
            && (await Journal.TryRecoverAsync(sessionId, ct).ConfigureAwait(false)
                || Journal.TryGet(sessionId, out _)))
        {
            claim = await AgentSessionAttach.ClaimAsync(Journal, _clients, client, request, sessionId, Name, ct)
                .ConfigureAwait(false);
        }
        if (claim.HeldBy is not null) return;
        if (claim.Entry is not { } entry)
        {
            await client.WriteErrorAsync(request.Id, Journal.MissingCode(sessionId),
                Journal.DescribeMissing(sessionId), ct).ConfigureAwait(false);
            return;
        }

        // Anything still held by the created-gate belongs to this session's history now.
        // Releasing it here keeps a reattach after a create that raced the disconnect from
        // stranding what the agent said during its handshake.
        MarkCreated(sessionId);

        var correlationId = request.GetStringParam("correlationId");
        var window = claim.ReplayWindow;
        var (from, before) = Journal.Store is not null && request.GetParam("page") is { ValueKind: System.Text.Json.JsonValueKind.True }
            ? entry.NewestPage() : (0, null);
        try
        {
            await WriteInProgressAsync(sessionId, client).WaitAsync(ct).ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id,
                response(new AgentAttachView(sessionId, correlationId, entry.Summarize())), ct).ConfigureAwait(false);
            // Every attach is announced and replayed — a retry included: attaches are serialised
            // per (client, session), so no earlier replay is still running (see Entry.Attach).
            await client.WriteLineAsync(JsonRpcProtocol.SerializeNotification(
                Name + ".created", new { sessionId, correlationId }), ct).ConfigureAwait(false);
            await ReplayAndStateAsync(entry, client, window, from, () => JsonRpcProtocol.SerializeNotification(
                Name + ".attached", attached(new AgentAttachView(sessionId, correlationId, entry.Summarize(), before))),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The reply has gone out (or the transport is gone); there is nobody to answer twice.
            ServerLog.Log($"{Name} attach of {sessionId} failed mid-replay: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // A failure before the drain must not leave its window open: live sends stay held
            // while one is, and nothing else would ever close it.
            entry.CancelReplay(window);
        }
        ServerLog.Log($"{Name} session attached: id={sessionId} client={client.Id[..Math.Min(8, client.Id.Length)]}");
    }

    /// <summary>
    /// Replays window <paramref name="window"/>'s transcript, writes the closing statement INSIDE
    /// the window, sends whatever was recorded meanwhile, and only then closes it.
    ///
    /// <para>
    /// The closing statement used to be written after the window closed. Live sends resume the
    /// moment it closes, on the session's own chain, so anything raised in that gap raced the
    /// statement and could overtake it — a live idle arriving first was taken for history, and the
    /// statement after it put the spinner back up for a turn that had already ended. Inside the
    /// window, live sends are still held in the transcript, so they are flushed behind it here.
    /// </para>
    /// </summary>
    private async Task ReplayAndStateAsync(AgentSessionEntry entry, ServerClient client, long window,
        long cursor, Func<string> statement, CancellationToken ct)
    {
        var stated = false;
        while (true)
        {
            var batch = entry.TakeReplayBatch(window, ref cursor);
            if (batch is null) return; // superseded by a later attach (or the client detached)

            if (batch.Count == 0)
            {
                if (!stated)
                {
                    BeforeAttachedForTest?.Invoke(entry.SessionId);
                    await client.WriteLineAsync(statement(), ct).ConfigureAwait(false);
                    stated = true;
                    if (client.IsFaulted) return;
                    continue; // anything raised while the statement went out follows it
                }
                if (entry.TryEndReplay(window, cursor)) return;
                continue;
            }

            foreach (var json in batch)
            {
                await client.WriteLineAsync(json, ct).ConfigureAwait(false);
                if (client.IsFaulted) return; // the finally abandons the window
            }
        }
    }

    // ---- test seams ---------------------------------------------------------------------------

    /// <summary>Runs when an attach has replayed the transcript, before its closing statement.</summary>
    internal Action<string>? BeforeAttachedForTest { get; set; }

    internal bool IsAnnouncedForTest(string sessionId)
    {
        lock (_gateLock) return _announced.Contains(sessionId);
    }

    internal bool HasPendingForTest(string sessionId)
    {
        lock (_gateLock) return _pending.ContainsKey(sessionId);
    }

    internal Task? SendChainForTest(string sessionId) => _sendChains.TryGetValue(sessionId, out var t) ? t : null;

    internal void SetCreatingCorrelationForTest(string sessionId, string correlationId)
        => _creatingCorrelation[sessionId] = correlationId;
}
