using System.Text.Json;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/outbox-courier.kdl. Bindings: send / sendNext = msg.send; hand* = delivery.accept of the item as delivery.pending
/// gives it, or as it was listed before once it is settled, then delivery.settle unless the courier stops (handCut).
/// Observed: msg.status as the lead, and msg.recv {peek: true} as the mate.
/// </summary>
sealed class OutboxCourierDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "two-hosts-and-a-courier";

    private readonly OutboxHosts _hosts = new(directory);
    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement> _listed = new(StringComparer.Ordinal);
    private Peer? _window;

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        // The sending daemon has heard of the other host once; the window is gone again.
        var window = _hosts.Near.NewPeer();
        var refused = await _hosts.IntroduceAsync(window);
        _hosts.Near.Messages.CleanupClient(window.Client.Id);
        return refused;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "connects":
                return await _hosts.IntroduceAsync(_window = _hosts.Near.NewPeer()) ?? Reply.Done();
            case "goes":
                _hosts.Near.Messages.CleanupClient(_window!.Client.Id);
                _window = null;
                return Reply.Done();
            case "senderRestarts":
                _hosts.RestartNear();
                return Reply.Done();
            case "receiverRestarts":
                _hosts.RestartFar();
                return Reply.Done();
            case "send" or "sendNext":
            {
                var (id, refused) = await _hosts.SendAsync(r.Instance!);
                if (id is not null) _ids[r.Instance!] = id;
                return refused ?? Reply.Done();
            }
            case "hand" or "handCut" or "handNext" or "handNextCut":
            {
                // Nobody is the courier: what asks for the list is not a window.
                if (_window is null) return await _hosts.AskAsNobodyAsync();
                var id = _ids[r.Instance!];
                // Settled: another courier still has it from the list it read before.
                if (await _hosts.ListAsync(_window, id) is { } item) _listed[id] = item;
                else if (!_listed.ContainsKey(id)) return Reply.Fault("the item is not on offer");
                var (outcome, refused) = await _hosts.HandAsync(_listed[id]);
                if (refused is not null) return refused;
                if (r.Action is "handCut" or "handNextCut") return Reply.Done();
                return await _hosts.ReportAsync(_window!, id, outcome) ?? Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Courier") return Reply.Ok(_window is null ? "Away" : "Connected");
        if (machine == "Daemons") return Reply.Ok("Serving");
        if (!_ids.TryGetValue(instance, out var id)) return Reply.Ok("Unsent");
        var there = await _hosts.CountAsync(instance);
        if (there > 1) return Reply.Ok("Twice");
        if (instance == "m2" && there == 1 && await _hosts.CountAsync("m1") == 0) return Reply.Ok("Early");
        return Reply.Ok((there, await _hosts.StatusAsync(id)) switch
        {
            (0, "queued") => "Queued",
            (1, "queued") => "Arrived",
            (1, "delivered") => "Delivered",
            var (n, status) => $"Other({n} there, {status})",
        });
    }
}

