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
/// </summary>
internal sealed class UserConsent
{
    internal const string Carrier = "daemon";
    internal const string IdPrefix = "beagle-consent-";
    internal const string AllowAction = "allow";
    internal const string DenyAction = "deny";
    internal const int MaxPending = 16;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    internal enum Outcome { Allowed, Declined, NoAnswer }

    private readonly record struct Grant(string CallerClientId, string ProcessId, string HolderClientId);

    private readonly SurfaceStore _store;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Grant, byte> _grants = new();
    private long _seq;

    public UserConsent(SurfaceStore store) => _store = store;

    /// <summary>How long the user has to answer. Tests shorten it.</summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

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
        if (_pending.Count >= MaxPending)
        {
            ServerLog.Log($"consent: {processId} not asked, {MaxPending} questions already open");
            return Outcome.NoAnswer;
        }

        var id = IdPrefix + Interlocked.Increment(ref _seq);
        var markdown = $"**{Clean(who)}** wants to **{verb}** this terminal ({Clean(what)}), which you hold.\n\n" +
                       "Allow it only if you asked for this. Deny, dismiss, or leave it to decline.";
        var data = JsonSerializer.SerializeToElement(new { markdown });
        var actions = new List<SurfaceAction>
        {
            new(AllowAction, "Allow", null, new SurfaceEffect("event", null, null), "danger"),
            new(DenyAction, "Deny", null, new SurfaceEffect("event", null, null), "primary"),
        };
        var record = new SurfaceRecord(id, processId, new SurfaceEmitter(Carrier, "BeagleTerm", null), Carrier,
            "markdown", "Allow another client to " + verb + " this terminal?", "panel", data, actions, "fresh",
            _store.NextSeq(), DateTime.UtcNow, markdown.Length + 256);

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = SurfaceStore.KeyOf(processId, id);
        _pending[key] = answer;
        try
        {
            if (_store.Put(record, byUser: true) != SurfaceStore.PutResult.Ok)
            {
                ServerLog.Log($"consent: {processId} could not be asked (surface store refused)");
                return Outcome.NoAnswer;
            }
            ServerLog.Log($"consent: asked {id} for {processId} verb={verb} caller={Short(callerClientId)}");
            bool allowed;
            try { allowed = await answer.Task.WaitAsync(Timeout, ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                ServerLog.Log($"consent: {id} for {processId} unanswered after {Timeout.TotalSeconds:0}s");
                return Outcome.NoAnswer;
            }
            ServerLog.Log($"consent: {id} for {processId} {(allowed ? "allowed" : "declined")}");
            if (!allowed) return Outcome.Declined;
            _grants[grant] = 0;
            return Outcome.Allowed;
        }
        finally
        {
            _pending.TryRemove(key, out _);
            _store.Remove(processId, id, "answered");
        }
    }

    /// <summary>A window answered (<c>surface.action</c>) or dismissed one. False when it is not an open question.</summary>
    public bool TryAnswer(string ownerProcessId, string id, bool allow) =>
        _pending.TryGetValue(SurfaceStore.KeyOf(ownerProcessId, id), out var tcs) && tcs.TrySetResult(allow);

    /// <summary>The terminal a question is about has gone: its open questions are declined, not left to time out.</summary>
    public void ForgetProcess(string processId)
    {
        var prefix = SurfaceStore.KeyOf(processId, "");
        foreach (var (key, tcs) in _pending)
            if (key.StartsWith(prefix, StringComparison.Ordinal)) tcs.TrySetResult(false);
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

    private static string Clean(string s)
    {
        var t = new string(s.Where(c => !char.IsControl(c) && c is not ('*' or '_' or '`' or '[' or ']' or '<' or '>')).ToArray()).Trim();
        return t.Length > 80 ? t[..80] : t.Length == 0 ? "?" : t;
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;
}
