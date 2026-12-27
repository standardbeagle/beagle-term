using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Asks the user, in the window, whether another client may act on a terminal the window holds
/// (<see cref="OwnershipGuard"/>), and waits for the answer.
///
/// <para>
/// The question is a surface on the held terminal itself — the same card <c>surface_ask</c> posts, so
/// the window renders it with no new UI: a markdown body naming who asks and what for, and Allow / Deny
/// buttons. It is the daemon's own (<see cref="Carrier"/>), so no emitter can update, close or answer it:
/// only a window's <c>surface.action</c> answers it, a window's dismiss declines it, and silence for
/// <see cref="Timeout"/> declines it. Nothing proceeds on anything but Allow.
/// </para>
/// <para>
/// An Allow is remembered for that caller connection, that terminal and that holder (<see cref="Grant"/>):
/// a CLI run is one connection and asks once; an MCP server asks once per terminal until it or the
/// window disconnects, or the window hands the terminal on. A consent is never transferable.
/// </para>
/// <para>
/// Every outcome is recorded with WHO answered (<see cref="Recent"/>, and the daemon log): the local window, a paired
/// device by id whose user verified with WebAuthn (the web host's relay, <c>surface.action {approvedBy}</c>), a
/// dismissal, or nobody. Bounded at <see cref="MaxRecent"/>.
/// </para>
/// </summary>
internal sealed class UserConsent
{
    internal const string Carrier = "daemon";
    internal const string IdPrefix = "beagle-consent-";
    internal const string AllowAction = "allow";
    internal const string DenyAction = "deny";
    internal const int MaxPending = 16;
    /// <summary>Answers remembered for the record (<see cref="Recent"/>).</summary>
    internal const int MaxRecent = 64;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    internal enum Outcome { Allowed, Declined, NoAnswer, NotAsked }

    /// <summary>One answered (or unanswered) question, for the record. <paramref name="By"/> says who answered.</summary>
    internal sealed record Answer(DateTime At, string Id, string ProcessId, string Verb, Outcome Outcome, string By)
    {
        /// <summary>The client it was answered on (<see cref="ClientKinds"/>), or null when nobody answered.</summary>
        public string? On => OnOf(By);
    }

    /// <summary>The client a <see cref="Answer.By"/> names: a paired device or a remote window is the web client.</summary>
    internal static string? OnOf(string by) =>
        by.StartsWith("device ", StringComparison.Ordinal) || by.StartsWith("remote window", StringComparison.Ordinal) ? ClientKinds.Web
        : by.StartsWith("window", StringComparison.Ordinal) ? ClientKinds.Desktop
        : null;

    /// <summary>
    /// Who settled a question this daemon asked (<see cref="Answer.By"/>'s words), for a second answer to be told
    /// "already answered on the desktop" instead of "no such action": null while it is open, or when it is not one
    /// asked recently. Read from the open entry first, because the record is written after the asker wakes.
    /// </summary>
    internal string? SettledBy(string ownerProcessId, string id)
    {
        if (_pending.TryGetValue(SurfaceStore.KeyOf(ownerProcessId, id), out var open)) return Volatile.Read(ref open.By);
        lock (_recent) return _recent.LastOrDefault(a => a.Id == id && a.ProcessId == ownerProcessId)?.By;
    }

    /// <summary>An open question: its answer, and who gave it.</summary>
    private sealed class Pending
    {
        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Who answered; claimed once (compare-and-set), so the record names the answer that won.</summary>
        public string? By;
    }

    private readonly record struct Grant(string CallerClientId, string ProcessId, string HolderClientId);

    private readonly SurfaceStore _store;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Queue<Answer> _recent = new();
    private readonly ConcurrentDictionary<Grant, byte> _grants = new();
    private long _seq;

    public UserConsent(SurfaceStore store) => _store = store;

