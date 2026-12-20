using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// The hosts of the answer and the setting models, each daemon a <see cref="DaemonOverFiles"/> over its own directory and with its own clock: the
/// user's computer, a second one of theirs, and the host that is away, with a terminal that asks and a desktop. The courier is the driver.
/// </summary>
sealed class GivenHosts : IDisposable
{
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly SessionStore _store;
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;

    public FakeTimeProvider NearTime { get; }
    public FakeTimeProvider FarTime { get; }
    public PostsFile NearFile { get; }
    public DaemonOverFiles Near { get; }
    public DaemonOverFiles Second { get; }
    public DaemonOverFiles Far { get; }
    public DesktopRpcHandler Desktops { get; }
    public string FarId => Far.Messages.Deliveries!.HostId()!;

    public GivenHosts(string directory)
    {
        _token = ProcessTokens.Issue(_asker);
        (NearTime, FarTime) = (new(_start), new(_start));
        PostsFile File(string name) => new(Directory.CreateDirectory(Path.Combine(directory, name)).FullName);
        DaemonOverFiles Open(PostsFile file, TimeProvider time)
        {
            var daemon = new DaemonOverFiles(file.Path, time);
            daemon.Messages.DaemonId = Guid.NewGuid().ToString("N");
            return daemon;
        }
        Near = Open(NearFile = File("near"), NearTime);
        Second = Open(File("second"), NearTime);
        Far = Open(File("far"), FarTime);
        Far.Terminal(_asker, "claude");
        _store = new SessionStore(Path.Combine(directory, "far", "desktops.db"));
        Desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
        Far.Messages.ApplySetting = (_, key, seen, value) => Desktops.RenameIf(key, seen, value);
    }

    public void Dispose()
    {
        foreach (var d in new[] { Near, Second, Far }) d.Dispose();
        _store.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    /// <summary>A window connects one of the user's computers and the host that is away, which each then know, and is the courier from here on.</summary>
    public async Task<Reply?> ConnectAsync(DaemonOverFiles from, Peer window) => Rpc.Refusal(await Rpc.CallAsync(from.Messages, window, "delivery.courier", new JsonObject
    {
        ["window"] = true, ["hosts"] = new JsonArray(new JsonObject { ["hostId"] = FarId, ["label"] = "far", ["exact"] = new JsonArray("far"), ["takes"] = true }),
    }));

    public async Task<JsonElement> AskAsync(string title)
    {
        var frame = await Rpc.CallAsync(Far.Posts, Far.NewPeer(), "post.post", new JsonObject
        {
            ["callerToken"] = _token, ["cwd"] = Path.GetTempPath(), ["title"] = title, ["key"] = "q", ["question"] = new JsonObject
            {
                ["options"] = new JsonArray(new JsonObject { ["id"] = "yes", ["label"] = "Yes" }, new JsonObject { ["id"] = "no", ["label"] = "No" }), ["freeText"] = true,
            },
        });
        return Rpc.Refusal(frame) is { } no ? throw new InvalidOperationException(no.Message) : frame.GetProperty("result").GetProperty("post").Clone();
    }

    public async Task WithdrawAsync(string post)
    {
        var frame = await Rpc.CallAsync(Far.Posts, Far.NewPeer(), "post.withdraw", new JsonObject { ["callerToken"] = _token, ["id"] = post });
        if (Rpc.Refusal(frame) is { } no) throw new InvalidOperationException(no.Message);
    }

    public async Task<JsonElement> PostAsync(string id) =>
        (await Rpc.CallAsync(Far.Posts, Far.Window, "post.get", new JsonObject { ["id"] = id })).GetProperty("result").GetProperty("post").Clone();

    public static async Task<JsonElement?> ListAsync(DaemonOverFiles from, Peer window, string farId, string id)
    {
        var frame = await Rpc.CallAsync(from.Messages, window, "delivery.pending", new JsonObject { ["window"] = true, ["toHost"] = farId, ["given"] = true });
        foreach (var item in frame.GetProperty("result").GetProperty("items").EnumerateArray())
            if (item.GetProperty("id").GetString() == id) return item.Clone();
        return null;
    }

    public static async Task<bool> ClaimAsync(DaemonOverFiles from, Peer window, string id, bool release = false)
    {
        var args = new JsonObject { ["window"] = true, ["id"] = id };
        if (release) args["release"] = true;
        return (await Rpc.CallAsync(from.Messages, window, "delivery.claim", args)).GetProperty("result").GetProperty("granted").GetBoolean();
    }

    public async Task<(JsonElement Outcome, Reply? Refused)> HandAsync(DaemonOverFiles from, JsonElement item)
    {
        var frame = await Rpc.CallAsync(Far.Messages, Far.NewPeer(), "delivery.accept", new JsonObject
        {
            ["window"] = true, ["toHost"] = FarId, ["floor"] = 0, ["item"] = JsonNode.Parse(item.GetRawText()),
            ["from"] = new JsonObject { ["hostId"] = from.Messages.Deliveries!.HostId(), ["label"] = "near" },
        });
        return Rpc.Refusal(frame) is { } refused ? (default, refused) : (frame.GetProperty("result").GetProperty("outcome").Clone(), null);
    }

    public static async Task<Reply?> ReportAsync(DaemonOverFiles from, Peer window, string id, JsonElement outcome) => Rpc.Refusal(await Rpc.CallAsync(from.Messages, window,
        "delivery.settle", new JsonObject { ["window"] = true, ["id"] = id, ["outcome"] = JsonNode.Parse(outcome.GetRawText()) }));

    /// <summary>What the user sees of one thing they gave (<c>delivery.given</c>); null when it is not there.</summary>
    public static async Task<string?> SeenAsync(DaemonOverFiles from, string id)
    {
        var frame = await Rpc.CallAsync(from.Messages, from.Window, "delivery.given", new JsonObject { ["window"] = true });
        foreach (var item in frame.GetProperty("result").GetProperty("items").EnumerateArray())
            if (item.GetProperty("id").GetString() == id) return item.GetProperty("state").GetString();
        return null;
    }

    /// <summary>The Inbox of the user's computer says that this did not arrive.</summary>
    public static bool IsInInbox(DaemonOverFiles from, string id) =>
        from.Posts.Store.List(BeagleTerm.SessionServer.Posts.Post.HostProjectKey).Any(p => p.InQueue && p.Key == BeagleTerm.SessionServer.Posts.HostNotices.GivenKeyPrefix + id);

    public static string NewId() => "d-" + Guid.NewGuid().ToString("N");
}

/// <summary>
/// models/outbox-answer.kdl. Bindings: give / giveThere = delivery.give on the user's computer / on their second one; takeBack = delivery.takeBack;
/// list, claim, release, hand*, report* = delivery.pending, .claim, .claim {release}, .accept, .settle; goes = the courier's connection ends;
/// changes = post.post under the same key; withdrawn = post.withdraw; answeredThere = post.answer from that host's window. Observed: delivery.given and the
/// Inbox there, the post where it was asked, and the outcome that host stored.
/// </summary>
sealed class OutboxAnswerDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "an-answer-for-a-host-that-is-away";

