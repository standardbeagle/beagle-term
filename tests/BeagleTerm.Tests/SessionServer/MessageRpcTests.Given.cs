using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Messaging;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// Answers and settings for a host that is away (MessageRpcHandler.Given): what may be given, by whom, and the window's real courier with them. Each order of events is
/// in the models (outbox-answer.kdl, outbox-setting.kdl), which drive the real post.answer and desktop.rename.
/// </summary>
public partial class MessageRpcTests
{
    private const string SeenAt = "2030-01-01T00:00:00.0000000Z";

    private static object Give(string id, string kind = DeliveryKinds.Answer, string to = "post-1", object? data = null, string host = FarLabel, string? title = "Which one?",
        string? device = null, bool? remote = null) =>
        new { window = true, remote, id, host, kind, to, title, device, data = data ?? new { seen = SeenAt, choices = new[] { "yes" } } };

    private static object Name(string value, params string[] seen) => new { seen, value };

    private static async Task<JsonElement[]> GivenAsync(Host host) =>
        [.. Result(await CallAsync(host.Rig, host.Rig.Window, "delivery.given", new { window = true })).GetProperty("items").EnumerateArray()];

    /// <summary>The host takes settings and answers, and keeps what it was given.</summary>
    private static ConcurrentQueue<string> Takes(Host host, string name = "Seen")
    {
        var got = new ConcurrentQueue<string>();
        host.Rig.Handler.ApplySetting = (_, key, seen, value) =>
        {
            if (name != value && !seen.Contains(name)) return new(MessageRpcHandler.SettingState.Changed, name);
            got.Enqueue($"{key}={name = value}");
            return new(MessageRpcHandler.SettingState.Applied);
        };
        host.Rig.Handler.GiveAnswer = (a, _) =>
        {
            got.Enqueue($"{a.PostId}:{string.Join(",", a.Choices)}");
            host.Store.Remember(DeliveryStore.TakenAs(a.Origin, a.Id!, a.Seq, new(DeliveryStore.Delivered)));
            return Task.FromResult(new PostRpcHandler.AnswerResult("event", null));
        };
        return got;
    }

    [Fact]
    public void TheKinds_AreThese_AndAPhoneGivesAnswersOnly()
    {
        Assert.Equal(["answer", "setting.desktop-name", "setting.project-pin"], DeliveryKinds.Given.Order(StringComparer.Ordinal));
        Assert.Equal(["answer"], DeliveryKinds.Given.Where(DeliveryKinds.ForDevices));
    }

    /// <summary>Nothing but a fixed kind with what that kind holds is kept, and a kind nobody knows is not taken from a courier either.</summary>
    [Fact]
    public async Task WhatIsNotOfAFixedKind_IsNeitherKeptNorTaken()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var got = Takes(far);
        async Task<string> No(object args) => Reason(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", args));
        foreach (var kind in new[] { "message", "setting", "setting.permission-level", "consent", "command" })
            Assert.Equal("unsupported", await No(Give(ItemId(1), kind)));
        Assert.Equal("bad-request", await No(Give(ItemId(1), data: new { choices = new[] { "yes" } })));
        Assert.Equal("bad-request", await No(Give(ItemId(1), data: new { seen = SeenAt, partial = true })));
        Assert.Equal("bad-request", await No(Give(ItemId(1), data: new { seen = SeenAt, answers = new { q1 = "yes" } })));
        Assert.Equal("bad-request", await No(Give(ItemId(1), DeliveryKinds.ProjectPin, "folder:x", Name("maybe", "true"))));
        Assert.Equal("bad-request", await No(Give(ItemId(1), DeliveryKinds.DesktopName, "d1", Name("  ", "Seen"))));
        Assert.Equal("bad-request", await No(Give(ItemId(1), DeliveryKinds.DesktopName, "d1", Name("New"))));
        Assert.Equal("no-window", await No(Give(ItemId(1), host: "nobody")));
        Assert.Empty(await GivenAsync(near));

        var forged = await CallAsync(far.Rig, far.Rig.Window, "delivery.accept", new
        {
            window = true, toHost = far.Id, from = new { hostId = near.Id, label = "near" },
            item = new { id = ItemId(2), seq = 1, kind = "setting.permission-level", @class = "record", body = new { to = "d1", data = Name("allow-all", "ask") } },
        });
        Assert.Equal("unsupported", Reason(forged));
        Assert.Empty(got);
    }

