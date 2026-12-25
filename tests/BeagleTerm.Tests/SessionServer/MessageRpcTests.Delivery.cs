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
        public FakeTimeProvider Time { get; }
        public Rig Rig { get; private set; }
        public Host(FakeTimeProvider? time = null)
        {
            Time = time ?? new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
            Rig = Open();
        }
        public DeliveryStore Store => Rig.Handler.Deliveries!;
        public string Id => Store.HostId()!;
        private Rig Open() => NewRig(mailboxes: new ProcessMailboxes(new MailboxStore(_dir.Db), Time));
        public string Folder => Path.GetDirectoryName(_dir.Db)!;
        public void Restart() => Rig = Open();
        public void LoseFiles()
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_dir.Db)!, "posts.db*")) File.Delete(f);
            Restart();
        }

        private readonly object _calls = new();
        private int _running;
        private bool _closed;

        /// <summary>One call of a courier on this host; none once it is disposed.</summary>
        public async Task CallAsync(Func<Task> call)
        {
            lock (_calls)
            {
                if (_closed) throw new IOException("The host is gone");
                _running++;
            }
            try { await call(); }
            finally { lock (_calls) { _running--; Monitor.PulseAll(_calls); } }
        }

        /// <summary>A courier that was disposed may still have a call here, and it writes to these files: they go when it has ended.</summary>
        public void Dispose()
        {
            lock (_calls)
            {
                _closed = true;
                while (_running > 0) Assert.True(Monitor.Wait(_calls, Bound), "a courier's call did not end");
            }
            _dir.Dispose();
        }
    }

    /// <summary>A host's clock that holds whoever saves which hosts a window reaches: the file is open, in a transaction.</summary>
    private sealed class HoldingClock() : FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero))
    {
        private readonly ManualResetEventSlim _go = new();
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _go.Set();
        public override DateTimeOffset GetUtcNow()
        {
            if (!_go.IsSet && new System.Diagnostics.StackTrace().GetFrames().Any(f => f.GetMethod() is { Name: var n } && n.Contains("<" + nameof(DeliveryStore.Seen) + ">")))
            {
                Held.TrySetResult();
                _go.Wait(Bound);
            }
            return base.GetUtcNow();
        }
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

        private readonly Host _host;
        private readonly Rig _rig;
        private readonly bool _old;
        private readonly ServerClient _client;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonRpcResponse>> _waiting = new();
        private int _next;
        public ConcurrentQueue<string> Calls { get; } = new();
        /// <summary>Called before a request reaches the daemon; throws to lose it.</summary>
        public Action<string>? Before { get; set; }
        /// <summary>The same with what is asked, as JSON.</summary>
        public Action<string, string>? Sending { get; set; }
        /// <summary>The daemon process it says it is: here every daemon is this one.</summary>
        public string? Instance { get; set; }
        /// <summary>With <see cref="Instance"/>: a daemon from before answers and settings were kept for a host.</summary>
        public bool BeforeGiven { get; set; }
        /// <summary>Called when the daemon has handled a request, before its answer is seen; throws to lose the answer.</summary>
        public Action<string>? After { get; set; }

        /// <param name="old">A daemon from before <c>delivery.*</c>.</param>
        public Link(Host host, bool old = false)
        {
            (_host, _rig, _old) = (host, host.Rig, old);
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
            Sending?.Invoke(method, JsonSerializer.Serialize(@params));
            Calls.Enqueue(method);
            var id = Interlocked.Increment(ref _next);
            if (_old && method.StartsWith("delivery.", StringComparison.Ordinal)) return new(id, null, new(-32601, "Method not found"));
            var answer = _waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _host.CallAsync(() => _rig.Handler.HandleAsync(method, _client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, @params))!, ct));
            var r = await answer.Task.WaitAsync(Bound, ct);
            After?.Invoke(method);
            if (Instance is not null && method == "delivery.courier" && !r.IsError)
                r = r with { Result = JsonSerializer.SerializeToElement(new { hostId = r.Result!.Value.GetProperty("hostId").GetString(), daemonInstanceId = Instance, given = !BeforeGiven }) };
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

    /// <summary>An item's end is stored first and its sender told next, so only then is there a note to read.</summary>
    private static bool EndedAndTold(Host host, string id, string state) =>
        host.Store.Get(id)!.State == state && host.Store.Untold().All(i => i.Id != id);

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

    /// <summary>The mate ends, and an act after that looks who is gone (here nothing says so by itself).</summary>
    private static async Task EndMateAsync(Host host)
    {
        host.Rig.MatePty.Kill();
        await Eventually(() => host.Rig.Handler.Resolve("p-mate") is null, "the mate ended");
        await CallAsync(host.Rig, "msg.directory", new { });
    }

    /// <summary>The far mate ends with one message of the near lead's unread, while the near host is away.</summary>
    private static async Task<string> EndsUnreadAsync(Host near, Host far, DeliveryCourier courier, Link a)
    {
        await Eventually(() => near.Store.Find("buildhost3", new HashSet<string> { far.Id }).Count == 1 && far.Store.PeerOf(near.Id) is not null, "the hosts are known");
        var id = IdOf(await SendFarAsync(near, "run the tests"));
        await Eventually(() => far.Rig.Handler.Mailboxes.Count(far.Rig.MatePane) == 1, "the message is there");
        Part(courier, null, a);
        await EndMateAsync(far);
        await Eventually(() => far.Store.Pending(near.Id).Items.Count == 1, "the note waits");
        return id;
    }

    /// <summary>
    /// The recipient ends without reading: the sender on another host is told once its host is back, and once, although the
    /// recipient's daemon started again in between and has the message to tell of anew.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATerminalThatEndsWithUnreadMail_ItsSenderOnAnotherHostIsTold_Once_WhenThatHostIsBack(bool startsAgain)
    {
        using Host near = new(), far = new();
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        var (a, b) = (Join(courier, null, new Link(near)), Join(courier, Far, new Link(far)));
        var id = await EndsUnreadAsync(near, far, courier, a);
        Assert.Empty(await LeadReadsAsync(near));

        if (startsAgain)
        {
            Part(courier, Far, b);
            far.Restart(); // over its files, with the terminal: the message is that one's again, and unread again when it ends
            await CallAsync(far.Rig, "msg.directory", new { });
            await Eventually(() => far.Rig.Handler.Mailboxes.Count(far.Rig.MatePane) == 1, "the message was kept");
            await EndMateAsync(far);
            await far.Rig.Handler.SweepNeverTakenOverAsync();
            Join(courier, Far, new Link(far));
        }
        Join(courier, null, new Link(near));
        await Eventually(() => near.Rig.Handler.Mailboxes.Count(near.Rig.LeadPane) == 1, "the sender is told");
        await Eventually(() => far.Rig.Handler.Mailboxes.HeldCount == 0 && far.Store.Pending(near.Id).Items.Count == 0, "nothing is left to tell");
        await far.Rig.Handler.SweepNeverTakenOverAsync();
        Assert.Contains($"{id}: your message to p-mate was not read: that terminal ended", Assert.Single(await LeadReadsAsync(near)));
        Assert.Empty(far.Store.Pending(near.Id).Items);
    }

    /// <summary>A sender whose mailbox is full refuses the note for good: it is told by another, once there is room.</summary>
    [Fact]
    public async Task ASenderOnAnotherHostWithNoRoom_IsToldOnceItHas()
    {
        using Host near = new(), far = new();
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        var (a, _) = (Join(courier, null, new Link(near)), Join(courier, Far, new Link(far)));
        var id = await EndsUnreadAsync(near, far, courier, a);
        for (var i = 0; i < ProcessMailboxes.MaxMessagesPerMailbox; i++)
            Result(await CallAsync(near.Rig, "msg.send", new { from = near.Rig.MatePane, to = near.Rig.LeadPane, text = "x" }));

        Join(courier, null, new Link(near));
        await Eventually(() => far.Store.Pending(near.Id).Items.Count == 0, "the note is refused");
        Assert.Equal(1, far.Rig.Handler.Mailboxes.HeldCount); // so the message is kept
        near.Rig.Handler.Mailboxes.Ack(near.Rig.LeadPane, null);
        await far.Rig.Handler.SweepNeverTakenOverAsync();
        Assert.Empty(far.Store.Pending(near.Id).Items); // not at every sweep
        far.Time.Advance(TimeSpan.FromHours(2));
        await far.Rig.Handler.SweepNeverTakenOverAsync();
        await Eventually(() => near.Rig.Handler.Mailboxes.Count(near.Rig.LeadPane) == 1, "the sender is told");
        Assert.Contains($"{id}: your message to p-mate was not read", Assert.Single(await LeadReadsAsync(near)));
        await Eventually(() => far.Rig.Handler.Mailboxes.HeldCount == 0, "the message is gone");
    }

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
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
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
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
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

    /// <summary>A pass is in a host's database as the window closes: nothing of the courier's runs once it is disposed.</summary>
    [Fact]
    public async Task ACourierIsDisposed_OnceItsPassHasEnded()
    {
        var clock = new HoldingClock();
        using Host near = new(clock), far = new();
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        try
        {
            Join(courier, null, new Link(near));
            Join(courier, Far, new Link(far));
            await clock.Held.Task.WaitAsync(Bound);

            var closing = courier.DisposeAsync().AsTask();
            await Task.WhenAny(closing, Task.Delay(200));
            Assert.False(closing.IsCompleted, "the courier was disposed with a pass still in a host's database");
            clock.Release();
            await closing.WaitAsync(Bound);
        }
        finally { clock.Release(); }
    }

    /// <summary>Ended without waiting: the pass that runs is cancelled, so it asks nothing more, and nothing starts again.</summary>
    [Fact]
    public async Task ACourierDisposedWithoutWaiting_CancelsItsPass_AndStartsNone()
    {
        using Host near = new(), far = new();
        using var go = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        try
        {
            var atNear = Join(courier, null, new Link(near) { Before = _ => { held.TrySetResult(); go.Wait(Bound); } });
            await held.Task.WaitAsync(Bound);

            courier.Dispose();
            courier.HostChanged(null);
            var late = Join(courier, Far, new Link(far));
            go.Set();
            await courier.DisposeAsync().AsTask().WaitAsync(Bound);

            Assert.Single(atNear.Calls);
            Assert.Empty(late.Calls);
        }
        finally { go.Set(); }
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

    /// <summary>The last terminal a start takes over arrives just as the daemon is asked whether it has them all.</summary>
    private static void ArrivesLast(Host host, string processId)
    {
        ManagedProcess? late = null;
        host.Rig.Handler.Settled = () =>
        {
            if (late is null)
            {
                late = NewProcess(processId, "claude", new QuietPty());
                late.AttachAndStartReading(null);
                host.Rig.Processes.SeedProcessForTest(late);
            }
            return true;
        };
    }

    private static async Task<string[]> ReadsAsync(Host host, string processId) =>
        Texts(await CallAsync(host.Rig, host.Rig.Other, "msg.recv", new { @as = processId }));

    /// <summary>A refusal is final, so a recipient that is taken over while its message is judged must get it.</summary>
    [Fact]
    public async Task ARecipientTakenOverWhileItsMessageIsJudged_GetsIt()
    {
        using var far = new Host();
        using var window = new Link(far);
        ArrivesLast(far, "p-later");
        var answer = await window.SendRequestAsync("delivery.accept", Handed(far, ItemId(1), 1, "for you", recipient: "p-later"));
        Assert.Equal("delivered", answer.Result!.Value.GetProperty("outcome").GetProperty("state").GetString());
        Assert.Equal(["for you"], await ReadsAsync(far, "p-later"));
    }

    /// <summary>The same for a sender that is owed word of how its message ended: told once, so it must be there to hear it.</summary>
    [Fact]
    public async Task ASenderTakenOverWhileItIsToldHowItsMessageEnded_HearsIt()
    {
        using Host near = new(), far = new();
        var id = near.Store.Accept(far.Id, new("reviewer", "x", null, null), new("%9", "p-later", "%9", null, null, true)).Item!.Id;
        near.Store.Settle(id, new(DeliveryStore.Uncertain));
        ArrivesLast(near, "p-later");
        near.Rig.Handler.StartDeliveries();
        near.Rig.Handler.StopDeliveries();
        Assert.True(EndedAndTold(near, id, "uncertain"));
        Assert.Contains("may or may not have arrived", Assert.Single(await ReadsAsync(near, "p-later")));
    }

    // ---- for a terminal of this host that is still to be taken over -----------------------------

    /// <summary>A daemon that has yet to take over <c>p-later</c>, and what <see cref="MessageRpcHandler.Settled"/> does when asked the second time: after a message was saved.</summary>
    private static Rig StillToTakeOver(MailDir dir, Action<Rig>? onceSaved = null)
    {
        var rig = NewRig(mailboxes: new ProcessMailboxes(new MailboxStore(dir.Db)));
        string[] left = ["p-later"];
        var asked = 0;
        rig.Handler.StillRunning = () => left;
        rig.Handler.Settled = () =>
        {
            if (++asked == 2 && onceSaved is not null)
            {
                left = [];
                onceSaved(rig);
            }
            return left.Length == 0;
        };
        return rig;
    }

    private static void TakeOver(Rig rig)
    {
        var late = NewProcess("p-later", "claude", new QuietPty());
        late.AttachAndStartReading(null);
        rig.Processes.SeedProcessForTest(late);
    }

    private static Task<JsonElement> SendLaterAsync(Rig rig, string text, string to = "p-later", string mode = "mailbox") =>
        CallAsync(rig, "msg.send", new { from = rig.LeadPane, to, text, mode });

    private static async Task<string[]> ReadsAsync(Rig rig, string processId) =>
        Texts(await CallAsync(rig, rig.Other, "msg.recv", new { @as = processId }));

    [Fact]
    public async Task AMessageForATerminalStillToBeTakenOver_IsSaved_AndReadOnceItIs()
    {
        using var dir = new MailDir();
        var rig = StillToTakeOver(dir);
        foreach (var text in new[] { "one", "two" })
        {
            var sent = First(await SendLaterAsync(rig, text));
            Assert.True(sent.GetProperty("delivered").GetBoolean());
            Assert.Contains("still taking over", sent.GetProperty("note").GetString());
        }
        // Everyone means it too.
        Assert.Contains("p-later", Result(await SendLaterAsync(rig, "all", to: "*")).GetProperty("results").EnumerateArray().Select(r => r.GetProperty("processId").GetString()));
        TakeOver(rig);
        rig.Handler.OnProcessesAdopted();
        Assert.Equal(["one", "two", "all"], await ReadsAsync(rig, "p-later"));
    }

    /// <summary>A name may be that of the terminal still to come, and typing needs its program: nothing is sent, and the sender may ask again.</summary>
    [Fact]
    public async Task WhoCannotBeKnownOrTypedToYet_IsAnsweredTryAgain_AndNoSuchRecipientOnceAllAreHere()
    {
        using var dir = new MailDir();
        var rig = StillToTakeOver(dir);
        Assert.Equal("starting", Reason(await SendLaterAsync(rig, "x", mode: "typed")));
        foreach (var to in new[] { "builder", "%77", "@77", "p-other" }) Assert.Equal("starting", Reason(await SendLaterAsync(rig, "x", to)));
        rig.Handler.StillRunning = () => [];
        rig.Handler.Settled = () => true;
        foreach (var to in new[] { "builder", "%77", "@77", "p-other", "p-later" }) Assert.Equal("no-recipient", Reason(await SendLaterAsync(rig, "x", to)));
    }

    /// <summary>Its take-over, or its end, can go by while the message is saved: then the sender's own look afterwards settles it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATerminalTakenOverOrEndedWhileItsMessageIsSaved_GetsIt_OrItsSenderIsTold(bool takenOver)
    {
        using var dir = new MailDir();
        var rig = StillToTakeOver(dir, r => { if (takenOver) TakeOver(r); });
        var id = IdOf(await SendLaterAsync(rig, "hello"));
        // Before any other request, which would look too.
        Assert.Equal(0, rig.Handler.Mailboxes.HeldCount);
        if (takenOver) Assert.Equal(["hello"], await ReadsAsync(rig, "p-later"));
        else
        {
            await rig.Handler.OnNeverTakenOverAsync(["p-later"]); // the take-over's own look, late: told once
            Assert.Contains("ended before", Assert.Single(await ReadsAsync(rig, "p-lead")));
            Assert.Equal("dropped", StatusOf(await CallAsync(rig, "msg.status", new { from = rig.LeadPane, ids = new[] { id } })));
        }
    }

    /// <summary>
    /// A pass finds the terminal ended while another is still left, so nothing is settled; the message is saved just after the pass
    /// looked. The send's own look must see that THIS one ended, or the message waits untold for months.
    /// </summary>
    [Fact]
    public async Task ATerminalFoundEndedWhileAnotherIsStillLeft_ItsLateMessagesSenderIsTold()
    {
        using var dir = new MailDir();
        var rig = NewRig(mailboxes: new ProcessMailboxes(new MailboxStore(dir.Db)));
        string[] left = ["p-later", "p-other"];
        var passed = false;
        rig.Handler.Settled = () => left.Length == 0;
        rig.Handler.StillRunning = () =>
        {
            var seen = left;
            if (!passed)
            {
                // the send has its snapshot; the pass runs before it saves: p-later ended, p-other still left
                passed = true;
                left = ["p-other"];
                rig.Handler.OnNeverTakenOverAsync(["p-later"]).GetAwaiter().GetResult();
            }
            return seen;
        };
        var id = IdOf(await SendLaterAsync(rig, "hello"));
        Assert.Equal(0, rig.Handler.Mailboxes.HeldCount);
        Assert.Contains("ended before", Assert.Single(await ReadsAsync(rig, "p-lead")));
        Assert.Equal("dropped", StatusOf(await CallAsync(rig, "msg.status", new { from = rig.LeadPane, ids = new[] { id } })));
    }

    /// <summary>The sender could not be told (its own mailbox full): its message is kept, and the next sweep tells and drops it.</summary>
    [Fact]
    public async Task ASenderThatCannotBeToldYet_KeepsTheMessageHeld_UntilASweepTellsIt()
    {
        using var dir = new MailDir();
        var rig = StillToTakeOver(dir);
        for (var i = 0; i < ProcessMailboxes.MaxMessagesPerMailbox; i++)
            Result(await CallAsync(rig, "msg.send", new { to = "p-lead", text = "x" }));
        // The send's snapshot still names p-later; its look after saving finds everything settled (p-later ended)
        var asked = 0;
        rig.Handler.Settled = () => ++asked >= 2;
        rig.Handler.StillRunning = () => asked >= 2 ? [] : ["p-later"];
        await SendLaterAsync(rig, "hello"); // the notice finds the sender's mailbox full
        Assert.Equal(1, rig.Handler.Mailboxes.HeldCount);
        while ((await ReadsAsync(rig, "p-lead")).Length > 0) { }
        await rig.Handler.SweepNeverTakenOverAsync();
        Assert.Equal(0, rig.Handler.Mailboxes.HeldCount);
        Assert.Contains("ended before", Assert.Single(await ReadsAsync(rig, "p-lead")));
    }

    /// <summary>A daemon that saved a message for a terminal still to be taken over went away; the next one never knew that terminal.</summary>
    [Fact]
    public async Task HeldMailANewDaemonInherits_ForATerminalNobodyRuns_IsDroppedAndItsSenderTold()
    {
        using var dir = new MailDir();
        var before = StillToTakeOver(dir);
        await SendLaterAsync(before, "hello");
        Assert.Equal(1, before.Handler.Mailboxes.HeldCount);

        var next = NewRig(mailboxes: new ProcessMailboxes(new MailboxStore(dir.Db)));
        next.Handler.StillRunning = () => [];
        next.Handler.Settled = () => true;
        await next.Handler.SweepNeverTakenOverAsync();
        Assert.Equal(0, next.Handler.Mailboxes.HeldCount);
        Assert.Contains("ended before", Assert.Single(await ReadsAsync(next, "p-lead")));
    }

    /// <summary>A sender that is itself still listed as left (adopted, its rebuild under way) is not mailed its own broadcast.</summary>
    [Fact]
    public async Task ABroadcastFromASenderStillListedAsLeft_DoesNotGoToItself()
    {
        using var dir = new MailDir();
        var rig = StillToTakeOver(dir);
        rig.Handler.StillRunning = () => ["p-later", "p-lead"];
        var results = Result(await SendLaterAsync(rig, "all", to: "*")).GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("processId").GetString()).ToList();
        Assert.Contains("p-later", results);
        Assert.DoesNotContain("p-lead", results);
        Assert.Empty(await ReadsAsync(rig, "p-lead"));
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

        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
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

    /// <summary>More than a page waits behind an item the receiver fails on: another conversation goes on at once, and this one within hours.</summary>
    [Fact]
    public async Task AnItemTheReceiverAlwaysFailsOn_HoldsUpNoOtherConversation_AndEnds_SoItsOwnGoesOn()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var bad = IdOf(await SendFarAsync(near, "bad"));
        for (var n = 0; n < DeliveryStore.PageItems; n++) await SendFarAsync(near, "behind " + n);
        var other = IdOf(await SendFarAsync(near, "other", to: "p-mate"));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near, near.Time);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far) { Sending = (m, json) => { if (m == "delivery.accept" && json.Contains(bad)) throw new TimeoutException(); } });

        // No time passes on the courier's clock: this is one pass.
        await Eventually(() => near.Store.Get(other)!.State == "delivered", "the other conversation went on");
        Assert.Equal("queued", near.Store.Get(bad)!.State);
        Assert.Equal(["other"], await MateReadsAsync(far));

        await Eventually(() => { near.Time.Advance(TimeSpan.FromMinutes(1)); return near.Store.Get(bad)!.State != "queued"; }, "the failing item ended");
        Assert.Equal(("uncertain", "failing"), (near.Store.Get(bad)!.State, near.Store.Get(bad)!.Outcome!.Reason));
        Assert.True(near.Time.GetUtcNow() - near.Store.Get(bad)!.CreatedAt < TimeSpan.FromDays(1));
        await Eventually(() => { near.Time.Advance(TimeSpan.FromMinutes(1)); return near.Store.Pending(far.Id).Items.Count == 0; }, "what came after it arrived");
        Assert.Equal(Enumerable.Range(0, DeliveryStore.PageItems).Select(n => "behind " + n), await MateReadsAsync(far));
        var told = Assert.Single(await LeadReadsAsync(near));
        Assert.Contains("may or may not have arrived", told);
        Assert.Contains("failed on this one every time", told);
    }

    /// <summary>The receiver answers nothing it is asked to take: that is no item's fault, and nothing ends for it.</summary>
    [Fact]
    public async Task AHostThatCanTakeNothing_EndsNoItem()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var one = IdOf(await SendFarAsync(near, "one"));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near, near.Time);
        Join(courier, null, new Link(near));
        var tries = 0;
        Join(courier, Far, new Link(far) { Before = m => { if (m == "delivery.accept") { Interlocked.Increment(ref tries); throw new TimeoutException(); } } });
        await Eventually(() => { near.Time.Advance(TimeSpan.FromMinutes(5)); return Volatile.Read(ref tries) > 4 * DeliveryStore.MaxFailures; }, "tried often");
        Assert.Equal("queued", near.Store.Get(one)!.State);
    }

    // ---- what is taken out of a text ------------------------------------------------------------

    [Fact]
    public async Task ASecretInTheText_IsTakenOut_AndBothSidesAreTold()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var secret = ProcessTokens.Issue("p-lead");
        var waiting = First(await SendFarAsync(near, "use " + secret + " for it"));
        Assert.True(waiting.GetProperty("redacted").GetBoolean());
        Assert.Contains("not delivered yet", waiting.GetProperty("note").GetString());
        Assert.Contains("bctl secret", waiting.GetProperty("note").GetString());

        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.Pending(far.Id).Items.Count == 0, "the first arrived");
        var delivered = First(await SendFarAsync(near, secret));
        Assert.True(delivered.GetProperty("delivered").GetBoolean());
        Assert.True(delivered.GetProperty("redacted").GetBoolean());
        Assert.Contains("bctl secret", delivered.GetProperty("note").GetString());
        Assert.False(First(await SendFarAsync(near, "nothing secret")).TryGetProperty("redacted", out _));

        var read = await MateReadsAsync(far);
        Assert.Equal(3, read.Length);
        Assert.All(read, text => Assert.DoesNotContain(secret, text));
        Assert.StartsWith(DeliveryStore.RemovedMark, read[0]);
        Assert.StartsWith(DeliveryStore.RemovedMark, read[1]);
        Assert.Equal("nothing secret", read[2]);
        // The mark must fit as well: refused here, not there days later.
        Assert.Equal("too-large", Reason(await SendFarAsync(near, secret + new string('x', ProcessMailboxes.MaxTextChars - secret.Length))));
    }

    // ---- a note that is about now ---------------------------------------------------------------

    private static async Task<Link> CourierByHandAsync(Host near, Host far)
    {
        var window = new Link(near);
        Assert.False((await window.SendRequestAsync("delivery.courier", new
        {
            window = true, hosts = new[] { new { hostId = far.Id, label = FarLabel, exact = new[] { Far, FarLabel }, names = new[] { Far, FarLabel }, takes = true } },
        })).IsError);
        return window;
    }

    private static async Task<bool?> NoteAsync(Host near) =>
        await near.Rig.Handler.SendFromDaemonToHostAsync(Far, "p-mate", "BeagleTerm", "your run uses too much now", CancellationToken.None);

    private static async Task<bool> ClaimsAsync(Link window, string id) =>
        (await window.SendRequestAsync("delivery.claim", new { window = true, id })).Result!.Value.GetProperty("granted").GetBoolean();

    private static string OnOffer(Host near, Host far) => near.Store.Pending(far.Id, daemon: near.Rig.Handler.DaemonId).Items.Single().Item.Id;

    [Fact]
    public async Task ADaemonsNote_Arrives_WhenItsHostIsConnected()
    {
        using Host near = new(), far = new();
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.PeerOf(far.Id) is not null, "introduced");
        Assert.True(await NoteAsync(near).WaitAsync(Bound));
        Assert.Equal(["your run uses too much now"], await MateReadsAsync(far));
    }

    /// <summary>Nobody took it in hand while its caller waited: a courier that read the list before may not hand it over any more.</summary>
    [Fact]
    public async Task ADaemonsNote_IsWithdrawnWhenItsWaitEnds_AndNoCourierGetsItAnyMore()
    {
        using Host near = new(), far = new();
        using var window = await CourierByHandAsync(near, far);
        var sending = NoteAsync(near);
        var id = OnOffer(near, far);
        var listed = (await window.SendRequestAsync("delivery.pending", new { window = true, toHost = far.Id })).Result!.Value.GetProperty("items")[0];
        Assert.True(listed.GetProperty("claim").GetBoolean());
        await Eventually(() => { near.Time.Advance(TimeSpan.FromSeconds(5)); return sending.IsCompleted; }, "the wait ended");
        Assert.False(await sending);
        Assert.False(await ClaimsAsync(window, id));
        Assert.Null(near.Store.Get(id));
    }

    [Fact]
    public async Task ADaemonsNoteACourierHasInHand_IsWaitedForALittleLonger_AndIsNeverHandedOverAgain()
    {
        using Host near = new(), far = new();
        using var window = await CourierByHandAsync(near, far);
        var sending = NoteAsync(near);
        Assert.True(await ClaimsAsync(window, OnOffer(near, far)));
        near.Time.Advance(MessageRpcHandler.ForwardTimeout);
        Assert.Empty(near.Store.Pending(far.Id, daemon: near.Rig.Handler.DaemonId).Items);
        Assert.False(sending.IsCompleted);
        window.Dispose();
        Assert.Null(await sending.WaitAsync(Bound)); // its courier went without a report: nobody can say
        Assert.Empty(near.Store.Pending(far.Id, daemon: near.Rig.Handler.DaemonId).Items);

        using var second = await CourierByHandAsync(near, far);
        sending = NoteAsync(near);
        var reported = OnOffer(near, far);
        Assert.True(await ClaimsAsync(second, reported));
        near.Time.Advance(MessageRpcHandler.ForwardTimeout);
        await second.SendRequestAsync("delivery.settle", new { window = true, id = reported, outcome = new { state = "delivered", address = "%2" } });
        Assert.True(await sending.WaitAsync(Bound));
    }

    /// <summary>The daemon whose caller waited is gone: the next one neither offers the note nor keeps it.</summary>
    [Fact]
    public async Task ADaemonsNote_DoesNotOutliveItsDaemon()
    {
        using Host near = new(), far = new();
        using var window = await CourierByHandAsync(near, far);
        _ = NoteAsync(near);
        var id = OnOffer(near, far);
        near.Restart();
        near.Rig.Handler.DaemonId = "the-next-one";
        using var next = await CourierByHandAsync(near, far);
        Assert.Equal(0, (await next.SendRequestAsync("delivery.pending", new { window = true, toHost = far.Id })).Result!.Value.GetProperty("items").GetArrayLength());
        Assert.False(await ClaimsAsync(next, id));
        near.Rig.Handler.StartDeliveries();
        near.Rig.Handler.StopDeliveries();
        Assert.Null(near.Store.Get(id));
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
        await Eventually(() => EndedAndTold(near, old, "expired"), "given up by the timer");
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

    /// <summary>The far host is connected under two spellings, which share one bridge. It is one host: named once, and handed each message once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostWithTwoSpellings_IsHandedAMessageOnce(bool old)
    {
        using Host near = new(), far = new();
        Heard(near, far, old: old);
        var one = IdOf(await SendFarAsync(near, "one"));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near, near.Time);
        Join(courier, null, new Link(near));
        var toFar = new Link(far, old: old);
        Join(courier, Far, toFar);
        courier.Attach("workspace://me@buildhost3", toFar);
        await Eventually(() => near.Store.Get(one)!.State == "delivered", "handed over");
        var two = IdOf(await SendFarAsync(near, "two"));
        await Eventually(() => near.Store.Get(two)!.State == "delivered", "the next as well");
        Assert.Equal(["one", "two"], await MateReadsAsync(far));
    }

    [Fact]
    public async Task AnOlderReceiver_IsSentAMessageOnce_AndWhenTheAnswerIsLostTheSenderIsToldNobodyKnows()
    {
        using Host near = new(), far = new();
        Heard(near, far, old: true);
        var one = IdOf(await SendFarAsync(near, "one"));
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        var toFar = new Link(far, old: true);
        toFar.After = m => { if (m == "msg.relay") { toFar.After = null; throw new IOException("cut"); } };
        Join(courier, Far, toFar);
        await Eventually(() => EndedAndTold(near, one, "uncertain"), "nobody can say");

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
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near));
        Join(courier, Far, new Link(far));
        await Eventually(() => near.Store.Get(id)!.State == "delivered", "handed over");
        Assert.Equal(["waited"], await MateReadsAsync(far));
    }

    [Fact]
    public async Task AMessageGivenUp_IsToldToTheUserToo()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        var told = new List<MessageRpcHandler.GivenUp>();
        near.Rig.Handler.GaveUp = told.AddRange;
        var id = IdOf(await SendFarAsync(near, "never read"));
        near.Time.Advance(DeliveryStore.OfferedFor + TimeSpan.FromMinutes(1));
        near.Rig.Handler.StartDeliveries();
        near.Rig.Handler.StopDeliveries();
        var one = Assert.Single(told);
        Assert.Equal((id, FarLabel + "/reviewer", "never read"), (one.Id, one.To, one.Begins));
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
