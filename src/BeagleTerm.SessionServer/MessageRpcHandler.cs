using System.Text;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>msg.*</c> — the daemon's processes listing and messaging one another (docs/features/process-messaging.md).
///
/// <para>
/// <c>msg.directory</c> is the address book: every live process with its pane, activity, desktop and
/// whether it can take a message right now. <c>msg.send</c> delivers one of two ways, and the
/// difference is the point: <b>mailbox</b> queues it in the daemon (<see cref="ProcessMailboxes"/>)
/// for a reader that asks (<c>msg.recv</c>), and <b>typed</b> writes one sanitised line into the
/// target's terminal for an agent that only reads its own screen — refused unless that terminal is
/// idle or waiting on input, so a message never lands in the middle of a running command, and held
/// while the user has an unfinished line there (<see cref="UserDraft"/>), so it never lands in theirs.
/// <c>msg.signal</c>/<c>msg.waitFor</c>/<c>msg.lock</c>/<c>msg.unlock</c> are tmux's <c>wait-for</c>
/// (<see cref="WaitChannels"/>).
/// </para>
/// <para>
/// Processes are read through <see cref="ProcessRpcHandler"/>'s existing surface, the way
/// <see cref="OperationRpcHandler"/> does; nothing here owns a process. The sender and the mailbox a
/// read names are the terminal the caller's token proves (<see cref="CallerIdentity"/>): <c>from</c> and
/// <c>as</c> are only checked against it. The record also carries the connection it really came from.
/// </para>
/// </summary>
internal sealed partial class MessageRpcHandler : RpcHandlerBase
{
    internal const int MaxTypedChars = 4096;
    internal const int MaxRecipientsNamed = 64;
    internal const int MaxAddressChars = 128;
    internal const int MaxThreadChars = 128;
    internal const int MaxAckIds = 256;
    internal const int DefaultRecvMax = 50;
    internal const int MaxRecvMax = 100;
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    private readonly ProcessRpcHandler _processes;
    private readonly Func<IReadOnlyDictionary<string, (string Id, string Name)>>? _desktops;

    /// <summary>The daemon's event bus, once wired (<see cref="SessionServer"/>); null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    internal ProcessMailboxes Mailboxes { get; }
    internal WaitChannels Channels { get; } = new();

    /// <summary>The idle ping: types "you have mail" into an idle agent's terminal (<see cref="MailboxPing"/>).</summary>
    internal MailboxPing Ping { get; }

    public MessageRpcHandler(ProcessRpcHandler processes,
        Func<IReadOnlyDictionary<string, (string Id, string Name)>>? desktops = null, ProcessMailboxes? mailboxes = null)
    {
        _processes = processes;
        Mailboxes = mailboxes ?? new ProcessMailboxes();
        _desktops = desktops;
        _processes.ExitReported = DeliverExitReport;
        _processes.AttentionNoted = DeliverAttentionNote;
        _processes.CameBack = DeliverKept;
        Ping = new MailboxPing(Mailboxes, processes);
        // Arrived or read: the count every window shows is pushed at the next (nudged) activity tick.
        _processes.UnreadMailOf = process => Mailboxes.Waiting(AddressesOf(PeerOf(process)), 0).Unread;
        Mailboxes.Changed = () => _processes.ActivityNudge?.Invoke();
        Mailboxes.EndedUnread = OnEndedUnread;
        _processes.MailboxActivity = (process, verdict) => Ping.Observe(PeerOf(process), verdict);
        Register("msg.directory", RpcWork.Plumbing, HandleDirectory);
        Register("msg.send", RpcWork.Plumbing, HandleSend);
        // A typed message held until the target is ready (TerminalInputWriter.InputPolicy.ReadyWait).
        Feature("msg.send.whenReady");
        Register("msg.recv", RpcWork.Plumbing, HandleRecv);
        // A reader that says it will ack what it is handed (msg.recv {willAck}).
        Feature("msg.recv.willAck");
        Register("msg.ack", RpcWork.Plumbing, HandleAck);
        Register("msg.waiting", RpcWork.Plumbing, HandleWaiting);
        Register("msg.signal", RpcWork.Plumbing, HandleSignal);
        Register("msg.waitFor", RpcWork.Plumbing, HandleWaitFor);
        Register("msg.lock", RpcWork.Plumbing, HandleLock);
        Register("msg.unlock", RpcWork.Plumbing, HandleUnlock);
        RegisterBridge();
    }

    // ---- peers --------------------------------------------------------------------------------

    /// <summary>A live process as an addressee. Its address is its pane id, else its process id.</summary>
    internal sealed class Peer(ManagedProcess process, PaneRegistry.Pane? pane, Func<ManagedProcess, string> nameOf)
    {
        public ManagedProcess Process { get; } = process;
        public PaneRegistry.Pane? Pane { get; } = pane;

        /// <summary>
        /// What the process is called on every surface (<see cref="TerminalNaming"/>): its sender name in a mailbox.
        /// Worked out when it is asked for: the activity tick needs every terminal's address and none of their names.
        /// </summary>
        public string Name => _name ??= nameOf(Process);
        private string? _name;

        public string Id => Process.Model.Id;
        public string? PaneId => Pane is { } p ? PaneRegistry.PaneId(p.Number) : null;
        public string Address => PaneId ?? Id;
    }

    private Peer PeerOf(ManagedProcess m) =>
        new(m, _processes.Panes.TryGet(m.Model.Id, out var pane) ? pane : null, p => _processes.TerminalNameOf(p).Name);

    private List<Peer> Peers() => _processes.LiveProcesses().Select(PeerOf).ToList();

    /// <summary>The live process a pane id or process id names, or null.</summary>
    internal Peer? Resolve(string? who)
    {
        if (string.IsNullOrEmpty(who)) return null;
        var pid = who[0] == '%' ? _processes.Panes.ResolveProcess(who) : who;
        return pid is not null && _processes.TryGetLiveProcess(pid, out var m) ? PeerOf(m) : null;
    }

    /// <summary>
    /// The address the live process <paramref name="address"/> names goes by now, or null when it names
    /// none (exited). A detached or suspended process is live. See <see cref="ProcessMailboxes.Prune(Func{string, string?})"/>.
    /// </summary>
    internal string? CurrentAddress(string address) =>
        Resolve(address)?.Address ?? (AgentChatCallers.IsLive(address) ? address : null);

