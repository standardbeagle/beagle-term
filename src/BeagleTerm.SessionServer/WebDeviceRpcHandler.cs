using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The approval card for a new web device (docs/design/web-client/DESIGN.md, "Pairing" step 4): the web
/// host (<c>beagle-web</c>) asks, and only the user's LOCAL window may answer.
///
/// <list type="bullet">
/// <item><c>webdevice.ask {label, fingerprint}</c> — a window (the web host declares itself a remote one) asks
/// the user; the reply waits for the answer: <c>{outcome: "allowed" | "denied" | "no-answer", fullTerminal, approve}</c>
/// (<c>fullTerminal</c>: the user also ticked "Full terminal" — typing into plain shells — on the card; <c>approve</c>:
/// "Approve with Face ID" — consent cards, each answer verified on the phone with WebAuthn). Silence for
/// <see cref="Timeout"/> is <c>no-answer</c>, which the web host treats as a deny.</item>
/// <item><c>webdevice.pending {window: true}</c> — the open questions, for a local window that just attached.</item>
/// <item><c>webdevice.answer {window: true, id, allow, fullTerminal?, approve?}</c> — the user's answer, from a local window only.</item>
/// <item><c>webdevice.changed {requests}</c> — sent to every local window whenever the open questions change.</item>
/// </list>
///
/// <para>
/// Why local only: a paired phone is a remote window too, and a device approving devices would let one
/// stolen phone add more. The card is answered in front of the computer, the same rule as a secret store.
/// The label is the phone's own words, so it is cleaned before anyone sees it; the fingerprint is the
/// server-computed one the phone also shows, so the user can match the two.
/// </para>
/// </summary>
internal sealed class WebDeviceRpcHandler : RpcHandlerBase
{
    public const string Ask = "webdevice.ask";
    public const string Pending = "webdevice.pending";
    public const string Answer = "webdevice.answer";
    public const string Changed = "webdevice.changed";

    internal const int MaxPending = 4;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Question> _pending = new(StringComparer.Ordinal);

    private sealed record Question(string Id, string Label, string Fingerprint, DateTimeOffset ExpiresAt, string AskerId)
    {
        public TaskCompletionSource<(bool Allow, bool FullTerminal, bool Approve)> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public WebDeviceRpcHandler(ConcurrentDictionary<string, ServerClient> clients, TimeProvider? time = null)
    {
        _clients = clients;
        _time = time ?? TimeProvider.System;
        Register(Ask, RpcWork.Plumbing, HandleAsk);
        Register(Pending, RpcWork.Plumbing, HandlePending);
        Register(Answer, RpcWork.Plumbing, HandleAnswer);
    }

    /// <summary>How long the user has to answer. Tests shorten it.</summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>Open questions (tests).</summary>
    internal int PendingCount => _pending.Count;

    private async Task HandleAsk(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        if (!client.IsWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only a window may ask",
                new { reason = "not-a-window" }, ct);
            return;
        }
        var label = Clean(request.GetStringParam("label"), 40);
        var fingerprint = request.GetStringParam("fingerprint") is { } f && IsFingerprint(f) ? f : null;
        if (label is null || fingerprint is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "label and fingerprint are required",
                new { reason = "bad-request" }, ct);
            return;
        }
        if (_pending.Count >= MaxPending)
        {
            await client.ReplyAsync(request, new { outcome = "busy" }, ct);
            return;
        }

        var question = new Question("wd-" + Guid.NewGuid().ToString("N")[..16], label, fingerprint,
            _time.GetUtcNow() + Timeout, client.Id);
        _pending[question.Id] = question;
        string outcome;
        var fullTerminal = false;
        var approve = false;
        try
        {
            await AnnounceAsync();
            ServerLog.Log($"webdevice: asked {question.Id} fingerprint={fingerprint}");
            try
            {
                var answer = await question.Answer.Task.WaitAsync(Timeout, _time, ct).ConfigureAwait(false);
                outcome = answer.Allow ? "allowed" : "denied";
                fullTerminal = answer.Allow && answer.FullTerminal;
                approve = answer.Allow && answer.Approve;
            }
            catch (TimeoutException)
            {
                outcome = "no-answer";
            }
            ServerLog.Log($"webdevice: {question.Id} {outcome}" + (fullTerminal ? " with full terminal" : "") + (approve ? " with approve" : ""));
        }
        finally
        {
            _pending.TryRemove(question.Id, out _);
            await AnnounceAsync();
        }
        await client.ReplyAsync(request, new { outcome, fullTerminal, approve }, ct);
    }

    private async Task HandlePending(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow)
        {
            await LocalOnlyAsync(client, request, ct);
            return;
        }
        await client.ReplyAsync(request, new { requests = Snapshot() }, ct);
    }

    private async Task HandleAnswer(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow)
        {
            if (!request.IsNotification) await LocalOnlyAsync(client, request, ct);
            return;
        }
        var id = request.GetStringParam("id");
        var allow = request.GetParam("allow") is { ValueKind: JsonValueKind.True };
        var fullTerminal = allow && request.GetParam("fullTerminal") is { ValueKind: JsonValueKind.True };
        var approve = allow && request.GetParam("approve") is { ValueKind: JsonValueKind.True };
        var answered = id is not null && _pending.TryGetValue(id, out var q) && q.Answer.TrySetResult((allow, fullTerminal, approve));
        if (!request.IsNotification)
        {
            if (answered) await client.ReplyAsync(request, new { answered = true }, ct);
            else await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such question",
                new { reason = "no-question" }, ct);
        }
    }

    /// <summary>The asker went away: its questions can no longer be acted on, so they are taken down.</summary>
    public void CleanupClient(string clientId)
    {
        foreach (var q in _pending.Values)
            if (q.AskerId == clientId) q.Answer.TrySetResult((false, false, false));
    }

    private object[] Snapshot() => _pending.Values.OrderBy(q => q.ExpiresAt)
        .Select(q => (object)new { id = q.Id, label = q.Label, fingerprint = q.Fingerprint, expiresAt = q.ExpiresAt.ToString("o") })
        .ToArray();

    private async Task AnnounceAsync()
    {
        var line = JsonRpcProtocol.SerializeNotification(Changed, new { requests = Snapshot() });
        foreach (var w in _clients.Values.Where(c => c.IsLocalWindow).ToArray())
        {
            try { await w.WriteLineAsync(line, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* a window that went away has nothing to show */ }
        }
    }

    private static Task LocalOnlyAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "A new device is approved only in the BeagleTerm window on this computer", new { reason = "local-window-only" }, ct);

    /// <summary><c>XXXX-XXXX</c> in Crockford base32 (the web host's short fingerprint).</summary>
    internal static bool IsFingerprint(string s) =>
        s.Length == 9 && s[4] == '-' && s.Where((c, i) => i != 4).All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c));

    /// <summary>Control characters and markup stripped, trimmed, at most <paramref name="max"/> characters; null when nothing is left.</summary>
    internal static string? Clean(string? s, int max)
    {
        if (s is null) return null;
        var t = new string(s.Where(c => !char.IsControl(c) && c is not ('<' or '>' or '*' or '_' or '`' or '[' or ']')).ToArray()).Trim();
        if (t.Length > max) t = t[..max].TrimEnd();
        return t.Length == 0 ? null : t;
    }
}
