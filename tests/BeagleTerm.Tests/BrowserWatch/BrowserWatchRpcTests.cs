using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.BrowserWatch;

/// <summary>
/// <c>browser.watch</c> on the daemon, without a socket (docs/features/browser-watch.md): a caller watches
/// a panel, the window is asked through <c>window.call</c>, the window's <c>browser.telemetry</c> is fanned
/// out to every watcher as <c>browser.watchEvent</c> lines — filtered, sanitized per watcher, sequenced,
/// coalesced, resynchronised when a watcher falls behind, and closed when the panel or window goes.
/// </summary>
public class BrowserWatchRpcTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    /// <summary>A stream whose writes can be held, to make a watcher that reads slowly.</summary>
    private sealed class GatedStream(MemoryStream inner) : Stream
    {
        private volatile TaskCompletionSource? _gate;
        public void Hold() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() { var g = _gate; _gate = null; g?.TrySetResult(); }
        private void Wait() => _gate?.Task.Wait(Bound);
        public override void Write(byte[] buffer, int offset, int count) { Wait(); lock (inner) inner.Write(buffer, offset, count); }
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (_gate is { } g) await g.Task.WaitAsync(Bound);
            lock (inner) inner.Write(buffer, offset, count);
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (_gate is { } g) await g.Task.WaitAsync(Bound);
            lock (inner) inner.Write(buffer.Span);
        }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink, GatedStream Gate)
    {
        public JsonElement[] Frames()
        {
            byte[] bytes;
            lock (Sink) bytes = Sink.ToArray();
            return Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
        }

        /// <summary>The event of every <c>browser.watchEvent</c> for <paramref name="watchId"/>, in order.</summary>
        public JsonElement[] Lines(string watchId) => Frames()
            .Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "browser.watchEvent"
                        && f.GetProperty("params").GetProperty("watchId").GetString() == watchId)
            .Select(f => f.GetProperty("params").GetProperty("event")).ToArray();
    }

    /// <summary>What the fake window answers to a browser window call: (ok, result, reason).</summary>
    private delegate (bool Ok, object? Result, string? Reason) Answerer(string cmd, JsonElement args);

    private sealed class Rig : IDisposable
    {
        public DesktopChangeFeed Feed { get; } = new();
        public WindowCallRpcHandler Windows { get; }
        public BrowserWatchRpcHandler Handler { get; }
        public ConcurrentQueue<(string Cmd, JsonElement Args, string Window)> Calls { get; } = new();
        private readonly CancellationTokenSource _stop = new();
        private int _ids = 100;

        public Rig()
        {
            Windows = new WindowCallRpcHandler(Feed);
            Handler = new BrowserWatchRpcHandler(Windows);
        }

        public void Dispose() { _stop.Cancel(); Handler.Shutdown(); }

        public Peer NewPeer()
        {
            var sink = new MemoryStream();
            var gate = new GatedStream(sink);
            var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(gate, new UTF8Encoding(false)) { AutoFlush = true });
            return new Peer(client, sink, gate);
        }

        /// <summary>A window that answers every browser window call with <paramref name="answer"/>.</summary>
        public Peer NewWindow(Answerer? answer = null)
        {
            var w = NewPeer();
            Assert.True(w.Client.TryDeclareWindow());
            Assert.True(Feed.Subscribe(w.Client.Id, window: true, line => w.Client.WriteLineAsync(line, CancellationToken.None)));
            answer ??= DefaultAnswer;
            _ = Task.Run(async () =>
            {
                var seen = new HashSet<string>();
                while (!_stop.IsCancellationRequested)
                {
                    foreach (var f in w.Frames())
                    {
                        if (!f.TryGetProperty("method", out var m) || m.GetString() != "window.callRequested") continue;
                        var p = f.GetProperty("params");
                        var callId = p.GetProperty("callId").GetString()!;
                        if (!seen.Add(callId)) continue;
                        var cmd = p.GetProperty("cmd").GetString()!;
                        var args = p.TryGetProperty("args", out var a) ? a.Clone() : default;
                        Calls.Enqueue((cmd, args, w.Client.Id));
                        var (ok, result, reason) = answer(cmd, args);
                        await Send(this, w, "window.callResult", new { callId, ok, result, reason }, id: Interlocked.Increment(ref _ids));
                    }
                    await Task.Delay(5);
                }
            });
            return w;
        }

        public static (bool, object?, string?) DefaultAnswer(string cmd, JsonElement args) => cmd switch
        {
            "watch" => (true, new
            {
                panelId = args.TryGetProperty("panelId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : "browser-1",
                url = "http://localhost:5173/",
                title = "App",
                loadState = "complete",
                watching = false,
            }, null),
            "unwatch" => (true, new { unwatched = true }, null),
            _ => (false, null, "unsupported"),
        };
    }

    private static Task Send(Rig rig, Peer peer, string method, object args, int? id = 7)
    {
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        var text = id is { } i ? JsonRpcProtocol.SerializeRequest(i, method, node) : JsonRpcProtocol.SerializeNotification(method, node);
        var request = JsonRpcProtocol.TryParseRequest(text)!;
        return method.StartsWith("window.", StringComparison.Ordinal)
            ? rig.Windows.HandleAsync(method, peer.Client, request, CancellationToken.None)
            : rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
    }

    private static async Task<JsonElement> ReplyAsync(Peer peer, int id = 7)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = peer.Frames().FirstOrDefault(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
            if (hit.ValueKind != JsonValueKind.Undefined) return hit;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no reply {id}");
            await Task.Delay(5);
        }
    }

    private static async Task<JsonElement[]> LinesAsync(Peer peer, string watchId, Func<JsonElement[], bool> until)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var lines = peer.Lines(watchId);
            if (until(lines)) return lines;
            if (DateTime.UtcNow > deadline)
                throw new Xunit.Sdk.XunitException("lines never arrived; have: " + string.Join("\n", lines.Select(l => l.GetRawText())));
            await Task.Delay(5);
        }
    }

    private static string Reason(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private static async Task<string> WatchAsync(Rig rig, Peer cli, object? args = null, int id = 7)
    {
        await Send(rig, cli, "browser.watch", args ?? new { }, id);
        var reply = await ReplyAsync(cli, id);
        Assert.True(reply.TryGetProperty("result", out var r), "watch refused: " + reply);
        var watchId = r.GetProperty("watchId").GetString()!;
        await LinesAsync(cli, watchId, l => l.Length >= 1);
        return watchId;
    }

    private static Task Telemetry(Rig rig, Peer window, object[] events, string panelId = "browser-1", long dropped = 0, int id = 50) =>
        Send(rig, window, "browser.telemetry", new { panelId, events, dropped }, id);

    private static string Type(JsonElement line) => line.GetProperty("type").GetString()!;

    // -- the stream ---------------------------------------------------------------------------------

    [Fact]
    public async Task AWatch_StartsWithWhereThePanelIs_ThenEveryEventInOrder_WithSeqAndAt()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();

        await Send(rig, cli, "browser.watch", new { });
        var reply = (await ReplyAsync(cli)).GetProperty("result");
        Assert.Equal("browser-1", reply.GetProperty("panelId").GetString());
        Assert.Equal("http://localhost:5173/", reply.GetProperty("url").GetString());
        Assert.Equal(["console", "errors", "nav", "network"], reply.GetProperty("types").EnumerateArray().Select(t => t.GetString()).ToArray());
        Assert.False(reply.GetProperty("bodies").GetBoolean());
        var watchId = reply.GetProperty("watchId").GetString()!;

        var (cmd, args, _) = Assert.Single(rig.Calls);
        Assert.Equal("watch", cmd);
        Assert.False(args.GetProperty("bodies").GetBoolean());
        Assert.Equal(BrowserWatchRpcHandler.LeaseMs, args.GetProperty("leaseMs").GetInt32());

        await Telemetry(rig, window,
        [
            new { type = "console", level = "warn", text = "careful", at = 1764400000123L },
            new { type = "error", kind = "error", message = "TypeError: x", source = new { url = "http://localhost:5173/app.js", line = 3, col = 4 } },
            new { type = "request", id = "r1", method = "GET", url = "http://localhost:5173/api", initiator = "fetch" },
            new { type = "response", id = "r1", method = "GET", url = "http://localhost:5173/api", initiator = "fetch", status = 200, durationMs = 12.5, size = 99 },
            new { type = "nav", kind = "push", url = "http://localhost:5173/home", title = "Home" },
            new { type = "load", state = "complete", url = "http://localhost:5173/home" },
        ]);
        Assert.Equal(6, (await ReplyAsync(window, 50)).GetProperty("result").GetProperty("accepted").GetInt32());

        var lines = await LinesAsync(cli, watchId, l => l.Length >= 7);
        Assert.Equal(["start", "console", "error", "request", "response", "nav", "load"], lines.Select(Type).ToArray());
        Assert.Equal(Enumerable.Range(1, 7).Select(i => (long)i), lines.Select(l => l.GetProperty("seq").GetInt64()));
        Assert.All(lines, l => Assert.True(l.GetProperty("at").GetInt64() > 0));
        Assert.Equal(1764400000123L, lines[1].GetProperty("at").GetInt64());

        var start = lines[0];
        Assert.Equal("browser-1", start.GetProperty("panelId").GetString());
        Assert.Equal("http://localhost:5173/", start.GetProperty("url").GetString());
        Assert.Equal("App", start.GetProperty("title").GetString());
        Assert.Equal("complete", start.GetProperty("loadState").GetString());
        Assert.Equal("careful", lines[1].GetProperty("text").GetString());
        Assert.Equal(3, lines[2].GetProperty("source").GetProperty("line").GetInt32());
        Assert.Equal(200, lines[4].GetProperty("status").GetInt32());
        Assert.Equal(12.5, lines[4].GetProperty("durationMs").GetDouble());
        Assert.Equal("push", lines[5].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Types_ChooseWhichEventsAWatcherGets()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var errorsOnly = rig.NewPeer();
        var netAndNav = rig.NewPeer();
        var e = await WatchAsync(rig, errorsOnly, new { types = new[] { "errors" } });
        var n = await WatchAsync(rig, netAndNav, new { types = "network,nav" });

        await Telemetry(rig, window,
        [
            new { type = "console", level = "log", text = "hi" },
            new { type = "error", message = "boom" },
            new { type = "request", id = "r1", url = "http://h/" },
            new { type = "load", state = "interactive", url = "http://h/" },
        ]);
        await ReplyAsync(window, 50);
        // A closing line is the end of both streams: everything before it has been written.
        await Telemetry(rig, window, [new { type = "closed" }], id: 51);

        var el = await LinesAsync(errorsOnly, e, l => l.Any(x => Type(x) == "closed"));
        var nl = await LinesAsync(netAndNav, n, l => l.Any(x => Type(x) == "closed"));
        Assert.Equal(["start", "error", "closed"], el.Select(Type).ToArray());
        Assert.Equal(["start", "request", "load", "closed"], nl.Select(Type).ToArray());
    }

    [Fact]
    public async Task AnUnknownType_IsRefused_BeforeTheWindowIsAsked()
    {
        using var rig = new Rig();
        rig.NewWindow();
        var cli = rig.NewPeer();
        await Send(rig, cli, "browser.watch", new { types = new[] { "console", "cookies" } });
        Assert.Equal("bad-params", Reason(await ReplyAsync(cli)));
        Assert.Empty(rig.Calls);
    }

    // -- privacy ----------------------------------------------------------------------------------

    [Fact]
    public async Task HeadersAndBodies_GoOnlyToTheWatcherThatAskedForThem_AndCredentialsNeverGoAtAll()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var plain = rig.NewPeer();
        var withBodies = rig.NewPeer();
        var p = await WatchAsync(rig, plain);
        var b = await WatchAsync(rig, withBodies, new { bodies = true });
        // The second watch asked the window for bodies: the window is told to capture them.
        Assert.True(rig.Calls.Last().Args.GetProperty("bodies").GetBoolean());

        await Telemetry(rig, window,
        [
            new
            {
                type = "request", id = "r1", method = "POST", url = "https://user:pw@api.example.com/login?code=abc123&x=1",
                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer ya29.secret-token-1", ["Cookie"] = "sid=s3ss10n", ["Content-Type"] = "application/json" },
                body = """{"user":"ann","password":"hunter2"}""", cookies = "sid=s3ss10n", formValues = new { password = "hunter2" },
            },
        ]);
        await ReplyAsync(window, 50);
        await Telemetry(rig, window, [new { type = "closed" }], id: 51);

        var pl = await LinesAsync(plain, p, l => l.Any(x => Type(x) == "closed"));
        var bl = await LinesAsync(withBodies, b, l => l.Any(x => Type(x) == "closed"));
        var pr = pl.Single(x => Type(x) == "request");
        var br = bl.Single(x => Type(x) == "request");

        Assert.False(pr.TryGetProperty("headers", out _));
        Assert.False(pr.TryGetProperty("body", out _));
        Assert.Equal("https://api.example.com/login?code=[redacted]&x=1", pr.GetProperty("url").GetString());

        var headers = br.GetProperty("headers");
        Assert.Equal(BrowserTelemetry.Redacted, headers.GetProperty("authorization").GetString());
        Assert.Equal(BrowserTelemetry.Redacted, headers.GetProperty("cookie").GetString());
        Assert.Equal("application/json", headers.GetProperty("content-type").GetString());
        Assert.Contains("\"user\":\"ann\"", br.GetProperty("body").GetString());

        foreach (var raw in new[] { plain, withBodies }.SelectMany(peer => peer.Frames()).Select(f => f.GetRawText()))
        {
            foreach (var secret in new[] { "hunter2", "s3ss10n", "ya29.secret", "abc123", "user:pw" })
                Assert.DoesNotContain(secret, raw);
            Assert.DoesNotContain("formValues", raw);
            Assert.DoesNotContain("cookies", raw);
        }
    }

    // -- a slow watcher -----------------------------------------------------------------------------

    [Fact]
    public async Task ASlowWatcher_GetsAResync_AndNeitherThePageNorAnotherWatcherWaitsForIt()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var slow = rig.NewPeer();
        var fast = rig.NewPeer();
        var f = await WatchAsync(rig, fast, id: 8);
        rig.Handler.QueueCapacityForTest = 8;
        var s = await WatchAsync(rig, slow);

        slow.Gate.Hold();
        const int total = 60;
        for (var i = 0; i < total; i++)
        {
            // Every batch is answered while the slow watcher's writes are held: the source never waits.
            await Telemetry(rig, window, [new { type = "console", level = "log", text = $"line {i}" }], id: 1000 + i);
            await ReplyAsync(window, 1000 + i);
        }
        var fl = await LinesAsync(fast, f, l => l.Length >= total + 1);
        Assert.Equal(Enumerable.Range(0, total).Select(i => $"line {i}"), fl.Skip(1).Select(l => l.GetProperty("text").GetString()));
        Assert.Equal(Enumerable.Range(1, total + 1).Select(i => (long)i), fl.Select(l => l.GetProperty("seq").GetInt64()));

        slow.Gate.Release();
        var sl = await LinesAsync(slow, s, l => l.Any(x => Type(x) == "console" && x.GetProperty("text").GetString() == $"line {total - 1}"));
        var resync = sl.First(x => Type(x) == "resync");
        Assert.Equal("gap", resync.GetProperty("reason").GetString());
        Assert.True(resync.GetProperty("lost").GetInt64() > 0);
        Assert.Equal("http://localhost:5173/", resync.GetProperty("url").GetString());
        // A jump in seq is always followed by a resync, and no event disappears uncounted: what was written
        // plus what the resyncs say was lost is everything the page sent.
        var seqs = sl.Select(l => l.GetProperty("seq").GetInt64()).ToArray();
        for (var i = 1; i < seqs.Length; i++)
        {
            Assert.True(seqs[i] > seqs[i - 1]);
            if (seqs[i] != seqs[i - 1] + 1) Assert.Equal("resync", Type(sl[i]));
        }
        var written = sl.Count(x => Type(x) == "console");
        var lost = sl.Where(x => Type(x) == "resync").Sum(x => x.GetProperty("lost").GetInt64());
        Assert.Equal(total, written + lost);
        Assert.True(written < total);
    }

    [Fact]
    public async Task ALoopingConsole_IsOneLineWithARepeatCount_WhileTheWatcherIsBehind()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        var w = await WatchAsync(rig, cli);
        cli.Gate.Hold();
        var same = Enumerable.Range(0, 10).Select(_ => (object)new { type = "console", level = "error", text = "tick" }).ToArray();
        await Telemetry(rig, window, same);
        await Telemetry(rig, window, [new { type = "console", level = "error", text = "tock" }], id: 51);
        cli.Gate.Release();
        var lines = await LinesAsync(cli, w, l => l.Any(x => Type(x) == "console" && x.GetProperty("text").GetString() == "tock"));
        var tick = lines.Where(x => Type(x) == "console" && x.GetProperty("text").GetString() == "tick").ToArray();
        // The first tick may already have been in the writer's hands; the rest fold into the one behind it.
        Assert.InRange(tick.Length, 1, 2);
        Assert.Equal(10, tick.Sum(t => t.TryGetProperty("repeat", out var r) ? r.GetInt32() : 1));
    }

    [Fact]
    public async Task DroppedAtTheSource_IsAResyncWithTheCount()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        var w = await WatchAsync(rig, cli);
        await Telemetry(rig, window, [new { type = "console", text = "after" }], dropped: 17);
        var lines = await LinesAsync(cli, w, l => l.Length >= 3);
        Assert.Equal("resync", Type(lines[1]));
        Assert.Equal("source", lines[1].GetProperty("reason").GetString());
        Assert.Equal(17, lines[1].GetProperty("lost").GetInt64());
        Assert.Equal("after", lines[2].GetProperty("text").GetString());
    }

    // -- the end ------------------------------------------------------------------------------------

    [Fact]
    public async Task ThePanelClosing_EndsEveryWatchOfIt_WithClosedAsTheLastLine()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var a = rig.NewPeer();
        var b = rig.NewPeer();
        var wa = await WatchAsync(rig, a);
        var wb = await WatchAsync(rig, b);
        await Telemetry(rig, window, [new { type = "console", text = "bye" }, new { type = "closed", reason = "panel-closed" }, new { type = "console", text = "never" }]);
        var reply = (await ReplyAsync(window, 50)).GetProperty("result");
        Assert.False(reply.GetProperty("watched").GetBoolean());

        foreach (var (peer, id) in new[] { (a, wa), (b, wb) })
        {
            var lines = await LinesAsync(peer, id, l => l.Any(x => Type(x) == "closed"));
            Assert.Equal(["start", "console", "closed"], lines.Select(Type).ToArray());
            Assert.Equal("panel-closed", lines[^1].GetProperty("reason").GetString());
        }
        Assert.Equal(0, rig.Handler.WatchCount);
        Assert.Equal(0, rig.Handler.HubCount);

        // Telemetry for a panel nobody watches is answered so the window can stop.
        await Telemetry(rig, window, [new { type = "console", text = "late" }], id: 52);
        Assert.False((await ReplyAsync(window, 52)).GetProperty("result").GetProperty("watched").GetBoolean());
    }

    [Fact]
    public async Task TheWindowGoing_EndsItsPanelsWatches_WithWindowGone()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        var w = await WatchAsync(rig, cli);
        rig.Feed.Unsubscribe(window.Client.Id);
        rig.Handler.CleanupClient(window.Client.Id);
        var lines = await LinesAsync(cli, w, l => l.Any(x => Type(x) == "closed"));
        Assert.Equal("window-gone", lines[^1].GetProperty("reason").GetString());
        Assert.Equal(0, rig.Handler.WatchCount);
    }

    [Fact]
    public async Task TheLastUnwatch_TellsTheWindowToStop_AndAWatchersCleanupEndsItsWatches()
    {
        using var rig = new Rig();
        rig.NewWindow();
        var a = rig.NewPeer();
        var b = rig.NewPeer();
        var wa = await WatchAsync(rig, a);
        await WatchAsync(rig, b);

        await Send(rig, b, "browser.unwatch", new { watchId = wa }, id: 9);
        Assert.False((await ReplyAsync(b, 9)).GetProperty("result").GetProperty("unwatched").GetBoolean()); // not b's watch

        await Send(rig, a, "browser.unwatch", new { watchId = wa }, id: 9);
        Assert.True((await ReplyAsync(a, 9)).GetProperty("result").GetProperty("unwatched").GetBoolean());
        Assert.DoesNotContain(rig.Calls, c => c.Cmd == "unwatch"); // b still watches

        rig.Handler.CleanupClient(b.Client.Id);
        var deadline = DateTime.UtcNow + Bound;
        while (!rig.Calls.Any(c => c.Cmd == "unwatch") && DateTime.UtcNow < deadline) await Task.Delay(5);
        var unwatch = rig.Calls.Single(c => c.Cmd == "unwatch");
        Assert.Equal("browser-1", unwatch.Args.GetProperty("panelId").GetString());
        Assert.Equal(0, rig.Handler.WatchCount);
    }

    [Fact]
    public async Task ARenewalTheWindowAnswersAsNew_IsAResync_AndOneForAGonePanelEndsTheStream()
    {
        using var rig = new Rig();
        var watching = true;
        var gone = false;
        var window = rig.NewWindow((cmd, args) => gone ? (false, null, "not-found")
            : cmd == "watch" ? (true, new { panelId = "browser-1", url = "http://h/after", title = "After", loadState = "loading", watching }, null)
            : Rig.DefaultAnswer(cmd, args));
        var cli = rig.NewPeer();
        var w = await WatchAsync(rig, cli);

        await rig.Handler.RenewAsync((window.Client.Id, "browser-1"));
        Assert.Equal(1, cli.Lines(w).Length); // the window kept watching: nothing to say

        watching = false;
        await rig.Handler.RenewAsync((window.Client.Id, "browser-1"));
        var lines = await LinesAsync(cli, w, l => l.Length >= 2);
        Assert.Equal("resync", Type(lines[1]));
        Assert.Equal("restarted", lines[1].GetProperty("reason").GetString());
        Assert.Equal("http://h/after", lines[1].GetProperty("url").GetString());
        Assert.Equal("loading", lines[1].GetProperty("loadState").GetString());

        gone = true;
        await rig.Handler.RenewAsync((window.Client.Id, "browser-1"));
        lines = await LinesAsync(cli, w, l => l.Any(x => Type(x) == "closed"));
        Assert.Equal("panel-closed", lines[^1].GetProperty("reason").GetString());
    }

    // -- who may ------------------------------------------------------------------------------------

    [Fact]
    public async Task Telemetry_FromAnyoneButThePanelsWindow_IsRefusedOrIgnored()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        var w = await WatchAsync(rig, cli);

        // A terminal's connection (not a window) cannot feed a panel.
        var impostor = rig.NewPeer();
        await Send(rig, impostor, "browser.telemetry", new { panelId = "browser-1", events = new[] { new { type = "console", text = "forged" } } }, id: 60);
        Assert.Equal("not-window", Reason(await ReplyAsync(impostor, 60)));

        // Nor can a connection that claimed to be a window after presenting a terminal's token.
        var tokened = rig.NewPeer();
        tokened.Client.MarkProcessCaller();
        Assert.False(tokened.Client.TryDeclareWindow());
        await Send(rig, tokened, "browser.telemetry", new { panelId = "browser-1", events = new[] { new { type = "console", text = "forged" } } }, id: 61);
        Assert.Equal("not-window", Reason(await ReplyAsync(tokened, 61)));

        // Another window is a window, but not this panel's: nothing it says reaches the watcher.
        var other = rig.NewWindow();
        await Send(rig, other, "browser.telemetry", new { panelId = "browser-1", events = new[] { new { type = "console", text = "forged" } } }, id: 62);
        Assert.False((await ReplyAsync(other, 62)).GetProperty("result").GetProperty("watched").GetBoolean());

        await Telemetry(rig, window, [new { type = "console", text = "real" }]);
        var lines = await LinesAsync(cli, w, l => l.Length >= 2);
        Assert.Equal("real", lines[1].GetProperty("text").GetString());
        Assert.DoesNotContain(cli.Frames(), f => f.GetRawText().Contains("forged"));
    }

    [Fact]
    public async Task AWatch_WithNoWindow_IsNoWindow_AndAMissingPanelIsNotFound()
    {
        using var rig = new Rig();
        var cli = rig.NewPeer();
        await Send(rig, cli, "browser.watch", new { });
        Assert.Equal("no-window", Reason(await ReplyAsync(cli)));

        rig.NewWindow((cmd, _) => (false, null, "not-found"));
        await Send(rig, cli, "browser.watch", new { panelId = "nope" }, id: 8);
        Assert.Equal("not-found", Reason(await ReplyAsync(cli, 8)));
        Assert.Equal(0, rig.Handler.WatchCount);
    }

    [Fact]
    public async Task TheCallerTheWindowHears_IsWhoItsTokenProves_NeverWhoItClaims()
    {
        using var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        await Send(rig, cli, "browser.watch", new { processId = "p-victim", callerProcessId = "p-victim", @as = "p-victim" });
        await ReplyAsync(cli);
        var req = window.Frames().First(f => f.TryGetProperty("method", out var m) && m.GetString() == "window.callRequested").GetProperty("params");
        Assert.True(!req.TryGetProperty("callerProcessId", out var c) || c.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task AConnection_HasABoundedNumberOfWatches()
    {
        using var rig = new Rig();
        rig.NewWindow();
        var cli = rig.NewPeer();
        for (var i = 0; i < BrowserWatchRpcHandler.MaxWatchesPerClient; i++)
            await WatchAsync(rig, cli, new { panelId = $"p{i}" }, id: 100 + i);
        await Send(rig, cli, "browser.watch", new { panelId = "one-more" }, id: 200);
        Assert.Equal("limit", Reason(await ReplyAsync(cli, 200)));
    }

    // -- the watcher on its own -----------------------------------------------------------------------

    [Fact]
    public async Task AWatcher_AlwaysHasRoomForItsClosingLine()
    {
        var written = new ConcurrentQueue<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var w = new BrowserWatcher("bw-t", "c", new HashSet<string> { "console" }, false,
            async line => { await gate.Task.WaitAsync(Bound); written.Enqueue(line); }, TimeProvider.System, capacity: 4);
        w.Start();
        var state = new JsonObject { ["url"] = "http://h/", ["loadState"] = "complete" };
        for (var i = 0; i < 20; i++) w.Offer(new JsonObject { ["type"] = "console", ["level"] = "log", ["text"] = $"m{i}" }, () => state);
        w.Close("panel-closed", state);
        w.Offer(new JsonObject { ["type"] = "console", ["text"] = "after close" }, () => state);
        gate.SetResult();
        await w.Finished.WaitAsync(Bound);

        var events = written.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("params").GetProperty("event").Clone()).ToArray();
        Assert.Equal("closed", Type(events[^1]));
        Assert.Contains(events, e => Type(e) == "resync");
        Assert.DoesNotContain(events, e => e.TryGetProperty("text", out var t) && t.GetString() == "after close");
    }
}