    private readonly GivenHosts _hosts = new(directory);
    private readonly string _id = GivenHosts.NewId(), _second = GivenHosts.NewId();
    private Peer? _window, _windowThere;
    private JsonElement _post, _item, _outcome;
    private string _courier = "Idle";
    private bool _given, _givenThere;

    public void Dispose() => _hosts.Dispose();

    private string Post => _post.GetProperty("id").GetString()!;

    public async Task<Reply?> StartAsync()
    {
        _post = await _hosts.AskAsync("Which one?");
        _window = _hosts.Near.NewPeer();
        _windowThere = _hosts.Second.NewPeer();
        return await _hosts.ConnectAsync(_hosts.Near, _window) ?? await _hosts.ConnectAsync(_hosts.Second, _windowThere);
    }

    private async Task<Reply> GiveAsync(DaemonOverFiles from, string id, string text) => Rpc.Refusal(await Rpc.CallAsync(from.Messages, from.Window, "delivery.give", new JsonObject
    {
        ["window"] = true, ["id"] = id, ["host"] = "far", ["kind"] = "answer", ["to"] = Post, ["title"] = "Which one?",
        ["data"] = new JsonObject { ["seen"] = _post.GetProperty("updatedAt").GetString(), ["choices"] = new JsonArray("yes"), ["text"] = text },
    })) ?? Reply.Done();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "give":
            {
                // Once it ended, the user may answer again: a new answer, which this model does not follow.
                if (_given && await GivenHosts.SeenAsync(_hosts.Near, _id) is null or "delivered" or "refused") return Reply.Unsupported("another answer, not this one");
                // Again, while it waits: from another window, so under an id of its own.
                var reply = await GiveAsync(_hosts.Near, _given ? GivenHosts.NewId() : _id, "from here");
                _given |= reply.Result == "done";
                return reply;
            }
            case "takeBack":
                return Rpc.Refusal(await Rpc.CallAsync(_hosts.Near.Messages, _hosts.Near.Window, "delivery.takeBack", new JsonObject { ["window"] = true, ["id"] = _id })) ?? Reply.Done();
            case "changes":
                // A post's version is its time of day, which the wall clock here gives to a tick.
                while (DateTime.UtcNow <= _post.GetProperty("updatedAt").GetDateTime().ToUniversalTime().AddMilliseconds(1)) await Task.Yield();
                await _hosts.AskAsync("Something else?");
                return Reply.Done();
            case "withdrawn":
                await _hosts.WithdrawAsync(Post);
                return Reply.Done();
            case "answeredThere":
                return Rpc.Refusal(await Rpc.CallAsync(_hosts.Far.Posts, _hosts.Far.Window, "post.answer", new JsonObject { ["id"] = Post, ["choices"] = new JsonArray("no") })) ?? Reply.Done();
            case "list":
                if (await GivenHosts.ListAsync(_hosts.Near, _window!, _hosts.FarId, _id) is not { } item) return Reply.Fault("the answer is not on offer");
                (_item, _courier) = (item, "Listed");
                return Reply.Done();
            case "claim" or "claimLate":
            {
                var granted = await GivenHosts.ClaimAsync(_hosts.Near, _window!, _id);
                _courier = granted ? "Claimed" : "Idle";
                return Reply.Done();
            }
            case "release":
                if (!await GivenHosts.ClaimAsync(_hosts.Near, _window!, _id, release: true)) return Reply.Fault("the claim was not released");
                _courier = "Idle";
                return Reply.Done();
            case "handGiven" or "handTooLate" or "handRepeat":
            {
                var (outcome, refused) = await _hosts.HandAsync(_hosts.Near, _item);
                if (refused is not null) return refused;
                (_outcome, _courier) = (outcome, "Handed");
                return Reply.Done();
            }
            case "reportGiven" or "reportTooLate":
                _courier = "Idle";
                return await GivenHosts.ReportAsync(_hosts.Near, _window!, _id, _outcome) ?? Reply.Done();
            case "goes":
                _hosts.Near.Messages.CleanupClient(_window!.Client.Id);
                _courier = "Idle";
                return await _hosts.ConnectAsync(_hosts.Near, _window = _hosts.Near.NewPeer()) ?? Reply.Done();
            case "giveThere":
            {
                var reply = await GiveAsync(_hosts.Second, _second, "from there");
                _givenThere = reply.Result == "done";
                return reply;
            }
            case "secondFirst" or "secondLate":
            {
                if (await GivenHosts.ListAsync(_hosts.Second, _windowThere!, _hosts.FarId, _second) is not { } item2) return Reply.Fault("the second answer is not on offer");
                if (!await GivenHosts.ClaimAsync(_hosts.Second, _windowThere!, _second)) return Reply.Fault("the second answer was not granted");
                var (outcome, refused) = await _hosts.HandAsync(_hosts.Second, item2);
                return refused ?? await GivenHosts.ReportAsync(_hosts.Second, _windowThere!, _second, outcome) ?? Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Courier": return Reply.Ok(_courier);
            case "Question":
            {
                var post = await _hosts.PostAsync(Post);
                if (post.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.Object)
                    return Reply.Ok(a.TryGetProperty("text", out var t) && t.GetString() == "from here" ? "Mine" : "Elsewhere");
                return Reply.Ok(post.GetProperty("state").GetString() switch
                {
                    "withdrawn" => "Withdrawn",
                    "open" => post.GetProperty("title").GetString() == "Which one?" ? "Open" : "Changed",
                    var other => $"Other({other})",
                });
            }
            case "Memory":
                return Reply.Ok(_hosts.Far.Messages.Deliveries!.OutcomeOf(_hosts.Near.Messages.Deliveries!.HostId()!, _id) switch
                {
                    (false, _) => "None",
                    (true, { State: DeliveryStore.Delivered }) => "Given",
                    (true, { State: DeliveryStore.Refused }) => "Refused",
                    _ => "Other",
                });
            case "Second":
                return Reply.Ok(await StateAsync(_hosts.Second, _second, _givenThere) is var s && s == "TakenBack" ? "Other" : s);
            default:
            {
                var state = await StateAsync(_hosts.Near, _id, _given);
                // Once a courier had it, it may be there for good: a claim after that is another one.
                return Reply.Ok(state == "Held" && _hosts.Near.Messages.Deliveries!.WasHanded(_id) ? "HeldAgain" : state);
            }
        }
    }

    private static async Task<string> StateAsync(DaemonOverFiles from, string id, bool given) => await GivenHosts.SeenAsync(from, id) switch
    {
        null => given ? "TakenBack" : "New",
        "waiting" => "Waiting",
        "in-hand" => "Held",
        "maybe" => "Maybe",
        "delivered" => "Delivered",
        "refused" => GivenHosts.IsInInbox(from, id) ? "TooLate" : "Other(no notice)",
        var other => $"Other({other})",
    };
}

