using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A device end to end against a real web host on loopback: pair with a code (the approval answered by a fake
/// daemon), sign in with the device key, open the socket with the cookie and the exact Origin, be refused what
/// its scopes do not allow, and be cut off with 4403 when revoked.
/// </summary>
public sealed class WebHostPairingFlowTests : IAsyncLifetime
{
    private readonly TestTempDir _dirTmp = TestTempDir.Create("webflow");
    private string _dir => _dirTmp.Path;
    private GoalHost _goals => _goalHost ??= new GoalHost(_dir, "local");
    private GoalHost? _goalHost;
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakeApprover _approver = new() { Fixed = "allowed" };
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private WebHost? _host;

    private string Origin => $"http://127.0.0.1:{_host!.Port}";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _host = new WebHost(new WebHostOptions(0, ["mybox.tail1234.ts.net:8443"], _dir), new WebAuth(_store, _approver));
        using var cts = TestTimeouts.HangToken();
        await _host.StartAsync(cts.Token);
        _http.BaseAddress = new Uri(Origin);
        _http.Timeout = TestTimeouts.Hang;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        _store.Dispose();
        _dirTmp.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> PostAsync(string path, object body, string? origin = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("Origin", origin ?? Origin);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        return (response.StatusCode, json, response);
    }

    /// <summary>Pairs <paramref name="device"/> and returns its device id.</summary>
    private async Task<string> PairAsync(TestDevice device)
    {
        var code = _host!.Auth.Pairing.CreateCode()!.Value.Code;
        var (status, body, _) = await PostAsync("/api/pair", new { code, publicKeyJwk = device.Jwk, label = "Test phone" });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(device.Key.Fingerprint, body.GetProperty("fingerprint").GetString());
        await _host.Auth.Pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        var (_, state, _) = await PostAsync("/api/pair/status", new { pairingId = body.GetProperty("pairingId").GetString() });
        Assert.Equal("approved", state.GetProperty("state").GetString());
        return state.GetProperty("deviceId").GetString()!;
    }

    /// <summary>Challenge + signature; returns the cookie pair <c>name=value</c>.</summary>
    private async Task<string> SignInAsync(TestDevice device, string deviceId)
    {
        var (cs, challenge, _) = await PostAsync("/api/session/challenge", new { deviceId });
        Assert.Equal(HttpStatusCode.OK, cs);
        var nonce = challenge.GetProperty("nonce").GetString()!;
        var (status, session, response) = await PostAsync("/api/session", new { deviceId, nonce, signature = device.Sign(nonce, Origin) });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["observe", "respond"], session.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()));
        // A new device may not start agents, so it may not change the order they start in.
        Assert.False(session.GetProperty("mayMovePlan").GetBoolean());
        Assert.True(session.GetProperty("mayAnswerPrompt").GetBoolean());
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-bt_session=", setCookie);
        foreach (var attribute in new[] { "Path=/", "HttpOnly", "Secure", "SameSite=Strict", "Max-Age=43200" })
            Assert.Contains(attribute, setCookie);
        return setCookie.Split(';')[0];
    }

    private async Task<ClientWebSocket> ConnectAsync(string? cookie, string? origin = null)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", origin ?? Origin);
        if (cookie is not null) ws.Options.SetRequestHeader("Cookie", cookie);
        using var cts = TestTimeouts.HangToken();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_host!.Port}/ws"), cts.Token);
        return ws;
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket ws)
    {
        using var cts = TestTimeouts.HangToken();
        var buffer = new byte[64 * 1024];
        var result = await ws.ReceiveAsync(buffer, cts.Token);
        return result.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    [Fact]
    public async Task APairedDevice_SignsIn_OpensTheSocket_AndIsRefusedWhatItsScopesDoNotAllow()
    {
        using var device = new TestDevice();
        var id = await PairAsync(device);
        var cookie = await SignInAsync(device, id);

        var (gs, session, _) = await GetSessionAsync(cookie);
        Assert.Equal(HttpStatusCode.OK, gs);
        Assert.Equal(id, session.GetProperty("deviceId").GetString());

        using var ws = await ConnectAsync(cookie);
        Assert.Equal(WebSocketState.Open, ws.State);
        await ws.SendAsync(Encoding.UTF8.GetBytes("""{"type":"secret:list","payload":{"correlationId":"c-1"}}"""),
            WebSocketMessageType.Text, true, CancellationToken.None);
        var reply = await ReceiveTextAsync(ws);
        Assert.NotNull(reply);
        using var doc = JsonDocument.Parse(reply!);
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("forbidden", doc.RootElement.GetProperty("payload").GetProperty("code").GetString());
        Assert.Equal("c-1", doc.RootElement.GetProperty("payload").GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task ADeviceThatMayOnlyLook_IsToldSo_AndItsAnswerToAnAgentIsRefused()
    {
        using var device = new TestDevice();
        var id = await PairAsync(device);
        var cookie = await SignInAsync(device, id);
        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe]));
        Assert.True(_host!.Auth.Rescope(id));

        var (_, session, _) = await GetSessionAsync(cookie);
        Assert.False(session.GetProperty("mayAnswerPrompt").GetBoolean());

        using var ws = await ConnectAsync(cookie);
        await ws.SendAsync(Encoding.UTF8.GetBytes("""{"type":"project:answerPrompt","payload":{"correlationId":"a-1","hostKey":"local","processId":"p","promptId":"q","choice":0,"label":"Yes"}}"""),
            WebSocketMessageType.Text, true, CancellationToken.None);
        using var doc = JsonDocument.Parse((await ReceiveTextAsync(ws))!);
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("forbidden", doc.RootElement.GetProperty("payload").GetProperty("code").GetString());
        Assert.Equal("a-1", doc.RootElement.GetProperty("payload").GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task RevokingADevice_ClosesItsLiveSocket_With4403_AndItCannotSignInAgain()
    {
        using var device = new TestDevice();
        var id = await PairAsync(device);
        var cookie = await SignInAsync(device, id);
        using var ws = await ConnectAsync(cookie);
        // The 101 reaches the client a moment before the hub has registered the socket.
        using (var cts = TestTimeouts.HangToken())
            while (_host!.Auth.Hub.SocketCount == 0) await Task.Delay(10, cts.Token);

        var (revoked, cut) = _host!.Auth.Revoke(id);
        Assert.True(revoked);
        Assert.Equal(1, cut);

        Assert.Null(await ReceiveTextAsync(ws));
        Assert.Equal((WebSocketCloseStatus)4403, ws.CloseStatus);
        var (gs, _, _) = await GetSessionAsync(cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, gs);
        var (cs, challenge, _) = await PostAsync("/api/session/challenge", new { deviceId = id });
        Assert.Equal(HttpStatusCode.Unauthorized, cs);
        Assert.Equal("unknown-device", challenge.GetProperty("error").GetString());
        await Assert.ThrowsAnyAsync<WebSocketException>(() => ConnectAsync(cookie));
    }

    /// <summary>
    /// The page "Next days" on a device: its messages go through the web host's socket and gate to the window's own handler and a
    /// daemon's real backlog.
    /// </summary>
    private sealed class LineOfWork(MessageDispatcher dispatcher, BacklogRpcHandler backlog, ClientWebSocket ws) : IDisposable
    {
        private int _sent;

        public string[] Order() => BacklogOrder.WithinProject(backlog.Service.List()).Select(i => i.Id).ToArray();

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, Dictionary<string, object?> payload)
        {
            var id = $"m-{++_sent}";
            payload = new(payload) { ["correlationId"] = id };
            using var cts = TestTimeouts.HangToken();
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type, payload }), WebSocketMessageType.Text, true, cts.Token);
            while (true)
            {
                using var doc = JsonDocument.Parse((await ReceiveTextAsync(ws))!);
                var reply = doc.RootElement.GetProperty("payload");
                var kind = doc.RootElement.GetProperty("type").GetString()!;
                if (kind != "rpc:progress" && reply.TryGetProperty("correlationId", out var c) && c.GetString() == id) return (kind, reply.Clone());
            }
        }

        /// <summary>Looks at putting an item before another one; the message that then makes that move.</summary>
        public async Task<Dictionary<string, object?>> LookAsync(string id, string beforeId)
        {
            var (type, seen) = await SendAsync("plan:backlog", new() { ["hostKey"] = "local", ["move"] = new { id, beforeId } });
            Assert.Equal("plan:backlog:result", type);
            var plan = Assert.Single(seen.GetProperty("hosts").EnumerateArray()).GetProperty("result");
            return new() { ["hostKey"] = "local", ["id"] = id, ["beforeId"] = beforeId, ["order"] = plan.GetProperty("order").GetString() };
        }

        public async Task RefusedAsync(Dictionary<string, object?> move)
        {
            var before = Order();
            var (type, refused) = await SendAsync("plan:move", move);
            Assert.Equal(("error", "forbidden"), (type, refused.GetProperty("code").GetString()));
            Assert.Equal(before, Order());
        }

        public void Dispose() { ws.Dispose(); dispatcher.Dispose(); }
    }

    private async Task<(LineOfWork Line, string DeviceId, string Cookie)> LineAsync(TestDevice device)
    {
        var backlog = ProjectPlanMoveTests.NewBacklog(_dir);
        foreach (var prompt in new[] { "a", "b", "c" })
            Assert.Null((await ProjectPlanMoveTests.DaemonBridge.CallAsync(backlog, "backlog.add",
                JsonSerializer.Serialize(new { project = "orchard-api", prompt }), CancellationToken.None).WaitAsync(TestTimeouts.Hang)).Error);
        var bridge = new ProjectPlanMoveTests.DaemonBridge(backlog);
        var dispatcher = new MessageDispatcher(_host!.Auth.Hub, WebHost.Gate);
        new ProjectPlanMessageHandler(dispatcher.Sender, _ => Task.FromResult<ISessionBridge>(bridge),
            new SessionManagerBridgeResolver(new ProjectPlanMoveTests.StubManager(bridge), new ProjectPlanMoveTests.NoRemotes(), new SessionTransportRegistry()))
            .Register(dispatcher.RegisterHandler);
        var goals = _goals.Connect();
        new ProjectGoalMessageHandler(dispatcher.Sender, _ => Task.FromResult<ISessionBridge>(goals),
            new SessionManagerBridgeResolver(new ProjectPlanMoveTests.StubManager(goals), new ProjectPlanMoveTests.NoRemotes(), new SessionTransportRegistry()))
            .Register(dispatcher.RegisterHandler);
        var id = await PairAsync(device);
        var cookie = await SignInAsync(device, id);
        var ws = await ConnectAsync(cookie);
        // Its scopes can be changed in place only once the hub has registered the socket.
        using var cts = TestTimeouts.HangToken();
        while (_host.Auth.Hub.SocketCount == 0) await Task.Delay(10, cts.Token);
        return (new LineOfWork(dispatcher, backlog, ws), id, cookie);
    }

    private async Task<bool> MayMoveAsync(string cookie) => (await GetSessionAsync(cookie)).Item2.GetProperty("mayMovePlan").GetBoolean();

    [Fact]
    public async Task ADeviceThatMayStartAgents_MovesWaitingWork_AndUndoesIt()
    {
        using var device = new TestDevice();
        var (line, id, cookie) = await LineAsync(device);
        using var held = line;
        Assert.True(_host!.Auth.SetScope(id, DeviceGate.Agents, true));
        Assert.True(await MayMoveAsync(cookie));
        var was = line.Order();

        var (type, made) = await line.SendAsync("plan:move", await line.LookAsync(was[2], was[0]));
        Assert.Equal("plan:move:result", type);
        Assert.Equal(new[] { was[2], was[0], was[1] }, line.Order());

        var undo = made.GetProperty("undo").Deserialize<Dictionary<string, object?>>()!;
        undo["hostKey"] = "local";
        (type, var _) = await line.SendAsync("plan:move", undo);
        Assert.Equal("plan:move:result", type);
        Assert.Equal(was, line.Order());
    }

    [Fact]
    public async Task ADeviceThatMayNotStartAgents_SeesTheOrder_AndCannotChangeIt()
    {
        using var device = new TestDevice();
        var (line, id, cookie) = await LineAsync(device);
        using var held = line;
        var was = line.Order();
        Assert.False(await MayMoveAsync(cookie));
        await line.RefusedAsync(await line.LookAsync(was[2], was[0]));

        // Taken away between the look and the move: the next message is refused already.
        Assert.True(_host!.Auth.SetScope(id, DeviceGate.Agents, true));
        var move = await line.LookAsync(was[2], was[0]);
        Assert.True(_host.Auth.SetScope(id, DeviceGate.Agents, false));
        await line.RefusedAsync(move);
        Assert.False(await MayMoveAsync(cookie));
    }

    /// <summary>Paired and with every permission it can be given: it reads the user's goals and changes none.</summary>
    [Fact]
    public async Task ADevice_ReadsTheGoals_AndChangesNone()
    {
        using var device = new TestDevice();
        var goal = _goals.Goals.Create("Autumn harvest", "2027-01-15").Goals[0];
        var (line, id, _) = await LineAsync(device);
        using var held = line;
        foreach (var scope in DeviceGate.Scopes.Keys) _host!.Auth.SetScope(id, scope, true);

        var (type, seen) = await line.SendAsync("goal:list", []);
        Assert.Equal("goal:list:result", type);
        Assert.Contains("Autumn harvest", seen.GetRawText(), StringComparison.Ordinal);

        var before = _goals.All();
        foreach (var (change, args) in new (string, Dictionary<string, object?>)[]
                 {
                     ("goal:create", new() { ["title"] = "Mine", ["dueOn"] = null }),
                     ("goal:edit", new() { ["id"] = goal.Id, ["revision"] = 1, ["dueOn"] = null }),
                     ("goal:delete", new() { ["id"] = goal.Id, ["revision"] = 1 }),
                     ("goal:restore", new() { ["id"] = goal.Id, ["revision"] = 1 }),
                     ("goal:link", new() { ["id"] = goal.Id, ["project"] = "web", ["piece"] = "pr:1", ["seen"] = null }),
                     ("goal:unlink", new() { ["project"] = "web", ["piece"] = "pr:1", ["seen"] = null }),
                     ("goal:take", new() { ["suggestion"] = "s1", ["seen"] = null }),
                     ("goal:refuse", new() { ["suggestion"] = "s1" }),
                     ("piece:correct", new() { ["project"] = "web", ["piece"] = "pr:1", ["part"] = "task:t1", ["belongs"] = true, ["seen"] = null }),
                 })
        {
            var (reply, refused) = await line.SendAsync(change, new(args) { ["hostKey"] = "local" });
            Assert.Equal(("error", "forbidden"), (reply, refused.GetProperty("code").GetString()));
        }
        Assert.Equal(before, _goals.All());
    }

    [Fact]
    public async Task ADeviceThatMayStartAgents_SendsNoOtherField_AndNoReorderOfItsOwn()
    {
        using var device = new TestDevice();
        var (line, id, _) = await LineAsync(device);
        using var held = line;
        Assert.True(_host!.Auth.SetScope(id, DeviceGate.Agents, true));
        var was = line.Order();
        var move = await line.LookAsync(was[2], was[0]);

        await line.RefusedAsync(new(move) { ["cwd"] = "/work" });
        var (type, refused) = await line.SendAsync("backlog:reorder", move);
        Assert.Equal(("error", "forbidden"), (type, refused.GetProperty("code").GetString()));
        Assert.Equal(was, line.Order());
    }

    /// <summary>
    /// A phone that never answers the close is still told why, and its connection is ended in order (FIN), not cut (RST):
    /// Windows throws away what the phone has received and not read yet when a connection is cut, the 4403 with it.
    /// </summary>
    [Fact]
    public async Task ARevokedDevice_ThatNeverAnswersTheClose_IsSent4403_AndItsConnectionEndsInOrder()
    {
        using var device = new TestDevice();
        var id = await PairAsync(device);
        var cookie = await SignInAsync(device, id);
        using var cts = TestTimeouts.HangToken();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _host!.Port, cts.Token);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /ws HTTP/1.1\r\nHost: 127.0.0.1:{_host.Port}\r\nOrigin: {Origin}\r\nCookie: {cookie}\r\n"
            + "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: AAAAAAAAAAAAAAAAAAAAAA==\r\n\r\n"), cts.Token);
        while (_host.Auth.Hub.SocketCount == 0) await Task.Delay(10, cts.Token);

        Assert.Equal((true, 1), _host.Auth.Revoke(id));

        // Everything until the host ends the connection. A cut one throws here instead of ending.
        using var all = new MemoryStream();
        await stream.CopyToAsync(all, cts.Token);
        var received = all.ToArray();
        var body = received.AsSpan(received.AsSpan().IndexOf("\r\n\r\n"u8) + 4).ToArray();
        byte[] close = [0x88, 9, 4403 >> 8, 4403 & 0xff, .. "revoked"u8];
        Assert.Equal(close, body[^close.Length..]);
    }

    [Fact]
    public async Task ADeviceGetsThreeSockets_TheFourthIsRefused()
    {
        using var device = new TestDevice();
        var cookie = await SignInAsync(device, await PairAsync(device));
        var open = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < DeviceSocketHub.MaxSocketsPerDevice; i++) open.Add(await ConnectAsync(cookie));
            await Assert.ThrowsAnyAsync<WebSocketException>(() => ConnectAsync(cookie));
        }
        finally
        {
            foreach (var ws in open) ws.Dispose();
        }
    }

    [Fact]
    public async Task TheApi_RefusesAForeignOrigin_AQueryString_AndAnotherContentType()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync("/api/pair", new { }, origin: "https://evil.example")).Status);

        var query = new HttpRequestMessage(HttpMethod.Post, "/api/session/challenge?deviceId=x") { Content = JsonContent.Create(new { }) };
        query.Headers.TryAddWithoutValidation("Origin", Origin);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(query)).StatusCode);

        var form = new HttpRequestMessage(HttpMethod.Post, "/api/pair") { Content = new StringContent("code=x", Encoding.UTF8, "application/x-www-form-urlencoded") };
        form.Headers.TryAddWithoutValidation("Origin", Origin);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await _http.SendAsync(form)).StatusCode);
    }

    [Fact]
    public async Task ASignatureMadeForAnotherOrigin_DoesNotSignIn()
    {
        using var device = new TestDevice();
        var id = await PairAsync(device);
        var (_, challenge, _) = await PostAsync("/api/session/challenge", new { deviceId = id });
        var nonce = challenge.GetProperty("nonce").GetString()!;
        var (status, body, response) = await PostAsync("/api/session", new { deviceId = id, nonce, signature = device.Sign(nonce, "https://mybox.tail1234.ts.net:8443") });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("bad-signature", body.GetProperty("error").GetString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    private async Task<(HttpStatusCode, JsonElement, HttpResponseMessage)> GetSessionAsync(string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/session");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone(), response);
    }
}
