using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The mailbox beyond one host, and delivery to an agent without typing (docs/guides/deliver-to-agent.md,
/// docs/features/process-messaging.md).
///
/// <list type="bullet">
/// <item><b>Addressing.</b> Besides a pane, process id or name, a recipient may be <c>self</c> (the terminal the
/// caller's token proves — a tool such as agnt running an agent in its own PTY), <c>pid:N</c> (the terminal of
/// this daemon whose process tree holds that OS pid: the agent a tool knows only by pid), or
/// <c>host/target</c> (a process on another host).</item>
/// <item><b>Across hosts, through the window — never daemon to daemon.</b> Daemons have no trust relationship
/// (<see cref="DesktopForwarding"/>). A send to <c>host/target</c> is handed to ONE attached window as
/// <c>msg.forwardRequested</c>; the window resolves the host among the bridges it holds, has that host's
/// daemon enqueue it (<c>msg.relay</c>, refused to anything but a window), and answers
/// <c>msg.forwardResult</c>. No window: refused <c>no-window</c>, naming the host.</item>
/// <item><b>Who sent it is proven, not claimed.</b> This daemon proves the sending process by its token; the
/// window adds the host by the bridge the request ARRIVED on; the receiving daemon records the sender as
/// <c>host/address</c>, so a reply routes back the same way. A tool's <c>label</c> is carried as a claim.</item>
/// <item><b>Receipts.</b> <c>msg.status</c> says, per recipient, whether a message is still queued, was read
/// (and how: recv, ack, hook, socket) or was dropped with its recipient.</item>
/// </list>
/// </summary>
internal sealed partial class MessageRpcHandler
{
    internal const string SelfAddress = "self";
    internal const string PidPrefix = "pid:";
    internal const int MaxLabelChars = 64;
    internal const int MaxPendingForwards = 32;
    internal const int MaxHostChars = 256;
    internal const int MaxForwardResultBytes = 4 * 1024 * 1024;
    internal const int MaxDetailChars = 512;
    internal static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How a reader may say it took a message (<c>msg.ack {via}</c>): what <c>msg.status</c> reports.</summary>
    internal static readonly IReadOnlySet<string> AckVias = new HashSet<string>(StringComparer.Ordinal) { "ack", "recv", "hook", "socket" };

    /// <summary>A recipient acked messages: the subject is the recipient; the payload names ids, never text.</summary>
    [Events.DaemonEventType]
    internal const string MessageReadEvent = "message.read";

    /// <summary>The reasons a cross-host send may fail with; anything else a window says is <c>refused</c>.</summary>
    internal static readonly IReadOnlyDictionary<string, string> RemoteReasons = new Dictionary<string, string>
    {
        ["no-window"] = "That process is on another host, and no BeagleTerm window is attached to this host's session server to relay it",
        ["no-host"] = "No host the BeagleTerm window is connected to goes by that name",
        ["ambiguous-host"] = "More than one connected host matches that name; use its connection key",
        ["unreachable"] = "The host that runs it could not be reached",
        ["no-recipient"] = "No such recipient on that host",
        ["ambiguous"] = "Recipient name is ambiguous on that host",
        ["mailbox-full"] = "The recipient's mailbox is full",
        ["store-full"] = "That host's session server holds too many messages",
        ["too-large"] = "Message is too large",
        ["remote-typed"] = "A message to another host goes to its mailbox; typed delivery is for this host's terminals",
        ["remote-address"] = "A message to another host names exactly one recipient",
        ["unsupported"] = "That host's session server cannot take relayed messages; update BeagleTerm there",
        ["refused"] = "The host that runs it refused the message",
        ["timeout"] = "The BeagleTerm window did not answer in time",
        ["window-gone"] = "The BeagleTerm window closed before answering",
        ["busy"] = "Too many relayed messages are waiting",
        ["no-identity"] = "'self' is the terminal you run in, and this caller has no terminal token",
        ["not-yours"] = "Only the message's sender may ask what became of it",
    };

    private WindowRequests? _forwards;
    private DesktopChangeFeed? _feed;

    /// <summary>The windows a cross-host request is relayed through; null relays nothing (<c>no-window</c>).</summary>
    internal DesktopChangeFeed? Feed
    {
        get => _feed;
        set
        {
            _feed = value;
            _forwards = value is null ? null : new WindowRequests(value, MaxPendingForwards);
        }
    }

    /// <summary>Pushes mail into an agent's own inbox socket (experimental; <see cref="AgentInboxPush"/>).</summary>
    internal AgentInboxPush Inbox { get; private set; } = null!;

    /// <summary>The OS process table, for <c>pid:N</c> and the inbox check. Test seam.</summary>
    internal Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> ProcessSnapshot { get; set; } = AgentProcessDetector.Snapshot;

    private void RegisterBridge()
    {
        Register("msg.relay", RpcWork.Plumbing, HandleRelay);
        Register("msg.status", RpcWork.Plumbing, HandleStatus);
        Register("msg.forwardResult", RpcWork.Plumbing, HandleForwardResult);
        Register("msg.registerInbox", RpcWork.Plumbing, HandleRegisterInbox);
        // `self` / `pid:N` / `label`, msg.status and render "agent": what `bctl msg deliver` needs.
        Feature("msg.deliver");
        // host/target addresses, relayed through the window.
        Feature("msg.remote");
        Inbox = new AgentInboxPush(this);
    }

    /// <summary>
    /// A window that disconnects fails the forwards it was handed (<c>window-gone</c>); mail a reader was handed and
    /// never acked is unread again.
    /// </summary>
    public void CleanupClient(string clientId)
    {
        _forwards?.ForgetWindow(clientId);
        Mailboxes.Release(clientId);
    }

    internal static bool IsRemoteAddress(string t) => t.Contains('/');

    /// <summary><c>host/target</c> split at the LAST slash: a target never has one, a connection key may.</summary>
    internal static (string Host, string Target) SplitRemote(string t)
    {
        var i = t.LastIndexOf('/');
        return (t[..i], t[(i + 1)..]);
    }

    private static bool TryLabel(JsonRpcRequest request, out string? label)
    {
        label = request.GetStringParam("label") is { Length: > 0 } l ? l : null;
        return label is null || IsCleanToken(label, MaxLabelChars);
    }

    /// <summary>
    /// The live terminal whose process tree holds OS pid <c>N</c>: the pid itself, or the nearest ancestor that
    /// is one of this daemon's terminals (the agent a tool started under a shell in it). Bounded walk.
    /// </summary>
    internal (Peer? Owner, Refusal? Why) ResolvePid(string target)
    {
        if (!int.TryParse(target.AsSpan(PidPrefix.Length), out var pid) || pid <= 0)
            return (null, new("'pid:' needs a positive process id", new { reason = "no-recipient", target }));
        var byPid = new Dictionary<int, ManagedProcess>();
        foreach (var m in _processes.LiveProcesses())
            if (m.Model.Pid is { } p && p > 0) byPid.TryAdd(p, m);
        if (byPid.TryGetValue(pid, out var direct)) return (PeerOf(direct), null);

        IReadOnlyList<AgentProcessDetector.ProcInfo> table;
        try { table = ProcessSnapshot(); }
        catch (Exception ex)
        {
            ServerLog.Log($"msg: pid lookup failed: {ex.GetType().Name}");
            table = [];
        }
        var parent = new Dictionary<int, int>();
        foreach (var info in table) parent.TryAdd(info.Pid, info.ParentPid);
        var at = pid;
        for (var hop = 0; hop < 64 && parent.TryGetValue(at, out var up) && up > 0 && up != at; hop++)
        {
            if (byPid.TryGetValue(up, out var owner)) return (PeerOf(owner), null);
            at = up;
        }
        return (null, new("No terminal of this session server runs that process", new { reason = "no-recipient", target }));
    }

    /// <summary>
    /// A message landed in <paramref name="peer"/>'s mailbox: pushed into its agent's inbox when one is
    /// registered (which pings on failure), else the idle ping (<see cref="MailboxPing"/>) when the sender allows it.
    /// </summary>
    private void Arrived(Peer peer, bool ping)
    {
        if (Inbox.IsRegistered(peer.Id)) _ = Inbox.PushAsync(peer, ping);
        else if (ping) _ = Ping.Trigger(peer, "arrived");
    }

    private static Task RefuseRemoteAsync(ServerClient client, JsonRpcRequest request, string reason, string? host,
        string? detail, CancellationToken ct)
    {
        if (!RemoteReasons.ContainsKey(reason)) reason = "refused";
        return client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, RemoteReasons[reason],
            new { reason, host, detail }, ct);
    }

    // ---- send to another host -----------------------------------------------------------------

    private async Task SendRemoteAsync(ServerClient client, JsonRpcRequest request, ProcessMailboxes.Sender sender,
        string target, string text, string mode, string? thread, string? replyTo, CancellationToken ct)
    {
        var (host, rest) = SplitRemote(target);
        if (host.Length == 0 || rest.Length == 0 || host.Length > MaxHostChars)
        {
            await RefuseAsync(client, request, new("Invalid recipient", new { reason = "no-recipient", target }), ct);
            return;
        }
        if (mode != "mailbox")
        {
            await RefuseRemoteAsync(client, request, "remote-typed", host, null, ct);
            return;
        }
        if (_forwards is null || _feed is not { HasWindow: true })
        {
            await RefuseRemoteAsync(client, request, "no-window", host, null, ct);
            return;
        }
        // A reply to a message relayed from that host keeps its thread; its id is this daemon's, not theirs.
        var answer = await _forwards.SendAsync("msg.forwardRequested", forwardId => new
        {
            forwardId,
            op = "send",
            host,
            @params = new { to = rest, text, thread, label = sender.Label },
            from = SenderWire(sender),
        }, ForwardTimeout, preferWindow: null, ct);
        if (answer is null)
        {
            await RefuseRemoteAsync(client, request, "no-window", host, null, ct);
            return;
        }
        if (!answer.Ok || answer.Result is not { ValueKind: JsonValueKind.Object } result)
        {
            await RefuseRemoteAsync(client, request, answer.Reason ?? "refused", host, Detail(answer.Detail), ct);
            return;
        }
        // Their ids, qualified by the host, so `msg status host/mN` and a reply route back there.
        var node = JsonNode.Parse(result.GetRawText())!.AsObject();
        var resolvedHost = node["host"]?.GetValue<string>() ?? host;
        var remoteId = node["messageId"]?.GetValue<string>() ?? "";
        if (node["results"] is JsonArray results)
            foreach (var r in results.OfType<JsonObject>())
            {
                if (r["address"]?.GetValue<string>() is { } a) r["address"] = resolvedHost + "/" + a;
                r["host"] = resolvedHost;
            }
        Mailboxes.Remember(resolvedHost + "/" + remoteId, node["thread"]?.GetValue<string>() ?? remoteId, sender);
        ServerLog.Log($"msg.send: {resolvedHost}/{remoteId} relayed from={sender.Address} to={resolvedHost}/{rest}");
        await client.ReplyAsync(request, new
        {
            messageId = resolvedHost + "/" + remoteId,
            thread = node["thread"]?.GetValue<string>(),
            from = SenderWire(sender),
            host = resolvedHost,
            results = node["results"],
        }, ct);
    }

    /// <summary>
    /// A note from BeagleTerm itself into a terminal on ANOTHER host's daemon (<paramref name="host"/> as the window
    /// names it): relayed through a window as any cross-host mail is, signed <paramref name="senderName"/>. True when
    /// that daemon took it into the terminal's mailbox. Daemons never reach each other directly.
    /// </summary>
    internal async Task<bool> SendFromDaemonToHostAsync(string host, string processId, string senderName, string text, CancellationToken ct)
    {
        if (_forwards is null || _feed is not { HasWindow: true }) return false;
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(processId) || processId.Length > 128) return false;
        var sender = new ProcessMailboxes.Sender("beagleterm", null, null, senderName, DaemonClientId, Verified: true);
        var body = text.Length > ProcessMailboxes.MaxTextChars ? text[..ProcessMailboxes.MaxTextChars] : text;
        var answer = await _forwards.SendAsync("msg.forwardRequested", forwardId => new
        {
            forwardId,
            op = "send",
            host,
            @params = new { to = processId, text = body },
            from = SenderWire(sender),
        }, ForwardTimeout, preferWindow: null, ct).ConfigureAwait(false);
        var ok = answer is { Ok: true, Result: { ValueKind: JsonValueKind.Object } r }
            && r.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
            && results.EnumerateArray().Any(x => x.TryGetProperty("delivered", out var d) && d.ValueKind == JsonValueKind.True);
        ServerLog.Log($"msg.daemonNote: -> {host}/{processId} relayed delivered={ok}{(answer is { Ok: false } ? " reason=" + answer.Reason : "")}");
        return ok;
    }

    private static string? Detail(string? d) =>
        d is null ? null : new string(d.Where(c => !char.IsControl(c)).Take(MaxDetailChars).ToArray());

    /// <summary><c>msg.forwardResult {forwardId, ok, result?, reason?, detail?}</c>: a window answers a forward.</summary>
    private async Task HandleForwardResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var forwardId = request.GetStringParam("forwardId");
        var result = request.GetParam("result");
        var reason = request.GetStringParam("reason");
        if (string.IsNullOrEmpty(forwardId) || forwardId.Length > MaxAddressChars
            || (result is { } re && re.GetRawText().Length > MaxForwardResultBytes)
            || (reason is not null && reason.Length > 64))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid forward result", ct);
            return;
        }
        var settled = _forwards?.Complete(client.Id, forwardId, new WindowRequests.Answer(
            request.GetParam("ok") is { ValueKind: JsonValueKind.True }, result?.Clone(), reason,
            Detail: Detail(request.GetStringParam("detail")))) ?? false;
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }

    // ---- msg.relay: a message another host sent, through the window ----------------------------

    /// <summary>
    /// <c>msg.relay {to, text, thread?, label?, from: {address, processId?, paneId?, name?, host, verified}}</c>
    /// — only from a window, which proved <c>from.host</c> by the bridge the request arrived on and carries what
    /// that host's daemon proved of the sender. One recipient, never a broadcast. Answers like <c>msg.send</c>.
    /// </summary>
    private async Task HandleRelay(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // The window says so on the request itself, as on desktop.subscribe (refused to a token-bearing caller).
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow)
        {
            await RefuseAsync(client, request, new("Only a BeagleTerm window may relay a message from another host",
                new { reason = "not-window" }), ct);
            return;
        }
        Mailboxes.Prune(CurrentAddress);
        var text = request.GetStringParam("text");
        var to = request.GetStringParam("to");
        if (text is null || text.Length > ProcessMailboxes.MaxTextChars)
        {
            await RefuseAsync(client, request, new("Message is missing or too large", new { reason = "too-large", maxChars = ProcessMailboxes.MaxTextChars }), ct);
            return;
        }
        if (to is null || to is "*" or "all" || to.StartsWith('@') || IsRemoteAddress(to) || to == SelfAddress)
        {
            await RefuseAsync(client, request, new("A relayed message names exactly one recipient on this host",
                new { reason = "remote-address", target = to }), ct);
            return;
        }
        if (request.GetParam("from") is not { ValueKind: JsonValueKind.Object } from
            || Str(from, "address") is not { Length: > 0 } address || !IsCleanToken(address, MaxAddressChars)
            || Str(from, "host") is not { Length: > 0 } host || !IsCleanToken(host, MaxHostChars))
        {
            await RefuseAsync(client, request, new("A relayed message needs its sender's address and host", new { reason = "bad-sender" }), ct);
            return;
        }
        if (!TryLabel(request, out var label))
        {
            await RefuseAsync(client, request, new("'label' must be a short printable name", new { reason = "bad-label" }), ct);
            return;
        }
        string? Clean(string name) => Str(from, name) is { } v && IsCleanToken(v, MaxAddressChars) ? v : null;
        var sender = new ProcessMailboxes.Sender(host + "/" + address, Clean("processId"), Clean("paneId"), Clean("name"),
            client.Id, Host: host, Label: label, Verified: from.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.True);

        var (peers, error) = ResolveRecipients([to], sender: null);
        if (error is not null)
        {
            await RefuseAsync(client, request, error, ct);
            return;
        }
        var peer = peers[0];
        var id = Mailboxes.NextId();
        var thread = request.GetStringParam("thread") is { Length: > 0 } t && IsCleanToken(t, MaxThreadChars) ? t : id;
        Mailboxes.Remember(id, thread, sender);
        var message = new ProcessMailboxes.Message(id, thread, null, sender, peer.Address, peer.Id, text, "mailbox", DateTime.UtcNow);
        var delivery = DeliverMailbox(peer, message).WithStatus();
        if (delivery.Delivered)
        {
            Notify(peer, message, client);
            Bus?.Emit(Events.EventTypes.MessageReceived, new Events.EventSubject(ProcessId: peer.Id, PaneId: peer.PaneId),
                new { messageId = id, thread, from = sender.Address, mode = "mailbox" });
            Arrived(peer, ping: true);
        }
        ServerLog.Log($"msg.relay: {id} from={sender.Address} to={peer.Address} delivered={delivery.Delivered}{ReasonSuffix(delivery)}");
        await client.ReplyAsync(request, new { messageId = id, thread, from = SenderWire(sender), results = new[] { delivery } }, ct);
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---- msg.status ---------------------------------------------------------------------------

    /// <summary>
    /// <c>msg.status {ids}</c> → <c>{messages: [{messageId, state, recipients: [{to, processId, state, at, via}]}]}</c>.
    /// <c>state</c> is <c>queued</c> while any recipient has it unread, <c>dropped</c> when one exited with it
    /// unread, <c>read</c> when every recipient took it, <c>unknown</c> past the receipt window (or never sent
    /// here). A <c>host/mN</c> id is asked of that host through the window. Only the sender (or a window) may ask.
    /// </summary>
    private async Task HandleStatus(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetParam("ids") is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() is 0 or > MaxAckIds)
        {
            await RefuseAsync(client, request, new("Pass 'ids' (1 to 256 message ids)", new { reason = "bad-ids", max = MaxAckIds }), ct);
            return;
        }
        var ids = arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
            .Where(i => IsCleanToken(i, MaxAddressChars + MaxHostChars)).Distinct().ToList();
        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        var rows = new List<object>(ids.Count);
        foreach (var group in ids.GroupBy(i => IsRemoteAddress(i) ? SplitRemote(i).Host : ""))
        {
            if (group.Key.Length == 0)
            {
                rows.AddRange(group.Select(id => LocalStatus(id, client, caller)));
                continue;
            }
            rows.AddRange(await RemoteStatusAsync(client, caller, group.Key, group.ToList(), ct));
        }
        await client.ReplyAsync(request, new { messages = rows }, ct);
    }

    private object LocalStatus(string id, ServerClient client, Caller caller)
    {
        var sent = Mailboxes.Recall(id);
        var receipts = Mailboxes.Receipts(id);
        if (sent is null || receipts is null) return new { messageId = id, state = "unknown" };
        // The sender's own question: its token's process, or (for an unproven sender) anyone on its host.
        var from = sent.Value.From;
        if (!client.IsLocalWindow && from.ProcessId is { } owner && from.Host is null && caller.ProcessId != owner)
            return new { messageId = id, state = "not-yours" };
        var state = receipts.Any(r => r.State == ProcessMailboxes.Queued) ? ProcessMailboxes.Queued
            : receipts.Any(r => r.State == ProcessMailboxes.Dropped) ? ProcessMailboxes.Dropped
            : ProcessMailboxes.Read;
        return new
        {
            messageId = id,
            state,
            recipients = receipts.Select(r => new { to = r.To, processId = r.ToProcessId, state = r.State, at = r.At.ToString("O"), via = r.Via }),
        };
    }

    private async Task<IEnumerable<object>> RemoteStatusAsync(ServerClient client, Caller caller, string host, List<string> ids,
        CancellationToken ct)
    {
        // Only what this daemon sent there: its own record of the send says who may ask.
        var mine = ids.Where(id => Mailboxes.Recall(id) is { } s && (client.IsLocalWindow || s.From.ProcessId is null || s.From.ProcessId == caller.ProcessId))
            .ToList();
        var rows = ids.Except(mine).Select(id => (object)new { messageId = id, state = Mailboxes.Recall(id) is null ? "unknown" : "not-yours" }).ToList();
        if (mine.Count == 0) return rows;
        WindowRequests.Answer? answer = null;
        if (_forwards is not null && _feed is { HasWindow: true })
            answer = await _forwards.SendAsync("msg.forwardRequested", forwardId => new
            {
                forwardId, op = "status", host, @params = new { ids = mine.Select(i => SplitRemote(i).Target).ToArray() },
            }, ForwardTimeout, preferWindow: null, ct);
        var why = answer is null ? "no-window" : answer.Ok ? null : answer.Reason ?? "refused";
        if (why is null && answer!.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("messages", out var ms)
            && ms.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in ms.EnumerateArray())
            {
                var node = JsonNode.Parse(m.GetRawText())!.AsObject();
                if (node["messageId"]?.GetValue<string>() is { } mid) node["messageId"] = host + "/" + mid;
                rows.Add(node);
            }
            return rows;
        }
        rows.AddRange(mine.Select(id => (object)new { messageId = id, state = "unknown", reason = why ?? "refused", host }));
        return rows;
    }

    // ---- msg.directory {allHosts} ---------------------------------------------------------------

    /// <summary>
    /// Every host's processes, through the window: <c>{hosts: [{host, label, self, processes | reason}]}</c>.
    /// This host's own rows come from here (with <c>you</c>); with no window only this host is listed and
    /// <c>note</c> says why.
    /// </summary>
    private async Task DirectoryAllHostsAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var local = LocalDirectory(client, request);
        var localNode = JsonSerializer.SerializeToNode(local, JsonRpcProtocol.SerializerOptions)!.AsObject();
        WindowRequests.Answer? answer = null;
        if (_forwards is not null && _feed is { HasWindow: true })
            answer = await _forwards.SendAsync("msg.forwardRequested", forwardId => new { forwardId, op = "directory" },
                ForwardTimeout, preferWindow: null, ct);
        if (answer is not { Ok: true, Result: { ValueKind: JsonValueKind.Object } result }
            || JsonNode.Parse(result.GetRawText()) is not JsonObject body || body["hosts"] is not JsonArray hosts)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                hosts = new[] { new { host = (string?)null, label = "this host", self = true, processes = localNode["processes"] } },
                note = answer is null ? "no-window" : answer.Reason ?? "refused",
            }, ct);
            return;
        }
        foreach (var h in hosts.OfType<JsonObject>())
            if (h["self"]?.GetValue<bool>() == true) h["processes"] = localNode["processes"]?.DeepClone();
        await client.WriteResponseAsync(request.Id, body, ct);
    }

    // ---- msg.registerInbox (experimental) -------------------------------------------------------

    /// <summary>
    /// <c>msg.registerInbox {socket}</c> — the beagleterm plugin's SessionStart hook names the agent's own
    /// inbox socket (Claude Code exports it to hooks as <c>CLAUDE_CODE_MESSAGING_SOCKET</c>). Only for the
    /// caller's own terminal (its token), only when the daemon runs with <c>BEAGLE_CC_SOCKET=on</c>, and only a
    /// socket whose listening process is in that terminal's process tree (<see cref="AgentInboxPush"/>).
    /// </summary>
    private async Task HandleRegisterInbox(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } pid || Resolve(pid) is not { } peer || peer.Id != pid)
        {
            await RefuseAsync(client, request, new(CallerIdentity.NoIdentity.Message, new { reason = CallerIdentity.NoIdentity.Reason }), ct);
            return;
        }
        // Only the Claude plugin's SessionStart hook registers an inbox; one run by a Claude the terminal's agent started
        // must not take the terminal's mail into that Claude (ClaudeHookScope).
        if (peer.Process is { } owner && !ClaudeHookScope.SpeaksFor(owner, "an inbox"))
        {
            await client.ReplyAsync(request, new { registered = false, outcome = "nested-agent", enabled = Inbox.Enabled }, ct);
            return;
        }
        var outcome = await Inbox.RegisterAsync(peer, request.GetStringParam("socket"), ct);
        await client.ReplyAsync(request, new { registered = outcome == "registered", outcome, enabled = Inbox.Enabled }, ct);
    }
}
