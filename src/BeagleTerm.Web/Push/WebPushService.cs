using BeagleTerm.App;
using BeagleTerm.Secrets;
using BeagleTerm.Store;
using BeagleTerm.Utilities;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web.Push;

/// <summary>
/// Web Push in the web host (W6), in one place: the VAPID key, the sender, the notifier, and the device-facing
/// subscription operations behind <c>/api/push*</c>. A device manages only its own subscription; every operation
/// names the device its session cookie proves.
/// </summary>
internal sealed class WebPushService : IDisposable
{
    private readonly SessionStore _store;
    private readonly TimeProvider _time;
    private readonly HttpClient? _ownedHttp;

    public WebPushService(SessionStore store, VapidKey vapid, TimeProvider time, HttpClient? http = null, PushEndpointPolicy? policy = null)
    {
        _store = store;
        _time = time;
        if (http is null)
        {
            // Push services only: no cookies, no redirects followed (a redirect would take the payload elsewhere).
            _ownedHttp = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            }) { Timeout = TimeSpan.FromSeconds(30) };
            http = _ownedHttp;
        }
        Sender = new PushSender(http, store, vapid, time, policy);
        Notifier = new PushNotifier(store, Sender, time);
    }

    /// <summary>The instance's push keys: the web-push directory, wrapped by the platform's key protector.</summary>
    public static WebPushService ForThisInstance(SessionStore store, TimeProvider time)
    {
        var dir = BeagleTermPaths.WebPushDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current);
        var vapid = VapidKeyStore.LoadOrCreate(dir, SecretKeyProtectors.ForPlatform(m => DiagnosticLog.Log(m)));
        return new WebPushService(store, vapid, time);
    }

    public PushSender Sender { get; }
    public PushNotifier Notifier { get; }

    /// <summary>What <c>GET /api/push</c> answers for a device.</summary>
    public object Describe(string deviceId)
    {
        var s = _store.GetWebPushSubscription(deviceId);
        var current = s is not null && s.VapidKeyId == Sender.Vapid.KeyId;
        return new
        {
            publicKey = Sender.Vapid.PublicKeyB64,
            subscribed = current,
            includeName = s?.IncludeName ?? false,
            state = !current ? "none" : s!.State,
        };
    }

    /// <summary>Records a device's subscription. Null when taken, else the error word.</summary>
    public string? Subscribe(string deviceId, string? endpoint, string? p256dh, string? auth, bool includeName)
    {
        if (!Sender.Policy.Allows(endpoint)) return "bad-endpoint";
        if (!WebPushCrypto.IsPublicKey(Base64Url.Decode(p256dh))) return "bad-key";
        if (Base64Url.Decode(auth) is not { Length: WebPushCrypto.AuthSecretLength }) return "bad-key";
        var ok = _store.PutWebPushSubscription(new WebPushSubscription(deviceId, endpoint!, p256dh!, auth!, Sender.Vapid.KeyId,
            includeName, _time.GetUtcNow().UtcDateTime, null, 0, null, null));
        if (!ok) return "unknown-device";
        DiagnosticLog.Log($"[WebPush] {deviceId} subscribed");
        return null;
    }

    public void Unsubscribe(string deviceId)
    {
        if (_store.DeleteWebPushSubscription(deviceId)) DiagnosticLog.Log($"[WebPush] {deviceId} unsubscribed");
    }

    public bool SetIncludeName(string deviceId, bool includeName) => _store.SetWebPushIncludeName(deviceId, includeName);

    public void Dispose()
    {
        Notifier.Dispose();
        Sender.Vapid.Dispose();
        _ownedHttp?.Dispose();
    }
}
