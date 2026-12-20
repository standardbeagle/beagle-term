using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// Messages between hosts (MessageRpcHandler.Delivery, DeliveryStore, DeliveryCourier): two daemons' message handlers over their
/// own files, and the window's real courier between them on bridges a test can cut at every step.
/// </summary>
public partial class MessageRpcTests
{
    private const string Far = "workspace://me@buildhost3:22";
    private const string FarLabel = "me@buildhost3:22";
    private const string Near = "basehub";

    /// <summary>A host: its terminals and its files, which outlive <see cref="Restart"/>.</summary>
    private sealed class Host : IDisposable
    {
        private readonly MailDir _dir = new();
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        public Rig Rig { get; private set; }
        public Host() => Rig = Open();
        public DeliveryStore Store => Rig.Handler.Deliveries!;
        public string Id => Store.HostId()!;
        private Rig Open() => NewRig(mailboxes: new ProcessMailboxes(new MailboxStore(_dir.Db), Time));
        public void Restart() => Rig = Open();
        public void LoseFiles()
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_dir.Db)!, "posts.db*")) File.Delete(f);
            Restart();
        }
        public void Dispose() => _dir.Dispose();
    }

    /// <summary>The window's bridge to a host's daemon, in memory.</summary>
    private sealed class Link : ISessionBridge
    {
        private sealed class Lines(Action<string> onLine) : Stream
        {
            private readonly List<byte> _line = [];
            public override void Write(byte[] b, int o, int c)
            {
                foreach (var x in b.AsSpan(o, c))
                    if (x != (byte)'\n') _line.Add(x);
                    else { var line = Encoding.UTF8.GetString([.. _line]); _line.Clear(); onLine(line); }
            }
            public override void Write(ReadOnlySpan<byte> b) => Write(b.ToArray(), 0, b.Length);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) { Write(b.ToArray(), 0, b.Length); return default; }
            public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) { Write(b, o, c); return Task.CompletedTask; }
            public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override int Read(byte[] b, int o, int c) => 0;
            public override long Seek(long o, SeekOrigin w) => 0; public override void SetLength(long v) { }
        }

        private readonly Rig _rig;
        private readonly bool _old;
        private readonly ServerClient _client;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonRpcResponse>> _waiting = new();
        private int _next;
        public ConcurrentQueue<string> Calls { get; } = new();
        /// <summary>Called before a request reaches the daemon; throws to lose it.</summary>
        public Action<string>? Before { get; set; }
        /// <summary>Called when the daemon has handled a request, before its answer is seen; throws to lose the answer.</summary>
        public Action<string>? After { get; set; }

        /// <param name="old">A daemon from before <c>delivery.*</c>.</param>
        public Link(Host host, bool old = false)
        {
            (_rig, _old) = (host.Rig, old);
            _client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(new Lines(OnLine), new UTF8Encoding(false)) { AutoFlush = true });
        }

        private void OnLine(string line)
        {
            var o = JsonDocument.Parse(line).RootElement;
            if (o.TryGetProperty("method", out var m)) NotificationReceived?.Invoke(this, new(m.GetString()!, o.GetProperty("params").Clone()));
            else if (_waiting.TryRemove(o.GetProperty("id").GetInt32(), out var t)) t.TrySetResult(JsonRpcProtocol.TryParseResponse(line)!);
        }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Before?.Invoke(method);
            Calls.Enqueue(method);
            var id = Interlocked.Increment(ref _next);
            if (_old && method.StartsWith("delivery.", StringComparison.Ordinal)) return new(id, null, new(-32601, "Method not found"));
            var answer = _waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _rig.Handler.HandleAsync(method, _client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, @params))!, ct);
            var r = await answer.Task.WaitAsync(Bound, ct);
            After?.Invoke(method);
            return r;
        }

        /// <summary>The connection ends, as the daemon sees it.</summary>
        public void Dispose() => _rig.Handler.CleanupClient(_client.Id);
        string ISessionBridge.Host => "link";
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
    }

    private static Link Join(DeliveryCourier courier, string? key, Link link)
    {
        link.NotificationReceived += (_, e) => { if (e.Method == "delivery.changed") courier.Changed(key, e.Params!.Value); };
        courier.Attach(key, link);
        return link;
    }

    private static void Part(DeliveryCourier courier, string? key, Link link)
    {
        courier.Detach(key, link);
        link.Dispose();
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("never: " + what);
            await Task.Delay(10);
        }
    }

    /// <summary>The near host has heard of the far one from a window, which is gone.</summary>
    private static void Heard(Host near, Host far, bool old = false) =>
        near.Store.Seen([new(old ? "old:" + FarLabel : far.Id, FarLabel, [Far, FarLabel], [Far, FarLabel, "buildhost3"], !old)]);

    private static async Task<JsonElement> SendFarAsync(Host near, string text, string to = "reviewer", string? retryOf = null, bool now = false) =>
        await CallAsync(near.Rig, "msg.send", new { from = near.Rig.LeadPane, to = "buildhost3/" + to, text, retryOf, now });

    private static string IdOf(JsonElement reply) => Result(reply).GetProperty("messageId").GetString()!;
    private static JsonElement First(JsonElement reply) => Result(reply).GetProperty("results")[0];
    private static async Task<string[]> MateReadsAsync(Host host) =>
        Texts(await CallAsync(host.Rig, host.Rig.Other, "msg.recv", new { @as = host.Rig.MatePane }));
    private static async Task<string[]> LeadReadsAsync(Host host) =>
        Texts(await CallAsync(host.Rig, host.Rig.Other, "msg.recv", new { @as = host.Rig.LeadPane }));
    private static async Task<JsonElement> StatusAsync(Host near, string id) =>
        Result(await CallAsync(near.Rig, "msg.status", new { from = near.Rig.LeadPane, ids = new[] { id } })).GetProperty("messages")[0].Clone();

    // ---- who may call -------------------------------------------------------------------------

    /// <summary>A program in a terminal says it is the window: refused on every call, and nothing it posts arrives.</summary>
    [Theory]
    [InlineData("delivery.courier")]
    [InlineData("delivery.pending")]
    [InlineData("delivery.accept")]
    [InlineData("delivery.claim")]
    [InlineData("delivery.settle")]
    public async Task ATerminalsToken_MayCallNothingOfTheCouriers(string method)
    {
        using var host = new Host();
        var id = "d-" + new string('a', 32);
        var origin = "h-" + new string('b', 32);
        var args = new
        {
            window = true, callerToken = ProcessTokens.Issue("p-lead"), toHost = host.Id, id, hosts = Array.Empty<object>(),
            from = new { hostId = origin, label = "far" }, outcome = new { state = "delivered" },
            item = new { id, seq = 1, kind = "message", @class = "record", body = new { to = "reviewer", text = "forged" }, actor = new { address = "%1", verified = true } },
        };
        Assert.Equal("not-window", Reason(await CallAsync(host.Rig, host.Rig.Cli, method, args)));
        // And having been refused once, it is no window without the token either.
        Assert.Equal("not-window", Reason(await CallAsync(host.Rig, host.Rig.Cli, method, new { window = true, toHost = host.Id, id, args.from, args.item, args.outcome })));
        Assert.Empty(await MateReadsAsync(host));
        Assert.False(host.Store.OutcomeOf(origin, id).Known);
    }

    private static object Handed(Host to, string id, long seq, string text = "x", string? after = null, long floor = 0, string recipient = "reviewer", string? origin = null) => new
    {
        window = true, toHost = to.Id, floor, from = new { hostId = origin ?? "h-" + new string('b', 32), label = "far" },
        item = new { id, seq, after, kind = "message", @class = "record", body = new { to = recipient, text }, actor = new { address = "%1", processId = "p-x", verified = true } },
    };

    private static string ItemId(int n) => "d-" + n.ToString("x32");

    // ---- from one host to the other -------------------------------------------------------------

    [Fact]
    public async Task ToAConnectedHost_IsDeliveredWhileTheSenderWaits_AndAReplyFindsItsWayBack()
    {
        using Host near = new(), far = new();
        using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.PeerOf(far.Id) is not null && far.Store.PeerOf(near.Id) is not null, "both hosts know each other");

        var sent = await SendFarAsync(near, "review please");
        Assert.True(First(sent).GetProperty("delivered").GetBoolean());
        Assert.Equal(FarLabel + "/" + far.Rig.MatePane, First(sent).GetProperty("address").GetString());

        var m = Assert.Single(Result(await CallAsync(far.Rig, far.Rig.Other, "msg.recv", new { @as = far.Rig.MatePane })).GetProperty("messages").EnumerateArray());
        Assert.Equal(IdOf(sent), m.GetProperty("messageId").GetString());
        Assert.Equal(Near + "/" + near.Rig.LeadPane, m.GetProperty("from").GetProperty("address").GetString());
        Assert.True(m.GetProperty("from").GetProperty("verified").GetBoolean());

        var reply = await CallAsync(far.Rig, far.Rig.Other, "msg.send", new { from = far.Rig.MatePane, replyTo = IdOf(sent), text = "done" });
        Assert.True(First(reply).GetProperty("delivered").GetBoolean());
        Assert.Equal(["done"], await LeadReadsAsync(near));
        // A name nobody has is refused while its sender waits, and it is not told twice.
        var wrong = await SendFarAsync(near, "x", to: "nobody");
        Assert.Equal("no-recipient", Reason(wrong));
        Assert.Empty(near.Store.Untold());
        Assert.Empty(await LeadReadsAsync(near));
        // The host's own name, as the window calls it, is this host.
        Assert.True(First(await CallAsync(near.Rig, "msg.send", new { from = near.Rig.LeadPane, to = Near + "/reviewer", text = "here" })).GetProperty("delivered").GetBoolean());
        Assert.Equal(["here"], await MateReadsAsync(near));
    }

    [Fact]
    public async Task ToAHostThatIsAway_IsQueuedAndSaysSo_AndArrivesOnce_InOrder_AfterBothDaemonsRestarted()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var one = await SendFarAsync(near, "one");
        Assert.False(First(one).GetProperty("delivered").GetBoolean());
        Assert.True(First(one).GetProperty("queued").GetBoolean());
        Assert.Equal("queued", First(one).GetProperty("status").GetString());
        Assert.Contains("not delivered yet", First(one).GetProperty("note").GetString());
        await SendFarAsync(near, "two");
        Assert.Equal("queued", (await StatusAsync(near, IdOf(one))).GetProperty("state").GetString());
        // A retry is the same message, not another.
        Assert.Equal(IdOf(one), IdOf(await SendFarAsync(near, "one", retryOf: IdOf(one))));
        Assert.Equal("no-window", Reason(await SendFarAsync(near, "at once or not at all", now: true)));

        near.Restart();
        far.Restart();
        using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        // The first answer is lost: the item is handed over again, and answered as before.
        var lost = 0;
        Join(courier, Far, new Link(far) { After = m => { if (m == "delivery.accept" && Interlocked.Exchange(ref lost, 1) == 0) throw new IOException("cut"); } });
        await Eventually(() => Volatile.Read(ref lost) == 1, "a hand-over whose answer was lost");
        courier.Changed(null, JsonSerializer.SerializeToElement(new { toHosts = new[] { far.Id } }));
        await Eventually(() => near.Store.Pending(far.Id).Items.Count == 0, "everything delivered");
        Assert.Equal(["one", "two"], await MateReadsAsync(far));
        Assert.Equal("delivered", near.Store.Get(IdOf(one))!.State);
    }

    [Fact]
    public async Task AWindowTooOldToCarry_IsNamedAtOnce()
    {
        using Host near = new(), far = new();
        WindowFeed(near.Rig, new ConcurrentQueue<JsonElement>());
        Assert.Equal("old-window", Reason(await SendFarAsync(near, "x")));
        Heard(near, far);
        var sent = First(await SendFarAsync(near, "x"));
        Assert.Equal("old-window", sent.GetProperty("reason").GetString());
        Assert.Contains("waits for an updated BeagleTerm window", sent.GetProperty("note").GetString());
    }

    // ---- once, in order, and never stuck -------------------------------------------------------

    [Fact]
    public async Task TwoWindowsHandOverTheSameItemAtOnce_ItIsThereOnce_AndBothAreAnsweredTheSame()
    {
        using var far = new Host();
        for (var round = 1; round <= 20; round++)
        {
            using Link a = new(far), b = new(far);
            using var start = new Barrier(2);
            var both = new[] { a, b }.Select(w => Task.Factory.StartNew(() =>
            {
                Assert.True(start.SignalAndWait(Bound));
                return w.SendRequestAsync("delivery.accept", Handed(far, ItemId(round), round, "m" + round));
            }, TaskCreationOptions.LongRunning).Unwrap()).ToArray();
            var answers = await Task.WhenAll(both).WaitAsync(Bound);
            Assert.All(answers, r => Assert.Equal("delivered", r.Result!.Value.GetProperty("outcome").GetProperty("state").GetString()));
            Assert.Equal(answers[0].Result!.Value.GetRawText(), answers[1].Result!.Value.GetRawText());
            Assert.Equal(["m" + round], await MateReadsAsync(far));
        }
    }

    [Fact]
    public async Task AnItemWhoseFormerNeverArrived_IsNotTaken_AndAWrongHostTakesNothing()
    {
        using var far = new Host();
        using var window = new Link(far);
        async Task<string?> Why(object args) => (await window.SendRequestAsync("delivery.accept", args)).Error?.Data?.GetProperty("reason").GetString();
        Assert.Equal("out-of-order", await Why(Handed(far, ItemId(2), 2, after: ItemId(1))));
        Assert.Null(await Why(Handed(far, ItemId(1), 1, "first")));
        Assert.Null(await Why(Handed(far, ItemId(2), 2, "second", after: ItemId(1))));
        using var other = new Host();
        Assert.Equal("wrong-host", await Why(Handed(other, ItemId(3), 3)));
        Assert.Equal(["first", "second"], await MateReadsAsync(far));
        // A recipient that may still arrive with the terminals a start takes over is not refused.
        far.Rig.Handler.Settled = () => false;
        Assert.Equal("starting", await Why(Handed(far, ItemId(4), 4, recipient: "p-later")));
        far.Rig.Handler.Settled = () => true;
        var refused = await window.SendRequestAsync("delivery.accept", Handed(far, ItemId(4), 4, recipient: "p-later"));
        Assert.Equal("no-recipient", refused.Result!.Value.GetProperty("outcome").GetProperty("reason").GetString());
        // A refused item counts as one that came: what follows it is taken.
        Assert.Null(await Why(Handed(far, ItemId(5), 5, "third", after: ItemId(4))));
    }

    /// <summary>The item before was settled, or the receiver lost its file and knows no id: what waits behind it still goes.</summary>
    [Fact]
    public async Task WhatWaitsBehindASettledItem_IsOfferedWithoutIt_AndAReceiverThatForgotEverythingTakesIt()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var one = IdOf(await SendFarAsync(near, "one"));
        var two = IdOf(await SendFarAsync(near, "two"));
        var three = IdOf(await SendFarAsync(near, "three"));
        Assert.Equal([null, one, two], near.Store.Pending(far.Id).Items.Select(o => o.After));
        near.Store.Settle(one, new("refused", "no-recipient"));
        Assert.Equal([null, two], near.Store.Pending(far.Id).Items.Select(o => o.After));

        using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        var toFar = new Link(far);
        // The far host takes "two" and then loses its file: no hand-over after the first gets through.
        var taken = 0;
        toFar.Before = m => { if (m == "delivery.accept" && Interlocked.Increment(ref taken) >= 2) throw new IOException("cut"); };
        Join(courier, null, new Link(near));
        Join(courier, Far, toFar);
        await Eventually(() => Volatile.Read(ref taken) >= 2, "the second hand-over was cut");
        Part(courier, Far, toFar);
        far.LoseFiles();
        var id = far.Id;
        // The id is not in the file that was lost: it is the same host, and "three" names nobody before it.
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.Get(three)!.State == "delivered", "what waited arrived");
        Assert.Equal(id, near.Store.Get(three)!.ToHost);
        Assert.Equal(["three"], await MateReadsAsync(far));
    }

    // ---- the clocks ---------------------------------------------------------------------------

    [Fact]
    public async Task AfterNinetyDaysOnThisHostsClock_AnItemIsGivenUp_ItsSenderTold_AndTheNextGoesOn()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var old = IdOf(await SendFarAsync(near, "too old"));
        near.Time.Advance(TimeSpan.FromDays(89));
        var next = IdOf(await SendFarAsync(near, "still good"));
        near.Rig.Handler.StartDeliveries();
        Assert.Empty(await LeadReadsAsync(near));

        near.Time.Advance(TimeSpan.FromDays(2)); // also what a clock that jumps does
        await Eventually(() => near.Store.Get(old)!.State == "expired", "given up by the timer");
        near.Rig.Handler.StopDeliveries();
        var told = Assert.Single(await LeadReadsAsync(near));
        Assert.Contains(old, told);
        Assert.Contains("given up", told);
        Assert.Contains("too old", told);
        var offer = Assert.Single(near.Store.Pending(far.Id).Items);
        Assert.Equal((next, (string?)null), (offer.Item.Id, offer.After));
        Assert.Equal("expired", (await StatusAsync(near, old)).GetProperty("state").GetString());
        // Told once, however often it is looked at.
        near.Restart();
        near.Rig.Handler.StartDeliveries();
        near.Rig.Handler.StopDeliveries();
        Assert.Empty(await LeadReadsAsync(near));
    }

    [Fact]
    public void AClockSetBack_OnlyOffersLonger()
    {
        using Host near = new(), far = new();
        var ahead = new DeliveryStore(near.Rig.Handler.Mailboxes.Store!, new FakeTimeProvider(new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var id = ahead.Accept(far.Id, new("reviewer", "x", null, null), new("%1", "p-lead", "%1", null, null, true)).Item!.Id;
        Assert.Empty(near.Store.GiveUp());
        Assert.Equal(id, Assert.Single(near.Store.Pending(far.Id).Items).Item.Id);
    }

    /// <summary>The receiver forgets by the sender's floor and a count, never by a clock: an item still on offer is never forgotten.</summary>
    [Fact]
    public void TheReceiverForgetsOnlyWhatIsNotOfferedAnyMore()
    {
        using var far = new Host();
        var store = new DeliveryStore(far.Rig.Handler.Mailboxes.Store!, far.Time) { OutcomesKept = 2 };
        for (var n = 1; n <= 6; n++) Assert.True(store.Remember(DeliveryStore.TakenAs("h-x", ItemId(n), n, new("delivered"))));
        far.Time.Advance(TimeSpan.FromDays(4000));
        store.Forget("h-x", floor: 3, every: 1);
        Assert.Equal([false, false, true, true, true, true], Enumerable.Range(1, 6).Select(n => store.OutcomeOf("h-x", ItemId(n)).Known));
        store.Forget("h-x", floor: 100, every: 1);
        Assert.Equal([false, false, false, false, true, true], Enumerable.Range(1, 6).Select(n => store.OutcomeOf("h-x", ItemId(n)).Known));
    }

    // ---- a daemon that cannot tell a repeat ----------------------------------------------------

    [Fact]
    public async Task AnOlderReceiver_IsSentAMessageOnce_AndWhenTheAnswerIsLostTheSenderIsToldNobodyKnows()
    {
        using Host near = new(), far = new();
        Heard(near, far, old: true);
        var one = IdOf(await SendFarAsync(near, "one"));
        using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        var toFar = new Link(far, old: true);
        toFar.After = m => { if (m == "msg.relay") { toFar.After = null; throw new IOException("cut"); } };
        Join(courier, Far, toFar);
        await Eventually(() => near.Store.Get(one)!.State == "uncertain", "nobody can say");

        var told = Assert.Single(await LeadReadsAsync(near));
        Assert.Contains("may or may not have arrived", told);
        Assert.Contains("not sent again", told);
        // The next one goes, to the same daemon, and the first is not sent a second time.
        var two = First(await SendFarAsync(near, "two"));
        Assert.True(two.GetProperty("delivered").GetBoolean());
        Assert.Equal(["one", "two"], await MateReadsAsync(far));
        Assert.Equal(2, toFar.Calls.Count(c => c == "msg.relay"));
    }

    [Fact]
    public async Task AClaim_IsOneCouriers_AndWhenItIsGoneOrTheDaemonIs_TheSenderIsTold_AndALateReportCorrectsIt()
    {
        using Host near = new(), far = new();
        Heard(near, far, old: true);
        var one = IdOf(await SendFarAsync(near, "one"));
        Link a = new(near), b = new(near);
        foreach (var w in new[] { a, b }) Assert.False((await w.SendRequestAsync("delivery.courier", new { window = true, hosts = Array.Empty<object>() })).IsError);
        async Task<bool> Claims(Link w, string id, bool release = false) =>
            (await w.SendRequestAsync("delivery.claim", new { window = true, id, release })).Result!.Value.GetProperty("granted").GetBoolean();
        Assert.True(await Claims(a, one));
        Assert.False(await Claims(b, one));
        Assert.False(await Claims(b, one, release: true));
        Assert.True(await Claims(a, one, release: true));
        Assert.True(await Claims(b, one));
        Assert.Empty(near.Store.Pending("old:" + FarLabel).Items);
        a.Dispose();
        Assert.Equal("sent", near.Store.Get(one)!.State);
        b.Dispose();
        Assert.Equal("uncertain", near.Store.Get(one)!.State);
        Assert.Contains("may or may not have arrived", Assert.Single(await LeadReadsAsync(near)));
        using var late = new Link(near);
        Assert.False((await late.SendRequestAsync("delivery.settle", new { window = true, id = one, outcome = new { state = "delivered", address = "%2" } })).IsError);
        Assert.Equal("delivered", near.Store.Get(one)!.State);

        var two = IdOf(await SendFarAsync(near, "two"));
        Assert.True(near.Store.Claim(two, "another-daemon:c1"));
        near.Restart();
        near.Rig.Handler.StartDeliveries();
        near.Rig.Handler.StopDeliveries();
        Assert.Equal("uncertain", near.Store.Get(two)!.State);
        Assert.Contains(two, Assert.Single(await LeadReadsAsync(near)));
    }

    [Fact]
    public async Task AnOlderHostThatIsUpdated_IsHandedWhatWaitedForIt()
    {
        using Host near = new(), far = new();
        Heard(near, far, old: true);
        var id = IdOf(await SendFarAsync(near, "waited"));
        using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.Get(id)!.State == "delivered", "handed over");
        Assert.Equal(["waited"], await MateReadsAsync(far));
    }

    // ---- hosts --------------------------------------------------------------------------------

    /// <summary>A copied disk: two machines say the same id. Nothing is handed to either, and the sender reads why.</summary>
    [Fact]
    public async Task TwoMachinesWithOneId_AreHandedNothing()
    {
        using Host near = new(), far = new();
        using var window = new Link(near);
        await window.SendRequestAsync("delivery.courier", new
        {
            window = true,
            hosts = new[] { new { hostId = far.Id, label = FarLabel, exact = new[] { FarLabel }, names = new[] { "buildhost3" }, takes = true, problem = "same-id" } },
        });
        var sent = First(await SendFarAsync(near, "x"));
        Assert.Equal("same-id", sent.GetProperty("reason").GetString());
        Assert.Contains("copied disk", sent.GetProperty("note").GetString());
    }

    [Fact]
    public void ANameSeveralHostsHave_IsTheOneConnected_ElseAmbiguous_AndAnOwnNameWins()
    {
        using var near = new Host();
        near.Store.Seen([new("h-1", "me@b:22", ["me@b:22"], ["me@b:22", "b"], true), new("h-2", "ops@b:22", ["ops@b:22"], ["ops@b:22", "b"], true)]);
        Assert.Equal(2, near.Store.Find("b", new HashSet<string>()).Count);
        Assert.Equal("h-2", Assert.Single(near.Store.Find("B", new HashSet<string> { "h-2" })).HostId);
        Assert.Equal("h-1", Assert.Single(near.Store.Find("me@b:22", new HashSet<string> { "h-2" })).HostId);
        Assert.Empty(near.Store.Find("c", new HashSet<string>()));
    }

    [Fact]
    public void WaitingItemsAreBounded_AndTheNewestIsRefused()
    {
        using var near = new Host();
        DeliveryStore.Actor me = new("%1", "p-lead", "%1", null, null, true);
        for (var n = 0; n < DeliveryStore.MaxWaitingPerHost; n++) Assert.Null(near.Store.Accept("h-1", new("a", "x", null, null), me).Reason);
        Assert.Equal("host-full", near.Store.Accept("h-1", new("a", "x", null, null), me).Reason);
        Assert.Null(near.Store.Accept("h-2", new("a", "x", null, null), me).Reason);
        Assert.Equal(DeliveryStore.PageItems, near.Store.Pending("h-1").Items.Count);
    }

    /// <summary>The recipient was closed while the message waited, and its agent resumed in another terminal: that one gets it.</summary>
    [Fact]
    public async Task AMessageForAnAgentThatWasResumed_ReachesItsNewTerminal()
    {
        using var far = new Host();
        far.Rig.Handler.OnConversationResumed("p-gone", "p-between");
        far.Rig.Handler.OnConversationResumed("p-between", "p-mate");
        using var window = new Link(far);
        var r = await window.SendRequestAsync("delivery.accept", Handed(far, ItemId(1), 1, "for you", recipient: "p-gone"));
        Assert.Equal("p-mate", r.Result!.Value.GetProperty("outcome").GetProperty("processId").GetString());
        Assert.Equal(["for you"], await MateReadsAsync(far));
    }
}