/// <summary>
/// models/outbox-old-receiver.kdl. Bindings: list = delivery.pending; claim / claimLate = delivery.claim; relay = msg.relay on the
/// receiving daemon; report = delivery.settle; goes = the courier's connection to the sending daemon ends
/// (MessageRpcHandler.CleanupClient). Observed: the item's row in the sender's file, and the mate's mailbox.
/// </summary>
sealed class OutboxOldReceiverDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "an-old-host-and-two-couriers";
    private const string Text = "statewalk";

    private sealed class Courier
    {
        public required Peer Window;
        public string State = "Idle";
        public JsonElement Item, Outcome;
    }

    private readonly OutboxHosts _hosts = new(directory, oldReceiver: true);
    private readonly Dictionary<string, Courier> _couriers = new(StringComparer.Ordinal);
    private string _id = "";

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        foreach (var name in new[] { "a", "b" })
        {
            _couriers[name] = new Courier { Window = _hosts.Near.NewPeer() };
            if (await _hosts.IntroduceAsync(_couriers[name].Window) is { } no) return no;
        }
        var (id, refused) = await _hosts.SendAsync(Text);
        _id = id ?? "";
        return refused;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        if (r.Action == "senderRestarts")
        {
            _hosts.RestartNear();
            return Reply.Done();
        }
        var courier = _couriers[r.Instance!];
        switch (r.Action)
        {
            case "list":
                if (await _hosts.ListAsync(courier.Window, _id) is not { } item) return Reply.Fault("the item is not on offer");
                (courier.Item, courier.State) = (item, "Listed");
                return Reply.Done();
            case "claim" or "claimLate":
            {
                var frame = await Rpc.CallAsync(_hosts.Near.Messages, courier.Window, "delivery.claim", new() { ["window"] = true, ["id"] = _id });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                courier.State = frame.GetProperty("result").GetProperty("granted").GetBoolean() ? "Claimed" : "Denied";
                return Reply.Done();
            }
            case "relay":
            {
                var (outcome, refused) = await _hosts.RelayAsync(courier.Item);
                if (refused is not null) return refused;
                (courier.Outcome, courier.State) = (outcome, "Relayed");
                return Reply.Done();
            }
            case "report":
                if (await _hosts.ReportAsync(courier.Window, _id, courier.Outcome) is { } no) return no;
                courier.State = "Done";
                return Reply.Done();
            case "goes":
                _hosts.Near.Messages.CleanupClient(courier.Window.Client.Id);
                courier.State = "Gone";
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine switch
    {
        "Courier" => _couriers[instance].State,
        "Mate" => await _hosts.CountAsync(Text) switch { 0 => "None", 1 => "One", _ => "Two" },
        _ => _hosts.StoredState(_id) switch { "queued" => "Waiting", "sent" => "Sent", "delivered" => "Delivered", "uncertain" => "Uncertain", var s => $"Other({s})" },
    });
}

/// <summary>
/// models/outbox-two-couriers.kdl. Bindings: list = delivery.pending; handFirst / handRepeat = delivery.accept; report =
/// delivery.settle; goes = the courier does nothing more. Observed: msg.status as the lead, and the mate's mailbox.
/// </summary>
sealed class OutboxTwoCouriersDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "two-couriers-one-message";
    private const string Text = "statewalk";

    private readonly OutboxHosts _hosts = new(directory);
    private readonly Dictionary<string, (Peer Window, string State, JsonElement Held)> _couriers = new(StringComparer.Ordinal);
    private string _id = "";

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        foreach (var name in new[] { "a", "b" })
        {
            _couriers[name] = (_hosts.Near.NewPeer(), "Idle", default);
            if (await _hosts.IntroduceAsync(_couriers[name].Window) is { } no) return no;
        }
        var (id, refused) = await _hosts.SendAsync(Text);
        _id = id ?? "";
        return refused;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var courier = _couriers[r.Instance!];
        switch (r.Action)
        {
            case "list":
                if (await _hosts.ListAsync(courier.Window, _id) is not { } item) return Reply.Fault("the item is not on offer");
                _couriers[r.Instance!] = (courier.Window, "Listed", item);
                return Reply.Done();
            case "handFirst" or "handRepeat":
            {
                var (outcome, refused) = await _hosts.HandAsync(courier.Held);
                if (refused is not null) return refused;
                _couriers[r.Instance!] = (courier.Window, "Handed", outcome);
                return Reply.Done();
            }
            case "report":
                if (await _hosts.ReportAsync(courier.Window, _id, courier.Held) is { } no) return no;
                _couriers[r.Instance!] = (courier.Window, "Reported", default);
                return Reply.Done();
            case "goes":
                _hosts.Near.Messages.CleanupClient(courier.Window.Client.Id);
                _couriers[r.Instance!] = (courier.Window, "Gone", default);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine switch
    {
        "Courier" => _couriers[instance].State,
        "Mate" => await _hosts.CountAsync(Text) switch { 0 => "None", 1 => "One", _ => "Two" },
        _ => await _hosts.StatusAsync(_id) switch { "queued" => "Waiting", "delivered" => "Delivered", var s => $"Other({s})" },
    });
}

