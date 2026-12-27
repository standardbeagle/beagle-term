using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>webdevice.*</c>: the web host (a remote window) asks whether a new device may pair, and only a LOCAL window
/// can answer — a paired phone is a remote window too, and must never approve devices. Silence is no-answer.
/// </summary>
public sealed class WebDeviceRpcHandlerTests : IAsyncDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly Peer _webHost = new();
    private readonly Peer _window = new();
    private readonly Peer _phone = new();
    private readonly Peer _process = new();
    private long _id;

    private sealed class Peer : IAsyncDisposable
    {
        public readonly MemoryStream Output = new();
        public readonly ServerClient Client;
        public Peer() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(Output, new UTF8Encoding(false)) { AutoFlush = true });

        public List<JsonElement> Lines()
        {
            var lines = new List<JsonElement>();
            foreach (var l in Encoding.UTF8.GetString(Output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try { lines.Add(JsonDocument.Parse(l).RootElement.Clone()); }
                catch (JsonException) { }
            }
            return lines;
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _webHost.DisposeAsync();
        await _window.DisposeAsync();
        await _phone.DisposeAsync();
        await _process.DisposeAsync();
    }

    private (WebDeviceRpcHandler Handler, FakeTimeProvider Time) Rig()
    {
        _window.Client.TryDeclareWindow();
        _phone.Client.TryDeclareWindow(WindowOrigin.Remote);
        var clients = new ConcurrentDictionary<string, ServerClient>(new Dictionary<string, ServerClient>
        {
            [_webHost.Client.Id] = _webHost.Client,
            [_window.Client.Id] = _window.Client,
            [_phone.Client.Id] = _phone.Client,
            [_process.Client.Id] = _process.Client,
        });
        var time = new FakeTimeProvider();
        return (new WebDeviceRpcHandler(clients, time), time);
    }

    private Task Send(WebDeviceRpcHandler handler, Peer peer, string method, object args) =>
        handler.HandleAsync(method, peer.Client, new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None);

    private static JsonElement Last(Peer peer) => peer.Lines().Last(l => l.TryGetProperty("id", out _));

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    private static async Task<string> QuestionIdAsync(Peer window)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            foreach (var l in window.Lines())
                if (l.TryGetProperty("method", out var m) && m.GetString() == WebDeviceRpcHandler.Changed
                    && l.GetProperty("params").GetProperty("requests") is { } r && r.GetArrayLength() > 0)
                    return r[0].GetProperty("id").GetString()!;
            await Task.Delay(10);
        }
        throw new TimeoutException("no webdevice.changed");
    }

    private static object AskArgs => new { window = true, remote = true, label = "Andy's <b>iPhone</b>\u0007", fingerprint = "ABCD-EF12" };

    [Fact]
    public async Task TheLocalWindow_SeesTheCard_AndItsAllow_IsTheAskersAnswer()
    {
        var (handler, _) = Rig();
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id = await QuestionIdAsync(_window);

        // Only the local window is told; the phone (a remote window) never sees the card.
        Assert.DoesNotContain(_phone.Lines(), l => l.TryGetProperty("method", out _));
        await Send(handler, _window, WebDeviceRpcHandler.Pending, new { window = true });
        var listed = Last(_window).GetProperty("result").GetProperty("requests")[0];
        Assert.Equal("Andy's biPhone/b", listed.GetProperty("label").GetString());
        Assert.Equal("ABCD-EF12", listed.GetProperty("fingerprint").GetString());

        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id, allow = true });
        await ask.WaitAsync(Bound);
        Assert.Equal("allowed", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());
        Assert.Equal(0, handler.PendingCount);
    }

    [Fact]
    public async Task FullTerminal_IsTheAnswerersToGive_AndOnlyWithAnAllow()
    {
        var (handler, _) = Rig();
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id = await QuestionIdAsync(_window);
        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id, allow = true, fullTerminal = true });
        await ask.WaitAsync(Bound);
        var result = Last(_webHost).GetProperty("result");
        Assert.Equal("allowed", result.GetProperty("outcome").GetString());
        Assert.True(result.GetProperty("fullTerminal").GetBoolean());
    }

    [Fact]
    public async Task FullTerminal_WithADeny_GivesNothing()
    {
        var (handler, _) = Rig();
        var ask2 = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id2 = await QuestionIdAsync(_window);
        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id = id2, allow = false, fullTerminal = true });
        await ask2.WaitAsync(Bound);
        var denied = Last(_webHost).GetProperty("result");
        Assert.Equal("denied", denied.GetProperty("outcome").GetString());
        Assert.False(denied.GetProperty("fullTerminal").GetBoolean());
    }

    [Fact]
    public async Task ARemoteWindow_OrAProcess_CannotAnswer_OrList()
    {
        var (handler, _) = Rig();
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        var id = await QuestionIdAsync(_window);

        await Send(handler, _phone, WebDeviceRpcHandler.Answer, new { window = true, remote = true, id, allow = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        // A remote connection that claims to be local afterwards stays remote.
        await Send(handler, _phone, WebDeviceRpcHandler.Answer, new { window = true, id, allow = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        await Send(handler, _phone, WebDeviceRpcHandler.Pending, new { window = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        await Send(handler, _process, WebDeviceRpcHandler.Answer, new { id, allow = true });
        Assert.Equal("local-window-only", Reason(Last(_process)));
        Assert.False(ask.IsCompleted);

        await Send(handler, _window, WebDeviceRpcHandler.Answer, new { window = true, id, allow = false });
        await ask.WaitAsync(Bound);
        Assert.Equal("denied", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Silence_IsNoAnswer_AndTheCardIsTakenDown()
    {
        var (handler, time) = Rig();
        handler.Timeout = TimeSpan.FromSeconds(30);
        var ask = Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs);
        await QuestionIdAsync(_window);
        // The wait's timer is created just after the card is announced: advance until it has fired.
        var deadline = DateTime.UtcNow + Bound;
        while (!ask.IsCompleted && DateTime.UtcNow < deadline)
        {
            time.Advance(TimeSpan.FromSeconds(31));
            await Task.Delay(10);
        }
        await ask.WaitAsync(Bound);
        Assert.Equal("no-answer", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());
        Assert.Equal(0, handler.PendingCount);
        var last = _window.Lines().Last(l => l.TryGetProperty("method", out _));
        Assert.Equal(0, last.GetProperty("params").GetProperty("requests").GetArrayLength());
    }

    [Fact]
    public async Task ANonWindow_CannotAsk_AndABadRequest_IsRefused()
    {
        var (handler, _) = Rig();
        await Send(handler, _process, WebDeviceRpcHandler.Ask, new { label = "x", fingerprint = "ABCD-EF12" });
        Assert.Equal("not-a-window", Reason(Last(_process)));
        await Send(handler, _webHost, WebDeviceRpcHandler.Ask, new { window = true, remote = true, label = "x", fingerprint = "abcd-ef12" });
        Assert.Equal("bad-request", Reason(Last(_webHost)));
        await Send(handler, _webHost, WebDeviceRpcHandler.Ask, new { window = true, remote = true, label = " \u0001 ", fingerprint = "ABCD-EF12" });
        Assert.Equal("bad-request", Reason(Last(_webHost)));
    }

    [Fact]
    public async Task OpenQuestions_AreBounded_AndAGoneAsker_Declines()
    {
        var (handler, _) = Rig();
        var asks = Enumerable.Range(0, WebDeviceRpcHandler.MaxPending).Select(_ => Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs)).ToList();
        var deadline = DateTime.UtcNow + Bound;
        while (handler.PendingCount < WebDeviceRpcHandler.MaxPending && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Send(handler, _webHost, WebDeviceRpcHandler.Ask, AskArgs).WaitAsync(Bound);
        Assert.Equal("busy", Last(_webHost).GetProperty("result").GetProperty("outcome").GetString());

        handler.CleanupClient(_webHost.Client.Id);
        await Task.WhenAll(asks).WaitAsync(Bound);
        Assert.Equal(0, handler.PendingCount);
    }

    // ---- web hosts on this host (DESIGN.md, "Pairing from another computer") --------------------------

    private const string Origin = "https://box.tailnet.ts.net:8443";

    private async Task<string> RegisterAsync(WebDeviceRpcHandler handler)
    {
        await Send(handler, _webHost, WebDeviceRpcHandler.HostRegister, new { window = true, remote = true, origin = Origin + "/" });
        return Last(_webHost).GetProperty("result").GetProperty("id").GetString()!;
    }

    /// <summary>The web host's side: waits for the request the daemon hands it, and answers with <paramref name="result"/>.</summary>
    private async Task<JsonElement> AnswerNextRequestAsync(WebDeviceRpcHandler handler, Peer host, object result, int skip = 0)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            var requests = host.Lines().Where(l => l.TryGetProperty("method", out var m) && m.GetString() == WebDeviceRpcHandler.HostRequest).ToList();
            if (requests.Count > skip)
            {
                var p = requests[skip].GetProperty("params");
                await Send(handler, host, WebDeviceRpcHandler.HostReply, new { requestId = p.GetProperty("requestId").GetString(), result });
                return p;
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("no webhost.request");
    }

    [Fact]
    public async Task AWebHost_Registers_AndTheLocalWindow_GetsACodeFromIt_ThroughTheDaemon()
    {
        var (handler, _) = Rig();
        var id = await RegisterAsync(handler);

        await Send(handler, _window, WebDeviceRpcHandler.HostList, new { window = true });
        var listed = Last(_window).GetProperty("result").GetProperty("webHosts")[0];
        Assert.Equal(id, listed.GetProperty("id").GetString());
        Assert.Equal(Origin, listed.GetProperty("origin").GetString());

        var call = Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "code.create" });
        var asked = await AnswerNextRequestAsync(handler, _webHost, new { code = "abcdefghjkmnpqrstvwxyz0123", expiresAt = "2026-12-10T12:05:00Z" });
        await call.WaitAsync(Bound);
        Assert.Equal("code.create", asked.GetProperty("op").GetString());
        var reply = Last(_window).GetProperty("result");
        Assert.Equal(Origin, reply.GetProperty("origin").GetString());
        Assert.Equal("abcdefghjkmnpqrstvwxyz0123", reply.GetProperty("result").GetProperty("code").GetString());
    }

    [Fact]
    public async Task OnlyARemoteWindow_Registers_AndOnlyTheLocalWindow_ListsOrCalls()
    {
        var (handler, _) = Rig();
        // The local window, a terminal that claims to be a window, and a plain client are not web hosts.
        await Send(handler, _window, WebDeviceRpcHandler.HostRegister, new { window = true, origin = Origin });
        Assert.Equal("not-a-web-host", Reason(Last(_window)));
        _process.Client.MarkProcessCaller();
        await Send(handler, _process, WebDeviceRpcHandler.HostRegister, new { window = true, remote = true, origin = Origin });
        Assert.Equal("not-a-web-host", Reason(Last(_process)));
        Assert.Equal(0, handler.WebHostCount);

        var id = await RegisterAsync(handler);
        // A phone (a remote window) and a terminal can neither list web hosts nor ask one for a code.
        await Send(handler, _phone, WebDeviceRpcHandler.HostList, new { window = true, remote = true });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        await Send(handler, _phone, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "code.create" });
        Assert.Equal("local-window-only", Reason(Last(_phone)));
        await Send(handler, _process, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "code.create" });
        Assert.Equal("local-window-only", Reason(Last(_process)));
        Assert.DoesNotContain(_webHost.Lines(), l => l.TryGetProperty("method", out var m) && m.GetString() == WebDeviceRpcHandler.HostRequest);
    }

    [Fact]
    public async Task OnlyTheListedOps_AreRelayed_AndARevokeNamesADevice()
    {
        var (handler, _) = Rig();
        var id = await RegisterAsync(handler);
        foreach (var op in new[] { "device.rescope", "push.test", "webdevice.answer", "" })
        {
            await Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op });
            Assert.Equal("bad-request", Reason(Last(_window)));
        }
        await Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "device.revoke", deviceId = "../x" });
        Assert.Equal("bad-request", Reason(Last(_window)));
        await Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id = "wh-nope", op = "devices.list" });
        Assert.Equal("no-web-host", Reason(Last(_window)));

        var call = Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "device.revoke", deviceId = "d_abc" });
        var asked = await AnswerNextRequestAsync(handler, _webHost, new { revoked = true, cut = 1 });
        await call.WaitAsync(Bound);
        Assert.Equal("d_abc", asked.GetProperty("deviceId").GetString());
        Assert.True(Last(_window).GetProperty("result").GetProperty("result").GetProperty("revoked").GetBoolean());
    }

    [Fact]
    public async Task AScopeChange_NamesADevice_OneOfTheThreeCheckboxes_AndOnOrOff()
    {
        var (handler, _) = Rig();
        var id = await RegisterAsync(handler);
        // Observe and respond are every device's; anything else is not a checkbox. A scope with no on/off, or a
        // device that is not a device id, is refused before the web host is asked.
        foreach (var bad in new object[]
        {
            new { window = true, id, op = "device.setScope", deviceId = "d_abc", scope = "observe", enabled = true },
            new { window = true, id, op = "device.setScope", deviceId = "d_abc", scope = "admin", enabled = true },
            new { window = true, id, op = "device.setScope", deviceId = "d_abc", scope = "agents" },
            new { window = true, id, op = "device.setScope", deviceId = "d_abc", scope = "agents", enabled = "yes" },
            new { window = true, id, op = "device.setScope", deviceId = "../x", scope = "agents", enabled = true },
        })
        {
            await Send(handler, _window, WebDeviceRpcHandler.HostCall, bad);
            Assert.Equal("bad-request", Reason(Last(_window)));
        }
        Assert.Empty(_webHost.Lines().Where(l => l.TryGetProperty("method", out var m) && m.GetString() == WebDeviceRpcHandler.HostRequest));

        // Only the user's local window sets one: a phone (a remote window) and the web host itself are refused.
        foreach (var peer in new[] { _phone, _webHost })
        {
            await Send(handler, peer, WebDeviceRpcHandler.HostCall,
                new { window = true, remote = true, id, op = "device.setScope", deviceId = "d_abc", scope = "agents", enabled = true });
            Assert.NotEqual(JsonValueKind.Undefined, Last(peer).GetProperty("error").ValueKind);
        }

        var call = Send(handler, _window, WebDeviceRpcHandler.HostCall,
            new { window = true, id, op = "device.setScope", deviceId = "d_abc", scope = "agents", enabled = true });
        var asked = await AnswerNextRequestAsync(handler, _webHost, new { devices = Array.Empty<object>() });
        await call.WaitAsync(Bound);
        Assert.Equal("device.setScope", asked.GetProperty("op").GetString());
        Assert.Equal("d_abc", asked.GetProperty("deviceId").GetString());
        Assert.Equal("agents", asked.GetProperty("scope").GetString());
        Assert.True(asked.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task OnlyTheWebHostACallWasHandedTo_AnswersIt()
    {
        var (handler, time) = Rig();
        var id = await RegisterAsync(handler);
        var call = Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "code.create" });
        // The phone sees nothing to answer; replaying the id from the web host's stream as the phone is refused.
        var deadline = DateTime.UtcNow + Bound;
        JsonElement? request = null;
        while (request is null && DateTime.UtcNow < deadline)
        {
            request = _webHost.Lines().Where(l => l.TryGetProperty("method", out var m) && m.GetString() == WebDeviceRpcHandler.HostRequest)
                .Select(l => (JsonElement?)l.GetProperty("params")).FirstOrDefault();
            if (request is null) await Task.Delay(10);
        }
        Assert.NotNull(request);
        await Send(handler, _phone, WebDeviceRpcHandler.HostReply, new { requestId = request!.Value.GetProperty("requestId").GetString(), result = new { code = "x" } });
        Assert.False(Last(_phone).GetProperty("result").GetProperty("accepted").GetBoolean());
        Assert.False(call.IsCompleted);

        // Silence is "no answer", never a code.
        var until = DateTime.UtcNow + Bound;
        while (!call.IsCompleted && DateTime.UtcNow < until)
        {
            time.Advance(handler.CallTimeout);
            await Task.Delay(10);
        }
        await call.WaitAsync(Bound);
        Assert.Equal("no-answer", Reason(Last(_window)));
    }

    /// <summary>
    /// A web host's answer over the size limit was refused and the window waited out the call to read "no answer".
    /// It now ends the call at once as too-large, and the host is told why its reply was refused.
    /// </summary>
    [Fact]
    public async Task AnOversizedHostAnswer_EndsTheCallAsTooLarge_AtOnce()
    {
        var (handler, _) = Rig();
        var id = await RegisterAsync(handler);
        var call = Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "devices.list" });
        JsonElement? request = null;
        var deadline = DateTime.UtcNow + Bound;
        while (request is null && DateTime.UtcNow < deadline)
        {
            request = _webHost.Lines().Where(l => l.TryGetProperty("method", out _))
                .Select(l => (JsonElement?)l.GetProperty("params")).FirstOrDefault();
            if (request is null) await Task.Delay(10);
        }
        Assert.NotNull(request);

        await Send(handler, _webHost, WebDeviceRpcHandler.HostReply, new
        {
            requestId = request!.Value.GetProperty("requestId").GetString(),
            result = new { blob = new string('z', WebDeviceRpcHandler.MaxReplyChars + 1) },
        });

        var reply = Last(_webHost).GetProperty("result");
        Assert.False(reply.GetProperty("accepted").GetBoolean());
        Assert.Equal("too-large", reply.GetProperty("reason").GetString());
        await call.WaitAsync(Bound);
        Assert.Equal("too-large", Reason(Last(_window)));
    }

    [Fact]
    public async Task AWebHostThatGoes_IsUnregistered_AndItsOpenCall_EndsUnanswered()
    {
        var (handler, _) = Rig();
        var id = await RegisterAsync(handler);
        var call = Send(handler, _window, WebDeviceRpcHandler.HostCall, new { window = true, id, op = "devices.list" });
        var deadline = DateTime.UtcNow + Bound;
        while (!_webHost.Lines().Any(l => l.TryGetProperty("method", out _)) && DateTime.UtcNow < deadline) await Task.Delay(10);

        handler.CleanupClient(_webHost.Client.Id);
        await call.WaitAsync(Bound);
        Assert.Equal("no-answer", Reason(Last(_window)));
        Assert.Equal(0, handler.WebHostCount);
        await Send(handler, _window, WebDeviceRpcHandler.HostList, new { window = true });
        Assert.Equal(0, Last(_window).GetProperty("result").GetProperty("webHosts").GetArrayLength());
    }

    [Theory]
    [InlineData("https://box.tailnet.ts.net:8443", "https://box.tailnet.ts.net:8443")]
    [InlineData("https://box.tailnet.ts.net/", "https://box.tailnet.ts.net")]
    [InlineData("http://127.0.0.1:5290", "http://127.0.0.1:5290")]
    [InlineData("http://box.tailnet.ts.net:8443", null)]
    [InlineData("https://box.tailnet.ts.net:8443/pair#c=x", null)]
    [InlineData("https://user@box.tailnet.ts.net", null)]
    [InlineData("https://10.0.0.1", null)]
    [InlineData("https://localhost:8443", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("http://127.0.0.1", null)]
    public void AnOrigin_IsExactlyAnOrigin_TheWindowMayDrawAQrCodeFor(string given, string? expected) =>
        Assert.Equal(expected, WebDeviceRpcHandler.NormalizeOrigin(given));
}
