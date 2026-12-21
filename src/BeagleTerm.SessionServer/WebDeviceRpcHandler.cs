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
/// <b>Web hosts on this host</b> (docs/design/web-client/DESIGN.md, "Pairing from another computer"). A web host
/// whose computer has no desktop window — a Linux server the user reaches over SSH — has no window of its own to
/// make a pairing code in. It registers with this daemon instead, and the user's window, attached here as a local
/// window, asks it through the daemon:
/// </para>
/// <list type="bullet">
/// <item><c>webhost.register {window: true, remote: true, origin}</c> — a REMOTE window (the web host) says it serves
/// at <c>origin</c> (<c>https://name[:port]</c>, or <c>http://127.0.0.1:port</c>) → <c>{id}</c>. Gone with its connection.</item>
/// <item><c>webhost.list {window: true}</c> — the registered web hosts, for a local window only.</item>
/// <item><c>webhost.call {window: true, id, op, deviceId?, scope?, enabled?}</c> — a local window asks web host <c>id</c>
/// for one of <see cref="CallOps"/>: a pairing code, its paired devices, to revoke one, or to turn one of
/// <see cref="SettableScopes"/> on or off for one. The daemon hands it to the web host as a
/// <c>webhost.request {requestId, op, deviceId?, scope?, enabled?}</c> notification and replies with the web host's
/// <c>webhost.reply {requestId, result}</c>: <c>{origin, result}</c>. Nothing else is ever relayed.</item>
/// </list>
/// <para>
/// Approval does not move: the web host still asks with <c>webdevice.ask</c> here, and only a local window answers.
/// A code is no approval — the phone that uses it is still shown on the window's card, fingerprint and all — and only
/// a local window may ask for one here, where any of the user's processes could ask web.sock for one.
/// </para>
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

    public const string HostRegister = "webhost.register";
    public const string HostList = "webhost.list";
    public const string HostCall = "webhost.call";
    public const string HostReply = "webhost.reply";
    /// <summary>The notification a registered web host is handed a call in.</summary>
    public const string HostRequest = "webhost.request";
    /// <summary>This daemon brokers web hosts' pairing for the window (<see cref="HostRegister"/>).</summary>
    internal const string HostPairingFeature = "webhost.pairing";

    /// <summary>What a window may ask a web host through this daemon, and nothing else.</summary>
    internal static readonly string[] CallOps = ["code.create", "devices.list", "device.revoke", "device.setScope"];

    /// <summary>
    /// The scopes the window may turn on or off for a device paired with a web host on another computer — the same
    /// three checkboxes Settings shows for this computer's devices (Full terminal, Start agents, Approve). Observe and
    /// respond are every paired device's; nothing else is ever set through here.
    /// </summary>
    internal static readonly string[] SettableScopes = ["terminal", "agents", "files", "chats", "approve"];
    internal const int MaxWebHosts = 4;
    internal const int MaxCalls = 8;
    internal const int MaxReplyChars = 64 * 1024;
    internal static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(10);

    internal const int MaxPending = 4;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Question> _pending = new(StringComparer.Ordinal);

    private sealed record WebHost(string Id, string ClientId, string Origin, DateTimeOffset RegisteredAt);
    private sealed record Call(string HostClientId, TaskCompletionSource<JsonElement?> Done);

    /// <summary>A host's answer over <see cref="MaxReplyChars"/>: the call ends as too-large.</summary>
    private sealed class AnswerTooLargeException(int chars) : Exception($"an answer of {chars} chars")
    {
        public int Chars { get; } = chars;
    }

    /// <summary>Registered web hosts, by the client id of the connection that registered.</summary>
    private readonly ConcurrentDictionary<string, WebHost> _webHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Call> _calls = new(StringComparer.Ordinal);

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
        Register(HostRegister, RpcWork.Plumbing, HandleHostRegister);
        Register(HostList, RpcWork.Plumbing, HandleHostList);
        Register(HostCall, RpcWork.Plumbing, HandleHostCall);
        Register(HostReply, RpcWork.Plumbing, HandleHostReply);
        Feature(HostPairingFeature);
    }

    /// <summary>How long a window waits for a web host's reply. Tests shorten it.</summary>
    public TimeSpan CallTimeout { get; set; } = DefaultCallTimeout;

    /// <summary>Registered web hosts (tests).</summary>
    internal int WebHostCount => _webHosts.Count;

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

    /// <summary>
    /// The asker went away: its questions can no longer be acted on, so they are taken down. A web host that went
    /// away is unregistered, and every call handed to it is answered as unanswered.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        foreach (var q in _pending.Values)
            if (q.AskerId == clientId) q.Answer.TrySetResult((false, false, false));
        if (_webHosts.TryRemove(clientId, out var gone))
            ServerLog.Log($"webhost: {gone.Id} gone");
        foreach (var c in _calls.Values)
            if (c.HostClientId == clientId) c.Done.TrySetResult(null);
    }

    // ---- web hosts ------------------------------------------------------------------------------

    private async Task HandleHostRegister(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        // Only a web host registers, and a web host is a REMOTE window: never a terminal (a token makes the
        // connection a terminal's), never the user's local window.
        if (!client.IsWindow || client.IsLocalWindow)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only a web host may register",
                new { reason = "not-a-web-host" }, ct);
            return;
        }
        if (NormalizeOrigin(request.GetStringParam("origin")) is not { } origin)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "origin is required",
                new { reason = "bad-request" }, ct);
            return;
        }
        if (!_webHosts.ContainsKey(client.Id) && _webHosts.Count >= MaxWebHosts)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Too many web hosts",
                new { reason = "busy" }, ct);
            return;
        }
        var entry = _webHosts.AddOrUpdate(client.Id,
            _ => new WebHost("wh-" + Guid.NewGuid().ToString("N")[..12], client.Id, origin, _time.GetUtcNow()),
            (_, old) => old with { Origin = origin });
        ServerLog.Log($"webhost: {entry.Id} registered at {origin}");
        await client.ReplyAsync(request, new { id = entry.Id }, ct);
    }

    private async Task HandleHostList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow)
        {
            await LocalOnlyAsync(client, request, ct);
            return;
        }
        var list = _webHosts.Values.OrderBy(h => h.RegisteredAt)
            .Select(h => (object)new { id = h.Id, origin = h.Origin, registeredAt = h.RegisteredAt.ToString("o") })
            .ToArray();
        await client.ReplyAsync(request, new { webHosts = list }, ct);
    }

    private async Task HandleHostCall(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow)
        {
            await LocalOnlyAsync(client, request, ct);
            return;
        }
        var id = request.GetStringParam("id");
        var op = request.GetStringParam("op");
        var deviceId = request.GetStringParam("deviceId");
        var scope = request.GetStringParam("scope");
        var enabled = request.GetParam("enabled") is { ValueKind: JsonValueKind.True or JsonValueKind.False } en
            ? en.ValueKind == JsonValueKind.True : (bool?)null;
        if (op is null || !CallOps.Contains(op, StringComparer.Ordinal)
            || (op is "device.revoke" or "device.setScope" && !IsDeviceId(deviceId))
            || (op == "device.setScope" && (scope is null || !SettableScopes.Contains(scope, StringComparer.Ordinal) || enabled is null)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Not something a web host is asked",
                new { reason = "bad-request" }, ct);
            return;
        }
        var host = id is null ? null : _webHosts.Values.FirstOrDefault(h => h.Id == id);
        if (host is null || !_clients.TryGetValue(host.ClientId, out var hostClient))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That web host is not running",
                new { reason = "no-web-host" }, ct);
            return;
        }
        if (_calls.Count >= MaxCalls)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "The web host is busy",
                new { reason = "busy" }, ct);
            return;
        }

        var requestId = Guid.NewGuid().ToString("N");
        var call = new Call(host.ClientId, new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously));
        _calls[requestId] = call;
        JsonElement? result;
        try
        {
            var args = new Dictionary<string, object?> { ["requestId"] = requestId, ["op"] = op };
            if (op is "device.revoke" or "device.setScope") args["deviceId"] = deviceId;
            if (op == "device.setScope")
            {
                args["scope"] = scope;
                args["enabled"] = enabled;
            }
            await hostClient.WriteLineAsync(JsonRpcProtocol.SerializeNotification(HostRequest, args), ct).ConfigureAwait(false);
            try { result = await call.Done.Task.WaitAsync(CallTimeout, _time, ct).ConfigureAwait(false); }
            catch (TimeoutException) { result = null; }
            catch (AnswerTooLargeException tooLarge)
            {
                ServerLog.Log($"webhost: {host.Id} {op} -> answer over {MaxReplyChars} chars ({tooLarge.Chars})");
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"The web host's answer is over {MaxReplyChars} characters", new { reason = "too-large", limit = MaxReplyChars }, ct);
                return;
            }
        }
        finally
        {
            _calls.TryRemove(requestId, out _);
        }
        // The op and the outcome only: a pairing code is a secret, and the reply carries one.
        ServerLog.Log($"webhost: {host.Id} {op} -> {(result is null ? "no answer" : "answered")}");
        if (result is not { } r)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "The web host did not answer",
                new { reason = "no-answer" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { origin = host.Origin, result = r }, ct);
    }

    private async Task HandleHostReply(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var requestId = request.GetStringParam("requestId");
        var result = request.GetParam("result");
        // Only the web host the call was handed to answers it, with an object of bounded size.
        if (requestId is null || !_calls.TryGetValue(requestId, out var call) || call.HostClientId != client.Id
            || result is not { ValueKind: JsonValueKind.Object } r)
        {
            if (!request.IsNotification) await client.ReplyAsync(request, new { accepted = false }, ct);
            return;
        }
        // Too large ends the call at once, said on both sides: the window used to wait out the call for "no answer".
        var chars = r.GetRawText().Length;
        if (chars > MaxReplyChars)
        {
            call.Done.TrySetException(new AnswerTooLargeException(chars));
            if (!request.IsNotification)
                await client.ReplyAsync(request, new { accepted = false, reason = "too-large", limit = MaxReplyChars }, ct);
            return;
        }
        var accepted = call.Done.TrySetResult(r.Clone());
        if (!request.IsNotification) await client.ReplyAsync(request, new { accepted }, ct);
    }

    /// <summary>A web device id as the web host mints them: <c>d_</c> and up to 62 more URL-safe characters.</summary>
    internal static bool IsDeviceId(string? s) =>
        s is { Length: > 2 and <= 64 } && s.StartsWith("d_", StringComparison.Ordinal)
        && s.Skip(2).All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// The origin a web host may say it serves at: <c>https://</c> a DNS name (a port only when not 443), or
    /// <c>http://127.0.0.1:port</c> (a host reachable only on its own computer, as in tests). No user, path, query
    /// or fragment. Null for anything else: the window draws a QR code from it, so it must be exactly an origin.
    /// </summary>
    internal static string? NormalizeOrigin(string? s)
    {
        if (s is null || s.Length > 300 || !Uri.TryCreate(s, UriKind.Absolute, out var u)) return null;
        if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0 || u.AbsolutePath != "/") return null;
        if (u.Scheme == Uri.UriSchemeHttps && u.HostNameType == UriHostNameType.Dns && u.Host.Contains('.'))
            return u.IsDefaultPort ? $"https://{u.Host}" : $"https://{u.Host}:{u.Port}";
        if (u.Scheme == Uri.UriSchemeHttp && u.Host == "127.0.0.1" && !u.IsDefaultPort)
            return $"http://127.0.0.1:{u.Port}";
        return null;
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