/// <summary>
/// models/outbox-drain.kdl. Bindings: hand* = delivery.accept, and delivery.settle unless the courier stops; refuse = the same while the
/// mate's terminal does not run; giveUp = the test clock passes the first message's 90 days (the second was sent two days later);
/// list / listFree = delivery.pending; forgets = the first message goes from the receiving daemon's file, and the daemon
/// starts again over it. Observed: msg.status as the lead, the receiver's record of ids in its file, the mate's mailbox.
/// </summary>
sealed class OutboxDrainDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "two-conversations";

    private readonly OutboxHosts _hosts = new(directory);
    private Peer _window = null!;
    private string _first = "", _second = "", _bad = "", _next = "";
    private bool _failed, _later;
    private readonly Dictionary<string, string> _ended = new(StringComparer.Ordinal);
    private JsonElement? _listed;
    private bool _had, _forgot;

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        _window = _hosts.Near.NewPeer();
        if (await _hosts.IntroduceAsync(_window) is { } no) return no;
        var (first, refused) = await _hosts.SendAsync("m1");
        if (refused is not null) return refused;
        _hosts.Time.Advance(TimeSpan.FromDays(2));
        (var second, refused) = await _hosts.SendAsync("m2");
        if (refused is not null) return refused;
        (var bad, refused) = await _hosts.SendAsync("bad", byName: true);
        if (refused is not null) return refused;
        (var next, refused) = await _hosts.SendAsync("next", byName: true);
        (_first, _second, _bad, _next) = (first!, second!, bad!, next ?? "");
        // The receiving daemon cannot save this one, and can save any other.
        _hosts.FarFile.RefuseOne("inbox", _bad);
        return refused;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "hand" or "handCut" or "handAgain" or "refuse":
            {
                if (await _hosts.ListAsync(_window, _first) is not { } item) return Reply.Fault("the first message is not on offer");
                if (r.Action == "refuse") _hosts.RestartFar(withMate: false);
                var (outcome, refused) = await _hosts.HandAsync(item);
                if (r.Action == "refuse") _hosts.RestartFar();
                if (refused is not null) return refused;
                _had = await _hosts.CountAsync("m1") == 1;
                _forgot = false;
                return r.Action == "handCut" ? Reply.Done() : await _hosts.ReportAsync(_window, _first, outcome) ?? Reply.Done();
            }
            case "giveUp":
                _hosts.Time.Advance(TimeSpan.FromDays(89));
                _hosts.Near.Messages.StartDeliveries();
                _hosts.Near.Messages.StopDeliveries();
                return Reply.Done();
            case "forgets":
                _hosts.FarFile.Read("DELETE FROM inbox_outcomes WHERE id = $v", _first);
                _hosts.FarFile.Read("DELETE FROM inbox WHERE id = $v", _first);
                _hosts.RestartFar();
                _forgot = true;
                return Reply.Done();
            case "fails":
                _failed = true;
                return await FailAsync();
            case "hour":
                _hosts.Time.Advance(TimeSpan.FromMinutes(61));
                _later = true;
                return Reply.Done();
            case "ends":
                for (var n = 1; n < DeliveryStore.MaxFailures; n++)
                    if (await FailAsync() is var tried && tried.Result != Reply.Done().Result) return tried;
                return Reply.Done();
            case "handNext":
            {
                if (await _hosts.ListAsync(_window, _next) is not { } item) return Reply.Fault("the next message is not on offer");
                var (outcome, refused) = await _hosts.HandAsync(item);
                return refused ?? await _hosts.ReportAsync(_window, _next, outcome) ?? Reply.Done();
            }
            case "list" or "listFree":
                _listed = await _hosts.ListAsync(_window, _second);
                return _listed is null ? Reply.Fault("the second message is not on offer") : Reply.Done();
            case "handAfter" or "handFree":
            {
                var (outcome, refused) = await _hosts.HandAsync(_listed!.Value);
                return refused ?? await _hosts.ReportAsync(_window, _second, outcome) ?? Reply.Done();
            }
            case "outOfOrder":
            {
                var (_, refused) = await _hosts.HandAsync(_listed!.Value);
                if (refused?.Code != "out-of-order") return Reply.Fault($"handed over out of order: {refused?.Code ?? "taken"}");
                _listed = null;
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "First":
                return Reply.Ok(await StatusAsync(_first) switch
                {
                    "queued" => _had ? "Arrived" : "Waiting", "delivered" => "Delivered", "refused" => "Refused", "expired" => "GivenUp", var s => $"Other({s})",
                });
            case "Bad":
                return Reply.Ok(await StatusAsync(_bad) switch { "queued" => _failed ? "Failing" : "Waiting", "uncertain" => "Ended", var s => $"Other({s})" });
            case "Next":
                return Reply.Ok((await StatusAsync(_next), await _hosts.CountAsync("next")) switch
                {
                    ("queued", 0) => "Waiting", ("delivered", 1) => "Delivered", var (s, n) => $"Other({n} there, {s})",
                });
            case "Time":
                return Reply.Ok(_later ? "Later" : "Now");
            case "Memory":
                return Reply.Ok(_hosts.FarFile.Read("SELECT id FROM inbox_outcomes WHERE id = $v", _first).Count == 1 ? "Knows" : _forgot ? "Forgot" : "None");
            default:
                if (await StatusAsync(_second) == "delivered") return Reply.Ok(await _hosts.CountAsync("m2") == 1 ? "Delivered" : "Other(not there once)");
                if (_listed is not { } listed) return Reply.Ok("Waiting");
                return Reply.Ok(listed.TryGetProperty("after", out var after) && after.GetString() == _first ? "ListedAfter" : "ListedFree");
        }
    }

    /// <summary>msg.status, which forgets a settled message after 7 days: what it ended as is what it was last seen as.</summary>
    private async Task<string> StatusAsync(string id)
    {
        var status = await _hosts.StatusAsync(id);
        if (status == "unknown" && _ended.TryGetValue(id, out var was)) return was;
        if (status != "queued") _ended[id] = status;
        return status;
    }

    /// <summary>One try as the courier makes it: the receiver fails on it, says that it can take others, and that is reported.</summary>
    private async Task<Reply> FailAsync()
    {
        if (await _hosts.ListAsync(_window, _bad) is not { } item) return Reply.Fault("the failing message is not on offer");
        var (_, refused) = await _hosts.HandAsync(item);
        if (refused?.Code != "not-saved") return Reply.Fault($"it did not fail: {refused?.Code ?? "taken"}");
        if (!await _hosts.TakesAsync()) return Reply.Fault("the receiver says that it can take nothing");
        return await _hosts.ReportAsync(_window, _bad, JsonSerializer.SerializeToElement(new { state = "failed" })) ?? Reply.Done();
    }
}

