using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.WindowCalls;

/// <summary>
/// <c>window.call</c> on the daemon, without a socket: a caller (a CLI in a terminal, or a script
/// with no token) asks; ONE window gets <c>window.callRequested</c>; only that window settles it with
/// <c>window.callResult</c>; and what the caller reads is the window's result verbatim or a fixed
/// reason — never the window's own words.
/// </summary>
public class WindowCallRpcTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed record Peer(ServerClient Client, MemoryStream Sink)
    {
        public JsonElement[] Frames()
        {
            byte[] bytes;
            lock (Sink) bytes = Sink.ToArray();
            return Encoding.UTF8.GetString(bytes)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone())
                .ToArray();
        }
    }

    private sealed class LockedStream(MemoryStream inner) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) { lock (inner) inner.Write(buffer, offset, count); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { lock (inner) inner.Write(buffer.Span); return ValueTask.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    private sealed class Rig
    {
        public DesktopChangeFeed Feed { get; } = new();
        public WindowCallRpcHandler Handler { get; }
        public ConcurrentDictionary<string, ServerClient> Clients { get; } = new();
        public Rig() => Handler = new WindowCallRpcHandler(Feed);

        public Peer NewPeer()
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(new LockedStream(sink), new UTF8Encoding(false)) { AutoFlush = true });
            Clients[client.Id] = client;
            return new Peer(client, sink);
        }

        public Peer NewWindow()
        {
            var w = NewPeer();
            Assert.True(w.Client.TryDeclareWindow());
            Assert.True(Feed.Subscribe(w.Client.Id, window: true, line => w.Client.WriteLineAsync(line, CancellationToken.None)));
            return w;
        }

        /// <summary>A remote window, subscribed as desktop.subscribe {window, remote} does (or <paramref name="again"/> re-subscribed).</summary>
        public Peer NewRemoteWindow(Peer? again = null)
        {
            var w = again ?? NewPeer();
            Assert.True(w.Client.TryDeclareWindow(WindowOrigin.Remote));
            Assert.True(Feed.Subscribe(w.Client.Id, window: true, line => w.Client.WriteLineAsync(line, CancellationToken.None),
                () => w.Client.IsLocalWindow));
            return w;
        }
    }

    private static Task Send(Rig rig, Peer peer, string method, object args, int id = 7)
    {
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, node))!;
        return rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
    }

    /// <summary>The reply to request <paramref name="id"/> on <paramref name="peer"/>.</summary>
    private static async Task<JsonElement> ReplyAsync(Peer peer, int id = 7)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = peer.Frames().FirstOrDefault(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
            if (hit.ValueKind != JsonValueKind.Undefined) return hit;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no reply {id}");
            await Task.Delay(10);
        }
    }

    private static async Task<JsonElement> RequestedAsync(Peer window, int nth = 0)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hits = window.Frames().Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "window.callRequested").ToArray();
            if (hits.Length > nth) return hits[nth].GetProperty("params");
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("no window.callRequested");
            await Task.Delay(10);
        }
    }

    /// <summary>The forwarded caller, null when absent (the daemon omits a null field) or null.</summary>
    private static string? CallerOf(JsonElement req) =>
        req.TryGetProperty("callerProcessId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;

    private static JsonElement Error(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e : throw new Xunit.Sdk.XunitException("not an error: " + reply);

    private static string Reason(JsonElement reply) => Error(reply).GetProperty("data").GetProperty("reason").GetString()!;

    private static object Call(string domain = "editor", string cmd = "open", object? args = null, int? timeoutMs = null,
        string? token = null, string? claim = null)
    {
        var o = new JsonObject { ["domain"] = domain, ["cmd"] = cmd };
        if (args is not null) o["args"] = JsonSerializer.SerializeToNode(args);
        if (timeoutMs is { } t) o["timeoutMs"] = t;
        if (token is not null) o[ProcessTokens.Param] = token;
        if (claim is not null) { o["processId"] = claim; o["as"] = claim; o["callerProcessId"] = claim; }
        return o;
    }

    [Fact]
    public async Task ACall_ReachesTheWindow_AndItsResultComesBackVerbatim()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();

        var call = Send(rig, cli, "window.call", Call(args: new { path = "/srv/app/main.go", line = 12 }));
        var req = await RequestedAsync(window);
        Assert.Equal("editor", req.GetProperty("domain").GetString());
        Assert.Equal("open", req.GetProperty("cmd").GetString());
        Assert.Equal("/srv/app/main.go", req.GetProperty("args").GetProperty("path").GetString());
        Assert.Null(CallerOf(req));

        await Send(rig, window, "window.callResult", new
        {
            callId = req.GetProperty("callId").GetString(), ok = true,
            result = new { id = "ed-1", path = "/srv/app/main.go", desktop = "d1", nested = new[] { 1, 2 } },
        }, id: 8);
        await call.WaitAsync(Bound);

        var result = (await ReplyAsync(cli)).GetProperty("result");
        Assert.Equal("ed-1", result.GetProperty("id").GetString());
        Assert.Equal(2, result.GetProperty("nested").GetArrayLength());
        Assert.True((await ReplyAsync(window, 8)).GetProperty("result").GetProperty("settled").GetBoolean());
        Assert.Equal(0, rig.Handler.PendingCount);
    }

    [Fact]
    public async Task OnlyTheWindowItWasHandedTo_MaySettleIt()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        var stranger = rig.NewPeer();

        var call = Send(rig, cli, "window.call", Call(cmd: "list"));
        var callId = (await RequestedAsync(window)).GetProperty("callId").GetString();

        await Send(rig, stranger, "window.callResult", new { callId, ok = true, result = new { forged = true } }, id: 9);
        Assert.False((await ReplyAsync(stranger, 9)).GetProperty("result").GetProperty("settled").GetBoolean());
        Assert.False(call.IsCompleted);

        await Send(rig, window, "window.callResult", new { callId, ok = true, result = new { editors = Array.Empty<object>() } }, id: 8);
        await call.WaitAsync(Bound);
        var result = (await ReplyAsync(cli)).GetProperty("result");
        Assert.False(result.TryGetProperty("forged", out _));
        Assert.True(result.TryGetProperty("editors", out _));
    }

    [Fact]
    public async Task AWindowThatDisconnects_FailsItsCalls_WindowGone()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();

        var call = Send(rig, cli, "window.call", Call());
        await RequestedAsync(window);
        rig.Feed.Unsubscribe(window.Client.Id);
        rig.Handler.CleanupClient(window.Client.Id);
        await call.WaitAsync(Bound);

        var reply = await ReplyAsync(cli);
        Assert.Equal("window-gone", Reason(reply));
        Assert.Equal(WindowCallContract.Reasons["window-gone"], Error(reply).GetProperty("message").GetString());
    }

    [Fact]
    public async Task AWindowThatNeverAnswers_IsATimeout()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();

        // Below the floor: clamped to the 1s minimum, not an instant failure.
        var call = Send(rig, cli, "window.call", Call(timeoutMs: 5));
        var req = await RequestedAsync(window);
        Assert.Equal(1000, req.GetProperty("timeoutMs").GetInt64());
        await call.WaitAsync(Bound);
        Assert.Equal("timeout", Reason(await ReplyAsync(cli)));
    }

    [Fact]
    public void Timeouts_AreClampedToTheContractRange()
    {
        Assert.Equal(WindowCallRpcHandler.DefaultTimeout, WindowCallRpcHandler.TimeoutFor(null));
        Assert.Equal(TimeSpan.FromSeconds(1), WindowCallRpcHandler.TimeoutFor(JsonDocument.Parse("1").RootElement));
        Assert.Equal(TimeSpan.FromSeconds(120), WindowCallRpcHandler.TimeoutFor(JsonDocument.Parse("99999999").RootElement));
        Assert.Equal(TimeSpan.FromSeconds(5), WindowCallRpcHandler.TimeoutFor(JsonDocument.Parse("5000").RootElement));
    }

    /// <summary>
    /// A window.call opens something in front of the computer (an editor, a viewer, a browser panel). A remote
    /// window — the user's phone, subscribed as a window like the desktop window — is never handed one: alone it
    /// is no-window, and beside the desktop window it is passed over even though it subscribed last.
    /// </summary>
    [Fact]
    public async Task ACall_NeverGoesToARemoteWindow()
    {
        var rig = new Rig();
        var phone = rig.NewRemoteWindow();
        var cli = rig.NewPeer();
        await Send(rig, cli, "window.call", Call()).WaitAsync(Bound);
        Assert.Equal("no-window", Reason(await ReplyAsync(cli)));

        var window = rig.NewWindow();
        rig.NewRemoteWindow(phone); // re-subscribes: the newest window again
        var call = Send(rig, cli, "window.call", Call(cmd: "list"), id: 11);
        var callId = (await RequestedAsync(window)).GetProperty("callId").GetString();
        Assert.DoesNotContain(phone.Frames(), f => f.TryGetProperty("method", out var m) && m.GetString() == "window.callRequested");

        // Nor may it settle the call it was never handed.
        await Send(rig, phone, "window.callResult", new { callId, ok = true, result = new { forged = true } }, id: 9);
        Assert.False((await ReplyAsync(phone, 9)).GetProperty("result").GetProperty("settled").GetBoolean());
        await Send(rig, window, "window.callResult", new { callId, ok = true, result = new { editors = Array.Empty<object>() } }, id: 8);
        await call.WaitAsync(Bound);
        Assert.True((await ReplyAsync(cli, 11)).GetProperty("result").TryGetProperty("editors", out _));
    }

    [Fact]
    public async Task NoWindow_IsNoWindow()
    {
        var rig = new Rig();
        var cli = rig.NewPeer();
        // A subscriber that is not a window does not count.
        rig.Feed.Subscribe(cli.Client.Id, window: false, _ => Task.CompletedTask);
        await Send(rig, cli, "window.call", Call()).WaitAsync(Bound);
        var reply = await ReplyAsync(cli);
        Assert.Equal("no-window", Reason(reply));
        Assert.Equal(WindowCallContract.Reasons["no-window"], Error(reply).GetProperty("message").GetString());
    }

    [Fact]
    public async Task PendingCalls_AreCapped_Busy()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var waiting = new List<Task>();
        for (var i = 0; i < WindowCallRpcHandler.MaxPending; i++)
            waiting.Add(Send(rig, rig.NewPeer(), "window.call", Call(cmd: "list", timeoutMs: 60_000)));
        var deadline = DateTime.UtcNow + Bound;
        while (rig.Handler.PendingCount < WindowCallRpcHandler.MaxPending)
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("calls did not queue");
            await Task.Delay(10);
        }

        var late = rig.NewPeer();
        await Send(rig, late, "window.call", Call(cmd: "list")).WaitAsync(Bound);
        Assert.Equal("busy", Reason(await ReplyAsync(late)));

        rig.Handler.CleanupClient(window.Client.Id);
        await Task.WhenAll(waiting).WaitAsync(Bound);
        Assert.Equal(0, rig.Handler.PendingCount);
    }

    [Fact]
    public async Task TheCallerToken_IsTheCallerProcessId_AndAClaimIsNeverForwarded()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var token = ProcessTokens.Issue("p-wc-caller");
        try
        {
            // Proven by its token.
            var a = rig.NewPeer();
            var callA = Send(rig, a, "window.call", Call(token: token));
            var reqA = await RequestedAsync(window, 0);
            Assert.Equal("p-wc-caller", reqA.GetProperty("callerProcessId").GetString());

            // Claimed with no token: nobody.
            var b = rig.NewPeer();
            var callB = Send(rig, b, "window.call", Call(claim: "p-wc-victim"));
            var reqB = await RequestedAsync(window, 1);
            Assert.Null(CallerOf(reqB));

            // A token AND a claim naming someone else: the token wins, the claim goes nowhere.
            var c = rig.NewPeer();
            var callC = Send(rig, c, "window.call", Call(token: token, claim: "p-wc-victim"));
            var reqC = await RequestedAsync(window, 2);
            Assert.Equal("p-wc-caller", reqC.GetProperty("callerProcessId").GetString());
            Assert.DoesNotContain("p-wc-victim", reqC.GetRawText());
            Assert.DoesNotContain(token, reqA.GetRawText() + reqB.GetRawText() + reqC.GetRawText());

            // An unknown token proves nothing.
            var d = rig.NewPeer();
            var callD = Send(rig, d, "window.call", Call(token: "not-a-token"));
            Assert.Null(CallerOf((await RequestedAsync(window, 3))));

            rig.Handler.CleanupClient(window.Client.Id);
            await Task.WhenAll(callA, callB, callC, callD).WaitAsync(Bound);
        }
        finally
        {
            ProcessTokens.Revoke("p-wc-caller");
        }
    }

    [Fact]
    public async Task ABrowserOpen_CarriesTheDaemonsReuseDecision_AndTheCallerItGoesBeside()
    {
        var rig = new Rig();
        rig.Handler.HostIdentity = "host-test";
        rig.Handler.ProjectOf = pid => pid == "p-wc-browser" ? "origin:example/tool" : null;
        var window = rig.NewWindow();
        var token = ProcessTokens.Issue("p-wc-browser");
        try
        {
            // Two opens of one site from the terminal (a caller's own reusePanelId / besideProcessId are dropped).
            var a = rig.NewPeer();
            var callA = Send(rig, a, "window.call", Call("browser", "open",
                new { url = "http://localhost:8765/open.html", reusePanelId = "browser-victim", besideProcessId = "p-victim" }, token: token));
            var reqA = await RequestedAsync(window, 0);
            var b = rig.NewPeer();
            var callB = Send(rig, b, "window.call", Call("browser", "open", new { url = "http://localhost:8765/pricing" }, token: token));
            var reqB = await RequestedAsync(window, 1);

            var idA = reqA.GetProperty("args").GetProperty("reusePanelId").GetString();
            Assert.Equal(BrowserPanelReuse.PanelIdFor("host-test", "project:origin:example/tool", "http://localhost:8765"), idA);
            Assert.Equal(idA, reqB.GetProperty("args").GetProperty("reusePanelId").GetString());
            Assert.Equal("p-wc-browser", reqA.GetProperty("args").GetProperty("besideProcessId").GetString());
            Assert.DoesNotContain("victim", reqA.GetRawText());

            // --new: no panel named.
            var c = rig.NewPeer();
            var callC = Send(rig, c, "window.call", Call("browser", "open", new { url = "http://localhost:8765/", reuse = false }, token: token));
            Assert.False((await RequestedAsync(window, 2)).GetProperty("args").TryGetProperty("reusePanelId", out _));

            // No token: nothing reused, nobody to go beside, and the reply says so.
            var d = rig.NewPeer();
            var callD = Send(rig, d, "window.call", Call("browser", "open", new { url = "http://localhost:8765/" }), id: 9);
            var reqD = await RequestedAsync(window, 3);
            Assert.False(reqD.GetProperty("args").TryGetProperty("reusePanelId", out _));
            Assert.False(reqD.GetProperty("args").TryGetProperty("besideProcessId", out _));
            await Send(rig, window, "window.callResult", new
            {
                callId = reqD.GetProperty("callId").GetString(), ok = true,
                result = new { panelId = "browser-x", reused = false, notes = new[] { "Port 8765 is forwarded from the host." } },
            }, id: 10);
            await callD.WaitAsync(Bound);
            var notes = (await ReplyAsync(d, 9)).GetProperty("result").GetProperty("notes").EnumerateArray().Select(n => n.GetString()).ToArray();
            Assert.Equal(["Port 8765 is forwarded from the host.", BrowserPanelReuse.NoCallerNote], notes);

            rig.Handler.CleanupClient(window.Client.Id);
            await Task.WhenAll(callA, callB, callC).WaitAsync(Bound);
        }
        finally
        {
            ProcessTokens.Revoke("p-wc-browser");
        }
    }

    [Fact]
    public async Task TheWindowHoldingTheCaller_IsPreferred_OverTheNewest()
    {
        var rig = new Rig();
        var holder = rig.NewWindow();
        var newest = rig.NewWindow();
        rig.Handler.HolderOf = pid => pid == "p-wc-held" ? holder.Client.Id : null;
        var token = ProcessTokens.Issue("p-wc-held");
        try
        {
            var mine = Send(rig, rig.NewPeer(), "window.call", Call(token: token));
            await RequestedAsync(holder);
            var anon = Send(rig, rig.NewPeer(), "window.call", Call());
            await RequestedAsync(newest);
            Assert.Single(holder.Frames(), f => f.TryGetProperty("method", out var m) && m.GetString() == "window.callRequested");

            rig.Handler.CleanupClient(holder.Client.Id);
            rig.Handler.CleanupClient(newest.Client.Id);
            await Task.WhenAll(mine, anon).WaitAsync(Bound);
        }
        finally
        {
            ProcessTokens.Revoke("p-wc-held");
        }
    }

    [Theory]
    [InlineData("rm -rf /home/user", "/home/user/.ssh/id_ed25519", "failed", false)]
    [InlineData("not-found", "/home/user/secret-project/x", "not-found", false)]
    [InlineData("failed", "no session on that host", "failed", true)]
    public async Task AWindowsFreeText_IsNeverForwarded(string windowReason, string windowDetail, string expectedReason, bool detailKept)
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();

        var call = Send(rig, cli, "window.call", Call());
        var callId = (await RequestedAsync(window)).GetProperty("callId").GetString();
        await Send(rig, window, "window.callResult", new { callId, ok = false, reason = windowReason, detail = windowDetail, error = windowDetail }, id: 8);
        await call.WaitAsync(Bound);

        var reply = await ReplyAsync(cli);
        Assert.Equal(expectedReason, Reason(reply));
        Assert.Equal(WindowCallContract.Reasons[expectedReason], Error(reply).GetProperty("message").GetString());
        var raw = reply.GetRawText();
        if (detailKept) Assert.Equal(windowDetail, Error(reply).GetProperty("data").GetProperty("detail").GetString());
        else Assert.DoesNotContain(windowDetail, raw);
        if (windowReason != expectedReason) Assert.DoesNotContain(windowReason, raw);
    }

    [Fact]
    public async Task ADetail_IsBoundedAndPrintable()
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        var call = Send(rig, cli, "window.call", Call());
        var callId = (await RequestedAsync(window)).GetProperty("callId").GetString();
        await Send(rig, window, "window.callResult", new { callId, ok = false, reason = "invalid", detail = "bad\u001b[31m" + new string('x', 500) }, id: 8);
        await call.WaitAsync(Bound);

        var detail = Error(await ReplyAsync(cli)).GetProperty("data").GetProperty("detail").GetString()!;
        Assert.True(detail.Length <= WindowCallContract.MaxDetailChars);
        Assert.DoesNotContain('\u001b', detail);
    }

    [Theory]
    [InlineData("terminal", "open", "unsupported")]
    [InlineData("editor", "open; rm", "invalid")]
    [InlineData("editor", "", "invalid")]
    public async Task ARequestOutsideTheVocabulary_IsRefusedBeforeAnyWindowSeesIt(string domain, string cmd, string reason)
    {
        var rig = new Rig();
        var window = rig.NewWindow();
        var cli = rig.NewPeer();
        await Send(rig, cli, "window.call", Call(domain, cmd)).WaitAsync(Bound);
        Assert.Equal(reason, Reason(await ReplyAsync(cli)));
        Assert.DoesNotContain(window.Frames(), f => f.TryGetProperty("method", out _));
    }

    [Fact]
    public async Task ArgsThatAreNotAnObject_AreInvalid()
    {
        var rig = new Rig();
        rig.NewWindow();
        var cli = rig.NewPeer();
        await Send(rig, cli, "window.call", new { domain = "editor", cmd = "open", args = "path" }).WaitAsync(Bound);
        Assert.Equal("invalid", Reason(await ReplyAsync(cli)));
    }
}