    /// <summary>How long the user has to answer. Tests shorten it.</summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>The clock <see cref="Timeout"/> runs on.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    public static bool IsConsent(SurfaceRecord record) => record.Carrier == Carrier;

    /// <summary>
    /// Asks the user whether <paramref name="callerClientId"/> may <paramref name="verb"/> the terminal
    /// <paramref name="processId"/>, which <paramref name="holderClientId"/> (a window) holds.
    /// </summary>
    public async Task<Outcome> AskAsync(string callerClientId, string holderClientId, string processId,
        string who, string verb, string what, CancellationToken ct)
    {
        var grant = new Grant(callerClientId, processId, holderClientId);
        if (_grants.ContainsKey(grant)) return Outcome.Allowed;
        var markdown = $"**{Clean(who)}** wants to **{verb}** this terminal ({Clean(what)}), which you hold.\n\n" +
                       "Allow it only if you asked for this. Deny, dismiss, or leave it to decline.";
        var outcome = await AskCoreAsync(callerClientId, processId, verb,
            "Allow another client to " + verb + " this terminal?", markdown, ct).ConfigureAwait(false);
        if (outcome == Outcome.Allowed) _grants[grant] = 0;
        return outcome;
    }

    /// <summary>
    /// Asks the user, on the terminal <paramref name="processId"/> a window holds, a question that is not "may another
    /// client act on this terminal": the caller IS that terminal, asking for something only the user may grant
    /// (<c>chat open --permission allow-all</c>). Never remembered: each request is its own question, because what it
    /// grants is not a standing right over one terminal. <paramref name="detail"/> is markdown; agent-supplied parts
    /// must already be cleaned (<see cref="Clean"/>). <paramref name="timeout"/>: for a question that takes longer to read.
    /// </summary>
    public Task<Outcome> AskOnceAsync(string callerClientId, string processId, string verb, string title, string detail,
        CancellationToken ct, TimeSpan? timeout = null)
        => AskCoreAsync(callerClientId, processId, verb, title,
            detail + "\n\nAllow it only if you asked for this. Deny, dismiss, or leave it to decline.", ct, timeout);

