using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A phone's terminal views through the web host (W5): a watch is held by the socket that asked for it, its frames
/// go to that socket alone, a device has a bound, a device ends only its own watches, and a socket that closes takes
/// its watches with it. Plus the scopes a device has, changed in place (Full terminal on or off).
/// </summary>
public sealed class DeviceSocketHubWatchTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly DeviceSocketHub _hub;
    private readonly List<string> _routed = [];
    private readonly CancellationTokenSource _cts = new();

    public DeviceSocketHubWatchTests()
    {
        _hub = new DeviceSocketHub(_time);
        _hub.MessageReceived += m => { lock (_routed) _routed.Add(m); };
    }

    public void Dispose()
    {
        _cts.Cancel();
        _hub.Dispose();
    }

    private string[] Routed() { lock (_routed) return _routed.ToArray(); }

    private sealed class FakeSocket : WebSocket
    {
        private readonly Channel<string> _in = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _out = Channel.CreateUnbounded<string>();
        private WebSocketState _state = WebSocketState.Open;

        public void Deliver(string text) => _in.Writer.TryWrite(text);
        public void Hangup() => _in.Writer.TryComplete();

        public async Task<JsonElement> NextAsync(Func<JsonElement, bool> match)
        {
            using var cts = new CancellationTokenSource(Bound);
            while (true)
            {
                var json = await _out.Reader.ReadAsync(cts.Token);
                var el = JsonDocument.Parse(json).RootElement.Clone();
                if (match(el)) return el;
            }
        }

        public bool TryNext(out JsonElement el)
        {
            if (_out.Reader.TryRead(out var json)) { el = JsonDocument.Parse(json).RootElement.Clone(); return true; }
            el = default;
            return false;
        }

        /// <summary>The phone stops reading: a send started from here on ends only when it is cancelled.</summary>
        public bool TakesNothing { get; set; }
        /// <summary>A send is stuck on the phone.</summary>
        public TaskCompletionSource Sending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (WebSocketCloseStatus Status, string? Why)? ClosedWith { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { ClosedWith = (s, d); _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (!await _in.Reader.WaitToReadAsync(ct)) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            _in.Reader.TryRead(out var text);
            var bytes = Encoding.UTF8.GetBytes(text!);
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType t, bool end, CancellationToken ct)
        {
            if (TakesNothing)
            {
                Sending.TrySetResult();
                return Task.Delay(Timeout.Infinite, ct);
            }
            _out.Writer.TryWrite(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            return Task.CompletedTask;
        }
    }

    private (FakeSocket Socket, Task Run) Connect(string deviceId, params string[] scopes)
    {
        var socket = new FakeSocket();
        Assert.True(_hub.TryReserve(deviceId));
        var session = new DeviceSession(deviceId, deviceId, scopes.Length == 0 ? [DeviceGate.Observe, DeviceGate.Respond] : scopes,
            _time.GetUtcNow().AddHours(12));
        return (socket, _hub.RunAsync(socket, session, _cts.Token));
    }

    private static string Frame(string type, object payload) => JsonSerializer.Serialize(new { type, payload });

    private async Task UntilRoutedAsync(Func<string[], bool> done)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!done(Routed()))
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the router");
            await Task.Delay(5);
        }
    }

    /// <summary>The router's reply to a screen:watch, as the hub sees it (a broadcast).</summary>
    private void Answer(string correlationId, string watchId) =>
        _hub.Send(Frame("screen:watch:result", new { correlationId, watchId, sessionManagerId = "sm-1", processId = "p1" }));

    /// <summary>
    /// A phone too slow for its queue is disconnected, so it connects again and lists everything afresh. It never was:
    /// the full queue said it had taken the frame it dropped, and the phone kept a screen or a question that was not so.
    /// </summary>
    [Fact]
    public async Task APhoneThatStopsTaking_IsDisconnected_RatherThanLosingFramesInSilence()
    {
        var (a, run) = Connect("dev-a");
        a.TakesNothing = true;
        _hub.Send(Frame("post:changed", new { }));
        await a.Sending.Task.WaitAsync(Bound);
        for (var i = 0; i < DeviceSocketHub.OutboundQueue; i++) _hub.Send(Frame("post:changed", new { }));
        Assert.False(run.IsCompleted);   // full, and nothing lost yet

        _hub.Send(Frame("post:changed", new { }));
        _time.Advance(TimeSpan.FromMinutes(1));
        await run.WaitAsync(Bound);
        Assert.Equal(0, _hub.SocketCount);
        Assert.Equal((WebSocketCloseStatus.PolicyViolation, "too slow"), a.ClosedWith);
    }

    /// <summary>Each is a tab on the computer. The bound is the device's, whichever of its sockets asks, and ends with the minute.</summary>
    [Fact]
    public async Task ADevice_MayHaveTheComputerOpenSoManyPagesAMinute()
    {
        static string Open(int i) => Frame("process:open-url", new { processId = "p1", url = "http://localhost:5173/", correlationId = "c" + i });
        var (a, _) = Connect("dev-a");
        var (again, _) = Connect("dev-a");
        var (b, _) = Connect("dev-b");
        for (var i = 0; i < DeviceSocketHub.PagesPerMinute; i++) a.Deliver(Open(i));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.PagesPerMinute);
        again.Deliver(Open(100));
        var refused = await again.NextAsync(e => e.GetProperty("type").GetString() == "error");
        Assert.Equal(("c100", "limit"), (refused.GetProperty("payload").GetProperty("correlationId").GetString(), refused.GetProperty("payload").GetProperty("code").GetString()));
        b.Deliver(Open(101));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.PagesPerMinute + 1);
        _time.Advance(TimeSpan.FromMinutes(1));
        a.Deliver(Open(102));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.PagesPerMinute + 2);
        Assert.DoesNotContain(Routed(), r => r.Contains("c100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EverySocket_IsSentTheHelloFirst()
    {
        _hub.Hello = () => Frame("web:hello", new { build = "/assets/mobile-x.js" });
        _hub.Send(Frame("post:changed", new { }));   // before anyone is connected: nobody gets it
        var (a, _) = Connect("dev-a");
        _hub.Send(Frame("post:changed", new { }));
        var first = await a.NextAsync(_ => true);
        Assert.Equal("web:hello", first.GetProperty("type").GetString());
        Assert.Equal("/assets/mobile-x.js", first.GetProperty("payload").GetProperty("build").GetString());
        Assert.Equal("post:changed", (await a.NextAsync(_ => true)).GetProperty("type").GetString());

        _hub.Hello = () => throw new InvalidOperationException("boom");
        var (b, _) = Connect("dev-b");
        _hub.Send(Frame("post:changed", new { }));
        Assert.Equal("post:changed", (await b.NextAsync(_ => true)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task AWatch_IsHeldByTheSocketThatAsked_AndItsFramesGoThereAlone()
    {
        var (a, _) = Connect("dev-a");
        var (b, _) = Connect("dev-b");

        a.Deliver(Frame("screen:watch", new { processId = "p1", correlationId = "c1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        Answer("c1", "w1");
        var reply = await a.NextAsync(e => e.GetProperty("type").GetString() == "screen:watch:result");
        Assert.Equal("w1", reply.GetProperty("payload").GetProperty("watchId").GetString());
        Assert.Equal(1, _hub.WatchCount);

        _hub.Send(Frame("screen:event", new { watchId = "w1", @event = new { type = "delta", seq = 2 } }));
        await a.NextAsync(e => e.GetProperty("type").GetString() == "screen:event");
        // A watch nobody holds, and b's socket, see nothing.
        _hub.Send(Frame("screen:event", new { watchId = "w-unknown", @event = new { type = "delta" } }));
        _hub.Send(Frame("post:changed", new { }));   // a broadcast, as a marker
        var next = await b.NextAsync(_ => true);
        Assert.Equal("post:changed", next.GetProperty("type").GetString());

        // exit ends the daemon's stream, and the watch with it.
        _hub.Send(Frame("screen:event", new { watchId = "w1", @event = new { type = "exit" } }));
        await a.NextAsync(e => e.GetProperty("type").GetString() == "screen:event");
        Assert.Equal(0, _hub.WatchCount);
    }

    /// <summary>
    /// The session server sends the first whole screen right behind its answer, and the backend relays the two by ways nothing
    /// orders. The screen that came first was dropped as nobody's, and the phone showed an empty terminal until something made
    /// the server send a whole one again: for a program waiting at a prompt, never. (A chat's backend handler puts its answer first.)
    /// </summary>
    [Fact]
    public async Task TheFirstScreen_ReachesThePhone_ThoughItOvertookTheAnswer()
    {
        const string family = "screen";
        var (a, _) = Connect("dev-a");
        var (b, _) = Connect("dev-b");
        a.Deliver(Frame(family + ":watch", new { correlationId = "c1", processId = "p1" }));
        await UntilRoutedAsync(r => r.Length == 1);

        _hub.Send(Frame(family + ":event", new { watchId = "w-1", @event = new { type = "snapshot", seq = 1 } }));
        _hub.Send(Frame(family + ":event", new { watchId = "w-1", @event = new { type = "delta", seq = 2 } }));
        _hub.Send(Frame(family + ":watch:result", new { correlationId = "c1", watchId = "w-1", sessionManagerId = "sm-1" }));
        _hub.Send(Frame(family + ":event", new { watchId = "w-1", @event = new { type = "delta", seq = 3 } }));

        // The answer first: the page knows a watch by it.
        Assert.Equal(family + ":watch:result", (await a.NextAsync(_ => true)).GetProperty("type").GetString());
        for (var seq = 1; seq <= 3; seq++)
            Assert.Equal(seq, (await a.NextAsync(_ => true)).GetProperty("payload").GetProperty("event").GetProperty("seq").GetInt32());

        _hub.Send(Frame("post:changed", new { }));
        Assert.Equal("post:changed", (await b.NextAsync(_ => true)).GetProperty("type").GetString());   // and nothing of the watch
    }

    /// <summary>
    /// A phone that goes while its watch is being made leaves nobody to end it: the session server went on sending that
    /// screen, and after enough of them refused the phone every terminal ("Too many watches on this connection").
    /// </summary>
    [Fact]
    public async Task ASocketThatCloses_WhileItsWatchIsBeingMade_HasItEndedWhenTheReplyComes()
    {
        var (a, run) = Connect("dev-a");
        a.Deliver(Frame("screen:watch", new { correlationId = "c1", processId = "p1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        a.Hangup();
        await run.WaitAsync(Bound);

        Answer("c1", "w-1");
        var unwatch = JsonDocument.Parse(Assert.Single(Routed().Skip(1))).RootElement;
        Assert.Equal("screen:unwatch", unwatch.GetProperty("type").GetString());
        Assert.Equal("w-1", unwatch.GetProperty("payload").GetProperty("watchId").GetString());
        Assert.Equal(0, _hub.WatchCount);
    }

    [Fact]
    public async Task FramesOfAWatchNobodyHereAskedFor_AreNotKept()
    {
        var (a, _) = Connect("dev-a");
        _hub.Send(Frame("screen:event", new { watchId = "w-other", @event = new { type = "snapshot", seq = 1 } }));
        a.Deliver(Frame("screen:watch", new { correlationId = "c1", processId = "p1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        _hub.Send(Frame("screen:event", new { watchId = "w-other", @event = new { type = "delta", seq = 2 } }));
        Answer("c1", "w-1");
        Assert.Equal(0, _hub.EarlyFrames);

        // One that is refused leaves nothing either.
        a.Deliver(Frame("screen:watch", new { correlationId = "c2", processId = "p2" }));
        await UntilRoutedAsync(r => r.Length == 2);
        _hub.Send(Frame("screen:event", new { watchId = "w-2", @event = new { type = "snapshot", seq = 1 } }));
        Assert.Equal(1, _hub.EarlyFrames);
        _hub.Send(Frame("screen:watch:error", new { correlationId = "c2", message = "no" }));
        Assert.Equal(0, _hub.EarlyFrames);
    }

    [Fact]
    public async Task AChatWatch_IsHeldByTheSocketThatAsked_HasItsOwnBound_AndEndsWithTheSocket()
    {
        var chats = new[] { DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Chats };
        var (a, run) = Connect("dev-a", chats);
        var (b, _) = Connect("dev-b", chats);

        // Terminal views do not use up the chat views' bound, nor the other way round.
        for (var i = 0; i < DeviceSocketHub.MaxWatchesPerDevice; i++)
            a.Deliver(Frame("screen:watch", new { processId = $"p{i}", correlationId = $"s{i}" }));
        a.Deliver(Frame("chat:watch", new { chatId = "chat-1", correlationId = "c1" }));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.MaxWatchesPerDevice + 1);
        _hub.Send(Frame("chat:watch:result", new { correlationId = "c1", watchId = "cw1", chatId = "chat-1", sessionManagerId = "sm-1" }));
        var reply = await a.NextAsync(e => e.GetProperty("type").GetString() == "chat:watch:result");
        Assert.Equal("cw1", reply.GetProperty("payload").GetProperty("watchId").GetString());

        _hub.Send(Frame("chat:event", new { watchId = "cw1", chatId = "chat-1", @event = new { method = "acp.delta", @params = new { content = "hi" } } }));
        await a.NextAsync(e => e.GetProperty("type").GetString() == "chat:event");
        _hub.Send(Frame("post:changed", new { }));   // b sees the broadcast, never the chat
        Assert.Equal("post:changed", (await b.NextAsync(_ => true)).GetProperty("type").GetString());

        // A screen:unwatch cannot end a chat watch, nor b's unwatch a's.
        b.Deliver(Frame("chat:unwatch", new { watchId = "cw1", correlationId = "u1" }));
        Assert.Equal("forbidden", (await b.NextAsync(e => e.GetProperty("type").GetString() == "error")).GetProperty("payload").GetProperty("code").GetString());

        a.Hangup();
        await run.WaitAsync(Bound);
        var unwatch = Routed().Select(r => JsonDocument.Parse(r).RootElement).Single(e => e.GetProperty("type").GetString() == "chat:unwatch");
        Assert.Equal("cw1", unwatch.GetProperty("payload").GetProperty("watchId").GetString());
        Assert.Equal("sm-1", unwatch.GetProperty("payload").GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task AChatList_IsAnsweredToTheSocketThatAsked_Only()
    {
        var chats = new[] { DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Chats };
        var (a, _) = Connect("dev-a", chats);
        var (b, _) = Connect("dev-b", chats);
        a.Deliver(Frame("chat:list", new { correlationId = "l1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        _hub.Send(Frame("chat:list:result", new { correlationId = "l1", chats = Array.Empty<object>() }));
        await a.NextAsync(e => e.GetProperty("type").GetString() == "chat:list:result");
        _hub.Send(Frame("post:changed", new { }));
        Assert.Equal("post:changed", (await b.NextAsync(_ => true)).GetProperty("type").GetString());

        // Without the scope, nothing reaches the router.
        var (c, _) = Connect("dev-c");
        c.Deliver(Frame("chat:list", new { correlationId = "l2" }));
        Assert.Equal("forbidden", (await c.NextAsync(e => e.GetProperty("type").GetString() == "error")).GetProperty("payload").GetProperty("code").GetString());
        Assert.Single(Routed());
    }

    [Fact]
    public async Task ADevice_HasABound_OnTheWatchesItHolds()
    {
        var (a, _) = Connect("dev-a");
        for (var i = 0; i < DeviceSocketHub.MaxWatchesPerDevice; i++)
            a.Deliver(Frame("screen:watch", new { processId = $"p{i}", correlationId = $"c{i}" }));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.MaxWatchesPerDevice);

        a.Deliver(Frame("screen:watch", new { processId = "p9", correlationId = "c9" }));
        var refused = await a.NextAsync(e => e.GetProperty("type").GetString() == "error");
        Assert.Equal("limit", refused.GetProperty("payload").GetProperty("code").GetString());
        Assert.Equal("c9", refused.GetProperty("payload").GetProperty("correlationId").GetString());
        Assert.Equal(DeviceSocketHub.MaxWatchesPerDevice, Routed().Length);

        // A watch without a correlation id cannot be followed to its socket, so it is not passed on.
        var (b, _) = Connect("dev-b");
        b.Deliver(Frame("screen:watch", new { processId = "p1" }));
        var noId = await b.NextAsync(e => e.GetProperty("type").GetString() == "error");
        Assert.Equal("forbidden", noId.GetProperty("payload").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ADevice_EndsOnlyItsOwnWatches()
    {
        var (a, _) = Connect("dev-a");
        var (b, _) = Connect("dev-b");
        a.Deliver(Frame("screen:watch", new { processId = "p1", correlationId = "c1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        Answer("c1", "w1");
        await a.NextAsync(e => e.GetProperty("type").GetString() == "screen:watch:result");

        b.Deliver(Frame("screen:unwatch", new { watchId = "w1", correlationId = "c2" }));
        var refused = await b.NextAsync(e => e.GetProperty("type").GetString() == "error");
        Assert.Equal("forbidden", refused.GetProperty("payload").GetProperty("code").GetString());
        Assert.Equal(1, _hub.WatchCount);

        a.Deliver(Frame("screen:unwatch", new { watchId = "w1", correlationId = "c3" }));
        await UntilRoutedAsync(r => r.Length == 2);
        Assert.Equal(0, _hub.WatchCount);
    }

    [Fact]
    public async Task ASocketThatCloses_EndsItsWatches_ThroughTheRouter()
    {
        var (a, run) = Connect("dev-a");
        a.Deliver(Frame("screen:watch", new { processId = "p1", correlationId = "c1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        Answer("c1", "w1");
        await a.NextAsync(e => e.GetProperty("type").GetString() == "screen:watch:result");

        a.Hangup();
        await run.WaitAsync(Bound);
        Assert.Equal(0, _hub.WatchCount);
        var unwatch = JsonDocument.Parse(Routed()[^1]).RootElement;
        Assert.Equal("screen:unwatch", unwatch.GetProperty("type").GetString());
        Assert.Equal("w1", unwatch.GetProperty("payload").GetProperty("watchId").GetString());
        Assert.Equal("sm-1", unwatch.GetProperty("payload").GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task FullTerminal_TurnedOnOrOff_TakesEffectOnTheOpenSockets()
    {
        var (a, _) = Connect("dev-a");
        a.Deliver(Frame("screen:inputAny", new { processId = "p1", data = "eA==", correlationId = "c1" }));
        var refused = await a.NextAsync(e => e.GetProperty("type").GetString() == "error");
        Assert.Equal("c1", refused.GetProperty("payload").GetProperty("correlationId").GetString());
        Assert.Empty(Routed());

        Assert.Equal(1, _hub.Rescope("dev-a", [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Terminal]));
        a.Deliver(Frame("screen:inputAny", new { processId = "p1", data = "eA==", correlationId = "c2" }));
        await UntilRoutedAsync(r => r.Length == 1);

        Assert.Equal(1, _hub.Rescope("dev-a", [DeviceGate.Observe, DeviceGate.Respond]));
        a.Deliver(Frame("screen:inputAny", new { processId = "p1", data = "eA==", correlationId = "c3" }));
        await a.NextAsync(e => e.GetProperty("type").GetString() == "error");
        Assert.Single(Routed());
        Assert.Equal(0, _hub.Rescope("dev-other", []));
    }

    // -- File transfer (files:*): replies carry file bytes and host paths, so they go to the asking socket alone ----

    [Fact]
    public async Task AFileTransferReply_GoesToTheSocketThatAsked_AndNoOther()
    {
        var (a, _) = Connect("dev-a", DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Files);
        var (b, _) = Connect("dev-b", DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Files);
        a.Deliver(Frame("files:download", new { path = "/home/me/secret.pdf", correlationId = "f1" }));
        await UntilRoutedAsync(r => r.Length == 1);
        Assert.Equal(1, _hub.PrivatePending);

        _hub.Send(Frame("rpc:progress", new { correlationId = "f1" }));
        _hub.Send(Frame("files:download:result", new { correlationId = "f1", data = "AQID" }));
        var reply = await a.NextAsync(e => e.GetProperty("type").GetString() == "files:download:result");
        Assert.Equal("AQID", reply.GetProperty("payload").GetProperty("data").GetString());
        Assert.Equal(0, _hub.PrivatePending);

        // A reply nobody asked for (or asked for again) is dropped, never broadcast.
        _hub.Send(Frame("files:download:result", new { correlationId = "f1", data = "AQID" }));
        _hub.Send(Frame("files:uploadEnd:result", new { correlationId = "nobody", path = "/x" }));
        _hub.Send(Frame("post:changed", new { }));   // a broadcast, as a marker
        Assert.Equal("rpc:progress", (await b.NextAsync(_ => true)).GetProperty("type").GetString());
        Assert.Equal("post:changed", (await b.NextAsync(_ => true)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task AFileTransfer_NeedsTheScope_ACorrelationId_AndABound()
    {
        var (plain, _) = Connect("dev-plain");
        plain.Deliver(Frame("files:uploadBegin", new { name = "a", size = 1, correlationId = "c0" }));
        Assert.Equal("forbidden", (await plain.NextAsync(e => e.GetProperty("type").GetString() == "error"))
            .GetProperty("payload").GetProperty("code").GetString());

        var (a, _) = Connect("dev-a", DeviceGate.Observe, DeviceGate.Files);
        a.Deliver(Frame("files:uploadBegin", new { name = "a", size = 1 }));
        Assert.Equal("forbidden", (await a.NextAsync(e => e.GetProperty("type").GetString() == "error"))
            .GetProperty("payload").GetProperty("code").GetString());

        for (var i = 0; i < DeviceSocketHub.MaxPrivatePerSocket; i++)
            a.Deliver(Frame("files:uploadBegin", new { name = "a", size = 1, correlationId = $"c{i}" }));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.MaxPrivatePerSocket);
        a.Deliver(Frame("files:uploadBegin", new { name = "a", size = 1, correlationId = "c-over" }));
        Assert.Equal("limit", (await a.NextAsync(e => e.GetProperty("type").GetString() == "error"))
            .GetProperty("payload").GetProperty("code").GetString());

        // One that is never answered (a cancel) is forgotten after a while, so the socket is not stuck at its bound.
        _time.Advance(DeviceSocketHub.PrivatePendingTtl + TimeSpan.FromSeconds(1));
        a.Deliver(Frame("files:uploadBegin", new { name = "a", size = 1, correlationId = "c-later" }));
        await UntilRoutedAsync(r => r.Length == DeviceSocketHub.MaxPrivatePerSocket + 1);
    }

}