/// <summary>
/// models/outbox-setting.kdl. Bindings: change* = delivery.give of a desktop's new name; apply*, refuse*, repeat* = delivery.pending, .claim, .accept and, unless the
/// courier goes first, .settle; changedThere = desktop.rename on that host; jumps* = one of the two clocks a day on. Observed: desktop.list there, delivery.given
/// and the Inbox here.
/// </summary>
sealed class OutboxSettingDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-desktop-renamed-while-its-host-is-away";
    private const string Desktop = "sw-desktop";

    private readonly GivenHosts _hosts = new(directory);
    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private Peer? _window;
    private string _clock = "Right";
    private bool _touched, _back;

    public void Dispose() => _hosts.Dispose();

    public async Task<Reply?> StartAsync() =>
        Rpc.Refusal(await Rpc.CallAsync(_hosts.Desktops, _hosts.Far.Window, "desktop.create", new JsonObject { ["id"] = Desktop, ["name"] = "Seen" }))
        ?? await _hosts.ConnectAsync(_hosts.Near, _window = _hosts.Near.NewPeer());

    private async Task<Reply> ChangeAsync(string instance, string shown, string name)
    {
        if (_ids.ContainsKey(instance)) return Reply.Unsupported("a third change, which this model does not follow");
        var id = _ids[instance] = GivenHosts.NewId();
        // The page shows the name the user chose last, and never heard what happened on the host since.
        return Rpc.Refusal(await Rpc.CallAsync(_hosts.Near.Messages, _hosts.Near.Window, "delivery.give", new JsonObject
        {
            ["window"] = true, ["id"] = id, ["host"] = "far", ["kind"] = "setting.desktop-name", ["to"] = Desktop, ["title"] = shown,
            ["data"] = new JsonObject { ["seen"] = new JsonArray(shown), ["value"] = name },
        })) ?? Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "jumpsAhead" or "jumpsBack":
                (r.Action == "jumpsAhead" ? _hosts.NearTime : _hosts.FarTime).Advance(TimeSpan.FromDays(1));
                _clock = r.Action == "jumpsAhead" ? "Ahead" : "Behind";
                return Reply.Done();
            case "changedThere" or "changedBack":
                _touched = true;
                _back = r.Action == "changedBack";
                return Rpc.Refusal(await Rpc.CallAsync(_hosts.Desktops, _hosts.Far.Window, "desktop.rename",
                    new JsonObject { ["id"] = Desktop, ["name"] = _back ? "Seen" : "Theirs" })) ?? Reply.Done();
            case "change": return await ChangeAsync("first", "Seen", "First");
            case "changeAgain" or "changeAfter": return await ChangeAsync("second", "First", "Second");
            case "apply" or "applyCut" or "refuse" or "refuseCut" or "repeatApplied" or "repeatRefused" or "applySecond" or "refuseSecond":
            {
                var id = _ids[r.Instance!];
                if (await GivenHosts.ListAsync(_hosts.Near, _window!, _hosts.FarId, id) is not { } item) return Reply.Fault("the change is not on offer");
                if (!await GivenHosts.ClaimAsync(_hosts.Near, _window!, id)) return Reply.Fault("the change was not granted");
                var (outcome, refused) = await _hosts.HandAsync(_hosts.Near, item);
                if (refused is not null) return refused;
                if (!r.Action!.EndsWith("Cut", StringComparison.Ordinal)) return await GivenHosts.ReportAsync(_hosts.Near, _window!, id, outcome) ?? Reply.Done();
                _hosts.Near.Messages.CleanupClient(_window!.Client.Id);
                return await _hosts.ConnectAsync(_hosts.Near, _window = _hosts.Near.NewPeer()) ?? Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Clock": return Reply.Ok(_clock);
            case "There": return Reply.Ok(_touched ? "Changed" : "Untouched");
            case "Value":
            {
                var frame = await Rpc.CallAsync(_hosts.Desktops, _hosts.Far.Window, "desktop.list", new JsonObject());
                var name = frame.GetProperty("result").GetProperty("desktops").EnumerateArray().Single(d => d.GetProperty("id").GetString() == Desktop).GetProperty("name").GetString();
                return Reply.Ok(_back && name == "Seen" ? "Back" : name);
            }
            case "FirstThere":
                return Reply.Ok(!_ids.TryGetValue("first", out var first) ? "None" : _hosts.Far.Messages.Deliveries!.OutcomeOf(_hosts.Near.Messages.Deliveries!.HostId()!, first) switch
                {
                    (false, _) => "None",
                    (true, { State: DeliveryStore.Delivered }) => "Applied",
                    (true, { State: DeliveryStore.Refused, Reason: "changed" }) => "Refused",
                    _ => "Other",
                });
        }
        if (!_ids.TryGetValue(instance, out var id)) return Reply.Ok("New");
        return Reply.Ok(await GivenHosts.SeenAsync(_hosts.Near, id) switch
        {
            null => "Replaced",
            "waiting" => "Waiting",
            "maybe" => "Maybe",
            "delivered" => "Applied",
            "refused" => GivenHosts.IsInInbox(_hosts.Near, id) ? "Refused" : "Other(no notice)",
            var other => $"Other({other})",
        });
    }
}