/// <summary>
/// models/outbox-now.kdl. Bindings: the note and its caller are one running SendFromDaemonToHostAsync on the test clock; waitEnds / inHandEnds =
/// the clock moves until it returns; list, claim, hand, report, goes = delivery.pending, delivery.claim, delivery.accept, delivery.settle and the
/// end of the courier's connection. Observed: the note's row in the sender's file, what the call returned, the mate's mailbox.
/// </summary>
sealed class OutboxNowDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-note-about-now";
    private const string Text = "about now";

    private readonly OutboxHosts _hosts = new(directory);
    private Peer _window = null!;
    private Task<bool> _call = null!;
    private string _id = "", _courier = "Idle";
    private JsonElement _item, _outcome;

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        _window = _hosts.Near.NewPeer();
        if (await _hosts.IntroduceAsync(_window) is { } no) return no;
        _call = _hosts.NoteAsync(Text);
        _id = _hosts.NearFile.Read("SELECT id FROM outbox").Single();
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var waits = !_call.IsCompleted;
        switch (r.Action)
        {
            case "list":
                if (await _hosts.ListAsync(_window, _id) is not { } item) return Reply.Fault("the note is not on offer");
                (_item, _courier) = (item, "Listed");
                return Reply.Done();
            case "claim" or "claimLate":
            {
                var frame = await Rpc.CallAsync(_hosts.Near.Messages, _window, "delivery.claim", new() { ["window"] = true, ["id"] = _id });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _courier = frame.GetProperty("result").GetProperty("granted").GetBoolean() ? "Claimed" : "Denied";
                return Reply.Done();
            }
            case "hand":
            {
                (_outcome, var refused) = await _hosts.HandAsync(_item);
                _courier = "Handed";
                return refused ?? Reply.Done();
            }
            case "report":
                if (await _hosts.ReportAsync(_window, _id, _outcome) is { } no) return no;
                _courier = "Done";
                if (waits) await _call.WaitAsync(Bound);
                return Reply.Done();
            case "goes":
                _hosts.Near.Messages.CleanupClient(_window.Client.Id);
                _courier = "Gone";
                if (waits) await _call.WaitAsync(Bound);
                return Reply.Done();
            case "waitEnds" or "inHandEnds":
            {
                var deadline = DateTime.UtcNow + Bound;
                while (!_call.IsCompleted)
                {
                    if (DateTime.UtcNow > deadline) return Reply.Fault("the call does not end");
                    _hosts.Time.Advance(TimeSpan.FromSeconds(10));
                    await Task.Delay(1);
                }
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine switch
    {
        "Courier" => _courier,
        "Caller" => !_call.IsCompleted ? "Waits" : await _call ? "ToldArrived" : "ToldNot",
        "Mate" => await _hosts.CountAsync(Text) switch { 0 => "None", 1 => "One", var n => $"Other({n})" },
        _ => _hosts.StoredState(_id) switch
        {
            "queued" => "Waiting", "sent" => "Held", "delivered" => "Arrived", "uncertain" => "Uncertain", "gone" => "Withdrawn", var s => $"Other({s})",
        },
    });
}

