using BeagleTerm.Utilities;
using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Messages between hosts (docs/features/process-messaging.md, "Across hosts"; the models are
/// tests/Statewalk/models/outbox-*.kdl). Daemons have no link to each other and no trust in each other. A message for another
/// host is written to this daemon's outbox (<see cref="DeliveryStore"/>) and its sender is answered; a BeagleTerm window
/// connected to both hosts, the courier, carries it: it reads what waits for a host (<c>delivery.pending</c>), hands it over
/// there (<c>delivery.accept</c>) and brings the answer back (<c>delivery.settle</c>). The courier keeps nothing and may stop at any
/// step; several at once are harmless.
///
/// <list type="bullet">
/// <item><b>Once.</b> The receiving daemon saves the message, its id and the answer in one commit, and answers a repeat with
/// what it answered before. A daemon too old for that gets the message through <c>msg.relay</c>, claimed by one courier
/// first (<c>delivery.claim</c>), so at most once; when nobody can say whether it arrived, its sender is told so.</item>
/// <item><b>In order, and never stuck.</b> See <see cref="DeliveryStore.Pending"/>.</item>
/// <item><b>Who may call.</b> Only the user's window on this computer, and where that window does not carry the phone service, which proves
/// itself (<see cref="IsCourierAsync"/>), for every <c>delivery.*</c>: which host a message comes from and who sent it are the courier's word. A program in a terminal is refused, whatever it declares, or it could post
/// mail that seems to come from another machine.</item>
/// <item><b>Nothing ends silently.</b> A sender that was told "queued" gets a message when its message was refused, may or
/// may not have arrived, or was given up.</item>
/// </list>
/// </summary>
internal sealed partial class MessageRpcHandler
{
    internal const int MaxHostsTold = 64;
    /// <summary>How long a send waits for the answer of a host that is connected, so a wrong name is still refused at once.</summary>
    internal TimeSpan AnswerWithin { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Which daemon a claim was made under. Test seam: two daemons in one process.</summary>
    internal string DaemonId { get; set; } = SessionServer.InstanceId;
    /// <summary>
    /// How long a note that is wanted now, and that a courier has in hand when its caller stops waiting, is waited for still: longer
    /// than the courier itself waits for the other daemon.
    /// </summary>
    internal TimeSpan InHandFor { get; set; } = TimeSpan.FromSeconds(40);
    internal const string SecretRemoved = "What looks like a secret was removed from the text before it was kept, and the recipient is shown that. " +
        "Do not send secrets in messages: a command that needs one gets it with bctl secret run";
    private static readonly TimeSpan GiveUpEvery = TimeSpan.FromHours(1);

    /// <summary>A courier, and the hosts it is connected to now with what keeps it from carrying there, if anything does.</summary>
    private sealed record Courier(ServerClient Client, IReadOnlyDictionary<string, string?> Reaches, bool Phone);

    private readonly ConcurrentDictionary<string, Courier> _couriers = new(StringComparer.Ordinal);
    /// <summary>Connections that proved to be the phone service.</summary>
    private readonly ConcurrentDictionary<string, bool> _phoneServices = new(StringComparer.Ordinal);
    /// <summary>The hosts a window carries to and from (<see cref="HeldByWindow"/>) as of the last change, under <see cref="_holding"/>.</summary>
    private HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly object _holding = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DeliveryStore.Item>> _awaited = new(StringComparer.Ordinal);
    /// <summary>Hand-overs are taken one at a time: what was answered before is read and the new answer written in one step.</summary>
    private readonly object _accepting = new();
    /// <summary>An item's end is recorded and told in one step, so a sender that waits for the answer is not also sent a message.</summary>
    private readonly object _ending = new();
    private ITimer? _giveUp;

    /// <summary>
    /// Whether this daemon knows every process it runs. Before that (a start that takes terminals over) one that is not here may
    /// still arrive, so nothing is refused for it. The same rule as <see cref="ConversationFollow"/>'s. Asked BEFORE a process is
    /// looked for: the other way round, one taken over between the two is missed and then counts as ended.
    /// </summary>
    internal Func<bool> Settled { get; set; } = () => true;

    /// <summary>What waits for other hosts; null when the mail is in memory (tests), and then nothing is sent to another host.</summary>
    internal DeliveryStore? Deliveries { get; set; }

    /// <summary>Messages of this host were given up after 90 days: the user is told as well. Called before their senders are.</summary>
    internal Action<IReadOnlyList<GivenUp>>? GaveUp { get; set; }

    internal sealed record GivenUp(string Id, string From, string To, DateTime SentAt, string Begins);

    /// <summary>Another machine has this host's id (its label), or none has any more (null).</summary>
    internal Action<string?>? SameIdElsewhere { get; set; }

    private void RegisterDelivery()
    {
        if (Mailboxes.Store is { } file) Deliveries = new DeliveryStore(file, Mailboxes.Time);
        Register("delivery.courier", RpcWork.Plumbing, HandleCourier);
        Register("delivery.pending", RpcWork.Plumbing, HandlePending);
        Register("delivery.accept", RpcWork.Plumbing, HandleAccept);
        Register("delivery.claim", RpcWork.Plumbing, HandleClaim);
        Register("delivery.settle", RpcWork.Plumbing, HandleSettle);
        // A message to another host waits for it, and arrives once.
        Feature("delivery.v1");
        RegisterGiven();
    }

    /// <summary>
    /// This daemon has settled who runs here (after a start, or a live upgrade): an item some courier of an earlier daemon had
    /// claimed can have no report any more, and senders that were not told are.
    /// </summary>
    internal void StartDeliveries()
    {
        _ = SweepNeverTakenOverAsync();
        if (Deliveries is not { } store) return;
        lock (_ending)
        {
            store.WithdrawOthers(DaemonId);
            foreach (var item in store.Abandon(null, exceptDaemon: DaemonId)) LogEnd(item);
        }
        GiveUpOld();
        TellGiven();
        TellSenders();
        _giveUp ??= store.Time.CreateTimer(CallbackGuard.ForTimer("message delivery give-up", m => ServerLog.Log(m),
            () => { GiveUpOld(); TellSenders(); _ = SweepNeverTakenOverAsync(); }, store.Time), null, GiveUpEvery, GiveUpEvery);
    }

    internal void StopDeliveries() => Interlocked.Exchange(ref _giveUp, null)?.Dispose();

    private void GiveUpOld()
    {
        lock (_ending)
        {
            var items = Deliveries?.GiveUp() ?? [];
            TellUser(items);
            foreach (var item in items) Ended(item);
        }
    }

    private void TellUser(IReadOnlyList<DeliveryStore.Item> items)
    {
        var lost = items.Where(i => i.State == DeliveryStore.Expired && !IsGiven(i)).Select(i => new GivenUp(i.Id, i.Actor.Name ?? i.Actor.Address,
            $"{Deliveries?.PeerOf(i.ToHost)?.Label ?? i.ToHost}/{i.Body.To}", i.CreatedAt, Shorten(i.Body.Text, 80))).ToList();
        if (lost.Count > 0) GaveUp?.Invoke(lost);
    }

    /// <summary>
    /// Whether a window is the courier between here and <paramref name="hostId"/>: then the phone service is not. A window that does not reach
    /// that host, or does not carry at all, holds nothing back, however long it stays open. One that sees two machines with that id does: the phone service
    /// may be connected to only one of them, and would take it for the one that is meant.
    /// </summary>
    private bool HeldByWindow(string hostId) => _couriers.Values.Any(c => !c.Phone && c.Reaches.TryGetValue(hostId, out var why) && Holds(why));

    private static bool Holds(string? problem) => problem is null or "same-id";

    /// <summary>The couriers that are connected to <paramref name="hostId"/> and may carry there, with what keeps them from it.</summary>
    private IEnumerable<(Courier Courier, string? Problem)> CouriersTo(string hostId)
    {
        var held = HeldByWindow(hostId);
        foreach (var courier in _couriers.Values)
            if (!(courier.Phone && held) && courier.Reaches.TryGetValue(hostId, out var why)) yield return (courier, why);
    }

    /// <summary>A courier came, went or said anew which hosts it reaches. A phone service that a window held back from a host is told when none does now.</summary>
    private void CouriersChanged()
    {
        List<string> released;
        lock (_holding)
        {
            var now = _couriers.Values.Where(c => !c.Phone).SelectMany(c => c.Reaches).Where(r => Holds(r.Value)).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
            released = [.. _held.Except(now)];
            _held = now;
        }
        if (released.Count > 0) TellCouriers("delivery.windowGone", c => c.Phone && released.Any(c.Reaches.ContainsKey));
    }

    private static void LogEnd(DeliveryStore.Item item) =>
        ServerLog.Log($"delivery: {item.Id} to {item.ToHost} {item.State}{(item.Outcome?.Reason is { } r ? " reason=" + r : "")}");

    /// <summary>Whether a courier is connected to <paramref name="hostId"/> now, and what keeps it from carrying.</summary>
    private (bool Reached, string? Problem) Reach(string hostId)
    {
        string? problem = null;
        foreach (var (_, why) in CouriersTo(hostId))
        {
            if (why is null) return (true, null);
            problem = why;
        }
        return (false, problem);
    }

    private HashSet<string> ReachedHosts() =>
        [.. _couriers.Values.SelectMany(c => c.Reaches.Keys).Distinct(StringComparer.Ordinal).Where(h => Reach(h).Reached)];

    // ---- sending ------------------------------------------------------------------------------

    /// <summary>The one host <paramref name="name"/> means, or why not: <c>no-host</c>, <c>ambiguous-host</c>, or that no window could say.</summary>
    private (DeliveryStore.Peer? Host, string? Reason) HostNamed(DeliveryStore store, string name)
    {
        var hits = store.Find(name, ReachedHosts());
        if (hits.Count == 1) return (hits[0], null);
        if (hits.Count > 1) return (null, "ambiguous-host");
        return (null, !_couriers.IsEmpty ? "no-host" : _feed is { HasWindow: true } ? "old-window" : "no-window");
    }

    /// <summary>What <c>host/target</c> names when the host is this one: the target, as any local one.</summary>
    private string? OnThisHost(string address)
    {
        var (name, rest) = SplitRemote(address);
        return rest.Length > 0 && Deliveries is { } store && HostNamed(store, name).Host is { } host && host.HostId == store.HostId() ? rest : null;
    }

    /// <summary>Why an item waits, for its sender: a word, and a sentence.</summary>
    private (string Why, string Note) Waits(DeliveryStore.Peer host)
    {
        var (reached, problem) = Reach(host.HostId);
        if (problem == "same-id")
            return ("same-id", $"not delivered yet: {host.Label} and another machine have the same BeagleTerm id (a copied disk), so nothing is handed to either");
        if (reached) return ("no-answer", $"not delivered yet: {host.Label} is connected but has not answered. It is kept and handed over again");
        if (Deliveries!.Find(host.Exact.FirstOrDefault() ?? host.Label, ReachedHosts()) is [{ } now] && now.HostId != host.HostId)
            return ("host-replaced", $"not delivered yet: the BeagleTerm now at {host.Label} is another installation than the one this was sent to. Send it again if it is meant for the new one");
        if (_couriers.IsEmpty && _feed is { HasWindow: true })
            return ("old-window", $"not delivered yet: it waits for an updated BeagleTerm window. The one attached to this host is too old to carry it to {host.Label}");
        return ("host-away", $"not delivered yet: it waits until a BeagleTerm window is connected to {host.Label}. Do not act as if it was read");
    }

    private async Task SendRemoteAsync(ServerClient client, JsonRpcRequest request, ProcessMailboxes.Sender sender,
        string target, ProcessMailboxes.Sender? replyTarget, string text, string mode, string? thread, string? replyTo, CancellationToken ct)
    {
        var (name, rest) = SplitRemote(target);
        if (name.Length == 0 || rest.Length == 0 || name.Length > MaxHostChars || rest.Length > MaxAddressChars)
        {
            await RefuseAsync(client, request, new("Invalid recipient", new { reason = "no-recipient", target }), ct);
            return;
        }
        if (mode != "mailbox")
        {
            await RefuseRemoteAsync(client, request, "remote-typed", name, null, ct);
            return;
        }
        if (Deliveries is not { } store)
        {
            await RefuseRemoteAsync(client, request, _feed is { HasWindow: true } ? "not-saved" : "no-window", name, null, ct);
            return;
        }
        // A retry of this sender's own message is that message: it is told what became of it.
        if (request.GetStringParam("retryOf") is { } retryOf && DeliveryStore.IsItemId(retryOf) && store.Get(retryOf) is { } earlier
            && earlier.Actor.Verified && earlier.Actor.ProcessId == sender.ProcessId)
        {
            await AnswerAsync(client, request, sender, earlier, store.PeerOf(earlier.ToHost), ct);
            return;
        }
        // A reply goes to the host and the process it came from, whatever they are called by now.
        DeliveryStore.Peer? host = null;
        string? reason = null;
        if (replyTarget?.HostId is { } from && store.PeerOf(from) is { } known)
        {
            host = known;
            rest = replyTarget.ProcessId ?? rest;
        }
        if (host is null) (host, reason) = HostNamed(store, name);
        if (host is null)
        {
            await RefuseRemoteAsync(client, request, reason!, name, null, ct);
            return;
        }
        if (request.GetParam("now") is { ValueKind: JsonValueKind.True } && !Reach(host.HostId).Reached)
        {
            await RefuseRemoteAsync(client, request, _couriers.IsEmpty ? "no-window" : "unreachable", host.Label, null, ct);
            return;
        }

        var (item, refused) = await SendToHostAsync(store, host, new(rest, text, thread, DeliveryStore.IsItemId(replyTo) ? replyTo : null),
            new(sender.Address, sender.ProcessId, sender.PaneId, sender.Name, sender.Label, sender.Verified), AnswerWithin, ct);
        if (item is null)
        {
            await RefuseRemoteAsync(client, request, refused!, host.Label, null, ct);
            return;
        }
        Mailboxes.Remember(item.Id, thread ?? item.Id, sender);
        ServerLog.Log($"msg.send: {item.Id} mailbox from={sender.Address} to={host.Label}/{rest} {item.State}");
        await AnswerAsync(client, request, sender, item, host, ct);
    }

    /// <summary>
    /// Puts an item in the outbox, tells the couriers, and when its host is connected waits a moment for the answer.
    /// The item as it stands then, or why it was not taken. Its end is this caller's to tell the sender only when it is settled here.
    /// </summary>
    private async Task<(DeliveryStore.Item? Item, string? Reason)> SendToHostAsync(DeliveryStore store, DeliveryStore.Peer host,
        DeliveryStore.Body body, DeliveryStore.Actor actor, TimeSpan within, CancellationToken ct)
    {
        // Handing over to a newer daemon: what is accepted now could miss the courier's last look at the list here.
        if (Mailboxes.IsFrozen) return (null, "upgrading");
        var (item, refused) = store.Accept(host.HostId, body, actor);
        if (item is null) return (null, refused);
        if (!Reach(host.HostId).Reached) return (item, null);

        var settled = new TaskCompletionSource<DeliveryStore.Item>(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaited[item.Id] = settled;
        NotifyCouriers(host.HostId);
        try { return (await settled.Task.WaitAsync(within, store.Time, ct).ConfigureAwait(false), null); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Nobody is told here any more, unless the answer came in this very moment.
            return _awaited.TryRemove(item.Id, out _) ? (item, null) : (await settled.Task.ConfigureAwait(false), null);
        }
    }

    /// <summary>What a send is answered for an item to another host: delivered, refused as a request is refused, or waiting and for what.</summary>
    private async Task AnswerAsync(ServerClient client, JsonRpcRequest request, ProcessMailboxes.Sender sender, DeliveryStore.Item item,
        DeliveryStore.Peer? host, CancellationToken ct)
    {
        var label = host?.Label ?? item.ToHost;
        if (item.State == DeliveryStore.Refused)
        {
            await RefuseRemoteAsync(client, request, item.Outcome?.Reason ?? "refused", label, Detail(item.Outcome?.Detail), ct);
        }
        else
        {
            Delivery result;
            if (item.State == DeliveryStore.Delivered)
                result = new Delivery(label + "/" + (item.Outcome?.Address ?? item.Body.To), item.Outcome?.ProcessId ?? "", true, "mailbox", Host: label,
                    Note: item.Body.Redacted ? SecretRemoved : null, Redacted: item.Body.Redacted ? true : null).WithStatus();
            else
            {
                var waits = host is null ? ("host-away", "not delivered yet") : Waits(host);
                var (why, note) = item.IsSettled ? (item.State, EndNote(item)) : waits;
                result = new Delivery(label + "/" + item.Body.To, "", false, "mailbox", why, Queued: item.IsSettled ? null : true, Host: label,
                    Note: item.Body.Redacted ? note + ". " + SecretRemoved : note, Redacted: item.Body.Redacted ? true : null,
                    Status: item.IsSettled ? item.State : ProcessMailboxes.Queued);
            }
            await client.ReplyAsync(request, new
            {
                messageId = item.Id, thread = item.Body.Thread ?? item.Id, from = SenderWire(sender), host = label, results = new[] { result },
            }, ct);
        }
        // A reply that could not be written told nobody: the sender gets a message instead.
        if (item.IsSettled && item.State != DeliveryStore.Delivered && client.IsFaulted) TellSender(item);
    }

    /// <summary>
    /// A note from BeagleTerm itself into a terminal on another host (<paramref name="host"/> as a window names it), signed
    /// <paramref name="senderName"/>. It is about now: it is sent only to a host that is connected, and withdrawn when the wait for its
    /// answer ends. True when it arrived.
    ///
    /// <para>
    /// Whether it can still be withdrawn is judged by the claim (<see cref="HandleClaim"/>), which a courier needs before it hands such a
    /// note over and gets only while this waits. Not claimed: nobody has it, and nobody will. Claimed: a courier has it in hand, so its
    /// report is waited for a little longer (<see cref="InHandFor"/>). No report, and nobody can say: false, and it is never handed over again.
    /// </para>
    /// </summary>
    /// <param name="orMaybe">True also when nobody can say whether it arrived, for a caller that would send it again.</param>
    internal async Task<bool> SendFromDaemonToHostAsync(string host, string processId, string senderName, string text, CancellationToken ct, bool orMaybe = false)
    {
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(processId) || processId.Length > MaxAddressChars) return false;
        if (Deliveries is not { } store || HostNamed(store, host).Host is not { } peer || !Reach(peer.HostId).Reached) return false;
        var body = text.Length > ProcessMailboxes.MaxTextChars ? text[..ProcessMailboxes.MaxTextChars] : text;
        if (Mailboxes.IsFrozen) return false;
        var (item, refused) = store.Accept(peer.HostId, new(processId, body, null, null),
            new("beagleterm", null, null, senderName, null, Verified: true), liveFor: DaemonId);
        var ended = item is null ? refused : await NowOrNeverAsync(store, item, ct).ConfigureAwait(false);
        ServerLog.Log($"msg.daemonNote: {item?.Id} -> {peer.Label}/{processId} {ended}");
        return ended == DeliveryStore.Delivered || orMaybe && ended == DeliveryStore.Uncertain;
    }

    /// <summary>What a daemon says to a process of another host: no process of its own sends it.</summary>
    private static bool IsDaemonNote(DeliveryStore.Item item) => item.Actor is { Address: "beagleterm", ProcessId: null };
    private static bool NoRoom(DeliveryStore.Item item) => item is { State: DeliveryStore.Refused, Outcome.Reason: "mailbox-full" or "store-full" };
    /// <summary>A sender with no room in its mailbox is tried again after an hour, then two, four and so on up to a day: more often than this never,
    /// in the 90 days a message is held.</summary>
    private const int MaxNoteTries = 200;
    private static TimeSpan RoomAfter(int tries) => TimeSpan.FromHours(Math.Min(24, 1 << Math.Min(tries, 5)));

    /// <summary>
    /// Tells a sender on another host that <paramref name="process"/> ended with its message unread: a message of BeagleTerm's in the
    /// outbox, which waits for that host as any other does. Null once that ended: it arrived, or nobody is left there to tell. Until
    /// then why not, and the message is kept, so the text is there however often this daemon starts again. The note's id is made from
    /// the message's: one that is in the outbox is found there and not made again. A sender with no room refused that one for good, so
    /// the next has an id of its own.
    /// </summary>
    private string? TellSenderElsewhere(string process, ProcessMailboxes.Message m, string sender)
    {
        if (Deliveries is not { } store) return "not-saved";
        if (Mailboxes.IsFrozen) return "upgrading";
        if (store.PeerOf(m.From!.HostId!) is not { } host) return "no-host";
        for (var n = 0; n < MaxNoteTries; n++)
        {
            var id = DeliveryStore.IdFor($"unread\n{m.Id}\n{process}\n{n}");
            if (store.Get(id) is { } earlier)
            {
                if (!earlier.IsSettled) return "waiting";
                if (NoRoom(earlier))
                {
                    // Sweeps come as often as other notes end, which says nothing about this mailbox.
                    if (store.Now - earlier.CreatedAt < RoomAfter(n)) return earlier.Outcome!.Reason;
                    continue;
                }
                return null;
            }
            var (item, refused) = store.Accept(host.HostId, new(sender, UnreadNote(m, process), m.Thread, null),
                new("beagleterm", null, null, "BeagleTerm", null, Verified: true), id: id);
            if (item is null) return refused;
            ServerLog.Log($"delivery: {item.Id} tells {host.Label}/{sender} that {m.Id} was not read");
            NotifyCouriers(host.HostId);
            return "waiting";
        }
        return null;
    }

    private async Task<string> NowOrNeverAsync(DeliveryStore store, DeliveryStore.Item item, CancellationToken ct)
    {
        var settled = new TaskCompletionSource<DeliveryStore.Item>(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaited[item.Id] = settled;
        NotifyCouriers(item.ToHost);
        foreach (var within in new[] { ForwardTimeout, InHandFor })
        {
            try { return (await settled.Task.WaitAsync(within, store.Time, ct).ConfigureAwait(false)).State; }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            // Claims and reports are recorded under this lock, so here it is one or the other.
            lock (_ending)
            {
                if (settled.Task.IsCompletedSuccessfully) return settled.Task.Result.State;
                var inHand = store.Get(item.Id)?.State == DeliveryStore.Sent;
                if (inHand && within == ForwardTimeout && !ct.IsCancellationRequested) continue;
                _awaited.TryRemove(item.Id, out _);
                if (inHand) store.Settle(item.Id, new(DeliveryStore.Uncertain));
                else store.Withdraw(item.Id);
                store.Told(item.Id);
                return inHand ? DeliveryStore.Uncertain : "withdrawn";
            }
        }
        return DeliveryStore.Uncertain;
    }

    private void NotifyCouriers(string hostId)
    {
        var line = JsonRpcProtocol.SerializeNotification("delivery.changed", new { toHosts = new[] { hostId } });
        foreach (var (courier, why) in CouriersTo(hostId))
            if (why is null) _ = courier.Client.WriteLineAsync(line, CancellationToken.None);
    }

    // ---- what became of it --------------------------------------------------------------------

    /// <summary>How an item that did not (surely) arrive ended, in words for its sender.</summary>
    private string EndNote(DeliveryStore.Item item)
    {
        var to = $"{Deliveries?.PeerOf(item.ToHost)?.Label ?? item.ToHost}/{item.Body.To}";
        return item.State switch
        {
            DeliveryStore.Uncertain when item.Outcome?.Reason == DeliveryStore.Failing => $"your message to {to} may or may not have arrived: the BeagleTerm " +
                "there takes other messages, but failed on this one every time for an hour or more. It was not sent again, and what you sent " +
                "after it goes on. Ask the recipient",
            DeliveryStore.Uncertain => $"your message to {to} may or may not have arrived: the connection was lost while it was handed over, " +
                "and the BeagleTerm there is too old to say. It was not sent again. Ask the recipient, or send it again if a second copy does no harm",
            DeliveryStore.Expired => $"your message to {to} was given up: in {DeliveryStore.OfferedFor.TotalDays:0} days nobody confirmed that it arrived. It will not be sent any more",
            _ => $"your message to {to} was not delivered: {RemoteReasons.GetValueOrDefault(item.Outcome?.Reason ?? "refused", RemoteReasons["refused"])}" +
                (Detail(item.Outcome?.Detail) is { Length: > 0 } detail ? $" ({detail})" : ""),
        };
    }

    private void TellSenders()
    {
        lock (_ending)
        {
            var items = Deliveries?.Untold() ?? [];
            TellUser(items);
            foreach (var item in items) TellSender(item);
        }
    }

    /// <summary>
    /// Puts how the item ended in its sender's mailbox, or in that of the process that resumed the sender's agent. The message's id is
    /// made from the item's, so telling twice is telling once. One that cannot be saved now is told later.
    /// </summary>
    private void TellSender(DeliveryStore.Item item)
    {
        if (Deliveries is not { } store) return;
        if (IsGiven(item)) { TellOfGiven(item); return; }
        if (item.Actor.ProcessId is not { } sender)
        {
            store.Told(item.Id);
            return;
        }
        var text = $"{item.Id}: {EndNote(item)}.\nIt began: {Shorten(item.Body.Text, 200)}";
        var id = "n" + item.Id;
        var from = new ProcessMailboxes.Sender("beagleterm", null, null, "BeagleTerm", DaemonClientId, Verified: true);
        var settled = Settled(); // before the process is looked for
        var result = MailProcess(store, sender, at => new(id, item.Body.Thread ?? item.Id, item.Id, from, at.Address, at.ProcessId, text, "mailbox", store.Now), null, out _);
        if (result is null && !settled) return;
        if (result is not (ProcessMailboxes.EnqueueResult.NotSaved or ProcessMailboxes.EnqueueResult.Upgrading)) store.Told(item.Id);
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>
    /// Puts a message in the mailbox of the process <paramref name="process"/> names: that process while it runs, the one that went on
    /// with its agent's conversation, or the mail kept for whoever does. Null when there is none of them.
    /// </summary>
    private ProcessMailboxes.EnqueueResult? MailProcess(DeliveryStore store, string process,
        Func<(string Address, string ProcessId), ProcessMailboxes.Message> message, MailboxStore.Taken? taken, out (string Address, string ProcessId) at)
    {
        at = (process, process);
        if (Resolve(process) is null && AgentChatCallers.Of(process) is null) at = (process = store.SuccessorOf(process), process);
        ProcessMailboxes.EnqueueResult result;
        if (Resolve(process) is { } peer)
        {
            at = (peer.Address, peer.Id);
            var mail = message(at);
            Mailboxes.Remember(mail.Id, mail.Thread, mail.From);
            result = Mailboxes.Enqueue(mail, taken);
            if (result != ProcessMailboxes.EnqueueResult.Ok) return result;
            Notify(peer, mail, sender: null);
            Bus?.Emit(Events.EventTypes.MessageReceived, new Events.EventSubject(ProcessId: peer.Id, PaneId: peer.PaneId),
                new { messageId = mail.Id, thread = mail.Thread, from = mail.From.Address, mode = "mailbox" });
            Arrived(peer, ping: true);
            return result;
        }
        var kept = message(at);
        Mailboxes.Remember(kept.Id, kept.Thread, kept.From);
        return AgentChatCallers.IsLive(process) ? Mailboxes.Enqueue(kept, taken) : Mailboxes.EnqueueKept(kept, taken);
    }

    /// <summary><see cref="ConversationFollow"/> gave what waited for an ended process to the one that resumed its agent.</summary>
    internal void OnConversationResumed(string from, string to) => Deliveries?.Succeeded(from, to);

    /// <summary>What <c>msg.status</c> says of an item this host sent; null when it is none of this host's.</summary>
    private object? ItemStatus(string id, ServerClient client, Caller caller, out DeliveryStore.Item? arrived)
    {
        arrived = null;
        if (!DeliveryStore.IsItemId(id) || Deliveries?.Get(id) is not { } item || IsGiven(item)) return null;
        if (!client.IsLocalWindow && item.Actor.ProcessId is { } owner && caller.ProcessId != owner) return new { messageId = id, state = "not-yours" };
        var host = Deliveries.PeerOf(item.ToHost);
        var label = host?.Label ?? item.ToHost;
        if (item.State == DeliveryStore.Delivered) arrived = item;
        if (item.IsSettled)
            return new
            {
                messageId = id, state = item.State, host = label, reason = item.Outcome?.Reason,
                note = item.State == DeliveryStore.Delivered ? null : EndNote(item),
            };
        var (why, note) = host is null ? ("host-away", "not delivered yet") : Waits(host);
        return new { messageId = id, state = DeliveryStore.Queued, host = label, waitingFor = why, note };
    }

    // ---- the courier ---------------------------------------------------------------------------

    /// <summary>
    /// Every <c>delivery.*</c> call is the courier's: the user's window on this computer, or the phone service. That a window is remote
    /// is only its word, and so is that it is a window at all, so the phone service proves itself with <c>proof</c>: what only the holder of a key on the
    /// user's computer can make for this host, and what that computer's window said to expect (<see cref="Messaging.CourierProof"/>).
    /// A terminal's program never is a courier, and neither is any other remote window.
    /// </summary>
    /// <param name="carries">The other host, when it takes an item for it or hands one over from it: the phone service may not where a window carries
    /// (<see cref="HeldByWindow"/>). It may always bring back an answer it has: what is already there cannot be handed over a second time, but its sender would not be told.</param>
    private async Task<bool> IsCourierAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct, string? carries = null)
    {
        client.TryDeclareWindow(request);
        if (client.IsLocalWindow) return true;
        if (client.IsWindow && Deliveries is { } store)
        {
            if (!_phoneServices.ContainsKey(client.Id) && request.GetStringParam("proof") is { } proof && Messaging.CourierProof.IsWellFormed(proof) && store.IsPhoneService(proof))
            {
                _phoneServices[client.Id] = true;
                if (client.IsFaulted) _phoneServices.TryRemove(client.Id, out _);
                ServerLog.Log($"delivery: {client.Id} is the phone service");
            }
            if (_phoneServices.ContainsKey(client.Id))
            {
                if (carries is null || !HeldByWindow(carries)) return true;
                await RefuseAsync(client, request, new("A BeagleTerm window is connected to that host and carries the messages", new { reason = "window-open" }), ct);
                return false;
            }
        }
        // The id is no secret, and what a proof is made for.
        await RefuseAsync(client, request, new("Only a BeagleTerm window may carry messages between hosts",
            new { reason = "not-window", hostId = client.IsWindow ? Deliveries?.HostId() : null }), ct);
        return false;
    }

    private void TellCouriers(string method, Func<Courier, bool> which)
    {
        var line = JsonRpcProtocol.SerializeNotification(method, new { });
        foreach (var courier in _couriers.Values.Where(which)) _ = courier.Client.WriteLineAsync(line, CancellationToken.None);
    }

    /// <summary>The user gives this host an id of its own (<see cref="Posts.HostNotices.SameId"/>). Its couriers ask for it again.</summary>
    internal bool TakeNewHostId()
    {
        if (Mailboxes.IsFrozen || Deliveries is not { } store || !store.NewHostId()) return false;
        ServerLog.Log("delivery: this host has a new id");
        TellCouriers("delivery.hostChanged", _ => true);
        return true;
    }

    private string ClaimerOf(ServerClient client) => DaemonId + ":" + client.Id;

    private static bool IsPeerId(string? id) =>
        DeliveryStore.IsHostId(id) || (id is not null && id.StartsWith(DeliveryStore.OldHostPrefix, StringComparison.Ordinal)
            && id.Length > DeliveryStore.OldHostPrefix.Length && IsCleanToken(id, MaxHostChars));

    /// <summary>
    /// <c>delivery.courier {hosts?: [{hostId, label, exact, names, takes, given?, problem?}], phone?, proof?}</c> → <c>{hostId, daemonInstanceId, given}</c>: a window
    /// says it carries, and which hosts it is connected to now. Said again whenever that changes; the last one counts. <c>phone</c>: what the phone
    /// service of that window's computer will show as <c>proof</c>; only a window on it can say so.
    /// </summary>
    private async Task HandleCourier(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct)) return;
        if (Deliveries is not { } store || store.HostId() is not { } hostId)
        {
            await RefuseAsync(client, request, new("This host's session server cannot keep messages", new { reason = "not-saved" }), ct);
            return;
        }
        if (client.IsLocalWindow && request.GetStringParam("phone") is { } expected && Messaging.CourierProof.IsWellFormed(expected)) store.ExpectPhoneService(expected);
        if (request.GetParam("hosts") is { ValueKind: JsonValueKind.Array } hosts)
        {
            static List<string> Names(JsonElement h, string name) =>
                h.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
                    ? [.. a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                        .Where(n => n.Length > 0 && IsCleanToken(n, MaxHostChars)).Take(DeliveryStore.MaxNames)] : [];
            var reaches = new Dictionary<string, string?>(StringComparer.Ordinal);
            var peers = new List<DeliveryStore.Peer>();
            foreach (var h in hosts.EnumerateArray().Where(h => h.ValueKind == JsonValueKind.Object).Take(MaxHostsTold))
            {
                if (Str(h, "hostId") is not { } id || !IsPeerId(id) || Str(h, "label") is not { Length: > 0 } label || !IsCleanToken(label, MaxHostChars)) continue;
                reaches[id] = Str(h, "problem") is { } p && IsCleanToken(p, 32) ? p : null;
                peers.Add(new(id, label, Names(h, "exact"), Names(h, "names"), h.TryGetProperty("takes", out var t) && t.ValueKind == JsonValueKind.True, Shared: reaches[id] == "same-id",
                    Given: h.TryGetProperty("given", out var g) && g.ValueKind is JsonValueKind.True or JsonValueKind.False ? g.ValueKind == JsonValueKind.True : null));
            }
            var phone = !client.IsLocalWindow;
            _couriers[client.Id] = new Courier(client, reaches, phone);
            if (store.Seen(peers)) TellGiven();
            if (reaches.TryGetValue(hostId, out var clash)) SameIdElsewhere?.Invoke(clash == "same-id" ? peers.First(p => p.HostId == hostId).Label : null);
            if (client.IsFaulted) _couriers.TryRemove(client.Id, out _);
            CouriersChanged();
        }
        await client.ReplyAsync(request, new { hostId, daemonInstanceId = SessionServer.InstanceId, given = true }, ct);
    }

    private bool CourierGone(string clientId)
    {
        if (!_couriers.TryRemove(clientId, out _)) return false;
        CouriersChanged();
        if (Deliveries is not { } store) return true;
        lock (_ending)
            foreach (var item in store.Abandon(DaemonId + ":" + clientId)) Ended(item);
        TellGiven();
        return true;
    }

    /// <summary>An item ended: whoever waits for it is told there, else its sender gets a message.</summary>
    private void Ended(DeliveryStore.Item item)
    {
        LogEnd(item);
        if (IsGiven(item))
        {
            TellOfGiven(item);
            TellGiven();
            return;
        }
        if (_awaited.TryRemove(item.Id, out var waiting))
        {
            Deliveries?.Told(item.Id);
            waiting.TrySetResult(item);
            return;
        }
        if (item.State != DeliveryStore.Delivered) TellSender(item);
        // The message it told of can go now. One with no room for it is tried at the next sweep, not at once.
        if (IsDaemonNote(item) && !NoRoom(item)) _ = Task.Run(SweepNeverTakenOverAsync);
    }

    /// <summary><c>delivery.pending {toHost, afterSeq?, given?}</c> → <c>{floor, items: [{id, seq, after, kind, class, ageMs, body, actor, claim?}]}</c>, oldest
    /// first, a page; none when nothing is left. <c>claim</c>: it is handed over only once claimed. <c>given</c>: the courier also carries what the user gave.</summary>
    private async Task HandlePending(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct, carries: request.GetStringParam("toHost"))) return;
        // The daemon that takes over has the same list.
        if (Deliveries is not { } store || Mailboxes.IsFrozen || request.GetStringParam("toHost") is not { } to || !IsPeerId(to))
        {
            await RefuseAsync(client, request, new("Nothing can be read for that host", new { reason = Mailboxes.IsFrozen ? "upgrading" : "no-host" }), ct);
            return;
        }
        GiveUpOld();
        TellSenders();
        var afterSeq = request.GetParam("afterSeq") is { ValueKind: JsonValueKind.Number } q && q.TryGetInt64(out var read) ? read : 0;
        var (items, floor) = store.Pending(to, afterSeq, DaemonId, request.GetParam("given") is { ValueKind: JsonValueKind.True });
        var now = store.Now;
        await client.ReplyAsync(request, new
        {
            floor,
            items = items.Select(o => new
            {
                id = o.Item.Id, seq = o.Item.Seq, after = o.After, kind = o.Item.Kind, @class = o.Item.Class,
                ageMs = (long)Math.Max(0, (now - o.Item.CreatedAt).TotalMilliseconds), body = o.Item.Body, actor = o.Item.Actor,
                claim = o.Item.LiveFor is null && !IsGiven(o.Item) ? (bool?)null : true,
            }),
        }, ct);
    }

    /// <summary><c>delivery.claim {id, release?}</c> → <c>{granted}</c>: before (and when it was not, instead of) handing over an item to
    /// a daemon that cannot tell a repeat, or one that is wanted now; the latter is granted only while its caller waits.</summary>
    private async Task HandleClaim(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("id");
        var claims = request.GetParam("release") is not { ValueKind: JsonValueKind.True } && DeliveryStore.IsItemId(id);
        if (!await IsCourierAsync(client, request, ct, carries: claims ? Deliveries?.Get(id!)?.ToHost : null)) return;
        var granted = false;
        if (Deliveries is { } store && DeliveryStore.IsItemId(id) && _couriers.ContainsKey(client.Id))
            lock (_ending)
                granted = request.GetParam("release") is { ValueKind: JsonValueKind.True } ? store.Unclaim(id!, ClaimerOf(client))
                    : !Mailboxes.IsFrozen && (_awaited.ContainsKey(id!) || store.Get(id!) is { LiveFor: null }) && store.Claim(id!, ClaimerOf(client));
        // Its connection ended while it claimed: the cleanup may have run before the claim was written.
        if (granted && client.IsFaulted && Deliveries is { } late)
            lock (_ending)
                foreach (var item in late.Abandon(ClaimerOf(client))) Ended(item);
        if (granted && Deliveries?.Get(id!) is { } held && IsGiven(held)) TellGiven();
        await client.ReplyAsync(request, new { granted }, ct);
    }

    /// <summary><c>delivery.settle {id, outcome: {state, reason?, detail?, address?, processId?, messageId?}}</c> → <c>{settled}</c>. The state <c>failed</c>: the
    /// other daemon failed on this item and can take others (<see cref="DeliveryStore.Failed"/>).</summary>
    private async Task HandleSettle(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct)) return;
        if (Deliveries is not { } store || request.GetStringParam("id") is not { } id || !DeliveryStore.IsItemId(id)
            || request.GetParam("outcome") is not { ValueKind: JsonValueKind.Object } o
            || Str(o, "state") is not (DeliveryStore.Delivered or DeliveryStore.Refused or DeliveryStore.Uncertain or "failed") || OutcomeFrom(o) is not { } outcome)
        {
            await RefuseAsync(client, request, new("Invalid outcome", new { reason = "bad-outcome" }), ct);
            return;
        }
        // Also while handing over: the daemon that takes over reads it from the file.
        DeliveryStore.Item? item;
        lock (_ending)
            if ((item = outcome.State == "failed" ? store.Failed(id) : store.Settle(id, outcome)) is not null) Ended(item);
        if (item is null && store.Get(id) is { } still && IsGiven(still)) TellGiven();
        await client.ReplyAsync(request, new { settled = item is not null }, ct);
    }

    /// <summary>What another daemon answered, as a courier brings it: words from the fixed set, and nothing that is not an address.</summary>
    private static DeliveryStore.Outcome OutcomeFrom(JsonElement o)
    {
        string? Word(string name) => Str(o, name) is { } v && IsCleanToken(v, MaxAddressChars) ? v : null;
        var reason = Word("reason");
        return new(Str(o, "state")!, reason is null || RemoteReasons.ContainsKey(reason) || GivenReasons.ContainsKey(reason) ? reason : "refused", Detail(Str(o, "detail")),
            Word("address"), Word("processId"), Word("messageId"));
    }

    // ---- receiving -----------------------------------------------------------------------------

    /// <summary>
    /// <c>delivery.accept {toHost, from: {hostId, label}, floor, item}</c> → <c>{outcome}</c>: an item another host sent, carried by a window.
    /// An item that arrived before is answered as it was then. Not an answer, so it stays with its sender: <c>wrong-host</c>,
    /// <c>out-of-order</c> (the item it comes after never arrived here), <c>unsupported</c>, <c>not-saved</c>, <c>upgrading</c>,
    /// <c>starting</c> (the recipient is not here, and may still arrive). With <c>check: true</c> and no item → <c>{ready}</c>: whether an item
    /// could be taken and saved now, through the same lock and the same file, so that a courier knows whose fault a failure was.
    /// </summary>
    private async Task HandleAccept(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct, carries: request.GetParam("from") is { ValueKind: JsonValueKind.Object } origin ? Str(origin, "hostId") : null)) return;
        if (request.GetParam("check") is { ValueKind: JsonValueKind.True })
        {
            bool ready;
            lock (_accepting) ready = !Mailboxes.IsFrozen && Deliveries is { } s && s.HostId() == request.GetStringParam("toHost") && s.CanSave();
            await client.ReplyAsync(request, new { ready }, ct);
            return;
        }
        Mailboxes.Prune(CurrentAddress);
        var (arrival, refusal) = ArrivalOf(request);
        DeliveryStore.Outcome? outcome = null;
        if (arrival is not null)
            (outcome, refusal) = DeliveryKinds.Given.Contains(Str(arrival.Item, "kind")!) ? await AcceptGivenAsync(Deliveries!, arrival, ct) : Accept(client, Deliveries!, arrival);
        if (refusal is not null)
        {
            await RefuseAsync(client, request, refusal, ct);
            return;
        }
        await client.ReplyAsync(request, new { outcome }, ct);
    }

    /// <summary>An item another host sent, as a courier hands it over. Its kind is one of <see cref="DeliveryKinds"/>.</summary>
    private sealed record Arrival(string Origin, string Label, string Id, long Seq, long? Floor, JsonElement Item);

    private (Arrival? Arrival, Refusal? Refusal) ArrivalOf(JsonRpcRequest request)
    {
        static (Arrival?, Refusal?) No(string reason, string text) => (null, new(text, new { reason }));
        if (Deliveries is not { } store || store.HostId() is not { } self) return No("not-saved", "This host's session server cannot keep messages");
        if (request.GetStringParam("toHost") != self) return No("wrong-host", "That message is for another host");
        if (request.GetParam("from") is not { ValueKind: JsonValueKind.Object } from || Str(from, "hostId") is not { } origin || !DeliveryStore.IsHostId(origin)
            || Str(from, "label") is not { Length: > 0 } label || !IsCleanToken(label, MaxHostChars)
            || request.GetParam("item") is not { ValueKind: JsonValueKind.Object } item || Str(item, "id") is not { } id || !DeliveryStore.IsItemId(id)
            || !item.TryGetProperty("seq", out var seqEl) || !seqEl.TryGetInt64(out var seq))
            return No("bad-item", "Not a message from another host");
        if (Str(item, "kind") is not { } kind || (kind != DeliveryKinds.Message && !DeliveryKinds.Given.Contains(kind)) || Str(item, "class") != DeliveryStore.ClassRecord)
            return No("unsupported", "This host's session server does not know that kind of item; update BeagleTerm there");
        return (new(origin, label, id, seq, request.GetParam("floor") is { ValueKind: JsonValueKind.Number } f && f.TryGetInt64(out var floor) ? floor : null, item), null);
    }

    private (DeliveryStore.Outcome? Outcome, Refusal? Refusal) Accept(ServerClient client, DeliveryStore store, Arrival arrival)
    {
        static (DeliveryStore.Outcome?, Refusal?) No(string reason, string text) => (null, new(text, new { reason }));
        var (origin, label, id, seq, _, item) = arrival;
        lock (_accepting)
        {
            var (known, before) = store.OutcomeOf(origin, id);
            if (known is null) return No("not-saved", "This host's session server cannot read what it was handed before");
            if (known == true) return (before, null);
            if (Str(item, "after") is { } after && store.OutcomeOf(origin, after).Known != true)
                return No("out-of-order", "The message before it has not arrived");

            var outcome = Take(store, origin, label, id, seq, item, client, out var saved);
            if (outcome is null) return No(saved, saved switch
            {
                "upgrading" => "This host's session server is handing over to a newer one",
                "starting" => "This host's session server is still taking over its terminals",
                _ => "This host's session server could not save the message",
            });
            if (arrival.Floor is { } floor) store.Forget(origin, floor);
            ServerLog.Log($"delivery: {id} from {label} {outcome.State}{(outcome.Address is { } a ? " to " + a : "")}{(outcome.Reason is { } r ? " reason=" + r : "")}");
            return (outcome, null);
        }
    }

    /// <summary>Delivers or refuses an item that never arrived before, and records which; null when that could not be saved (<paramref name="why"/>).</summary>
    private DeliveryStore.Outcome? Take(DeliveryStore store, string origin, string label, string id, long seq, JsonElement item, ServerClient client, out string why)
    {
        why = "not-saved";
        DeliveryStore.Outcome? Refuse(string reason, string? detail = null)
        {
            var refused = new DeliveryStore.Outcome(DeliveryStore.Refused, reason, detail);
            return store.Remember(DeliveryStore.TakenAs(origin, id, seq, refused)) ? refused : null;
        }
        if (!item.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object || !item.TryGetProperty("actor", out var actor)
            || actor.ValueKind != JsonValueKind.Object || Str(body, "text") is not { } text || text.Length > ProcessMailboxes.MaxTextChars)
            return Refuse("too-large");
        if (Str(body, "to") is not { Length: > 0 } to || to is "*" or "all" || to[0] == '@' || IsRemoteAddress(to) || to == SelfAddress) return Refuse("remote-address");
        string? Clean(JsonElement o, string name, int max = MaxAddressChars) => Str(o, name) is { Length: > 0 } v && IsCleanToken(v, max) ? v : null;
        if (Clean(actor, "address") is not { } address) return Refuse("refused");

        var sender = new ProcessMailboxes.Sender(label + "/" + address, Clean(actor, "processId"), Clean(actor, "paneId"), Clean(actor, "name"), client.Id,
            Host: label, Label: Clean(actor, "label", MaxLabelChars), Verified: actor.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True, HostId: origin);
        var age = item.TryGetProperty("ageMs", out var ms) && ms.TryGetInt64(out var n) ? TimeSpan.FromMilliseconds(Math.Clamp(n, 0, (long)DeliveryStore.OfferedFor.TotalMilliseconds)) : TimeSpan.Zero;
        ProcessMailboxes.Message Mail((string Address, string ProcessId) at) =>
            new(id, Clean(body, "thread", MaxThreadChars) ?? id, Clean(body, "replyTo", MaxThreadChars), sender, at.Address, at.ProcessId, text, "mailbox", store.Now - age);

        var settled = Settled(); // before the process is looked for
        // By id first: the process, the one that resumed its agent, or mail kept for that. Else by name, among those that run.
        var process = Resolve(to)?.Id ?? (to[0] == '%' ? null : to);
        // BeagleTerm's own note is for that process or whoever went on with its conversation, never for one that has its id as a name.
        var note = address == "beagleterm" && sender.ProcessId is null;
        if (process == to && !note && Resolve(to) is null)
        {
            var (peers, error) = ResolveRecipients([to], sender: null);
            if (error is null) process = peers[0].Id;
            else if (ReasonOf(error) == "ambiguous") return Refuse("ambiguous", CandidatesOf(error));
        }
        DeliveryStore.Outcome? Nobody(out string reason)
        {
            reason = settled ? "not-saved" : "starting";
            return reason == "starting" ? null : Refuse("no-recipient");
        }
        if (process is null) return Nobody(out why);

        // The answer is saved with the message, so it is made first: the address it goes by is the one it is found at.
        var found = Resolve(process) ?? Resolve(store.SuccessorOf(process));
        var delivered = new DeliveryStore.Outcome(DeliveryStore.Delivered, Address: found?.Address ?? process, ProcessId: found?.Id ?? process, MessageId: id);
        var taken = DeliveryStore.TakenAs(origin, id, seq, delivered);
        switch (MailProcess(store, process, at => Mail(at) with { MakesRoom = note }, taken, out _))
        {
            case ProcessMailboxes.EnqueueResult.Ok: return delivered;
            case ProcessMailboxes.EnqueueResult.Duplicate: return store.Remember(taken) ? delivered : null;
            case ProcessMailboxes.EnqueueResult.MailboxFull: return Refuse("mailbox-full");
            case ProcessMailboxes.EnqueueResult.StoreFull: return Refuse("store-full");
            case ProcessMailboxes.EnqueueResult.Upgrading: why = "upgrading"; return null;
            case ProcessMailboxes.EnqueueResult.NotSaved: return null;
            default: return Nobody(out why);
        }
    }

    private static string? ReasonOf(Refusal r) => Str(JsonSerializer.SerializeToElement(r.Data), "reason");

    private static string? CandidatesOf(Refusal r) =>
        JsonSerializer.SerializeToElement(r.Data).TryGetProperty("candidates", out var c) && c.ValueKind == JsonValueKind.Array
            ? string.Join(", ", c.EnumerateArray().Take(16).Select(e => e.GetString())) : null;
}
