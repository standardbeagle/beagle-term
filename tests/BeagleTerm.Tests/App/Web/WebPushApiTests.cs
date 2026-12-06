using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using BeagleTerm.Web.Push;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// <c>/api/push*</c> against a real web host on loopback: only a signed-in device manages its own subscription, the
/// exact Origin is required, and Settings' test push (web.sock <c>push.test</c>) reaches the fake push service.
/// </summary>
public sealed class WebPushApiTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-webpush-" + Guid.NewGuid().ToString("N"));
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakePushService _service = new();
    private readonly HttpClient _pushHttp;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private WebPushService? _push;
    private WebHost? _host;

    public WebPushApiTests() => _pushHttp = new HttpClient(_service);

    private string Origin => $"http://127.0.0.1:{_host!.Port}";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _push = new WebPushService(_store, VapidKey.Create(), TimeProvider.System, _pushHttp, PushNotifierTests.TestPolicy);
        var auth = new WebAuth(_store, new FakeApprover { Fixed = "allowed" }) { Push = _push };
        _host = new WebHost(new WebHostOptions(0, [], _dir), auth, _push);
        using var cts = TestTimeouts.HangToken();
        await _host.StartAsync(cts.Token);
        _http.BaseAddress = new Uri(Origin);
        _http.Timeout = TestTimeouts.Hang;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        _push?.Dispose();
        _pushHttp.Dispose();
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null,
        string? cookie = null, string? origin = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("Origin", origin ?? Origin);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private async Task<(string DeviceId, string Cookie)> PairAndSignInAsync(TestDevice device)
    {
        var code = _host!.Auth.Pairing.CreateCode()!.Value.Code;
        var (_, pair) = await SendAsync(HttpMethod.Post, "/api/pair", new { code, publicKeyJwk = device.Jwk, label = "Phone" });
        await _host.Auth.Pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        var (_, state) = await SendAsync(HttpMethod.Post, "/api/pair/status", new { pairingId = pair.GetProperty("pairingId").GetString() });
        var id = state.GetProperty("deviceId").GetString()!;
        var (_, challenge) = await SendAsync(HttpMethod.Post, "/api/session/challenge", new { deviceId = id });
        var nonce = challenge.GetProperty("nonce").GetString()!;
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/session")
        {
            Content = JsonContent.Create(new { deviceId = id, nonce, signature = device.Sign(nonce, Origin) }),
        };
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (id, response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }

    [Fact]
    public async Task ASignedInDevice_SubscribesItself_SetsTheNameOptIn_AndUnsubscribes()
    {
        using var device = new TestDevice();
        using var phone = new TestPushReceiver();
        var (id, cookie) = await PairAndSignInAsync(device);

        var (s0, before) = await SendAsync(HttpMethod.Get, "/api/push", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, s0);
        Assert.Equal(_push!.Sender.Vapid.PublicKeyB64, before.GetProperty("publicKey").GetString());
        Assert.False(before.GetProperty("subscribed").GetBoolean());

        var subscription = new { endpoint = "https://fcm.push.test/send/abc", keys = new { p256dh = phone.P256dh, auth = phone.AuthB64 } };
        var (s1, after) = await SendAsync(HttpMethod.Post, "/api/push/subscribe", subscription, cookie);
        Assert.Equal(HttpStatusCode.OK, s1);
        Assert.True(after.GetProperty("subscribed").GetBoolean());
        Assert.False(after.GetProperty("includeName").GetBoolean());
        Assert.Equal("subscribed", after.GetProperty("state").GetString());

        var (s2, named) = await SendAsync(HttpMethod.Post, "/api/push/settings", new { includeName = true }, cookie);
        Assert.Equal(HttpStatusCode.OK, s2);
        Assert.True(named.GetProperty("includeName").GetBoolean());

        // Settings' test push, as the desktop window asks for it over web.sock.
        var reply = JsonSerializer.SerializeToElement(await _host!.Auth.HandleControlAsync(
            JsonSerializer.SerializeToElement(new { method = "push.test", id })));
        Assert.True(reply.GetProperty("sent").GetBoolean());
        var test = phone.DecryptJson(Assert.Single(_service.Requests).Body);
        Assert.Equal("test", test.GetProperty("kind").GetString());

        var (s3, gone) = await SendAsync(HttpMethod.Post, "/api/push/unsubscribe", new { }, cookie);
        Assert.Equal(HttpStatusCode.OK, s3);
        Assert.False(gone.GetProperty("subscribed").GetBoolean());
        Assert.Null(_store.GetWebPushSubscription(id));
        var notSubscribed = JsonSerializer.SerializeToElement(await _host.Auth.HandleControlAsync(
            JsonSerializer.SerializeToElement(new { method = "push.test", id })));
        Assert.Equal("not-subscribed", notSubscribed.GetProperty("error").GetString());
    }

    [Fact]
    public async Task WithoutASession_OrFromAnotherOrigin_NothingIsDone()
    {
        using var device = new TestDevice();
        using var phone = new TestPushReceiver();
        var (id, cookie) = await PairAndSignInAsync(device);
        var subscription = new { endpoint = "https://fcm.push.test/send/abc", keys = new { p256dh = phone.P256dh, auth = phone.AuthB64 } };

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/push")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/push/subscribe", subscription)).Status);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Post, "/api/push/subscribe", subscription, cookie, origin: "https://evil.example")).Status);
        var (bad, error) = await SendAsync(HttpMethod.Post, "/api/push/subscribe",
            new { endpoint = "https://169.254.169.254/latest", keys = new { p256dh = phone.P256dh, auth = phone.AuthB64 } }, cookie);
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Equal("bad-endpoint", error.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "/api/push/settings", new { includeName = true }, cookie)).Status);
        Assert.Null(_store.GetWebPushSubscription(id));

        // A revoked device's cookie stops working at once, and its subscription is gone with it.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/push/subscribe", subscription, cookie)).Status);
        _host!.Auth.Revoke(id);
        Assert.Null(_store.GetWebPushSubscription(id));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/push", cookie: cookie)).Status);
    }

    [Fact]
    public async Task TheWorkerAndTheManifest_AreServedFromSlashM_WithTypesABrowserAccepts()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "m"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "m", "sw.js"), "self.addEventListener('push',()=>{});");
        await File.WriteAllTextAsync(Path.Combine(_dir, "m", "manifest.webmanifest"), """{"name":"BeagleTerm"}""");

        var sw = await _http.GetAsync("/m/sw.js");
        Assert.Equal(HttpStatusCode.OK, sw.StatusCode);
        Assert.Equal("application/javascript", sw.Content.Headers.ContentType?.MediaType);   // a worker must be JavaScript
        var manifest = await _http.GetAsync("/m/manifest.webmanifest");
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        Assert.Equal("application/manifest+json", manifest.Content.Headers.ContentType?.MediaType);
        Assert.Equal("default-src 'self'", manifest.Headers.GetValues("Content-Security-Policy").Single());
    }
}
