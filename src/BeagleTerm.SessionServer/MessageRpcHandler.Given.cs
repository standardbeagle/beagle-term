using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the user gives for a host that is away (docs/features/process-messaging.md, "Answers and settings"; tests/Statewalk/models/outbox-answer.kdl and
/// outbox-setting.kdl): an answer to a question, the name of a desktop, a project's pin. The daemon of the computer they are at saves it
/// (<c>delivery.give</c>), the courier carries it as it carries messages, and the daemon it is for judges it (<see cref="AcceptGivenAsync"/>).
///
/// <list type="bullet">
/// <item><b>Which kinds.</b> <see cref="DeliveryKinds"/>, checked here when one is saved and again where it arrives.</item>
/// <item><b>Who may give.</b> The user's window on this computer; the phone service for a paired device, and only answers.</item>
/// <item><b>What was meant.</b> An answer names the version of the question the user read, a setting the value they saw. The daemon it is for applies it only
/// while that is still so. No clock decides.</item>
/// <item><b>The user knows.</b> Every window and device sees what waits, what is in a courier's hand and what became of it
/// (<c>delivery.given</c>); what did not arrive is in the Inbox too.</item>
/// <item><b>Never changed.</b> A text that looks like it holds a secret is refused, not altered, and nothing is kept.</item>
/// </list>
/// </summary>
internal sealed partial class MessageRpcHandler
{
    private const int MaxGivenKeyChars = Projects.ProjectRpcHandler.MaxKeyChars;
    private const int MaxTitleChars = 200;

    /// <summary>Why something the user gave did not arrive, for them. Reasons of <see cref="PostRpcHandler.Closed"/> and of <see cref="SettingResult"/>.</summary>
    internal static readonly IReadOnlyDictionary<string, string> GivenReasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["answered"] = "It was answered elsewhere first",
        ["dismissed"] = "The question was dismissed there",
        ["withdrawn"] = "The agent took the question back",
        ["superseded"] = "The question changed after you read it",
        ["expired"] = "The question no longer takes an answer",
        ["poster-gone"] = "The terminal that asked has ended",
        ["not-found"] = "It does not exist there any more",
        ["not-a-question"] = "It does not take an answer",
        [PostRpcHandler.OnlyLive] = "It takes an answer only while its computer is connected",
        ["no-action"] = "The question no longer has that choice",
        ["bad-answer"] = "The answer does not fit the question",
        ["queue-full"] = "The terminal that asked was not taking answers",
        ["undelivered"] = "The terminal that asked did not take it",
        ["too-large"] = "The answer is too large",
        ["changed"] = "It was changed on that computer after you saw it, so that computer's value stays",
        [DeliveryStore.Revoked] = "It came from a device you removed, and may have arrived before that",
        [DeliveryStore.Failing] = "The BeagleTerm there failed on it every time, so it may or may not have arrived",
    };

    internal enum SettingState { Applied, Changed, NotFound, NotSaved }

    /// <param name="Now">The host's own value, when it is not the one the user saw.</param>
    internal readonly record struct SettingResult(SettingState State, string? Now = null);

    /// <summary>Gives an answer to a post here (<see cref="PostRpcHandler.AnswerAsync"/>); null where this daemon has no posts.</summary>
    internal Func<PostRpcHandler.UserAnswer, CancellationToken, Task<PostRpcHandler.AnswerResult>>? GiveAnswer { get; set; }

    /// <summary>Changes a setting here if its value is one of those the user saw, or is already the one they want: (kind, key, seen, value).</summary>
    internal Func<string, string, IReadOnlyList<string>, string, SettingResult>? ApplySetting { get; set; }

    internal sealed record GivenEnd(string Id, string? Title, string Body);

    /// <summary>Tells the user how something they gave ended; a null title takes that back. False: it could not be written.</summary>
    internal Func<GivenEnd, bool>? GivenEnded { get; set; }

    private readonly SemaphoreSlim _givenGate = new(1, 1);
    private readonly ConcurrentDictionary<string, (ServerClient Client, bool Phone)> _givenTo = new(StringComparer.Ordinal);
    private readonly object _givenTelling = new();
    private long _givenRev;
    /// <summary>Devices the user removed: an answer that was on its way here as they did is not kept.</summary>
    private readonly ConcurrentDictionary<string, bool> _removedDevices = new(StringComparer.Ordinal);

    private void RegisterGiven()
    {
        Register("delivery.give", RpcWork.Plumbing, HandleGive);
        Register("delivery.takeBack", RpcWork.Plumbing, HandleTakeBack);
        Register("delivery.given", RpcWork.Plumbing, HandleGivenList);
        Register("delivery.cancelDevice", RpcWork.Plumbing, HandleCancelDevice);
        // Answers and settings for a host that is away are kept, and applied if they still stand.
        Feature("delivery.given.v1");
    }

    /// <summary>Of those <see cref="IsCourierAsync"/> lets through, the one that is not the window here: it gives and sees answers only.</summary>
    private static bool IsPhone(ServerClient client) => !client.IsLocalWindow;

    private static bool IsGiven(DeliveryStore.Item item) => item.Kind != DeliveryStore.KindMessage;

    // ---- giving --------------------------------------------------------------------------------

    private static Refusal NotGiven(string reason, string text, object? item = null) => new(text, new { reason, item });

    /// <summary><c>delivery.give {id, host, kind, to, title?, data, device?}</c> → <c>{item}</c>. <c>id</c> is the caller's own, so that
    /// asking twice gives once, also when the first try went to the host itself.</summary>
    private async Task HandleGive(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct)) return;
        var phone = IsPhone(client);
        var (item, refusal) = Give(request, phone);
        if (refusal is not null)
        {
            await RefuseAsync(client, request, refusal, ct);
            return;
        }
        ServerLog.Log($"delivery: {item!.Id} {item.Kind} for {item.ToHost} waits");
        NotifyCouriers(item.ToHost);
        TellGiven();
        await client.ReplyAsync(request, new { item = GivenWire(new(item, false)) }, ct);
    }

    private (DeliveryStore.Item? Item, Refusal? Refusal) Give(JsonRpcRequest request, bool phone)
    {
        static (DeliveryStore.Item?, Refusal?) No(string reason, string text, object? item = null) => (null, NotGiven(reason, text, item));
        if (request.GetStringParam("kind") is not { } kind || !DeliveryKinds.Given.Contains(kind))
            return No("unsupported", "That is not kept for a computer that is away");
        if (phone && !DeliveryKinds.ForDevices(kind)) return No("not-for-devices", "Only the BeagleTerm window on your computer can change that");
        if (request.GetStringParam("id") is not { } id || !DeliveryStore.IsItemId(id) || request.GetStringParam("host") is not { Length: > 0 and <= MaxHostChars } name
            || request.GetStringParam("to") is not { Length: > 0 } to || !IsCleanToken(to, MaxGivenKeyChars))
            return No("bad-request", "That could not be read");
        var device = request.GetStringParam("device");
        if (phone && (device is null || !IsCleanToken(device, MaxAddressChars))) return No("bad-request", "That could not be read");

        JsonElement? data = DeliveryKinds.IsSetting(kind)
            ? SettingOf(kind, request.GetParam("data"))?.ToJson()
            : AnswerOf(to, request.GetParam("data")) is null ? null : request.GetParam("data");
        if (data is not { } given) return No("bad-request", "That could not be read");
        if (HoldsSecret(given, null))
            return No("looks-secret", "Not sent, the computer is away. This looks like it holds a password or a key, and those are never saved for later. Send it when the computer is connected");

        if (Deliveries is not { } store) return No("not-saved", "Not sent: this computer's session server could not save it");
        // Handing over to a newer daemon: what is saved now could miss the courier's last look at the list here.
        if (Mailboxes.IsFrozen) return No("upgrading", "Not sent: this computer's session server is being upgraded. Try again in a few seconds");
        var (host, why) = HostNamed(store, name);
        if (host is null || host.HostId == store.HostId())
            return No(why ?? "no-host", "Not sent: this computer's session server does not know that computer yet. Connect to it once");
        if (!host.Takes) return No("old-host", $"Not sent: {host.Label} is away, and the BeagleTerm there is too old to take it later");

        var title = request.GetStringParam("title") is { Length: > 0 } t ? Secrets.SecretText.Redact(Shorten(Detail(t)!, MaxTitleChars)) : "";
        lock (_ending)
        {
            if (device is not null && _removedDevices.ContainsKey(device)) return No("not-for-devices", "This device was removed");
            var (item, reason) = store.Give(id, host.HostId, kind, new(to, title, null, null, Data: given),
                new("user", null, null, null, null, Verified: true, phone ? ClientKinds.Web : ClientKinds.Desktop, phone ? device : null));
            return reason switch
            {
                null => (item, null),
                DeliveryStore.AlreadyWaiting => No(reason, $"You answered this already. The answer waits until {host.Label} is connected",
                    GivenWire(new(item!, store.WasHanded(item!.Id)))),
                "not-saved" => No(reason, "Not sent: this computer's session server could not save it (its disk is full or cannot be written)"),
                _ => No(reason, $"Not sent: too much already waits for {host.Label}"),
            };
        }
    }

    private static DeliveryStore.Setting? SettingOf(string kind, JsonElement? data) =>
        DeliveryStore.Setting.From(data) is { Seen.Count: > 0 } s && (kind == DeliveryKinds.ProjectPin
            ? s.Value is "true" or "false"
            : !string.IsNullOrWhiteSpace(s.Value) && IsCleanToken(s.Value, DesktopRpcHandler.MaxNameChars)
              && s.Seen.All(n => n.Length <= DesktopRpcHandler.MaxNameChars)) ? s : null;

    /// <summary>
    /// An answer as it is kept and handed over: <c>{seen, choices?, text?, actionId?, values?, label?}</c>. Null when it is none. Without the version the user
    /// read (<c>seen</c>) nobody could tell whether the question still stands. A piece of an answer, and an answer to a program's round, are none.
    /// </summary>
    private static PostRpcHandler.UserAnswer? AnswerOf(string post, JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d || Str(d, "seen") is not { Length: <= 40 } s
            || !DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var seen)) return null;
        JsonElement? values = null;
        List<string> choices = [];
        string? text = null, action = null;
        foreach (var p in d.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.Null) continue;
            switch (p.Name)
            {
                case "seen": break;
                case "label" when p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length <= MaxTitleChars: break;
                case "text" when p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length <= PostAsks.MaxTextChars: text = p.Value.GetString(); break;
                case "actionId" when p.Value.ValueKind == JsonValueKind.String && Surfaces.SurfaceRpcHandler.IsCleanId(p.Value.GetString()): action = p.Value.GetString(); break;
                case "values" when p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                                   && System.Text.Encoding.UTF8.GetByteCount(p.Value.GetRawText()) <= Surfaces.SurfaceStore.MaxValuesBytes: values = p.Value; break;
                case "choices" when p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() <= PostAsks.MaxOptions
                                    && p.Value.EnumerateArray().All(c => c.ValueKind == JsonValueKind.String && c.GetString()!.Length is > 0 and <= PostAsks.MaxOptionIdChars):
                    choices = [.. p.Value.EnumerateArray().Select(c => c.GetString()!)]; break;
                default: return null;
            }
        }
        return new(post, action, values, choices, text, seen.ToUniversalTime());
    }

    private static bool HoldsSecret(JsonElement value, string? name) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(p => HoldsSecret(p.Value, p.Name)),
        JsonValueKind.Array => value.EnumerateArray().Any(e => HoldsSecret(e, name)),
        JsonValueKind.String => value.GetString()! is var s && (ScreenRedactor.HoldsCredential(s) || (name is not null && ScreenRedactor.HoldsCredential($"{name}={s}"))),
        _ => false,
    };

    // ---- taking back ---------------------------------------------------------------------------

    /// <summary><c>delivery.takeBack {id}</c> → <c>{takenBack: true}</c>: only what no courier ever had. One that has it in hand, or had it, may have handed it over.</summary>
    private async Task HandleTakeBack(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct)) return;
        var phone = IsPhone(client);
        Refusal? refusal = null;
        lock (_ending)
        {
            if (request.GetStringParam("id") is not { } id || !DeliveryStore.IsItemId(id) || Deliveries?.Get(id) is not { } item || !IsGiven(item)
                || (phone && !DeliveryKinds.ForDevices(item.Kind)))
                refusal = NotGiven("not-found", "It does not wait here any more");
            else if (Mailboxes.IsFrozen) refusal = NotGiven("upgrading", "This computer's session server is being upgraded. Try again in a few seconds");
            else if (Deliveries.TakeBack(id)) ServerLog.Log($"delivery: {id} taken back");
            else refusal = Deliveries.Get(id) is { IsSettled: true } ended
                ? NotGiven("settled", ended.State == DeliveryStore.Delivered ? "It has arrived already" : "It did not arrive", GivenWire(new(ended, true)))
                : NotGiven("in-hand", "It is being handed over, so it may be there already");
        }
        if (refusal is not null)
        {
            await RefuseAsync(client, request, refusal, ct);
            return;
        }
        TellGiven();
        await client.ReplyAsync(request, new { takenBack = true }, ct);
    }

    /// <summary><c>delivery.cancelDevice {device}</c> → <c>{cancelled, uncertain}</c>: the user removed a paired device. Nothing it gave is handed over from here on.</summary>
    private async Task HandleCancelDevice(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct)) return;
        if (request.GetStringParam("device") is not { Length: > 0 } device || !IsCleanToken(device, MaxAddressChars))
        {
            await RefuseAsync(client, request, NotGiven("bad-request", "That could not be read"), ct);
            return;
        }
        var (gone, uncertain) = (0, 0);
        lock (_ending)
        {
            _removedDevices[device] = true;
            if (Deliveries?.CancelDevice(device) is { } result)
            {
                (gone, uncertain) = (result.Gone, result.Uncertain.Count);
                foreach (var item in result.Uncertain) Ended(item);
            }
        }
        if (gone + uncertain > 0) ServerLog.Log($"delivery: a device was removed; {gone} of its answers taken back, {uncertain} may have arrived");
        TellGiven();
        await client.ReplyAsync(request, new { cancelled = gone, uncertain }, ct);
    }

    // ---- what the user sees --------------------------------------------------------------------

    /// <summary><c>delivery.given {subscribe?}</c> → <c>{rev, items}</c>, and with <c>subscribe</c> every change after it as <c>delivery.givenChanged</c>, whole each time.</summary>
    private async Task HandleGivenList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await IsCourierAsync(client, request, ct)) return;
        var phone = IsPhone(client);
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            _givenTo[client.Id] = (client, phone);
            if (client.IsFaulted) _givenTo.TryRemove(client.Id, out _);
        }
        object list;
        lock (_givenTelling) list = GivenList(phone, _givenRev);
        await client.ReplyAsync(request, list, ct);
    }

    private object GivenList(bool phone, long rev) => new
    {
        daemonInstanceId = DaemonId,
        rev,
        items = (Deliveries?.GivenItems() ?? []).Where(g => !phone || DeliveryKinds.ForDevices(g.Item.Kind)).Select(GivenWire).ToArray(),
    };

    private void TellGiven()
    {
        lock (_givenTelling)
        {
            _givenRev++;
            foreach (var group in _givenTo.Values.GroupBy(t => t.Phone))
            {
                var line = JsonRpcProtocol.SerializeNotification("delivery.givenChanged", GivenList(group.Key, _givenRev));
                foreach (var (client, _) in group) _ = client.WriteLineAsync(line, CancellationToken.None);
            }
        }
    }

    private object GivenWire(DeliveryStore.GivenItem g)
    {
        var item = g.Item;
        var host = Deliveries?.PeerOf(item.ToHost);
        var answer = item.Kind == DeliveryKinds.Answer ? AnswerOf(item.Body.To, item.Body.Data) : null;
        var state = item.State switch
        {
            DeliveryStore.Queued => g.Handed ? "maybe" : "waiting",
            DeliveryStore.Sent => "in-hand",
            var ended => ended,
        };
        return new
        {
            id = item.Id, kind = item.Kind, to = item.Body.To, title = item.Body.Text, host = host?.Label ?? item.ToHost, hostNames = host?.Exact ?? [],
            state, reason = item.Outcome?.Reason, now = item.Outcome?.Detail, note = item.IsSettled && item.State != DeliveryStore.Delivered ? WhyNot(item) : null,
            needsUpdate = state == "waiting" && host is { NeedsUpdate: true },
            on = item.Actor.On, at = item.CreatedAt, settledAt = item.SettledAt,
            choices = answer?.Choices, text = answer?.Text, actionId = answer?.ActionId,
            label = item.Body.Data is { } d ? Str(d, "label") : null,
            value = DeliveryStore.Setting.From(item.Body.Data)?.Value,
        };
    }

    private static string WhyNot(DeliveryStore.Item item) =>
        item.State == DeliveryStore.Expired ? $"The computer was not connected for {DeliveryStore.OfferedFor.TotalDays:0} days, so it is not sent any more"
        : GivenReasons.GetValueOrDefault(item.Outcome?.Reason ?? "", RemoteReasons.GetValueOrDefault(item.Outcome?.Reason ?? "refused", RemoteReasons["refused"]));

    /// <summary>Something the user gave ended. Arrived: an earlier notice that it had not is taken back. Else they are told, once it is written.</summary>
    private void TellOfGiven(DeliveryStore.Item item)
    {
        if (item.State == DeliveryStore.Delivered) { GivenEnded?.Invoke(new(item.Id, null, "")); return; }
        var host = Deliveries?.PeerOf(item.ToHost)?.Label ?? item.ToHost;
        var about = item.Body.Text is { Length: > 0 } t ? $"\"{t}\"" : "a question";
        var may = item.State == DeliveryStore.Uncertain;
        var title = item.Kind switch
        {
            DeliveryKinds.Answer when may => "An answer may not have arrived",
            DeliveryKinds.Answer => "Your answer came too late",
            _ => may ? "A change may not have been made" : "Your change was not made",
        };
        var what = item.Kind switch
        {
            DeliveryKinds.Answer => $"Your answer to {about} on {host}",
            DeliveryKinds.DesktopName => $"The new name for the desktop {about} on {host}, \"{DeliveryStore.Setting.From(item.Body.Data)?.Value}\"",
            _ => $"{(DeliveryStore.Setting.From(item.Body.Data)?.Value == "true" ? "Pinning" : "Unpinning")} the project {about} on {host}",
        };
        var now = item.Outcome is { Reason: "changed", Detail: { Length: > 0 } d } ? $" It is \"{d}\" there." : "";
        if (GivenEnded?.Invoke(new(item.Id, title, $"{what}: {WhyNot(item)}.{now}")) == true) Deliveries?.Told(item.Id);
    }

    // ---- receiving -----------------------------------------------------------------------------

    /// <summary>
    /// What a user gave on another computer, carried here. Judged by this daemon as it is now, through the code a live one takes, one at a time, and answered as before
    /// when it comes again. Not an answer, so it stays with its sender: as for a message (<see cref="HandleAccept"/>).
    /// </summary>
    private async Task<(DeliveryStore.Outcome? Outcome, Refusal? Refusal)> AcceptGivenAsync(DeliveryStore store, Arrival a, CancellationToken ct)
    {
        static (DeliveryStore.Outcome?, Refusal?) No(string reason, string text) => (null, new(text, new { reason }));
        await _givenGate.WaitAsync(ct);
        try
        {
            if (Mailboxes.IsFrozen) return No("upgrading", "This host's session server is handing over to a newer one");
            var (known, before) = store.OutcomeOf(a.Origin, a.Id);
            if (known is null) return No("not-saved", "This host's session server cannot read what it was handed before");
            if (known == true) return (before, null);
            if (Str(a.Item, "after") is { } after && store.OutcomeOf(a.Origin, after).Known != true)
                return No("out-of-order", "The change before it has not arrived");

            var kind = Str(a.Item, "kind")!;
            var body = a.Item.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
            var to = body.ValueKind == JsonValueKind.Object && Str(body, "to") is { Length: > 0 } t && IsCleanToken(t, MaxGivenKeyChars) ? t : null;
            JsonElement? data = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("data", out var d) ? d : null;
            DeliveryStore.Outcome outcome;
            if (kind == DeliveryKinds.Answer && to is not null && AnswerOf(to, data) is { } answer && GiveAnswer is { } give)
            {
                var on = a.Item.TryGetProperty("actor", out var actor) && actor.ValueKind == JsonValueKind.Object && Str(actor, "on") == ClientKinds.Web ? ClientKinds.Web : ClientKinds.Desktop;
                PostRpcHandler.AnswerResult result;
                // It saves its own outcome, in the commit that gives the answer.
                using (PostStore.ActAs(on))
                    result = await give(answer with { Id = a.Id, Origin = a.Origin, Seq = a.Seq, Starting = !Settled() }, ct);
                if (result.Reason is PostRpcHandler.NotSaved) return No("not-saved", "This host's session server could not save the answer");
                if (result.Reason is PostRpcHandler.StillStarting) return No("starting", "This host's session server is still taking over its terminals");
                outcome = result.Via is not null ? new(DeliveryStore.Delivered) : new(DeliveryStore.Refused, result.Reason);
            }
            else
            {
                if (to is null || SettingOf(kind, data) is not { } setting) outcome = new(DeliveryStore.Refused, "bad-answer");
                else if (ApplySetting is null) return No("unsupported", "This host's session server does not know that setting");
                else
                {
                    var result = ApplySetting(kind, to, setting.Seen, setting.Value);
                    if (result.State == SettingState.NotSaved) return No("not-saved", "This host's session server could not save the setting");
                    outcome = result.State switch
                    {
                        SettingState.Applied => new(DeliveryStore.Delivered),
                        SettingState.NotFound => new(DeliveryStore.Refused, "not-found"),
                        _ => new(DeliveryStore.Refused, "changed", Detail(result.Now)),
                    };
                }
                // Applied and not remembered: it comes again, and finds the value it wants.
                if (!store.Remember(DeliveryStore.TakenAs(a.Origin, a.Id, a.Seq, outcome))) return No("not-saved", "This host's session server could not save the answer");
            }
            if (a.Floor is { } floor) store.Forget(a.Origin, floor);
            ServerLog.Log($"delivery: {a.Id} {kind} from {a.Label} {outcome.State}{(outcome.Reason is { } r ? " reason=" + r : "")}");
            return (outcome, null);
        }
        finally { _givenGate.Release(); }
    }
}