    /// <summary>The text is refused as it is, with the reason, and is nowhere in the file; a title only names the question, so it is shown without the secret.</summary>
    [Fact]
    public async Task AnAnswerThatLooksLikeASecret_IsNotSaved_AndNotChanged()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var secret = "ghp_" + new string('a', 36);
        foreach (var data in new object[]
                 {
                     new { seen = SeenAt, text = "use " + secret }, new { seen = SeenAt, actionId = "send", values = new { password = "correct-horse-battery" } },
                     new { seen = SeenAt, actionId = "send", values = new { note = new[] { secret } } },
                 })
            Assert.Equal("looks-secret", Reason(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1), data: data))));
        Assert.Empty(await GivenAsync(near));
        foreach (var file in Directory.GetFiles(near.Folder, "posts.db*"))
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new StreamReader(f, System.Text.Encoding.Latin1);
            Assert.DoesNotContain(secret, r.ReadToEnd());
        }
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1), data: new { seen = SeenAt, text = "the second one, and rotate the password" })));
        Assert.Equal("the second one, and rotate the password", Assert.Single(await GivenAsync(near)).GetProperty("text").GetString());
    }

    /// <summary>Asked again under its own id it is the one there is; by another window it is already waiting, and the refusal carries it.</summary>
    [Fact]
    public async Task TheSameAnswer_IsGivenOnce_AndASecondIsShownTheFirst()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1))));
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1))));
        var again = await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(2), data: new { seen = SeenAt, choices = new[] { "no" } }));
        Assert.Equal("already-waiting", Reason(again));
        Assert.Equal(ItemId(1), again.GetProperty("error").GetProperty("data").GetProperty("item").GetProperty("id").GetString());
        var shown = Assert.Single(await GivenAsync(near));
        Assert.Equal(("waiting", "yes", "desktop"), (shown.GetProperty("state").GetString(), shown.GetProperty("choices")[0].GetString(), shown.GetProperty("on").GetString()));
    }

    /// <summary>A phone's answers, through the phone service with its proof: it sees answers only, gives answers only, and what it gave is gone with it.</summary>
    [Fact]
    public async Task APhone_GivesAnswersOnly_AndWhatItGaveGoesWithIt()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Expects(near);
        var phone = near.Rig.Other;
        Assert.Equal("not-window", Reason(await CallAsync(near.Rig, phone, "delivery.give", Give(ItemId(1), device: "dev-a", remote: true))));
        Result(await CallAsync(near.Rig, phone, "delivery.given", new { window = true, remote = true, proof = CourierProof.For(Key, near.Id) }));
        var hears = near.Rig.Cli;
        Result(await CallAsync(near.Rig, hears, "delivery.given", new { window = true, remote = true, proof = CourierProof.For(Key, near.Id), subscribe = true }));
        Assert.Equal("not-for-devices", Reason(await CallAsync(near.Rig, phone, "delivery.give", Give(ItemId(1), DeliveryKinds.DesktopName, "d1", Name("New", "Seen"), device: "dev-a", remote: true))));
        Assert.Equal("bad-request", Reason(await CallAsync(near.Rig, phone, "delivery.give", Give(ItemId(1), remote: true))));
        Result(await CallAsync(near.Rig, phone, "delivery.give", Give(ItemId(1), device: "dev-a", remote: true)));
        Result(await CallAsync(near.Rig, phone, "delivery.give", Give(ItemId(2), to: "post-2", device: "dev-b", remote: true)));
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(3), DeliveryKinds.DesktopName, "d1", Name("New", "Seen"))));
        // The phone service hears of the setting as of a change, and not what it is.
        var last = Frames(hears).Last(f => f.TryGetProperty("method", out var m) && m.GetString() == "delivery.givenChanged").GetProperty("params").GetProperty("items");
        Assert.All(last.EnumerateArray(), i => Assert.Equal("answer", i.GetProperty("kind").GetString()));
        Assert.Equal("not-found", Reason(await CallAsync(near.Rig, phone, "delivery.takeBack", new { window = true, remote = true, id = ItemId(3) })));

        var cancelled = Result(await CallAsync(near.Rig, phone, "delivery.cancelDevice", new { window = true, remote = true, device = "dev-a" }));
        Assert.Equal(1, cancelled.GetProperty("cancelled").GetInt32());
        Assert.Equal([ItemId(2), ItemId(3)], (await GivenAsync(near)).Select(i => i.GetProperty("id").GetString()).Order());
        // Nor by the daemon that serves next: an answer on its way through a live upgrade is passed on to that one.
        near.Restart();
        Assert.Equal("not-for-devices", Reason(await CallAsync(near.Rig, near.Rig.Other, "delivery.give",
            new { window = true, remote = true, proof = CourierProof.For(Key, near.Id), id = ItemId(4), host = FarLabel, kind = DeliveryKinds.Answer, to = "post-4", title = "Which one?", device = "dev-a", data = new { seen = SeenAt, choices = new[] { "yes" } } })));
    }

    /// <summary>An item that ends while this daemon hands over is told by the one that serves next: a notice written here now is in an Inbox nobody reads.</summary>
    [Fact]
    public async Task WhatEndsDuringAHandOver_IsToldByTheDaemonThatServesNext()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var told = new List<string>();
        near.Rig.Handler.GivenEnded = end => { told.Add("old"); return true; };
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1))));
        near.Rig.Handler.Mailboxes.Freeze();
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.settle", new { window = true, id = ItemId(1), outcome = new { state = "refused", reason = "gone" } }));
        Assert.Equal("refused", near.Store.Get(ItemId(1))!.State);
        Assert.Empty(told);

        near.Restart();
        near.Rig.Handler.GivenEnded = end => { told.Add("new"); return true; };
        near.Rig.Handler.StartDeliveries();
        Assert.Equal(["new"], told);
    }

    /// <summary>What a removed phone gave and a courier had in hand may be there: it is not handed over again, and the user is told so.</summary>
    [Fact]
    public async Task AnAnswerOfARemovedPhone_ThatACourierHadInHand_EndsAsUncertain()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var told = new List<string>();
        near.Rig.Handler.GivenEnded = end => { told.Add($"{end.Title}: {end.Body}"); return true; };
        near.Store.Give(ItemId(1), far.Id, DeliveryKinds.Answer, new("post-1", "Which one?", null, null, Data: JsonSerializer.SerializeToElement(new { seen = SeenAt, choices = new[] { "yes" } })),
            new("user", null, null, null, null, true, "web", "dev-a"));
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.courier", new { window = true, hosts = Array.Empty<object>() }));
        Assert.True(Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.claim", new { window = true, id = ItemId(1) })).GetProperty("granted").GetBoolean());
        var cancelled = Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.cancelDevice", new { window = true, device = "dev-a" }));
        Assert.Equal((0, 1), (cancelled.GetProperty("cancelled").GetInt32(), cancelled.GetProperty("uncertain").GetInt32()));
        Assert.Equal("uncertain", Assert.Single(await GivenAsync(near)).GetProperty("state").GetString());
        Assert.Contains("a device you removed", Assert.Single(told));
        Assert.Empty(near.Store.Pending(far.Id, given: true).Items);
    }

    /// <summary>Given while the host is away; when the window connects it, each arrives once, in order, and the list says so.</summary>
    [Fact]
    public async Task TheWindowsCourier_BringsThemOnce_AndTheListSaysDelivered()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var got = Takes(far);
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1))));
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(2), DeliveryKinds.DesktopName, "d1", Name("New", "Seen"))));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        var lost = 0;
        // Its first answer is lost on the way back: the same one is handed over again, and is not given twice.
        Join(courier, Far, new Link(far) { After = m => { if (m == "delivery.accept" && Interlocked.Increment(ref lost) == 1) throw new IOException("cut"); } });
        await Eventually(() => near.Store.Get(ItemId(1))!.State == "delivered" && near.Store.Get(ItemId(2))!.State == "delivered", "both arrived");
        Assert.Equal(["post-1:yes", "d1=New"], got);
        Assert.All(await GivenAsync(near), i => Assert.Equal("delivered", i.GetProperty("state").GetString()));
    }

    /// <summary>The host's own value changed after the user saw it: it stays, and the user is told what it is.</summary>
    [Fact]
    public async Task ASettingThatWasChangedThere_Stays_AndTheUserIsTold()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var got = Takes(far, name: "Theirs");
        string? told = null;
        near.Rig.Handler.GivenEnded = end => { told = $"{end.Title}: {end.Body}"; return true; };
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1), DeliveryKinds.DesktopName, "d1", Name("New", "Seen"), title: "Seen")));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.Get(ItemId(1))!.State == "refused" && near.Store.Untold().Count == 0, "it was refused");
        Assert.Empty(got);
        Assert.Contains("\"Theirs\"", told);
        var shown = Assert.Single(await GivenAsync(near));
        Assert.Equal(("changed", "Theirs"), (shown.GetProperty("reason").GetString(), shown.GetProperty("now").GetString()));
    }

    /// <summary>A later change names every value the user went past, unless the host judges the earlier one by itself: then only what that one chose.</summary>
    [Fact]
    public async Task ALaterChange_NamesTheOlderValue_OnlyWhenTheHostNeverJudgesTheEarlierOne()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        async Task<string> SeenByAsync(int id, string value, string shown)
        {
            Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(id), DeliveryKinds.DesktopName, "d1", Name(value, shown))));
            return string.Join(",", DeliveryStore.Setting.From(near.Store.Get(ItemId(id))!.Body.Data)!.Seen);
        }
        Assert.Equal("A", await SeenByAsync(1, "B", "A"));
        // It takes the place of one that no courier had: the host still has A.
        Assert.Equal("B,A", await SeenByAsync(2, "C", "B"));
        Assert.Null(near.Store.Get(ItemId(1)));
        // Delivered: A there now is somebody's own choice.
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        var got = Takes(far, name: "A");
        Join(courier, null, new Link(near));
        var link = Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.Get(ItemId(2))!.State == "delivered", "it arrived");
        Assert.Equal(["d1=C"], got);
        // The host stops answering, so the next ones stay here.
        link.Before = _ => throw new IOException("cut");
        Assert.Equal("C", await SeenByAsync(3, "D", "C"));
    }

    /// <summary>A courier had the earlier one and did not report: it stays and goes first, so the later one leaves the older value to it.</summary>
    [Fact]
    public async Task ALaterChange_AfterOneThatMayBeThere_NamesOnlyWhatThatOneChose()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1), DeliveryKinds.DesktopName, "d1", Name("B", "A"))));
        Assert.True(near.Store.Claim(ItemId(1), "d:courier"));
        near.Store.Abandon("d:courier");
        Assert.True(near.Store.WasHanded(ItemId(1)));
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(2), DeliveryKinds.DesktopName, "d1", Name("C", "B"))));
        Assert.NotNull(near.Store.Get(ItemId(1)));
        Assert.Equal(["B"], DeliveryStore.Setting.From(near.Store.Get(ItemId(2))!.Body.Data)!.Seen);
    }

    /// <summary>A host whose BeagleTerm is too old for answers and settings is connected: nothing is taken from the list for it, and the user is told what it waits for.</summary>
    [Fact]
    public async Task AHostThatIsTooOldForThese_IsWaitedFor_UntilItIsUpdated()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var got = Takes(far);
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1))));
        async Task<(string?, bool)> StandsAsync()
        {
            var item = Assert.Single(await GivenAsync(near));
            return (item.GetProperty("state").GetString(), item.GetProperty("needsUpdate").GetBoolean());
        }
        Assert.Equal(("waiting", false), await StandsAsync());
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        var old = Join(courier, Far, new Link(far) { Instance = "i-old", BeforeGiven = true });
        await Eventually(() => near.Store.PeerOf(far.Id) is { Given: false }, "it is known to be too old");
        Assert.Equal(("waiting", true), await StandsAsync());
        Assert.Empty(got);
        // Updated: it connects anew, and takes what waits.
        courier.Detach(Far, old);
        Join(courier, Far, new Link(far) { Instance = "i-new" });
        await Eventually(() => near.Store.Get(ItemId(1))!.State == "delivered", "it arrived after the update");
        Assert.Equal(("delivered", false), await StandsAsync());
    }

    /// <summary>A session server that keeps messages and not these says so, and what was given stays here.</summary>
    [Fact]
    public async Task AHostThatCannotSaveIt_LeavesItWaiting()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        far.Rig.Handler.ApplySetting = (_, _, _, _) => new(MessageRpcHandler.SettingState.NotSaved);
        Result(await CallAsync(near.Rig, near.Rig.Window, "delivery.give", Give(ItemId(1), DeliveryKinds.DesktopName, "d1", Name("New", "Seen"))));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        var link = Join(courier, Far, new Link(far));
        await Eventually(() => link.Calls.Contains("delivery.accept") && near.Store.Get(ItemId(1))!.State == "queued", "it was handed over and not taken");
        Assert.False(far.Store.OutcomeOf(near.Id, ItemId(1)).Known);
    }

    /// <summary>The page's own path on a phone: the proof is shown when the daemon asks for it, the device is the web host's word, and the window's is ignored.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRelay_ProvesThePhoneService_AndNamesTheDevice(bool phone)
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Expects(near);
        var link = new Link(near);
        var transport = new Sent();
        var handler = new GivenMessageHandler(new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), _ => Task.FromResult<BeagleTerm.Pty.Transport.ISessionBridge>(link), () => Key) { Window = WindowDeclaration.For(phone) };
        var on = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => on[t] = h);
        await on["delivery:give"](JsonSerializer.SerializeToElement(new
        {
            correlationId = "c-1", id = ItemId(1), host = FarLabel, kind = "answer", to = "post-1", title = "Which one?", device = "dev-a", data = new { seen = SeenAt, choices = new[] { "yes" } },
        }));
        Assert.Contains("\"delivery:give:result\"", Assert.Single(transport.Messages));
        Assert.Equal(phone ? "dev-a" : null, near.Store.Get(ItemId(1))!.Actor.Device);
        Assert.True(await handler.CancelDeviceAsync("dev-a", CancellationToken.None));
        Assert.Equal(phone, near.Store.Get(ItemId(1)) is null);
    }

    private sealed class Sent : IMessageTransport
    {
        public List<string> Messages { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
