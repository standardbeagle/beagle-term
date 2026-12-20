using System.Text.Json;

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
    public const string Fixture = "two-messages-in-line";

    private readonly OutboxHosts _hosts = new(directory);
    private Peer _window = null!;
    private string _first = "", _second = "";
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
        (_first, _second) = (first!, second ?? "");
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
                return Reply.Ok(await _hosts.StatusAsync(_first) switch
                {
                    "queued" => _had ? "Arrived" : "Waiting", "delivered" => "Delivered", "refused" => "Refused", "expired" => "GivenUp", var s => $"Other({s})",
                });
            case "Memory":
                return Reply.Ok(_hosts.FarFile.Read("SELECT id FROM inbox_outcomes WHERE id = $v", _first).Count == 1 ? "Knows" : _forgot ? "Forgot" : "None");
            default:
                if (await _hosts.StatusAsync(_second) == "delivered") return Reply.Ok(await _hosts.CountAsync("m2") == 1 ? "Delivered" : "Other(not there once)");
                if (_listed is not { } listed) return Reply.Ok("Waiting");
                return Reply.Ok(listed.TryGetProperty("after", out var after) && after.GetString() == _first ? "ListedAfter" : "ListedFree");
        }
    }
}