/// <summary>
/// models/outbox-phone.kdl. Bindings: opens / opensApart / losesHost / closes = a window's connections to both daemons or the sending one, with delivery.courier; the phone service = one connection to
/// each, with its proof; byWindow = the window's list, hand-over and report. Observed: the connections, msg.status, the mate's mailbox.
/// </summary>
sealed class OutboxPhoneDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-window-and-the-phone-service";
    private const string Text = "by either";

    private readonly OutboxHosts _hosts = new(directory);
    private Peer? _windowNear, _windowFar;
    private Peer _phoneNear = null!, _phoneFar = null!;
    private string _id = "", _window = "Away", _phone = "Idle";
    private JsonElement _item, _outcome;

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        // A window was there once: it named the other host, and said what the phone service will show.
        var once = _hosts.Near.NewPeer();
        if (await _hosts.IntroduceAsync(once) is { } no) return no;
        _hosts.Near.Messages.CleanupClient(once.Client.Id);
        _hosts.ExpectPhone();
        if (await ConnectPhoneAsync() is { } unproven) return unproven;
        (var id, var refused) = await _hosts.SendAsync(Text);
        _id = id ?? "";
        return refused;
    }

    private async Task<Reply?> ConnectPhoneAsync()
    {
        (_phoneNear, _phoneFar) = (_hosts.Near.NewPeer(), _hosts.Far.NewPeer());
        return await _hosts.IntroduceAsync(_phoneNear, phone: true);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "opens":
                (_windowNear, _windowFar, _window) = (_hosts.Near.NewPeer(), _hosts.Far.NewPeer(), "Open");
                return await _hosts.IntroduceAsync(_windowNear) ?? await _hosts.IntroduceFarAsync(_windowFar) ?? Reply.Done();
            case "opensApart":
                (_windowNear, _window) = (_hosts.Near.NewPeer(), "Apart");
                return await _hosts.IntroduceAloneAsync(_windowNear) ?? Reply.Done();
            case "losesHost":
                _hosts.Far.Messages.CleanupClient(_windowFar!.Client.Id);
                _window = "Apart";
                return await _hosts.IntroduceAloneAsync(_windowNear!) ?? Reply.Done();
            case "closes":
                _hosts.Near.Messages.CleanupClient(_windowNear!.Client.Id);
                _hosts.Far.Messages.CleanupClient(_windowFar!.Client.Id);
                _window = "Closed";
                return Reply.Done();
            case "list":
            {
                var (item, refused) = await _hosts.PhoneListAsync(_phoneNear, _id);
                if (refused is not null) return refused;
                if (item is null) return Reply.Fault("the message is not on offer");
                (_item, _phone) = (item.Value, "Listed");
                return Reply.Done();
            }
            case "listRefused":
                return (await _hosts.PhoneListAsync(_phoneNear, _id)).Refused?.Code == "window-open" ? Reply.Done() : Reply.Fault("the phone service was given the list");
            case "handFirst" or "handRepeat":
            {
                (_outcome, var refused) = await _hosts.HandAsync(_item, _phoneFar);
                if (refused is null) _phone = "Handed";
                return refused ?? Reply.Done();
            }
            case "handRefused":
                if ((await _hosts.HandAsync(_item, _phoneFar)).Refused?.Code != "window-open") return Reply.Fault("the phone service handed it over");
                _phone = "Idle";
                return Reply.Done();
            case "report":
                _phone = "Idle";
                return await _hosts.ReportAsync(_phoneNear, _id, _outcome, phone: true) ?? Reply.Done();
            case "goes":
                _hosts.Near.Messages.CleanupClient(_phoneNear.Client.Id);
                _hosts.Far.Messages.CleanupClient(_phoneFar.Client.Id);
                _phone = "Idle";
                return await ConnectPhoneAsync() ?? Reply.Done();
            case "byWindow" or "byWindowAgain":
            {
                if (await _hosts.ListAsync(_windowNear!, _id) is not { } item) return Reply.Fault("the message is not on offer");
                var (outcome, refused) = await _hosts.HandAsync(item);
                return refused ?? await _hosts.ReportAsync(_windowNear!, _id, outcome) ?? Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine switch
    {
        "Window" => _window,
        "Phone" => _phone,
        "Message" => await _hosts.StatusAsync(_id) switch { "queued" => "Waiting", "delivered" => "Delivered", var s => $"Other({s})" },
        _ => await _hosts.CountAsync(Text) switch { 0 => "None", 1 => "One", 2 => "Two", var n => $"Other({n})" },
    });
}

