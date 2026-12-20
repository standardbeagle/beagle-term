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
/// "Type anyway", asked once per terminal per device session (the web host's <see cref="HeldTerminalGrants"/>):
/// granted by the device's own "Type anyway" send, reused for that session's later typing into that terminal (the hub
/// marks it <c>typeWhileHeld</c>), never forged by a device, and gone on expiry, sign-out, revocation, a scope change
/// or the terminal's exit. The router's resend under the mark is <c>ScreenHandlerTests</c>'.
/// </summary>
public sealed class HeldTerminalGrantTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly DeviceSocketHub _hub;
    private readonly List<string> _routed = [];
    private readonly CancellationTokenSource _cts = new();

    public HeldTerminalGrantTests()
    {
        _hub = new DeviceSocketHub(_time);
        _hub.MessageReceived += m => { lock (_routed) _routed.Add(m); };
    }

    public void Dispose()
    {
        _cts.Cancel();
        _hub.Dispose();
    }

    private DeviceSession Session(string device = "dev-a", string id = "s_1", TimeSpan? life = null) =>
        new(device, device, [DeviceGate.Observe, DeviceGate.Respond], _time.GetUtcNow() + (life ?? TimeSpan.FromHours(12)), id);

    // ---- the store --------------------------------------------------------------------------------------------

    [Fact]
    public void AGrant_IsThisSessionsAndThisTerminalsOnly()
    {
        var grants = new HeldTerminalGrants(_time);
        var s = Session();
        Assert.False(grants.IsAllowed(s, null, "p1"));
        Assert.True(grants.Allow(s, null, "p1"));
        Assert.True(grants.IsAllowed(s, null, "p1"));
        Assert.True(grants.IsAllowed(s, null, "p1"));   // reused, not consumed
        Assert.False(grants.IsAllowed(s, null, "p2"));
        Assert.False(grants.IsAllowed(s, "host:me@box:22", "p1"));
        // The same device signed in again is a new session: asked again.
        Assert.False(grants.IsAllowed(Session(id: "s_2"), null, "p1"));
        // Another device can never borrow it, even naming the same session id.
        Assert.False(grants.IsAllowed(Session(device: "dev-b"), null, "p1"));
    }

    [Fact]
    public void AGrant_EndsWithTheSession()
    {
        var grants = new HeldTerminalGrants(_time);
        var s = Session(life: TimeSpan.FromMinutes(30));
        grants.Allow(s, null, "p1");
        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.True(grants.IsAllowed(s, null, "p1"));
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(grants.IsAllowed(s, null, "p1"));
        Assert.Equal(0, grants.Count);
        // An expired session cannot make one either, nor one with no id.
        Assert.False(grants.Allow(s, null, "p1"));
        Assert.False(grants.Allow(Session(id: ""), null, "p1"));
    }

    [Fact]
    public void SignOut_Revocation_AndExit_ForgetIt()
    {
        var grants = new HeldTerminalGrants(_time);
        grants.Allow(Session(id: "s_1"), null, "p1");
        grants.Allow(Session(id: "s_2"), null, "p1");
        grants.Allow(Session(device: "dev-b", id: "s_3"), null, "p1");
        grants.Allow(Session(device: "dev-b", id: "s_3"), null, "p9");

        Assert.Equal(1, grants.ForgetSession("s_1"));
        Assert.False(grants.IsAllowed(Session(id: "s_1"), null, "p1"));
        Assert.True(grants.IsAllowed(Session(id: "s_2"), null, "p1"));

        Assert.Equal(1, grants.ForgetDevice("dev-a"));
        Assert.False(grants.IsAllowed(Session(id: "s_2"), null, "p1"));

        Assert.Equal(1, grants.ForgetProcess("p9"));
        Assert.True(grants.IsAllowed(Session(device: "dev-b", id: "s_3"), null, "p1"));
    }

    [Fact]
    public void Grants_AreBoundedPerSession_OldestFirst()
    {
        var grants = new HeldTerminalGrants(_time);
        var s = Session();
        for (var i = 0; i < HeldTerminalGrants.MaxPerSession + 5; i++)
        {
            grants.Allow(s, null, $"p{i}");
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Equal(HeldTerminalGrants.MaxPerSession, grants.Count);
        Assert.False(grants.IsAllowed(s, null, "p0"));
        Assert.True(grants.IsAllowed(s, null, $"p{HeldTerminalGrants.MaxPerSession + 4}"));
    }

    [Fact]
    public void ASessionId_IsADigest_NeverTheToken()
    {
        var id = DeviceSessions.SessionIdOf("tok-123");
        Assert.StartsWith("s_", id);
        Assert.DoesNotContain("tok-123", id);
        Assert.Equal(id, DeviceSessions.SessionIdOf("tok-123"));
        Assert.NotEqual(id, DeviceSessions.SessionIdOf("tok-124"));
    }

    // ---- the hub: asked once across several entries, again after revocation -----------------------------------

    private string[] Routed() { lock (_routed) return _routed.ToArray(); }

    private async Task<JsonElement> RoutedPayloadAsync(int index)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (Routed().Length <= index)
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the router");
            await Task.Delay(5);
        }
        return JsonDocument.Parse(Routed()[index]).RootElement.GetProperty("payload").Clone();
    }

    private (FakeSocket Socket, Task Run) Connect(DeviceSession session)
    {
        var socket = new FakeSocket();
        Assert.True(_hub.TryReserve(session.DeviceId));
        return (socket, _hub.RunAsync(socket, session, _cts.Token));
    }

    private static string Frame(string type, object payload) => JsonSerializer.Serialize(new { type, payload });

    private static bool Marked(JsonElement p) =>
        p.TryGetProperty("typeWhileHeld", out var v) && v.ValueKind == JsonValueKind.True;

    [Fact]
    public async Task TypeAnyway_IsAskedOnce_ForEveryLaterEntry_ThenAgainAfterRevocation()
    {
        var session = Session();
        var (a, _) = Connect(session);

        // The first entry: not marked (the router answers "held", the phone asks).
        a.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", correlationId = "c1" }));
        Assert.False(Marked(await RoutedPayloadAsync(0)));
        // "Type anyway": the resend names the holder — and that is the grant.
        a.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", force = "win-1", correlationId = "c2" }));
        var forced = await RoutedPayloadAsync(1);
        Assert.Equal("win-1", forced.GetProperty("force").GetString());
        Assert.False(Marked(forced));

        // Every later entry into that terminal, key or line, is marked: not asked again.
        a.Deliver(Frame("screen:input", new { processId = "p1", data = "Gw==", correlationId = "c3" }));
        a.Deliver(Frame("msg:send", new { processId = "p1", text = "go on", correlationId = "c4" }));
        a.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", correlationId = "c5" }));
        Assert.True(Marked(await RoutedPayloadAsync(2)));
        Assert.True(Marked(await RoutedPayloadAsync(3)));
        Assert.True(Marked(await RoutedPayloadAsync(4)));
        // Another terminal is its own question.
        a.Deliver(Frame("screen:input", new { processId = "p2", data = "DQ==", correlationId = "c6" }));
        Assert.False(Marked(await RoutedPayloadAsync(5)));

        // A reload is a new socket in the same session: still granted.
        var (b, _) = Connect(session);
        b.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", correlationId = "c7" }));
        Assert.True(Marked(await RoutedPayloadAsync(6)));

        // Revoked: gone. A device signed in again after re-pairing is asked again.
        _hub.Cut(session.DeviceId, DeviceSocketHub.ClosedRevoked, "revoked");
        Assert.Equal(0, _hub.Grants.Count);
        var (c, _) = Connect(Session(id: "s_after"));
        c.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", correlationId = "c8" }));
        Assert.False(Marked(await RoutedPayloadAsync(7)));
    }

    /// <summary>Which device an answer for a host that is away is of is the web host's word: removing that device takes it back.</summary>
    [Fact]
    public async Task AnAnswerForAHostThatIsAway_CarriesTheDeviceItCameFrom()
    {
        var (a, _) = Connect(Session("dev-a"));
        a.Deliver(Frame("delivery:give", new { id = "d-1", device = "dev-b", correlationId = "c1" }));
        Assert.Equal("dev-a", (await RoutedPayloadAsync(0)).GetProperty("device").GetString());
    }

    [Fact]
    public async Task ADevice_CannotMarkItsOwnFrame()
    {
        var (a, _) = Connect(Session());
        a.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", typeWhileHeld = true, correlationId = "c1" }));
        a.Deliver(Frame("msg:send", new { processId = "p1", text = "hi", typeWhileHeld = true, correlationId = "c2" }));
        Assert.False((await RoutedPayloadAsync(0)).TryGetProperty("typeWhileHeld", out _));
        Assert.False((await RoutedPayloadAsync(1)).TryGetProperty("typeWhileHeld", out _));
        Assert.Equal(0, _hub.Grants.Count);
    }

    [Fact]
    public async Task AScopeChange_AndTheTerminalsExit_AskAgain()
    {
        var session = Session();
        var (a, _) = Connect(session);
        a.Deliver(Frame("screen:input", new { processId = "p1", data = "DQ==", force = "win-1", correlationId = "c1" }));
        a.Deliver(Frame("screen:input", new { processId = "p2", data = "DQ==", force = "win-1", correlationId = "c2" }));
        await RoutedPayloadAsync(1);
        Assert.Equal(2, _hub.Grants.Count);

        // The same scopes again change nothing.
        _hub.Rescope(session.DeviceId, [DeviceGate.Observe, DeviceGate.Respond]);
        Assert.Equal(2, _hub.Grants.Count);

        // The terminal ended: its grant goes with it.
        _hub.Send(Frame("process:exited", new { processId = "p2" }));
        Assert.Equal(1, _hub.Grants.Count);

        // Full terminal turned on (or off) in Settings: everything this device was allowed while held is asked again.
        _hub.Rescope(session.DeviceId, [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Terminal]);
        Assert.Equal(0, _hub.Grants.Count);
        a.Deliver(Frame("screen:inputAny", new { processId = "p1", data = "DQ==", correlationId = "c3" }));
        Assert.False(Marked(await RoutedPayloadAsync(2)));
    }

    private sealed class FakeSocket : WebSocket
    {
        private readonly Channel<string> _in = Channel.CreateUnbounded<string>();
        private WebSocketState _state = WebSocketState.Open;

        public void Deliver(string text) => _in.Writer.TryWrite(text);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (!await _in.Reader.WaitToReadAsync(ct)) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            _in.Reader.TryRead(out var text);
            var bytes = Encoding.UTF8.GetBytes(text!);
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType t, bool end, CancellationToken ct) => Task.CompletedTask;
    }
}