    private async Task<Outcome> AskCoreAsync(string callerClientId, string processId, string verb, string title,
        string markdown, CancellationToken ct, TimeSpan? timeout = null)
    {
        var wait = timeout ?? Timeout;
        if (_pending.Count >= MaxPending)
        {
            ServerLog.Log($"consent: {processId} not asked, {MaxPending} questions already open");
            return Outcome.NotAsked;
        }

        var id = IdPrefix + Interlocked.Increment(ref _seq);
        var data = JsonSerializer.SerializeToElement(new { markdown });
        var actions = new List<SurfaceAction>
        {
            new(AllowAction, "Allow", null, new SurfaceEffect("event", null, null), "danger"),
            new(DenyAction, "Deny", null, new SurfaceEffect("event", null, null), "primary"),
        };
        var record = new SurfaceRecord(id, processId, new SurfaceEmitter(Carrier, "BeagleTerm", null), Carrier,
            "markdown", title, "panel", data, actions, "fresh",
            _store.NextSeq(), DateTime.UtcNow, markdown.Length + 256);

        var pending = new Pending();
        var key = SurfaceStore.KeyOf(processId, id);
        _pending[key] = pending;
        try
        {
            if (_store.Put(record, byUser: true) != SurfaceStore.PutResult.Ok)
            {
                ServerLog.Log($"consent: {processId} could not be asked (surface store refused)");
                return Outcome.NotAsked;
            }
            ServerLog.Log($"consent: asked {id} for {processId} verb={verb} caller={Short(callerClientId)}");
            bool allowed;
            try { allowed = await pending.Answer.Task.WaitAsync(wait, Time, ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
#if STATEWALK_SEAMS
                StatewalkSeams.At("consent.timeUp");
#endif
                // The end of the wait settles the question as an answer does, and only the first of them counts: a window
                // that was told its Allow was taken must not see the action refused for want of one.
                if (Interlocked.CompareExchange(ref pending.By, "nobody", null) is not null)
                    return Settled(await pending.Answer.Task.ConfigureAwait(false));
                ServerLog.Log($"consent: {id} for {processId} unanswered after {wait.TotalSeconds:0}s");
                Record(id, processId, verb, Outcome.NoAnswer, "nobody");
                return Outcome.NoAnswer;
            }
            catch (OperationCanceledException)
            {
#if STATEWALK_SEAMS
                StatewalkSeams.At("consent.gone");
#endif
                // Whoever asked has gone, so an answer from now on would come to nothing: the window is told so. One that was
                // taken before that still counts.
                if (Interlocked.CompareExchange(ref pending.By, "nobody", null) is not null)
                    return Settled(await pending.Answer.Task.ConfigureAwait(false));
                Record(id, processId, verb, Outcome.NoAnswer, "nobody");
                throw;
            }
            return Settled(allowed);
        }
        finally
        {
            _pending.TryRemove(key, out _);
            _store.Remove(processId, id, "answered");
        }

        Outcome Settled(bool allowed)
        {
            var by = Volatile.Read(ref pending.By) ?? "window";
            var outcome = allowed ? Outcome.Allowed : Outcome.Declined;
            ServerLog.Log($"consent: {id} for {processId} {(allowed ? "allowed" : "declined")} by {by}");
            Record(id, processId, verb, outcome, by);
            return outcome;
        }
    }

    /// <summary>
    /// A window answered (<c>surface.action</c>) or dismissed one; <paramref name="by"/> is who, for the record (null:
    /// the window). False when it is not an open question, or it was answered already.
    /// </summary>
    public bool TryAnswer(string ownerProcessId, string id, bool allow, string? by = null)
    {
        if (!_pending.TryGetValue(SurfaceStore.KeyOf(ownerProcessId, id), out var pending)) return false;
        if (Interlocked.CompareExchange(ref pending.By, by ?? "window", null) is not null) return false;
        return pending.Answer.TrySetResult(allow);
    }

    /// <summary>The last <see cref="MaxRecent"/> outcomes, oldest first: who answered which question, how.</summary>
    internal IReadOnlyList<Answer> Recent
    {
        get { lock (_recent) return _recent.ToArray(); }
    }

    private void Record(string id, string processId, string verb, Outcome outcome, string by)
    {
        lock (_recent)
        {
            _recent.Enqueue(new Answer(DateTime.UtcNow, id, processId, verb, outcome, by));
            while (_recent.Count > MaxRecent) _recent.Dequeue();
        }
    }

    /// <summary>The terminal a question is about has gone: its open questions are declined, not left to time out.</summary>
    public void ForgetProcess(string processId)
    {
        var prefix = SurfaceStore.KeyOf(processId, "");
        foreach (var (key, pending) in _pending)
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                if (Interlocked.CompareExchange(ref pending.By, "terminal gone", null) is null) pending.Answer.TrySetResult(false);
        foreach (var g in _grants.Keys)
            if (g.ProcessId == processId) _grants.TryRemove(g, out _);
    }

    /// <summary>A client left: no grant it was given, or that named it as the holder, survives it.</summary>
    public void ForgetClient(string clientId)
    {
        foreach (var g in _grants.Keys)
            if (g.CallerClientId == clientId || g.HolderClientId == clientId) _grants.TryRemove(g, out _);
    }

    /// <summary>Test seam: open questions.</summary>
    internal int PendingCount => _pending.Count;

    internal static string Clean(string s)
    {
        var t = new string(s.Where(c => !char.IsControl(c) && c is not ('*' or '_' or '`' or '[' or ']' or '<' or '>')).ToArray()).Trim();
        return t.Length > 80 ? t[..80] : t.Length == 0 ? "?" : t;
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;
}