/// <summary>
/// models/outbox-same-id.kdl. Bindings: newId = TakeNewHostId on the copy; handFirst / handRepeat = list, delivery.accept under that machine's id, report;
/// read = msg.recv. Observed: both host ids, each machine's outbox row, the mate's mailbox.
/// </summary>
sealed class OutboxSameIdDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-copied-disk";
    private const string Text = "on both disks";

    private readonly OutboxHosts _hosts = new(directory);
    private string _id = "";
    private bool _read;

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync()
    {
        var window = _hosts.Near.NewPeer();
        if (await _hosts.IntroduceAsync(window) is { } no) return no;
        _hosts.Near.Messages.CleanupClient(window.Client.Id);
        (var id, var refused) = await _hosts.SendAsync(Text);
        _id = id ?? "";
        if (refused is null) _hosts.CopyNear();
        return refused;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "newId":
                return _hosts.Copy.Messages.TakeNewHostId() ? Reply.Done() : Reply.Fault("no new id");
            case "read":
                _read = true;
                return await _hosts.ReadAsync();
            case "handFirst" or "handRepeat":
            {
                var daemon = r.Instance == "copied" ? _hosts.Copy : _hosts.Near;
                var window = daemon.NewPeer();
                if (await _hosts.ListAsync(window, _id, daemon) is not { } item) return Reply.Fault("the message is not on offer");
                var (outcome, refused) = await _hosts.HandAsync(item, originId: daemon.Messages.Deliveries!.HostId());
                return refused ?? await _hosts.ReportAsync(window, _id, outcome, daemon: daemon) ?? Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine switch
    {
        "Copy" => _hosts.Copy.Messages.Deliveries!.HostId() == _hosts.NearId ? "Same" : "Own",
        "Item" => (instance == "copied" ? _hosts.CopyFile : _hosts.NearFile).Read("SELECT state FROM outbox WHERE id = $v", _id).Single() switch
        {
            "queued" => "Waiting", "delivered" => "Delivered", var s => $"Other({s})",
        },
        _ => (await _hosts.CountAsync(Text), _read) switch { (0, false) => "None", (1, false) => "One", (0, true) => "Read", _ => "Two" },
    });
}
