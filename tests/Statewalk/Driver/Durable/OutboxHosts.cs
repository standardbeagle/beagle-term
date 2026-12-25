using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Messaging;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// Two hosts for the outbox models: a lead on the sending one, a mate on the receiving one, each daemon a
/// <see cref="DaemonOverFiles"/> over its own directory. The courier is the driver: each of its steps is one call, so the order
/// of the calls is the interleaving. A send never waits for the answer (<c>AnswerWithin</c> is zero).
/// The window's own courier (<c>DeliveryCourier</c>) is tested in <c>MessageRpcTests.Delivery</c>.
/// </summary>
sealed class OutboxHosts : IDisposable
{
    public const string FarLabel = "far";
    private static readonly string OldFar = DeliveryStore.OldHostPrefix + FarLabel;

    private readonly string _lead = "sw-lead-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _mate = "sw-mate-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _leadToken;
    private readonly string _mateToken;
    private readonly List<DaemonOverFiles> _all = [];

    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);
    public PostsFile NearFile { get; }
    public PostsFile FarFile { get; }
    public DaemonOverFiles Near { get; private set; }
    public DaemonOverFiles Far { get; private set; }
    public string NearId { get; }
    /// <summary>What the sending daemon knows the other host by.</summary>
    public string FarId { get; }

    public OutboxHosts(string directory, bool oldReceiver = false)
    {
        _leadToken = ProcessTokens.Issue(_lead);
        _mateToken = ProcessTokens.Issue(_mate);
        NearFile = new PostsFile(Directory.CreateDirectory(Path.Combine(directory, "near")).FullName);
        FarFile = new PostsFile(Directory.CreateDirectory(Path.Combine(directory, "far")).FullName);
        Near = StartNear();
        Far = StartFar();
        NearId = Near.Messages.Deliveries!.HostId()!;
        FarId = oldReceiver ? OldFar : Far.Messages.Deliveries!.HostId()!;
    }

    public void Dispose()
    {
        foreach (var d in _all) d.Dispose();
        ProcessTokens.Revoke(_lead);
        ProcessTokens.Revoke(_mate);
    }

    private DaemonOverFiles Open(PostsFile file)
    {
        var daemon = new DaemonOverFiles(file.Path, Time);
        daemon.Messages.DaemonId = Guid.NewGuid().ToString("N");
        daemon.Messages.AnswerWithin = TimeSpan.Zero;
        _all.Add(daemon);
        return daemon;
    }

    /// <summary>The sending daemon dies and the next one starts over its file.</summary>
    public void RestartNear()
    {
        Near = StartNear();
        Near.Messages.StartDeliveries();
        Near.Messages.StopDeliveries();
    }

    public void RestartFar(bool withMate = true) => Far = StartFar(withMate);

    private DaemonOverFiles StartNear()
    {
        var daemon = Open(NearFile);
        daemon.Terminal(_lead, "bash");
        return daemon;
    }

    private DaemonOverFiles StartFar(bool withMate = true)
    {
        var daemon = Open(FarFile);
        if (withMate) daemon.Terminal(_mate, "claude");
        return daemon;
    }

    // ---- the phone service ----

    private static readonly string Key = new('7', 64);

    /// <summary>What a window on the user's computer says to each host of its phone service.</summary>
    public void ExpectPhone()
    {
        foreach (var d in new[] { Near, Far })
            d.Messages.Deliveries!.ExpectPhoneService(CourierProof.Expected(CourierProof.For(Key, d.Messages.Deliveries.HostId()!)));
    }

    private static JsonObject AsPhone(JsonObject args, string hostId)
    {
        args["remote"] = true;
        args["proof"] = CourierProof.For(Key, hostId);
        return args;
    }

    public async Task<(JsonElement? Item, Reply? Refused)> PhoneListAsync(Peer phone, string id)
    {
        var frame = await Rpc.CallAsync(Near.Messages, phone, "delivery.pending", AsPhone(new JsonObject { ["window"] = true, ["toHost"] = FarId }, NearId));
        if (Rpc.Refusal(frame) is { } refused) return (null, refused);
        foreach (var item in frame.GetProperty("result").GetProperty("items").EnumerateArray())
            if (item.GetProperty("id").GetString() == id) return (item.Clone(), null);
        return (null, null);
    }

    /// <summary>A window says to the receiving daemon that it reaches the sending one.</summary>
    public async Task<Reply?> IntroduceFarAsync(Peer window) =>
        Rpc.Refusal(await Rpc.CallAsync(Far.Messages, window, "delivery.courier", new JsonObject
        {
            ["window"] = true, ["hosts"] = new JsonArray(new JsonObject { ["hostId"] = NearId, ["label"] = "near", ["takes"] = true }),
        }));

    /// <summary>A window says to the sending daemon that it reaches no other host.</summary>
    public async Task<Reply?> IntroduceAloneAsync(Peer window) =>
        Rpc.Refusal(await Rpc.CallAsync(Near.Messages, window, "delivery.courier", new JsonObject { ["window"] = true, ["hosts"] = new JsonArray() }));

    // ---- a copied disk ----

    private DaemonOverFiles? _copy;
    private PostsFile? _copyFile;
    public DaemonOverFiles Copy => _copy!;
    public PostsFile CopyFile => _copyFile!;

    /// <summary>A second machine starts from a copy of the sending one's disk.</summary>
    public void CopyNear()
    {
        var from = System.IO.Path.GetDirectoryName(NearFile.Path)!;
        var to = Directory.CreateDirectory(from + "-copy").FullName;
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, System.IO.Path.Combine(to, System.IO.Path.GetFileName(file)));
        _copyFile = new PostsFile(to);
        _copy = Open(_copyFile);
    }

    /// <summary>The mate reads its mail.</summary>
    public async Task<Reply> ReadAsync() =>
        Rpc.Refusal(await Rpc.CallAsync(Far.Messages, Far.NewPeer(), "msg.recv", new JsonObject { ["callerToken"] = _mateToken })) ?? Reply.Done();

    /// <summary>A window tells the sending daemon that it reaches the other host.</summary>
    public async Task<Reply?> IntroduceAsync(Peer window, bool phone = false)
    {
        var row = new JsonObject
        {
            ["hostId"] = FarId, ["label"] = FarLabel, ["exact"] = new JsonArray(FarLabel), ["names"] = new JsonArray(FarLabel), ["takes"] = FarId != OldFar,
        };
        var args = new JsonObject { ["window"] = true, ["hosts"] = new JsonArray(row) };
        return Rpc.Refusal(await Rpc.CallAsync(Near.Messages, window, "delivery.courier", phone ? AsPhone(args, NearId) : args));
    }

    /// <summary>The sending daemon's own note to the mate, which it waits for (<c>SendFromDaemonToHostAsync</c>).</summary>
    public async Task<bool> NoteAsync(string text) => await Near.Messages.SendFromDaemonToHostAsync(FarLabel, _mate, "BeagleTerm", text, CancellationToken.None) == true;

    /// <summary>Whether the receiving daemon could take and save an item now (<c>delivery.accept {check}</c>).</summary>
    public async Task<bool> TakesAsync()
    {
        var frame = await Rpc.CallAsync(Far.Messages, Far.NewPeer(), "delivery.accept", new JsonObject { ["window"] = true, ["toHost"] = FarId, ["check"] = true });
        return frame.GetProperty("result").GetProperty("ready").GetBoolean();
    }

    /// <summary>The lead sends the mate a message; its id, when it was queued.</summary>
    /// <param name="byName">To the mate's name instead of its process: another conversation with the same terminal.</param>
    public async Task<(string? Id, Reply? Refused)> SendAsync(string text, bool byName = false)
    {
        var frame = await Rpc.CallAsync(Near.Messages, Near.NewPeer(), "msg.send",
            new JsonObject { ["to"] = FarLabel + "/" + (byName ? "claude" : _mate), ["text"] = text, ["callerToken"] = _leadToken });
        if (Rpc.Refusal(frame) is { } refused) return (null, refused);
        var result = frame.GetProperty("result");
        return result.GetProperty("results")[0].GetProperty("status").GetString() == "queued"
            ? (result.GetProperty("messageId").GetString(), null) : (null, Reply.Fault("msg.send was not answered queued"));
    }

    /// <summary><c>delivery.pending</c>: the item as listed, or null when it is not on offer.</summary>
    public async Task<JsonElement?> ListAsync(Peer window, string id, DaemonOverFiles? daemon = null)
    {
        var frame = await Rpc.CallAsync((daemon ?? Near).Messages, window, "delivery.pending", new JsonObject { ["window"] = true, ["toHost"] = FarId });
        foreach (var item in frame.GetProperty("result").GetProperty("items").EnumerateArray())
            if (item.GetProperty("id").GetString() == id) return item.Clone();
        return null;
    }

    /// <summary>A connection that is no window asks for what waits: the daemon's refusal, or that it gave the list.</summary>
    public async Task<Reply> AskAsNobodyAsync() =>
        Rpc.Refusal(await Rpc.CallAsync(Near.Messages, Near.NewPeer(), "delivery.pending", new JsonObject { ["toHost"] = FarId })) ?? Reply.Done();

    /// <summary><c>delivery.accept</c>: the receiver's answer, or why it gave none.</summary>
    public async Task<(JsonElement Outcome, Reply? Refused)> HandAsync(JsonElement item, Peer? phone = null, string? originId = null)
    {
        var args = new JsonObject
        {
            ["window"] = true, ["toHost"] = FarId, ["floor"] = 0,
            ["from"] = new JsonObject { ["hostId"] = originId ?? NearId, ["label"] = "near" }, ["item"] = JsonNode.Parse(item.GetRawText()),
        };
        var frame = await Rpc.CallAsync(Far.Messages, phone ?? Far.NewPeer(), "delivery.accept", phone is null ? args : AsPhone(args, FarId));
        return Rpc.Refusal(frame) is { } refused ? (default, refused) : (frame.GetProperty("result").GetProperty("outcome").Clone(), null);
    }

    public async Task<Reply?> ReportAsync(Peer window, string id, JsonElement outcome, bool phone = false, DaemonOverFiles? daemon = null)
    {
        var args = new JsonObject { ["window"] = true, ["id"] = id, ["outcome"] = JsonNode.Parse(outcome.GetRawText()) };
        return Rpc.Refusal(await Rpc.CallAsync((daemon ?? Near).Messages, window, "delivery.settle", phone ? AsPhone(args, NearId) : args));
    }

    /// <summary>The message through <c>msg.relay</c>, the only way an older daemon takes one.</summary>
    public async Task<(JsonElement Outcome, Reply? Refused)> RelayAsync(JsonElement item)
    {
        var body = item.GetProperty("body");
        var frame = await Rpc.CallAsync(Far.Messages, Far.NewPeer(), "msg.relay", new JsonObject
        {
            ["window"] = true, ["to"] = body.GetProperty("to").GetString(), ["text"] = body.GetProperty("text").GetString(),
            ["from"] = new JsonObject { ["address"] = item.GetProperty("actor").GetProperty("address").GetString(), ["host"] = "near", ["verified"] = true },
        });
        return Rpc.Refusal(frame) is { } refused ? (default, refused) : (JsonSerializer.SerializeToElement(new { state = "delivered" }), null);
    }

    /// <summary>What the lead is told of its message.</summary>
    public async Task<string> StatusAsync(string id)
    {
        var frame = await Rpc.CallAsync(Near.Messages, Near.NewPeer(), "msg.status", new JsonObject { ["ids"] = new JsonArray(id), ["callerToken"] = _leadToken });
        return frame.GetProperty("result").GetProperty("messages")[0].GetProperty("state").GetString()!;
    }

    /// <summary>How often the mate has a message of that text.</summary>
    public async Task<int> CountAsync(string text)
    {
        var frame = await Rpc.CallAsync(Far.Messages, Far.NewPeer(), "msg.recv", new JsonObject { ["peek"] = true, ["callerToken"] = _mateToken });
        return frame.GetProperty("result").GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("text").GetString() == text);
    }

    public string StoredState(string id) => NearFile.Read("SELECT state FROM outbox WHERE id = $v", id).FirstOrDefault() ?? "gone";
}