    internal sealed record Refusal(string Message, object Data);

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, Refusal refusal, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message, refusal.Data, ct);

    private static bool IsCleanToken(string s, int max) => s.Length <= max && !s.Any(char.IsControl);

    /// <summary>
    /// The processes a list of targets names: pane, process id, window broadcast (<c>@N</c>), all
    /// (<c>*</c>), or a unique name. A broadcast leaves the sender out; naming the sender does not.
    /// </summary>
    /// <param name="takingOver">Read before this call: it gets the terminals meant that this daemon has yet to take over.</param>
    private (List<Peer> Peers, Refusal? Error) ResolveRecipients(IReadOnlyList<string> targets, Peer? sender, TakingOver? takingOver = null)
    {
        Refusal NotHere(Refusal refusal) => takingOver is { Settled: false } && refusal.Data is { } data && ReasonIn(data) == "no-recipient"
            ? StillStarting(targets) : refusal;
        var found = new Dictionary<string, Peer>(StringComparer.Ordinal);
        List<Peer>? all = null;
        List<Peer> All() => all ??= Peers();
        bool NotSender(Peer p) => sender is null || p.Id != sender.Id;

        foreach (var t in targets)
        {
            if (t.Length == 0 || !IsCleanToken(t, MaxAddressChars))
                return ([], new("Invalid recipient", new { reason = "no-recipient", target = t.Length > MaxAddressChars ? t[..MaxAddressChars] : t }));
            if (IsRemoteAddress(t))
                return ([], new("A message to another host names exactly one recipient", new { reason = "remote-address", target = t }));
            if (t == SelfAddress)
            {
                if (sender is null)
                    return ([], new("'self' is the terminal you run in, and this caller has no terminal token", new { reason = "no-identity", target = t }));
                found.TryAdd(sender.Id, sender);
                continue;
            }
            if (t.StartsWith(PidPrefix, StringComparison.Ordinal))
            {
                var (owner, why) = ResolvePid(t);
                if (owner is null) return ([], NotHere(why!));
                found.TryAdd(owner.Id, owner);
                continue;
            }

            if (t is "*" or "all")
            {
                foreach (var p in All().Where(NotSender)) found.TryAdd(p.Id, p);
                takingOver?.MeantAll(sender?.Id);
                continue;
            }
            if (t[0] == '@')
            {
                if (_processes.Panes.ResolveWindow(t) is not { } window)
                    return ([], NotHere(new("No such window", new { reason = "no-recipient", target = t })));
                foreach (var (pid, _) in _processes.Panes.InWindow(window))
                {
                    if (Resolve(pid) is not { } p) takingOver?.Meant(pid);
                    else if (NotSender(p)) found.TryAdd(p.Id, p);
                }
                continue;
            }
            if (Resolve(t) is { } direct)
            {
                found.TryAdd(direct.Id, direct);
                continue;
            }
            if (takingOver?.Meant(t[0] == '%' ? _processes.Panes.ResolveProcess(t) : t) == true) continue;
            // By the name every surface shows, the pane title it may differ from, or the spawn name it had before.
            var named = All().Where(p => string.Equals(p.Name, t, StringComparison.OrdinalIgnoreCase)
                                         || string.Equals(p.Pane?.Title, t, StringComparison.OrdinalIgnoreCase)
                                         || string.Equals(p.Process.Model.Name, t, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0)
                return ([], NotHere(NoSuchRecipient(t)));
            if (named.Count > 1)
                return ([], new("Recipient name is ambiguous", new
                {
                    reason = "ambiguous", target = t, candidates = named.Select(p => p.Address).ToArray(),
                }));
            found.TryAdd(named[0].Id, named[0]);
        }
        takingOver?.Found(found.Keys);
        return (found.Values.ToList(), null);
    }

    /// <summary>
    /// The terminals a crashed server left that still run and this one does not hold yet (<see cref="SessionServer.LeftRunning"/>).
    /// </summary>
    internal Func<IReadOnlyList<string>> StillRunning { get; set; } = () => [];

    /// <summary>
    /// What this daemon has yet to take over, and which of it a send meant. Made before the processes are looked through: one
    /// taken over meanwhile is then found there.
    /// </summary>
    private sealed class TakingOver(bool settled, IReadOnlyList<string> stillRunning)
    {
        private readonly HashSet<string> _meant = new(StringComparer.Ordinal);
        /// <summary>Nothing is left to take over, so one that is not here is nowhere.</summary>
        public bool Settled => settled;
        public IReadOnlyCollection<string> Recipients => _meant;
        public bool Meant(string? process) => process is not null && stillRunning.Contains(process) && (_meant.Add(process) || true);
        /// <summary>Everyone still to be taken over but the sender, who is not mailed its own broadcast (as <c>NotSender</c> keeps it from those here).</summary>
        public void MeantAll(string? sender) => _meant.UnionWith(stillRunning.Where(p => p != sender));
        public void Found(IEnumerable<string> here) => _meant.ExceptWith(here);
    }

    private static string? ReasonIn(object data) => Str(JsonSerializer.SerializeToElement(data), "reason");

    private static Refusal NoSuchRecipient(string target) => new("No such recipient", new { reason = "no-recipient", target });

    /// <summary>What the user types for a terminal that may still be taken over waits here. The daemon shares it with the posts.</summary>
    internal TakeOverHold Hold { get; set; } = new();

    /// <summary>Nothing was sent: who is meant cannot be known, or cannot be typed to, until this daemon has its terminals. bctl asks again by itself.</summary>
    private static Refusal StillStarting(IReadOnlyList<string> targets) => new(
        "This host's session server is still taking over its terminals, and has no such recipient yet. Try again in a moment",
        new { reason = "starting", target = targets[0] });

    private static List<string> Targets(JsonRpcRequest request)
    {
        var el = request.GetParam("to");
        if (el is { ValueKind: JsonValueKind.String } s) return s.GetString() is { Length: > 0 } one ? [one] : [];
        if (el is { ValueKind: JsonValueKind.Array } arr)
            return arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!).Take(MaxRecipientsNamed + 1).ToList();
        return [];
    }

    /// <summary><c>force</c>: one holder id or several. Naming the holder is what overrides OwnershipGuard.</summary>
    private static HashSet<string> ForcedHolders(JsonRpcRequest request)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (OwnershipGuard.ParseForce(request) is { } one) set.Add(one);
        if (request.GetParam("force") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var e in arr.EnumerateArray().Take(MaxRecipientsNamed))
                if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } h) set.Add(h);
        return set;
    }

    // ---- wire shapes --------------------------------------------------------------------------

    private static object SenderWire(ProcessMailboxes.Sender s) => new
    {
        address = s.Address, processId = s.ProcessId, paneId = s.PaneId, name = s.Name, clientId = s.ClientId,
        host = s.Host, label = s.Label, verified = s.Verified,
    };

    internal static object MessageWire(ProcessMailboxes.Message m) => new
    {
        messageId = m.Id,
        thread = m.Thread,
        replyTo = m.ReplyTo,
        mode = m.Mode,
        from = SenderWire(m.From),
        to = m.To,
        toProcessId = m.ToProcessId,
        text = m.Text,
        sentAt = m.SentAt.ToString("O"),
    };

    /// <param name="Queued">When-ready: held in the daemon, to be typed when the target is ready (reason <c>queued</c>).</param>
    /// <param name="TimeoutMs">When-ready and queued: how long it will be held at most.</param>
    /// <param name="EnterPresses">Typed: how many Enters it took.</param>
    /// <param name="Submitted">
    /// Typed: the input box let go of it (true), still held it after every Enter (false, reason
    /// <c>not-submitted</c> — the text IS in the terminal, so it is delivered and must not be resent), or there
    /// was no box to read (null).
    /// </param>
    /// <param name="WaitedMs">When-ready: how long it was held before the outcome.</param>
    /// <param name="Typed">Typed mode: the text reached the terminal. Never true on a refusal.</param>
    /// <param name="AsksUser">Queued: the user's window holds the target, and the user will be asked to allow it once it is ready.</param>
    /// <param name="Duplicate">Mailbox: this recipient already had this message id (a retry); nothing was added.</param>
    /// <param name="Note">What happened and what the sender can do, in words, for a refusal, a hold, or mail to an agent that is not in a turn.</param>
    internal sealed record Delivery(string Address, string ProcessId, bool Delivered, string Mode,
        string? Reason = null, string? State = null, string? HolderClientId = null,
        long? WaitedForDraftMs = null, bool? DraftExpired = null,
        bool? Queued = null, long? TimeoutMs = null, int? EnterPresses = null, bool? Submitted = null, long? WaitedMs = null,
        bool? Typed = null, bool? AsksUser = null, string? Note = null, string? Status = null, string? Host = null,
        bool? Duplicate = null, bool? Redacted = null)
    {
        /// <summary>
        /// A dialog or question stands where the agent's input box would be, and the line was not typed into it: what it says, or "" when
        /// there is only no box to see. With <see cref="Queued"/>, the message lies in the mailbox until the box is back.
        /// </summary>
        public string? InTheWay { get; init; }

        /// <summary>There, or held by the daemon that brings it there: nothing for the sender to do again.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Taken => Delivered || Queued == true;

        /// <summary>
        /// The one-word outcome a tool reads (<c>msg deliver</c>): <c>queued</c> — in the recipient's mailbox,
        /// or held to be typed when ready; <c>delivered</c> — typed into its terminal; <c>failed</c> — refused.
        /// A queued mailbox message becomes <c>read</c> in <c>msg.status</c> once the recipient takes it.
        /// </summary>
        public Delivery WithStatus() => this with
        {
            Status = Delivered ? (Mode == "mailbox" ? ProcessMailboxes.Queued : "delivered") : Queued == true ? ProcessMailboxes.Queued : "failed",
        };
    }

    // ---- msg.directory ------------------------------------------------------------------------

    private async Task HandleDirectory(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (request.GetParam("allHosts") is { ValueKind: JsonValueKind.True })
        {
            await DirectoryAllHostsAsync(client, request, ct);
            return;
        }
        await client.WriteResponseAsync(request.Id, LocalDirectory(client, request), ct);
    }

    /// <summary>This daemon's own <c>msg.directory</c> reply.</summary>
    private object LocalDirectory(ServerClient client, JsonRpcRequest request)
    {
        Mailboxes.Prune(CurrentAddress);
        var desktops = _desktops?.Invoke() ?? new Dictionary<string, (string Id, string Name)>();
        var now = DateTime.UtcNow;
        // `you` marks the caller's own row, from its token: the one identity rule (CallerIdentity), so a
        // client never works out which row is its own from its environment.
        var self = CallerIdentity.Of(client, request).ProcessId;
        var rows = Peers()
            .OrderBy(p => p.Pane?.Number ?? int.MaxValue).ThenBy(p => p.Process.Model.StartedAt)
            .Select(p =>
            {
                var m = p.Process.Model;
                var verdict = p.Process.CurrentActivity(now);
                var state = verdict?.State ?? ActivityClassifier.Unknown;
                var surface = p.Process.CurrentSurface();
                object? desktop = desktops.TryGetValue(m.Id, out var d) ? new { id = d.Id, name = d.Name } : null;
                return new
                {
                    processId = m.Id,
                    you = self is not null && self == m.Id,
                    address = p.Address,
                    paneId = p.PaneId,
                    windowId = p.Pane is { } pane ? PaneRegistry.WindowId(pane.Window) : null,
                    kind = p.Process.HasScreen ? "pty" : "pipes",
                    command = m.Command,
                    // What every surface calls it (TerminalNaming); the spawn name it had before is spawnName.
                    name = p.Name,
                    spawnName = m.Name,
                    title = p.Pane?.Title is { Length: > 0 } t ? t : surface.Title,
                    cwd = p.Pane?.Cwd,
                    pid = m.Pid,
                    sessionManagerId = m.SessionManagerId,
                    state,
                    evidence = verdict?.Evidence,
                    // Is it stuck, and on what (ActivityWhy), as the activity tick last decided it: the line a hover shows.
                    why = p.Process.LastWhy?.Text(now),
                    promptCache = _processes.PromptCacheOf?.Invoke(m.Id)?.Wire(),
                    lastOutputAt = p.Process.LastOutputAt?.ToString("O"),
                    attached = !string.IsNullOrEmpty(p.Process.AttachedClientId),
                    desktop,
                    accepts = new
                    {
                        mailbox = true,
                        typed = p.Process.HasScreen && state is ActivityClassifier.Idle or ActivityClassifier.NeedsInput,
                    },
                    unread = Mailboxes.Count(p.Address),
                    userVars = surface.UserVars,
                    agent = p.Process.DetectedAgent,
                };
            })
            .ToList();
        return new { processes = rows, daemonInstanceId = SessionServer.InstanceId };
    }

    // ---- msg.send -----------------------------------------------------------------------------

    private async Task HandleSend(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        Mailboxes.Prune(CurrentAddress);

        var text = request.GetStringParam("text");
        if (text is null)
        {
            await RefuseAsync(client, request, new("Missing required 'text' parameter", new { reason = "bad-text" }), ct);
            return;
        }
        if (text.Length > ProcessMailboxes.MaxTextChars)
        {
            await RefuseAsync(client, request, new("Message is too large",
                new { reason = "too-large", maxChars = ProcessMailboxes.MaxTextChars }), ct);
            return;
        }
        var mode = request.GetStringParam("mode") ?? "mailbox";
        if (mode is not ("mailbox" or "typed"))
        {
            await RefuseAsync(client, request, new("'mode' must be mailbox or typed", new { reason = "bad-mode" }), ct);
            return;
        }
        var typedText = mode == "typed" ? SanitizeTyped(text) : null;
        if (typedText is { Length: > MaxTypedChars })
        {
            await RefuseAsync(client, request, new("Typed message is too large",
                new { reason = "too-large", maxChars = MaxTypedChars }), ct);
            return;
        }

        // The sender is the terminal the caller's token proves; `from` is only checked against it.
        // No token and no `from`: a client outside every terminal, recorded as that client.
        Peer? senderPeer = null;
        var caller = CallerIdentity.Of(client, request);
        var from = request.GetStringParam("from") is { Length: > 0 } f ? f : null;
        // An /acp chat acting through BeagleTerm's MCP server (AgentChatCallers): it sends as itself, verified by its
        // token like a terminal, and a `from` may only name it.
        var chat = AgentChatCallers.Of(caller.ProcessId);
        if (chat is not null && from is not null && from != chat.Id)
        {
            await RefuseAsync(client, request, new(CallerIdentity.NotYou.Message, new { reason = CallerIdentity.NotYou.Reason }), ct);
            return;
        }
        if (chat is null && (from is not null || caller.ProcessId is not null))
        {
            if (from is not null && !IsCleanToken(from, MaxAddressChars)) from = "\u0000";
            var (self, refused) = CallerIdentity.Self(caller, from, Resolve, p => p.Id);
            if (self is null)
            {
                // A token for a process that has since gone, with no claim: send as a plain client.
                if (from is not null)
                {
                    await RefuseAsync(client, request, new(refused!.Message, new { reason = refused.Reason }), ct);
                    return;
                }
            }
            senderPeer = self;
        }
        if (!TryLabel(request, out var label))
        {
            await RefuseAsync(client, request, new("'label' must be a short printable name",
                new { reason = "bad-label", maxChars = MaxLabelChars }), ct);
            return;
        }
        // A paired device (a remote window, or a window relaying a phone with device:true): the user typing from
        // their phone. Only a typed message, into an agent unless fullTerminal, never a secret prompt, a held
        // terminal only with its holder named, and its words go in as the user's own (no [from …] header).
        var device = senderPeer is null && client.IsWindow
            && (!client.IsLocalWindow || request.GetParam("device") is { ValueKind: JsonValueKind.True });
        var fullTerminal = request.GetParam("fullTerminal") is { ValueKind: JsonValueKind.True };
        if (device && mode != "typed")
        {
            await RefuseAsync(client, request, new("A paired device sends typed messages only", new { reason = "bad-mode" }), ct);
            return;
        }
        var sender = senderPeer is { } sp
            ? new ProcessMailboxes.Sender(sp.Address, sp.Id, sp.PaneId, sp.Name, client.Id, Label: label, Verified: true)
            : chat is not null
                ? new ProcessMailboxes.Sender(chat.Id, chat.Id, null, chat.Name, client.Id, Label: label, Verified: true)
                : new ProcessMailboxes.Sender("client:" + client.Id, null, null, null, client.Id, Label: label, AsUser: device);

        // A retry of this sender's own earlier message keeps its id and thread — from the same connection, or (after
        // this daemon was restarted or replaced) from the process that provably sent it.
        string? id = null, thread = null;
        if (Mailboxes.Recall(request.GetStringParam("retryOf")) is { } prior
            && ((prior.From.ClientId == client.Id && prior.From.Address == sender.Address)
                || (prior.From is { Verified: true, Host: null, ProcessId: { } sentBy } && sender.Verified && sentBy == sender.ProcessId)))
        {
            id = request.GetStringParam("retryOf");
            thread = prior.Thread;
        }

        var replyTo = request.GetStringParam("replyTo") is { Length: > 0 } r && IsCleanToken(r, MaxThreadChars) ? r : null;
        var recalled = Mailboxes.Recall(replyTo);
        var explicitThread = request.GetStringParam("thread") is { Length: > 0 } th && IsCleanToken(th, MaxThreadChars) ? th : null;
        thread ??= explicitThread ?? recalled?.Thread ?? replyTo;

        var targets = Targets(request);
        ProcessMailboxes.Sender? replyTarget = null;
        if (targets.Count == 0 && recalled is { } original)
        {
            replyTarget = original.From;
            targets = [original.From.Address];
        }
        else if (targets.Count == 1 && IsRemoteAddress(targets[0]) && OnThisHost(targets[0]) is { } here) targets = [here];
        // Another host's process (`host/target`, or a reply to a message from one): kept here until a window carries it.
        if (targets.Count == 1 && IsRemoteAddress(targets[0]))
        {
            await SendRemoteAsync(client, request, sender, targets[0], replyTarget, text, mode, explicitThread ?? recalled?.Thread, replyTo, ct);
            return;
        }
        if (targets.Count == 0)
        {
            await RefuseAsync(client, request, new("Missing 'to' (or a 'replyTo' whose sender is still known)",
                new { reason = "no-recipient" }), ct);
            return;
        }
        if (targets.Count > MaxRecipientsNamed)
        {
            await RefuseAsync(client, request, new("Too many recipients",
                new { reason = "too-many-recipients", max = MaxRecipientsNamed }), ct);
            return;
        }
        // An /acp chat (AgentChatCallers) has a mailbox and no terminal: a reply to what it sent, or a message
        // naming it, is queued for its message_read. Nothing is typed into a chat.
        if (targets.Count == 1 && AgentChatCallers.Of(targets[0]) is { } toChat)
        {
            if (mode == "typed")
            {
                await RefuseAsync(client, request, new("An agent chat takes mailbox messages only", new { reason = "bad-mode" }), ct);
                return;
            }
            id ??= Mailboxes.NextId();
            thread ??= id;
            Mailboxes.Remember(id, thread, sender);
            var toChatMessage = new ProcessMailboxes.Message(id, thread, replyTo, sender, toChat.Id, toChat.Id, text, mode, DateTime.UtcNow, false);
            var chatDelivery = DeliverMailbox(toChat.Id, toChat.Id, toChatMessage).WithStatus();
            ServerLog.Log($"msg.send: {id} {mode} from={sender.Address} to={toChat.Id} delivered={chatDelivery.Delivered}{ReasonSuffix(chatDelivery)}");
            await client.ReplyAsync(request, new { messageId = id, thread, from = SenderWire(sender), results = new[] { chatDelivery } }, ct);
            return;
        }
        (TakingOver TakingOver, List<Peer> Peers, Refusal? Error) Look(bool held)
        {
            var toTake = new TakingOver(Settled(), StillRunning());
            var (found, refused) = ResolveRecipients(targets, senderPeer, toTake);
            // Typing needs the program on the line.
            if (refused is null && mode == "typed" && found.Count == 0 && toTake.Recipients.Count > 0) refused = StillStarting(targets);
            // Held for the terminal with that id, never for another one that has it as a name.
            if (held && refused is null && found.Any(p => p.Id != targets[0])) refused = NoSuchRecipient(targets[0]);
            return (toTake, found, refused);
        }
        // What the user types on a phone is held until its terminal is here. bctl and the MCP tools ask again by themselves.
        var (takingOver, peers, error) = device && targets.Count == 1
            ? await Hold.TryAsync(client, (targets[0], text), held => Task.FromResult(Look(held)), l => l.Error is { } e && ReasonIn(e.Data) == "starting", ct)
            : Look(false);
        if (error is not null)
        {
            await RefuseAsync(client, request, error, ct);
            return;
        }

        id ??= Mailboxes.NextId();
        thread ??= id;
        Mailboxes.Remember(id, thread, sender);

        var interrupt = request.GetParam("interrupt") is { ValueKind: JsonValueKind.True };
        var submit = request.GetParam("submit") is not { ValueKind: JsonValueKind.False };
        TimeSpan? whenReady = null;
        if (request.GetParam("whenReady") is { ValueKind: JsonValueKind.True })
        {
            if (mode != "typed" || interrupt)
            {
                await RefuseAsync(client, request, new("'whenReady' is for a typed message, and cannot be combined with 'interrupt'",
                    new { reason = "bad-mode" }), ct);
                return;
            }
            var timeoutEl = request.GetParam("timeoutMs");
            if (timeoutEl is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) }
                && !(timeoutEl is { ValueKind: JsonValueKind.Number } t && t.TryGetInt64(out var ms) && ms > 0))
            {
                await RefuseAsync(client, request, new("'timeoutMs' must be a positive number of milliseconds",
                    new { reason = "bad-timeout", maxMs = (long)InputPolicy.MaxReadyWait.TotalMilliseconds }), ct);
                return;
            }
            whenReady = timeoutEl is { ValueKind: JsonValueKind.Number } n && n.GetInt64() is var asked
                ? TimeSpan.FromMilliseconds(Math.Min(asked, (long)InputPolicy.MaxReadyWait.TotalMilliseconds))
                : InputPolicy.DefaultReadyWait;
        }
        var forced = ForcedHolders(request);
        // The sender's say on the idle ping (MailboxPing): noPing leaves the message for a reader that asks.
        var ping = request.GetParam("noPing") is not { ValueKind: JsonValueKind.True };
        var now = DateTime.UtcNow;
        var results = new List<Delivery>(peers.Count);
        foreach (var peer in peers)
        {
            var message = new ProcessMailboxes.Message(id, thread, replyTo, sender, peer.Address, peer.Id, text, mode, now, ping);
            var delivery = mode != "typed" ? DeliverMailbox(peer, message)
                : whenReady is { } timeout
                    ? await HoldToTypeAsync(peer, message, TypedLine(message, typedText!), CallerOf(client, request, senderPeer, forced, peer), senderPeer, submit, timeout,
                        device ? t => InputPolicy.DeviceMessageWhenReady(t, fullTerminal) : InputPolicy.TypedMessageWhenReady)
                    : await DeliverTypedAsync(peer, message, typedText!, client, request, senderPeer, interrupt, submit, forced, ct,
                        device ? InputPolicy.DeviceMessage(interrupt, fullTerminal) : null);
            // Said before the ping goes, of the agent as the message found it.
            if (delivery is { Delivered: true, Mode: "mailbox", Duplicate: null } && !Inbox.IsRegistered(peer.Id)
                && Ping.OutlookFor(peer.Process, ping) is { } outlook)
                delivery = delivery with { State = outlook.State, Note = outlook.Note };
            delivery = delivery.WithStatus();
            results.Add(delivery);
            if (delivery is { Delivered: true, Duplicate: null })
            {
                Notify(peer, message, client);
                // Who wrote to whom, never what: the text is the mailbox's, and events are logged.
                Bus?.Emit(Events.EventTypes.MessageReceived, new Events.EventSubject(ProcessId: peer.Id, PaneId: peer.PaneId),
                    new { messageId = id, thread, from = sender.Address, mode });
                if (mode == "mailbox") Arrived(peer, ping);
            }
        }
        foreach (var process in takingOver.Recipients)
            results.Add((mode == "typed"
                ? new Delivery(process, process, false, mode, "starting", Note: "not typed: this host's session server is still taking over that terminal. Try again in a moment")
                : await DeliverStillRunningAsync(new ProcessMailboxes.Message(id, thread, replyTo, sender, process, process, text, mode, now, ping))).WithStatus());
        ServerLog.Log($"msg.send: {id} {mode} from={sender.Address} to={string.Join(',', targets)} " +
                      $"delivered={results.Count(d => d.Delivered)}/{results.Count}{string.Concat(results.Select(ReasonSuffix).Distinct())}");
        await client.ReplyAsync(request, new { messageId = id, thread, from = SenderWire(sender), results }, ct);
    }

    private Delivery DeliverMailbox(Peer peer, ProcessMailboxes.Message message) => DeliverMailbox(peer.Address, peer.Id, message);

    /// <summary>
    /// Saves a message for a terminal this daemon has yet to take over. Whichever way that went while it was saved, whoever looks
    /// last sees the message: the take-over, which gives it, the end, which drops it and tells its sender, or this.
    /// </summary>
    private async Task<Delivery> DeliverStillRunningAsync(ProcessMailboxes.Message message)
    {
        var process = message.ToProcessId!;
        var delivery = DeliveryOf(process, process, Mailboxes.EnqueueKept(message, stillRunning: true) ?? ProcessMailboxes.EnqueueResult.NotSaved);
        // Before the process is looked for. Settled says no terminal at all is left; a pass that found THIS one ended says so
        // for it alone (NeverTakenOver), while another may still be left and keep Settled false. Or it was taken over, and has ended since.
        var ended = Settled() || _neverTakenOver.ContainsKey(process) || EndedHere(process);
        if (Resolve(process) is { } here)
        {
            Mailboxes.Prune(CurrentAddress);
            Arrived(here, message.Ping);
        }
        else if (ended) await OnNeverTakenOverAsync([process]);
        return delivery.Delivered ? delivery with { Note = "saved: this host's session server is still taking over that terminal, which gets the message then" } : delivery;
    }

    /// <summary>
    /// Terminals a pass found ended before this daemon took them over. Marked BEFORE their held mail is read, so a send that saves
    /// for one after the read sees the mark and settles its own message (<see cref="DeliverStillRunningAsync"/>).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _neverTakenOver = new(StringComparer.Ordinal);

    /// <summary>The processes this daemon had and saw end, the newest of them. That one is not here, nor left to take over, proves nothing: another
    /// daemon may hold it now.</summary>
    private readonly Queue<string> _endedHere = new();
    private const int MaxEndedHere = 4096;
    /// <summary>How long a sender that is not here, and was not seen to end, is waited for before its unread message goes.</summary>
    internal static readonly TimeSpan SenderMayCome = TimeSpan.FromDays(1);
    private bool EndedHere(string process) { lock (_endedHere) return _endedHere.Contains(process); }

    private void NoteEndedHere(string process)
    {
        lock (_endedHere)
        {
            if (_endedHere.Contains(process)) return;
            _endedHere.Enqueue(process);
            if (_endedHere.Count > MaxEndedHere) _endedHere.Dequeue();
        }
    }

    /// <summary>
    /// Terminals this daemon meant to take over and that ended first. What was sent to them is dropped, as an exited process's mail
    /// is, and its senders are told: they were answered that it was saved. Told first, under an id of its own, so once. A message
    /// whose sender could not be told yet (its mailbox full, the disk full, an upgrade starting) stays held, and the next sweep
    /// (<see cref="SweepNeverTakenOverAsync"/>) tells and drops it: never dropped untold while someone could be told.
    /// </summary>
    internal async Task OnNeverTakenOverAsync(IReadOnlyList<string> processes)
    {
        foreach (var process in processes) _neverTakenOver[process] = 0;
        await TellSendersAndDropAsync(processes).ConfigureAwait(false);
    }

    /// <summary>Tells who wrote to these ended processes what was not read, and drops it. One that fails is left to the next sweep.</summary>
    private async Task TellSendersAndDropAsync(IReadOnlyList<string> processes)
    {
        foreach (var process in processes)
        {
            var messages = Mailboxes.HeldFor(process);
            if (messages.Count == 0) continue;
            var settled = new List<ProcessMailboxes.Message>();
            string? untold = null;
            foreach (var m in messages)
            {
                if (m.From is not { ProcessId: { } sender } || m.From is { Host: not null, HostId: null })
                {
                    settled.Add(m); // no process to tell, or on a host too old to say which it is: a name may be another's by now
                    continue;
                }
                if (m.From.Host is not null)
                {
                    if (TellSenderElsewhere(process, m, sender) is { } why) untold ??= why;
                    else settled.Add(m);
                    continue;
                }
                var told = await TellNeverTakenOverAsync(sender, process, m).ConfigureAwait(false);
                // Told, or nobody left to tell. A sender this daemon never saw end may be another one's now, and come here yet.
                if (told.Delivered || (told.Reason == "exited" && (EndedHere(sender) || DateTime.UtcNow - m.SentAt > SenderMayCome))) settled.Add(m);
                else untold ??= told.Reason;
            }
            if (settled.Count > 0) Mailboxes.DropHeld(process, settled);
            ServerLog.Log($"Mailboxes: dropped {settled.Count} unread message(s) for {process}, which ended" +
                          (untold is null ? "" : $"; kept {messages.Count - settled.Count} whose sender could not be told yet ({untold})"));
        }
    }

    /// <summary>
    /// After this daemon has settled who runs here, and then on each delivery tick: held mail for a process nobody runs here, that
    /// is not left to take over and that no agent will resume, belongs to a terminal that ended untaken: one a previous daemon held
    /// mail for, one whose pass ran before the message was saved, or one whose sender could not be told the first time.
    /// </summary>
    internal Task SweepNeverTakenOverAsync()
    {
        if (!Settled()) return Task.CompletedTask;
        var left = StillRunning();
        return TellSendersAndDropAsync([.. Mailboxes.HeldProcesses().Where(p => !left.Contains(p) && Resolve(p) is null)]);
    }

    private string UnreadNote(ProcessMailboxes.Message m, string process)
    {
        var how = EndedHere(process) ? "ended first" : "ended before its host's session server could take it over";
        return $"{m.Id}: your message to {process} was not read: that terminal {how}.\nIt began: {Shorten(m.Text, 200)}";
    }

    /// <summary>The note to <paramref name="sender"/>: a terminal, or a live agent chat, which reads mail but is no terminal.</summary>
    private async Task<Delivery> TellNeverTakenOverAsync(string sender, string process, ProcessMailboxes.Message m)
    {
        var id = $"n{m.Id}.{process}";
        var text = UnreadNote(m, process);
        if (Resolve(sender) is null && AgentChatCallers.IsLive(sender))
        {
            var from = new ProcessMailboxes.Sender("beagleterm", null, null, "BeagleTerm", DaemonClientId, Verified: true);
            Mailboxes.Remember(id, id, from);
            return DeliveryOf(sender, sender, Mailboxes.Enqueue(new(id, id, m.Id, from, sender, sender, text, "mailbox", DateTime.UtcNow) { MakesRoom = true }));
        }
        return await SendFromDaemonAsync(sender, "BeagleTerm", text, typed: false, CancellationToken.None, id, StillRunning().Contains(sender), makesRoom: true).ConfigureAwait(false);
    }

    private Delivery DeliverMailbox(string address, string processId, ProcessMailboxes.Message message) =>
        DeliveryOf(address, processId, Mailboxes.Enqueue(message));

    private static Delivery DeliveryOf(string address, string processId, ProcessMailboxes.EnqueueResult result) =>
        result switch
        {
            ProcessMailboxes.EnqueueResult.Ok => new(address, processId, true, "mailbox"),
            ProcessMailboxes.EnqueueResult.Duplicate => new(address, processId, true, "mailbox", Duplicate: true),
            ProcessMailboxes.EnqueueResult.MailboxFull => new(address, processId, false, "mailbox", "mailbox-full",
                Note: $"not delivered: their mailbox is full ({ProcessMailboxes.MaxMessagesPerMailbox} unread messages). Send it again once they have read some"),
            ProcessMailboxes.EnqueueResult.NotSaved => new(address, processId, false, "mailbox", "not-saved",
                Note: "not delivered: this host's session server could not save the message (its disk is full or cannot be written; server.log says which). Send it again once that is fixed"),
            ProcessMailboxes.EnqueueResult.Upgrading => new(address, processId, false, "mailbox", "upgrading",
                Note: "not delivered: this host's session server is handing over to a newer one. Send it again in a few seconds"),
            ProcessMailboxes.EnqueueResult.BeingGiven => new(address, processId, false, "mailbox", "being-given"),
            _ => new(address, processId, false, "mailbox", "store-full",
                Note: "not delivered: this host holds as many unread messages as it can. Send it again once some have been read"),
        };

    private static string ReasonSuffix(Delivery d) => d.Delivered || d.Reason is null ? "" : " reason=" + d.Reason;

    private async Task<Delivery> DeliverTypedAsync(Peer peer, ProcessMailboxes.Message message, string sanitized,
        ServerClient client, JsonRpcRequest request, Peer? senderPeer, bool interrupt, bool submit,
        HashSet<string> forced, CancellationToken ct, InputPolicy? policy = null)
    {
        // Every guard is the input writer's (InputPolicy.TypedMessage): a screen; idle or needs-input
        // unless interrupting; process.input's holder rule — a terminal of the sender's own team (same
        // tmux session, report-to link, proved by its token) takes it whoever holds it, otherwise nobody
        // holds it, the caller does, or the caller named the holder, except the user's window, which no
        // id overrides and which takes the user's Allow (force "user"); then the user's unfinished line
        // first — until they submit or clear it, or the draft window has passed since their last key
        // (then it goes in anyway, as herdr does: a draft walked away from must not hold messages
        // forever). Interrupting does not skip the draft: interrupt is about a busy program. The RPC
        // heartbeat keeps the sender's silence deadline alive meanwhile (RequestProgress).
        var caller = CallerOf(client, request, senderPeer, forced, peer);
        policy ??= InputPolicy.TypedMessage(interrupt);
        var line = TypedLine(message, sanitized);
        var outcome = await _processes.Input.WriteAsync(peer.Process, InputPayload.Line(line, submit), policy, caller, ct);
        // A dialog is no reason to lose the message: it lies in the mailbox, and is typed when the input box is back.
        return outcome.Reason == InputOutcome.NoInputBox
            ? await HoldToTypeAsync(peer, message, line, caller, senderPeer, submit, InputPolicy.DefaultReadyWait, left => InputPolicy.OnceTheBoxIsBack(policy, left))
            : DeliveryOf(peer, "typed", outcome);
    }

    private static InputCaller CallerOf(ServerClient client, JsonRpcRequest request, Peer? senderPeer, HashSet<string> forced, Peer to) =>
        new(client, request, senderPeer?.Id, forced, new OwnershipGuard.Subject(to.Id, to.Name));

    /// <summary>A write's outcome as a delivery result; a failed write is reported as the target having exited.</summary>
    private static Delivery DeliveryOf(Peer peer, string mode, InputOutcome o)
    {
        long? waitedMs = o.Draft.Held ? (long)o.Draft.Waited.TotalMilliseconds : null;
        var delivery = DeliveryOf(peer, mode, o, waitedMs);
        // The when-ready mode's own facts: how long it was held, and what its Enter did.
        if (o.Queued) delivery = delivery with { WaitedMs = (long)o.WaitedForReady.TotalMilliseconds };
        if (o.EnterPresses > 0) delivery = delivery with { EnterPresses = o.EnterPresses, Submitted = o.Submitted };
        else if (o.Submitted == false) delivery = delivery with { Submitted = false }; // a question came up before its first Enter
        if (mode == "typed") delivery = delivery with { Typed = o.Written };
        if (delivery.Reason is { } reason) delivery = delivery with { Note = RefusalNote(peer.Address, reason, delivery) };
        return delivery;
    }

    private static Delivery DeliveryOf(Peer peer, string mode, InputOutcome o, long? waitedMs)
    {
        // Written is delivered, whatever its Enter did: the text is in the terminal, and a sender told
        // otherwise resends it (not-submitted keeps its reason, so the sender knows to ask for an Enter).
        if (o.Written)
            return new(peer.Address, peer.Id, true, mode, o.Reason == InputOutcome.NotSubmitted ? o.Reason : null,
                State: o.State, WaitedForDraftMs: waitedMs, DraftExpired: o.Draft.Expired ? true : null);
        return o.Reason switch
        {
            InputOutcome.NoTerminal => new(peer.Address, peer.Id, false, mode, "no-terminal"),
            InputOutcome.ReadOnly => new(peer.Address, peer.Id, false, mode, InputOutcome.ReadOnly),
            InputOutcome.Busy => new(peer.Address, peer.Id, false, mode, "busy", o.State, WaitedForDraftMs: waitedMs),
            InputOutcome.NoInputBox => new(peer.Address, peer.Id, false, mode, o.Reason, o.State, WaitedForDraftMs: waitedMs) { InTheWay = Shown(o.Detail) },
            // Read from the mailbox before it could be typed (HoldToTypeAsync).
            InputOutcome.NothingToWrite => new(peer.Address, peer.Id, true, "mailbox", State: o.State),
            InputOutcome.Held => new(peer.Address, peer.Id, false, mode, "held", o.State, o.HolderClientId),
            InputOutcome.UserHeld or "user-declined" or "user-no-answer" or "user-no-window" or "user-not-asked" => new(peer.Address, peer.Id, false, mode, o.Reason, o.State),
            InputOutcome.NotAnAgent or InputOutcome.SecretPrompt => new(peer.Address, peer.Id, false, mode, o.Reason, o.State),
            InputOutcome.TimedOut or InputOutcome.DraftPresent =>
                new(peer.Address, peer.Id, false, mode, o.Reason, o.State, WaitedForDraftMs: waitedMs),
            _ => new(peer.Address, peer.Id, false, mode, "exited", WaitedForDraftMs: waitedMs),
        };
    }

    // ---- typed when ready ---------------------------------------------------------------------

    /// <summary>When-ready messages held for one target at once; the next is refused (<c>queue-full</c>).</summary>
    internal const int MaxWhenReadyPerTarget = 16;
    /// <summary>When-ready messages held across the daemon at once.</summary>
    internal const int MaxWhenReadyTotal = 256;

    /// <summary>A when-ready typed message's last word: on the event stream, and to a sender terminal that was told "queued".</summary>
    [Events.DaemonEventType]
    internal const string TypedEventType = "message.typed";

    private readonly object _whenReadyLock = new();
    // Per target: the last when-ready delivery started (each waits for the one before: two messages that
    // became ready at the same moment must not be typed into one another), and how many are held.
    private readonly Dictionary<string, (string MessageId, Task Run)> _whenReadyTail = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _whenReadyHeld = new(StringComparer.Ordinal);
    private int _whenReadyTotal;

    /// <summary>Test seam: the last when-ready delivery started for a process, or a finished task.</summary>
    internal Task WhenReadySettled(string processId)
    {
        lock (_whenReadyLock) return _whenReadyTail.TryGetValue(processId, out var t) ? t.Run : Task.CompletedTask;
    }

    /// <summary>
    /// A typed message held by the daemon until the target is ready (<see cref="InputPolicy.TypedMessageWhenReady"/>), or until the
    /// dialog it found in its way is gone (<see cref="InputPolicy.OnceTheBoxIsBack"/>). While a dialog is in its way it lies in the
    /// target's mailbox, where it can be read like any other message and survives this daemon. One that was read there is not
    /// typed as well; one that could not be typed in time stays there.
    /// Answers with the outcome when it is decided at once (typed now, or refused), and with <c>queued</c> the
    /// moment it has to wait. The wait belongs to the daemon, not to this request: it is not cancelled when
    /// the sender disconnects, and its outcome is told later — a <see cref="TypedEventType"/> event every time,
    /// and a note in the sender terminal's mailbox when it was not typed.
    /// </summary>
    private async Task<Delivery> HoldToTypeAsync(Peer peer, ProcessMailboxes.Message message, string line, InputCaller? caller,
        Peer? senderPeer, bool submit, TimeSpan timeout, Func<TimeSpan, InputPolicy> policyFor)
    {
        // The reply: the outcome, or "queued" — whichever is decided first, once (RunWhenReadyAsync).
        var reply = new TaskCompletionSource<Delivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        Delivery Queued(WhenReadyQueued q)
        {
            if (q.InTheWay is not null) Mailboxes.EnqueueToBeTyped(message with { Mode = "mailbox" }); // once: its id is known after that
            return new(peer.Address, peer.Id, false, "typed", "queued", q.State,
                Queued: true, TimeoutMs: (long)timeout.TotalMilliseconds, Typed: false, AsksUser: q.AsksUser ? true : null,
                Note: QueuedNote(peer.Address, timeout, q.AsksUser, Shown(q.InTheWay), InMailbox(message, peer))) { InTheWay = Shown(q.InTheWay) };
        }
        Task previous;
        // Its own run begins once the sender is answered: what puts it in the mailbox here must not come after it was typed.
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_whenReadyLock)
        {
            var held = _whenReadyHeld.GetValueOrDefault(peer.Id);
            if (held >= MaxWhenReadyPerTarget || _whenReadyTotal >= MaxWhenReadyTotal)
                return new(peer.Address, peer.Id, false, "typed", "queue-full") { Note = RefusalNote(peer.Address, "queue-full", new(peer.Address, peer.Id, false, "typed")) };
            _whenReadyHeld[peer.Id] = held + 1;
            _whenReadyTotal++;
            previous = _whenReadyTail.TryGetValue(peer.Id, out var tail) ? tail.Run : Task.CompletedTask;
            var first = previous.IsCompleted ? previous : Task.WhenAll(previous, answered.Task);
            if (ReferenceEquals(first, previous)) answered.SetResult();
            var run = Task.Run(() => RunWhenReadyAsync(first, peer, message, line, caller, senderPeer, submit, timeout,
                q => reply.TrySetResult(Queued(q)), reply, policyFor));
            if (!run.IsCompleted) _whenReadyTail[peer.Id] = (message.Id, run);
        }
        // Behind another message for the same terminal: queued already.
        if (!answered.Task.IsCompleted)
        {
            try
            {
                var inTheWay = TerminalInputWriter.Precheck(peer.Process, policyFor(timeout)) is { Reason: InputOutcome.NoInputBox } blocked ? blocked.Detail ?? "" : null;
                reply.TrySetResult(Queued(new WhenReadyQueued(peer.Process.CurrentActivity(DateTime.UtcNow)?.State,
                    caller is not null && caller.Forced.Contains(OwnershipGuard.ForceUser) && OwnershipGuard.IsUserHeld(peer.Process.GuardedBy, caller.Client), inTheWay)));
            }
            finally { answered.SetResult(); }
        }
        return await reply.Task.ConfigureAwait(false);
    }

    /// <summary>Whether a message that was to be typed lies, or lay, in its mailbox: a dialog was in its way.</summary>
    private bool InMailbox(ProcessMailboxes.Message message, Peer peer) => Mailboxes.StateOf(message.Id, peer.Id) is not null;

    private async Task RunWhenReadyAsync(Task previous, Peer peer, ProcessMailboxes.Message message, string line,
        InputCaller? caller, Peer? senderPeer, bool submit, TimeSpan timeout, Action<WhenReadyQueued> queued,
        TaskCompletionSource<Delivery> reply, Func<TimeSpan, InputPolicy> policyFor)
    {
        var input = _processes.Input;
        var start = input.Time.GetTimestamp();
        InputOutcome outcome;
        try
        {
            try { await previous.ConfigureAwait(false); }
            catch { /* the previous message's outcome is its own */ }
            var left = timeout - input.Time.GetElapsedTime(start);
            outcome = left <= TimeSpan.Zero
                ? InputOutcome.Refused(InputOutcome.TimedOut)
                : await input.WriteAsync(peer.Process,
                    () => !InMailbox(message, peer) || Mailboxes.TakeToType(message.Id, peer.Id) 
                        // Not mail any more from the moment it is in the terminal: a successor of this daemon would give it again.
                        ? InputPayload.Line(line, submit) with { OnTyped = () => Mailboxes.Typed(message.Id, peer.Id) } : null,
                    submit, policyFor(left), caller, CancellationToken.None, queued).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"msg.whenReady: {message.Id} -> {peer.Address} failed: {ex.GetType().Name}");
            outcome = InputOutcome.Refused(InputOutcome.Failed);
        }

        try { Report(); }
        finally
        {
            // Never leave the sender's request without an answer.
            reply.TrySetResult(new(peer.Address, peer.Id, false, "typed", "failed"));
            lock (_whenReadyLock)
            {
                if (_whenReadyHeld.TryGetValue(peer.Id, out var held))
                {
                    if (held <= 1) _whenReadyHeld.Remove(peer.Id);
                    else _whenReadyHeld[peer.Id] = held - 1;
                }
                _whenReadyTotal--;
                if (_whenReadyTail.TryGetValue(peer.Id, out var tail) && tail.MessageId == message.Id) _whenReadyTail.Remove(peer.Id);
            }
        }

        void Report()
        {
            var waited = input.Time.GetElapsedTime(start);
            var kept = InMailbox(message, peer);
            if (kept && outcome.Written) Mailboxes.Typed(message.Id, peer.Id);
            else if (kept)
            {
                Mailboxes.LeaveToReader(message.Id, peer.Id);
                if (Mailboxes.Holds(message.Id)) Arrived(peer, message.Ping);
            }
            var delivery = DeliveryOf(peer, "typed", outcome) with { WaitedMs = (long)waited.TotalMilliseconds };
            // Exactly one of: the sender's reply carries this outcome, or it already said "queued" and the
            // outcome is told here.
            var wasQueued = !reply.TrySetResult(delivery);
            // Typed is typed: once the text is in the terminal the outcome says so, and says what the Enter did.
            var said = outcome.Written ? "typed" : outcome.Reason == InputOutcome.NothingToWrite ? Mailboxes.Holds(message.Id) ? "upgrading" : "read" : delivery.Reason ?? "failed";
            var submitted = !outcome.Written ? null : outcome.Submitted switch
            {
                true => "submitted",
                false => "not-submitted",
                null => "unconfirmed",
            };
            Bus?.Emit(TypedEventType, new Events.EventSubject(ProcessId: peer.Id, PaneId: peer.PaneId), new
            {
                messageId = message.Id,
                from = message.From.Address,
                outcome = said,
                submit = submitted,
                state = delivery.State,
                queued = wasQueued,
                waitedMs = (long)waited.TotalMilliseconds,
                enterPresses = outcome.EnterPresses > 0 ? outcome.EnterPresses : (int?)null,
                submitted = outcome.Submitted,
            });
            ServerLog.Log($"msg.whenReady: {message.Id} -> {peer.Address} {said}" + (submitted is { } sb ? $" ({sb})" : "") + (wasQueued ? $" after {(long)waited.TotalMilliseconds}ms queued" : ""));
            if (!wasQueued) return;
            if (outcome.Written)
            {
                Notify(peer, message, caller?.Client);
                Bus?.Emit(Events.EventTypes.MessageReceived, new Events.EventSubject(ProcessId: peer.Id, PaneId: peer.PaneId),
                    new { messageId = message.Id, thread = message.Thread, from = message.From.Address, mode = "typed" });
            }
            // The sender is told unless it went in and was submitted (or could not be confirmed either way).
            // A terminal that ended with the message in its mailbox has that told already, as of all its unread mail.
            if ((!delivery.Delivered || outcome.Submitted == false) && !(kept && said == InputOutcome.Exited)
                && senderPeer is not null && Resolve(senderPeer.Id) is { } sender && sender.Id == senderPeer.Id)
                MailFromDaemon(sender, "beagleterm", WhenReadyNote(message.Id, peer.Address, said, delivery, timeout, kept));
        }
    }

    /// <summary>
    /// The note a sender terminal gets when its queued typed message was not typed — or was typed and its Enter
    /// did not take, which is said as exactly that: the text is in the target's input box, and resending it
    /// would put it there twice.
    /// </summary>
    internal static string WhenReadyNote(string messageId, string to, string outcome, Delivery d, TimeSpan timeout, bool inMailbox = false)
    {
        if (d.Typed == true || outcome == "typed")
            return d.Submitted == false && d.EnterPresses is null
                ? $"[beagleterm] your typed message {messageId} to {to} was typed, but not submitted: a question came up before its " +
                  "Enter, which would have answered it. Do not resend it; its Enter is pressed once the question is answered."
                : d.Submitted == false
                ? $"[beagleterm] your typed message {messageId} to {to} was typed, but not submitted: it was still in its " +
                  $"input box after {d.EnterPresses} Enter presses. Do not resend it; ask the user (or send one Enter) to submit it."
                : $"[beagleterm] your typed message {messageId} to {to} was typed";
        return $"[beagleterm] your typed message {messageId} to {to} was not typed: {outcome}: {Why(outcome, to, d, timeout)}" +
               (inMailbox ? ". It is in their mailbox; do not resend it" : "");
    }

    /// <summary>A typed refusal's reason, in words, with what the sender can do about it.</summary>
    private static string Why(string reason, string to, Delivery d, TimeSpan? timeout) => reason switch
    {
        InputOutcome.TimedOut => $"it was not at its prompt within {Describe(timeout ?? TimeSpan.Zero)} (last {d.State ?? "unknown"}); nothing was typed",
        "exited" => "it exited first",
        InputOutcome.NoInputBox => $"{Blocked(d.InTheWay)}{(timeout is { } wait ? $" for the whole {Describe(wait)}" : "")}, and nothing is typed into that",
        "queue-full" => $"{MaxWhenReadyPerTarget} messages already wait to be typed there, or {MaxWhenReadyTotal} on this host; send it to the mailbox",
        InputOutcome.DraftPresent => timeout is { } t
            ? $"the user had an unsent line in it for the whole {Describe(t)}"
            : "the user has an unsent line in it",
        "held" => $"another client holds it ({d.HolderClientId}); --force {d.HolderClientId} to type anyway",
        "user-held" => $"the user's window holds {to}; resend with force \"user\" to ask the user to allow it (they are asked " +
                       "in the window, and have 10 minutes to answer), or send it to the mailbox",
        "user-declined" => "the user declined",
        "user-no-answer" => "the user did not answer the Allow question in time",
        "user-not-asked" => "the user could not be asked: too many questions are open; try later, or send it to the mailbox",
        "user-no-window" => "no BeagleTerm window is open to ask the user in; send it to the mailbox",
        "no-terminal" => "it has no terminal to type into; send it to the mailbox",
        InputOutcome.NotAnAgent => "it is not running an agent (a paired device types into a shell only with the Full terminal scope)",
        InputOutcome.SecretPrompt => "it is asking for a password or secret, which is answered at the computer",
        "busy" => $"it is busy ({d.State}); add when_ready to have it typed when it is next at its prompt, or send it to the mailbox",
        _ => reason,
    };

    /// <summary>What is on the screen in place of the input box, in words.</summary>
    private static string Blocked(string? inTheWay) => inTheWay is { Length: > 0 } ? $"it shows \"{inTheWay}\"" : "it shows no input box";

    /// <summary>A question from the screen, for a sentence: one line, not too long.</summary>
    private static string? Shown(string? inTheWay) =>
        inTheWay is null ? null : SanitizeTyped(inTheWay) is { Length: > 120 } longer ? longer[..120] + "…" : SanitizeTyped(inTheWay);

    private static string Describe(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{t.TotalHours:0.#}h" : t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0.#}m" : $"{t.TotalSeconds:0.#}s";

    /// <summary>The <see cref="Delivery.Note"/> of a typed result with a reason.</summary>
    private static string? RefusalNote(string to, string reason, Delivery d) => reason switch
    {
        InputOutcome.NotSubmitted when d.EnterPresses is null => $"typed into {to}, but a question came up before its Enter, which would have answered it: " +
                                     "do not resend it; its Enter is pressed once the question is answered",
        InputOutcome.NotSubmitted => $"typed into {to}, but still in its input box after {d.EnterPresses} Enter presses: " +
                                     "do not resend it; ask the user (or send one Enter) to submit it",
        "queued" => null,
        _ => $"not typed: {Why(reason, to, d, null)}",
    };

    /// <summary>The <see cref="Delivery.Note"/> of a held when-ready message.</summary>
    /// <param name="inTheWay">What stands where its input box would be, or ""; null: it only is not at its prompt.</param>
    /// <param name="inMailbox">The message lies in the mailbox meanwhile.</param>
    internal static string QueuedNote(string to, TimeSpan timeout, bool asksUser, string? inTheWay = null, bool inMailbox = false) =>
        (inTheWay is null
            ? $"queued: waiting for {to} to be at its prompt (up to {Describe(timeout)})"
            : $"queued: {to} {Blocked(inTheWay)[3..]}, and nothing is typed into that. " +
              $"{(inMailbox ? "The message is in its mailbox and" : "It")} is typed when the input box is back (up to {Describe(timeout)})") +
        (asksUser
            ? "; the user's window holds it, so the user will be asked to allow it then (not now)"
            : "") +
        "; the outcome comes as a message.typed event, and in your mailbox unless it is typed and submitted";

    /// <summary>The line typed into a terminal: <c>[from %3 lead | m12 re m9] text</c>.</summary>
    internal static string TypedLine(ProcessMailboxes.Message m, string sanitized)
    {
        if (m.From.AsUser) return sanitized;
        var who = m.From.PaneId ?? m.From.ProcessId ?? CliTool.Name;
        var name = m.From.Name is { Length: > 0 } n && n != who ? " " + SanitizeTyped(n) : "";
        var re = m.ReplyTo is { Length: > 0 } r ? " re " + r : "";
        return $"[from {who}{name} | {m.Id}{re}] {sanitized}";
    }

    /// <summary>
    /// One line with no control characters: CR/LF/TAB become spaces and every other C0, DEL and C1
    /// character goes, so a message cannot press Enter early, send Ctrl-C, or inject an escape
    /// sequence into another program's terminal.
    /// </summary>
    internal static string SanitizeTyped(string text)
    {
        var b = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\r' or '\n' or '\t') b.Append(' ');
            else if (!char.IsControl(c)) b.Append(c);
        }
        return b.ToString().Trim();
    }

    /// <summary>Tells the window holding the recipient (never the sender's own connection).</summary>
    /// <summary>The client id a daemon-made message (an exit report) is recorded as coming from.</summary>
    internal const string DaemonClientId = "daemon";

    /// <summary>
    /// Mails a linked process's exit to its parent: <c>[op &lt;id&gt; exited &lt;code&gt;] &lt;command&gt;</c>, then
    /// the end of its screen. From the process itself, so a reply names it. A parent that has gone is
    /// logged and dropped: there is nobody left to tell.
    /// </summary>
    internal void DeliverExitReport(ProcessRpcHandler.ExitReport report) =>
        MailParentFromChild("exitReport", report.ProcessId, report.PaneId, report.Name, report.ReportTo, ExitReportText(report));

    /// <summary>A linked child entered needs-input: its parent hears it in its mailbox, from the child.</summary>
    internal void DeliverAttentionNote(ProcessRpcHandler.AttentionNote note)
    {
        var text = note.Text.Length > ProcessMailboxes.MaxTextChars ? note.Text[..ProcessMailboxes.MaxTextChars] : note.Text;
        MailParentFromChild("attention", note.ProcessId, note.PaneId, note.Name, note.ParentId, text);
    }

    /// <summary>
    /// The daemon's mail on a child's behalf (exit report, attention note): from the child's address,
    /// to the parent's mailbox. A parent that is gone gets nothing; the child's own exit is unaffected. One a server stop cut
    /// off that may still come back has it kept (<see cref="DeliverKept"/>).
    /// </summary>
    private void MailParentFromChild(string what, string childId, string? childPane, string childName, string parentRef, string text)
    {
        var asked = parentRef;
        if (_processes.SuccessorOf(asked) is { } successor) parentRef = successor;
        if (Resolve(parentRef) is not { } parent || parent.Id == childId)
        {
            var kept = parentRef != childId && Keep(parentRef, new KeptReport(what, childId, childPane, childName, text));
            // It may have come back between the two looks: what was kept for it then went out before this was, and nothing else sends it.
            var back = _processes.SuccessorOf(asked) ?? asked;
            if (back != childId && Resolve(back) is { } now && now.Id != childId)
            {
                if (kept) DeliverKept(parentRef, back);
                else MailParentFromChild(what, childId, childPane, childName, back, text);
                return;
            }
            if (kept) return;
            ServerLog.Log($"msg.{what}: {childId} -> {parentRef}: no such live parent");
            return;
        }
        var sender = new ProcessMailboxes.Sender(childPane ?? childId, childId, childPane, childName, DaemonClientId, Verified: true);
        var id = Mailboxes.NextId();
        Mailboxes.Remember(id, id, sender);
        var message = new ProcessMailboxes.Message(id, id, null, sender, parent.Address, parent.Id, text, "mailbox", DateTime.UtcNow);
        var delivery = DeliverMailbox(parent, message);
        if (delivery.Delivered)
        {
            Notify(parent, message, sender: null);
            Arrived(parent, ping: true);
        }
        ServerLog.Log($"msg.{what}: {id} {childId} -> {parent.Address} delivered={delivery.Delivered}{ReasonSuffix(delivery)}");
    }

    private sealed record KeptReport(string What, string ChildId, string? ChildPane, string ChildName, string Text);
    internal const int MaxKeptPerParent = 32;
    internal const int MaxKeptParents = 128;

    /// <summary>Reports for parents a server stop cut off, by the parent's id then. In memory: another stop before the parent is back loses them.</summary>
    private readonly Dictionary<string, List<KeptReport>> _keptReports = new(StringComparer.Ordinal);

    private bool Keep(string parentRef, KeptReport report)
    {
        if (!_processes.MayComeBack(parentRef)) return false;
        lock (_keptReports)
        {
            if (!_keptReports.TryGetValue(parentRef, out var kept))
            {
                if (_keptReports.Count >= MaxKeptParents) return false;
                _keptReports[parentRef] = kept = [];
            }
            if (kept.Count >= MaxKeptPerParent) return false;
            kept.Add(report);
        }
        ServerLog.Log($"msg.{report.What}: {report.ChildId} -> {parentRef}: kept until that terminal is back");
        return true;
    }

    /// <summary>A terminal of the server before this one is back, as <paramref name="successor"/>: what was kept for it is delivered.</summary>
    private void DeliverKept(string processId, string successor)
    {
        List<KeptReport>? kept;
        lock (_keptReports) _keptReports.Remove(processId, out kept);
        foreach (var r in kept ?? []) MailParentFromChild(r.What, r.ChildId, r.ChildPane, r.ChildName, successor, r.Text);
    }

    /// <summary>
    /// A note from BeagleTerm itself to one terminal, signed <paramref name="senderName"/>: into its mailbox,
    /// or typed as one line, the way the user's own prompt arrives. Typed goes in only while the terminal
    /// is <c>idle</c> — never at <c>needs-input</c>, where the Enter would answer whatever choice the
    /// prompt has highlighted — and after the user's unfinished line (the draft wait), re-checking the
    /// state afterwards. No ownership check: the sender is the daemon on the user's behalf, not a client
    /// acting on a terminal another holds. <paramref name="messageId"/>: for mail that may be sent twice and must arrive once.
    /// <paramref name="stillRunning"/>: one not here runs and is yet to be taken over, so mail for it is saved.
    /// <paramref name="whenReady"/>: a terminal that has just been opened, or is at work, takes the line once it is idle. It lies in its
    /// mailbox until then, and stays there when that takes too long or this daemon ends.
    /// </summary>
    internal async Task<Delivery> SendFromDaemonAsync(string processId, string senderName, string text, bool typed, CancellationToken ct, string? messageId = null,
        bool stillRunning = false, bool makesRoom = false, bool whenReady = false)
    {
        var mode = typed ? "typed" : "mailbox";
        if (Resolve(processId) is not { } peer || peer.Id != processId)
        {
            if (typed) return new(processId, processId, false, mode, "exited");
            // Ended, but its agent can be resumed: kept for then.
            var keptFrom = new ProcessMailboxes.Sender("beagleterm", null, null, senderName, DaemonClientId, Verified: true);
            var keptId = messageId ?? Mailboxes.NextId();
            Mailboxes.Remember(keptId, keptId, keptFrom);
            var kept = Mailboxes.EnqueueKept(new(keptId, keptId, null, keptFrom, processId, processId,
                text.Length > ProcessMailboxes.MaxTextChars ? text[..ProcessMailboxes.MaxTextChars] : text, "mailbox", DateTime.UtcNow) { MakesRoom = makesRoom }, stillRunning: stillRunning);
            // null: nothing keeps it, so nobody is left to tell ("exited"); a refusal says why it could not be saved now
            return kept is { } result ? DeliveryOf(processId, processId, result) with { Mode = mode } : new(processId, processId, false, mode, "exited");
        }
        if (!typed) return MailFromDaemon(peer, senderName, text, messageId, makesRoom);
        var sender = new ProcessMailboxes.Sender("beagleterm", null, null, senderName, DaemonClientId, Verified: true);
        var id = Mailboxes.NextId();
        Mailboxes.Remember(id, id, sender);
        // Idle only, after the user's draft, no holder check: the input writer's DaemonNote policy.
        var line = $"[{SanitizeTyped(senderName)} | {id}] {SanitizeTyped(text)}";
        if (line.Length > MaxTypedChars) line = line[..MaxTypedChars];
        var message = new ProcessMailboxes.Message(id, id, null, sender, peer.Address, peer.Id, text.Length > ProcessMailboxes.MaxTextChars ? text[..ProcessMailboxes.MaxTextChars] : text, "typed", DateTime.UtcNow);
        if (whenReady)
        {
            var kept = DeliveryOf(peer.Address, peer.Id, Mailboxes.EnqueueToBeTyped(message with { Mode = "mailbox" }));
            if (!kept.Delivered) return kept;
            var held = await HoldAsync();
            if (held.Reason != "queue-full") return held;
            // Nobody will type it, so it is mail like any other.
            Mailboxes.LeaveToReader(id, peer.Id);
            Arrived(peer, message.Ping);
            return kept;
        }
        var outcome = await _processes.Input.WriteAsync(peer.Process, InputPayload.Line(line, submit: true),
            InputPolicy.DaemonNote, caller: null, ct);
        if (outcome.Written) ServerLog.Log($"msg.daemonNote: {id} -> {peer.Address} typed");
        // As any typed message that finds a dialog in its way.
        if (outcome.Reason == InputOutcome.NoInputBox)
            return await HoldAsync();
        return DeliveryOf(peer, mode, outcome);

        Task<Delivery> HoldAsync() => HoldToTypeAsync(peer, message, line, caller: null, senderPeer: null, submit: true, InputPolicy.DefaultReadyWait,
            left => InputPolicy.OnceTheBoxIsBack(InputPolicy.DaemonNote, left));
    }

    /// <summary>A note from BeagleTerm itself into <paramref name="peer"/>'s mailbox, signed <paramref name="senderName"/>, announced as mail is.</summary>
    private Delivery MailFromDaemon(Peer peer, string senderName, string text, string? messageId = null, bool makesRoom = false)
    {
        var sender = new ProcessMailboxes.Sender("beagleterm", null, null, senderName, DaemonClientId, Verified: true);
        var id = messageId ?? Mailboxes.NextId();
        Mailboxes.Remember(id, id, sender);
        var body = text.Length > ProcessMailboxes.MaxTextChars ? text[..ProcessMailboxes.MaxTextChars] : text;
        var message = new ProcessMailboxes.Message(id, id, null, sender, peer.Address, peer.Id, body, "mailbox", DateTime.UtcNow) { MakesRoom = makesRoom };
        var delivery = DeliverMailbox(peer, message);
        if (delivery.Delivered && delivery.Duplicate != true)
        {
            Notify(peer, message, sender: null);
            Arrived(peer, ping: true);
        }
        ServerLog.Log($"msg.daemonNote: {id} -> {peer.Address} mailbox delivered={delivery.Delivered}{ReasonSuffix(delivery)}");
        return delivery;
    }

    /// <summary>The headline, then as much of the screen's END as fits: the last lines are the verdict.</summary>
    internal static string ExitReportText(ProcessRpcHandler.ExitReport report)
    {
        var how = report.CutOff is not null ? "cut off" : report.NeverRan ? "never started"
            : report.ExitCode is { } code ? $"exited {code}" : "ended, result not known";
        var head = $"[op {report.ProcessId} {how}] {report.Command}";
        var tail = (report.CutOff ?? report.Tail)?.TrimEnd();
        if (string.IsNullOrEmpty(tail)) return head.Length > ProcessMailboxes.MaxTextChars ? head[..ProcessMailboxes.MaxTextChars] : head;
        var room = ProcessMailboxes.MaxTextChars - head.Length - 1;
        if (room <= 0) return head[..ProcessMailboxes.MaxTextChars];
        if (tail.Length > room) tail = tail[^room..];
        return head + "\n" + tail;
    }

    private void Notify(Peer peer, ProcessMailboxes.Message message, ServerClient? sender)
    {
        if (!_processes.TryGetOwnerClient(peer.Id, out var owner) || owner.Id == sender?.Id) return;
        _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.message", MessageWire(message)),
            CancellationToken.None);
    }

    // ---- msg.recv / msg.ack -------------------------------------------------------------------

    /// <summary>
    /// Whose mailbox a request reads: the terminal its token proves (an <c>as</c> naming another is
    /// refused, <c>not-you</c>), or for a window the one it names. No token: no mailbox.
    /// </summary>
    private async Task<MailboxOwner?> MailboxOwnerAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var who = request.GetStringParam("as");
        if (who is { Length: > 0 } && !IsCleanToken(who, MaxAddressChars)) who = "\u0000";
        var caller = CallerIdentity.Of(client, request);
        // An /acp chat reads its own mailbox (the answers and replies sent to it), and only its own.
        if (AgentChatCallers.Of(caller.ProcessId) is { } chat)
        {
            if (string.IsNullOrEmpty(who) || who == chat.Id) return new MailboxOwner(chat.Id, chat.Id, null);
            await RefuseAsync(client, request, new(CallerIdentity.NotYou.Message, new { reason = CallerIdentity.NotYou.Reason }), ct);
            return null;
        }
        var (self, refused) = CallerIdentity.Self(caller, who, Resolve, p => p.Id);
        if (self is not null) return new MailboxOwner(self.Address, self.Id, self.PaneId, self.Process);
        await RefuseAsync(client, request, new(refused!.Message, new { reason = refused.Reason }), ct);
        return null;
    }

    /// <summary>
    /// Whose mailbox a read names: a terminal's (its pane or process address) or an /acp chat's, which has no
    /// <paramref name="Process"/>.
    /// </summary>
    private sealed record MailboxOwner(string Address, string Id, string? PaneId, ManagedProcess? Process = null);

    private async Task HandleRecv(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (await MailboxOwnerAsync(client, request, ct) is not { } peer) return;
        var max = Math.Clamp(GetIntParam(request, "max") ?? DefaultRecvMax, 1, MaxRecvMax);
        var wait = TimeSpan.FromMilliseconds(Math.Clamp(GetIntParam(request, "waitMs") ?? 0, 0, (int)MaxWait.TotalMilliseconds));
        var peek = request.GetParam("peek") is { ValueKind: JsonValueKind.True };
        Mailboxes.Prune(CurrentAddress);
        // render "agent": the messages framed for an agent (AgentMessageFraming) — what the plugin's hooks hand
        // it — with only those that fit, so the reader acks exactly what it was shown. Always a peek then.
        var render = request.GetStringParam("render") == "agent";
        // render "agent" is the Claude plugin's mail hook. Run by a Claude that the terminal's agent started (agy running
        // `claude -p`), it would hand that Claude — and ack — the mail addressed to the terminal (ClaudeHookScope).
        if (render && peer.Process is { } owner && !ClaudeHookScope.SpeaksFor(owner, "a mail read"))
        {
            await client.WriteResponseAsync(request.Id, new
            {
                address = peer.Address, messages = Array.Empty<object>(), remaining = Mailboxes.Remaining(peer.Address),
                context = (string?)null, ignored = "nested-agent",
            }, ct);
            return;
        }
        if (!peek && !render)
        {
            await HandOverAsync(client, request, peer.Address, max, wait, ct);
            return;
        }
        if (render) TurnHook(peer.Address, request.GetStringParam("hook"));
        var messages = await Mailboxes.ReceiveAsync(peer.Address, max, peek: true, wait, ct);
        string? context = null;
        if (render)
        {
            var (shown, text) = AgentMessageFraming.Render(messages);
            messages = shown;
            context = shown.Count > 0 ? text : null;
        }
        await client.WriteResponseAsync(request.Id, new
        {
            address = peer.Address,
            messages = messages.Select(MessageWire).ToArray(),
            remaining = Mailboxes.Remaining(peer.Address),
            context,
        }, ct);
    }

    /// <summary>
    /// A read that takes. The messages leave the mailbox when the reader acks them: <c>willAck: true</c> says it will,
    /// and they come back if its connection ends first (<see cref="CleanupClient"/>). A reader from before that never
    /// acks, so for it the written reply is the delivery; one that could not be written puts them back.
    /// </summary>
    private async Task HandOverAsync(ServerClient client, JsonRpcRequest request, string address, int max, TimeSpan wait, CancellationToken ct)
    {
        if (Mailboxes.IsFrozen)
        {
            await RefuseAsync(client, request, new("This host's session server is handing over to a newer one; read again in a few seconds",
                new { reason = "upgrading" }), ct);
            return;
        }
        var willAck = request.GetParam("willAck") is { ValueKind: JsonValueKind.True };
        var messages = await Mailboxes.OfferAsync(address, max, new(client.Id, () => client.IsLiveHolder), willAck, wait, ct);
        var written = false;
        try
        {
            await client.WriteResponseAsync(request.Id, new
            {
                address, messages = messages.Select(MessageWire).ToArray(), remaining = Mailboxes.Remaining(address), context = (string?)null,
            }, ct);
            // A dead transport does not throw; it faults the client.
            written = !client.IsFaulted;
        }
        finally
        {
            if (!written) Mailboxes.Release(client.Id, messages);
            else if (!willAck) Mailboxes.Taken(client.Id, messages);
        }
    }

    /// <summary>A process left the index: its mailbox goes with it, now, so its mail is not found again after a restart.</summary>
    internal void OnProcessGone(string process)
    {
        NoteEndedHere(process);
        Mailboxes.Prune(CurrentAddress);
        // Saved for it as it was being taken over, and not given to it any more.
        if (Mailboxes.HeldFor(process).Count > 0) OnEndedUnread([process]);
    }

    /// <summary>A process here ended with unread mail from others here: they are told, on a thread of their own, as any act may prune.</summary>
    private void OnEndedUnread(IReadOnlyList<string> processes) => _ = Task.Run(async () =>
    {
        foreach (var process in processes) NoteEndedHere(process);
        try { await TellSendersAndDropAsync(processes).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"Mailboxes: telling the senders of unread mail failed, and is tried again: {ex.GetType().Name}: {ex.Message}"); }
    });

    /// <summary>Processes arrived from another daemon (a live upgrade, a crash recovery): their saved mail is theirs again.</summary>
    internal void OnProcessesAdopted()
    {
        Mailboxes.SyncFromStore();
        Mailboxes.Prune(CurrentAddress);
    }

    /// <summary>Mail of an ended process became this one's (<see cref="ConversationFollow"/>): its agent is told as of any that arrives.</summary>
    internal void OnMailFollowed(string processId)
    {
        if (Resolve(processId) is { } peer) Arrived(peer, ping: true);
    }

    /// <summary>Where a process's unread mail may be held: its address now, and its process id until the next prune moves it.</summary>
    private static string[] AddressesOf(Peer peer) => [peer.Id, peer.Address];

    /// <summary>
    /// <c>msg.waiting {processId, max?}</c> → <c>{processId, address, unread, messages}</c>: what waits unread in a
    /// terminal's mailbox, for the user to look at. It cannot consume — there is no way to ask it to — so the user
    /// looking never takes a message from the agent it was sent to. Any window may ask (the phone can already watch that
    /// terminal's screen), and a terminal about itself.
    /// </summary>
    private async Task HandleWaiting(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        var who = request.GetStringParam("processId");
        var peer = who is { Length: > 0 } && IsCleanToken(who, MaxAddressChars) ? Resolve(who) : null;
        if (!client.IsWindow && (caller.ProcessId is null || caller.ProcessId != peer?.Id))
        {
            await RefuseAsync(client, request, new("Only the user's window, or the terminal itself, can see its messages",
                new { reason = "not-you" }), ct);
            return;
        }
        if (peer is null)
        {
            await RefuseAsync(client, request, new("No such live terminal", new { reason = "no-recipient" }), ct);
            return;
        }
        Mailboxes.Prune(CurrentAddress);
        var max = Math.Clamp(GetIntParam(request, "max") ?? DefaultRecvMax, 1, MaxRecvMax);
        var (unread, newest) = Mailboxes.Waiting(AddressesOf(peer), max);
        await client.WriteResponseAsync(request.Id, new
        {
            processId = peer.Id, address = peer.Address, unread, messages = newest.Select(MessageWire).ToArray(),
        }, ct);
    }

    private async Task HandleAck(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // Its terminal ended after it was handed the messages: it has read them, and can prove no terminal any more.
        if (request.GetParam("ids") is { ValueKind: JsonValueKind.Array } handed && handed.GetArrayLength() <= MaxAckIds)
        {
            var had = Mailboxes.AckHeld(client.Id, handed.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                .ToHashSet(StringComparer.Ordinal), request.GetStringParam("via") is { } how && AckVias.Contains(how) ? how : ProcessMailboxes.ByName);
            if (had > 0)
            {
                await client.ReplyAsync(request, new { address = (string?)null, acked = had, remaining = 0 }, ct);
                return;
            }
        }
        if (await MailboxOwnerAsync(client, request, ct) is not { } peer) return;
        HashSet<string>? ids = null;
        if (request.GetParam("ids") is { ValueKind: JsonValueKind.Array } arr)
        {
            if (arr.GetArrayLength() > MaxAckIds)
            {
                await RefuseAsync(client, request, new("Too many ids", new { reason = "too-many-ids", max = MaxAckIds }), ct);
                return;
            }
            ids = arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                .ToHashSet(StringComparer.Ordinal);
        }
        else if (request.GetParam("all") is not { ValueKind: JsonValueKind.True })
        {
            await RefuseAsync(client, request, new("Pass 'ids' or 'all'", new { reason = "bad-ack" }), ct);
            return;
        }
        Mailboxes.Prune(CurrentAddress);
        var via = request.GetStringParam("via") is { } v && AckVias.Contains(v) ? v : ProcessMailboxes.ByName;
        var acked = Mailboxes.Ack(peer.Address, ids, via);
        if (acked > 0) Bus?.Emit(MessageReadEvent, new Events.EventSubject(ProcessId: peer.Id, PaneId: peer.PaneId),
            new { address = peer.Address, ids = ids?.Take(32).ToArray(), all = ids is null, acked, via });
        await client.ReplyAsync(request, new { address = peer.Address, acked, remaining = Mailboxes.Remaining(peer.Address) }, ct);
    }

    // ---- wait-for channels --------------------------------------------------------------------

    private async Task<string?> ChannelAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.GetStringParam("channel");
        if (WaitChannels.IsValidName(name)) return name;
        await RefuseAsync(client, request, new("Invalid channel name", new { reason = "bad-channel", maxChars = WaitChannels.MaxNameChars }), ct);
        return null;
    }

    private TimeSpan ChannelWait(JsonRpcRequest request) =>
        TimeSpan.FromMilliseconds(Math.Clamp(GetIntParam(request, "waitMs") ?? (int)MaxWait.TotalMilliseconds,
            0, (int)MaxWait.TotalMilliseconds));

    private Task ReplyOutcomeAsync(ServerClient client, JsonRpcRequest request, string channel,
        WaitChannels.Outcome outcome, CancellationToken ct) => outcome switch
    {
        WaitChannels.Outcome.Ok => client.ReplyAsync(request, new { channel, ok = true }, ct),
        WaitChannels.Outcome.TimedOut => client.ReplyAsync(request, new { channel, ok = false, timedOut = true }, ct),
        WaitChannels.Outcome.NotLocked => RefuseAsync(client, request, new("Channel is not locked", new { reason = "not-locked", channel }), ct),
        _ => RefuseAsync(client, request, new("Too many channels", new { reason = "too-many-channels", max = WaitChannels.MaxChannels }), ct),
    };

    private async Task HandleSignal(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ChannelAsync(client, request, ct) is not { } channel) return;
        await ReplyOutcomeAsync(client, request, channel, Channels.Signal(channel), ct);
    }

    private async Task HandleWaitFor(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ChannelAsync(client, request, ct) is not { } channel) return;
        await ReplyOutcomeAsync(client, request, channel, await Channels.WaitAsync(channel, ChannelWait(request), ct), ct);
    }

    private async Task HandleLock(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ChannelAsync(client, request, ct) is not { } channel) return;
        await ReplyOutcomeAsync(client, request, channel, await Channels.LockAsync(channel, ChannelWait(request), ct), ct);
    }

    private async Task HandleUnlock(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ChannelAsync(client, request, ct) is not { } channel) return;
        await ReplyOutcomeAsync(client, request, channel, Channels.Unlock(channel), ct);
    }
}
