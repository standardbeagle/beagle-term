using BeagleTerm.App;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Store;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web.Push;

/// <summary>
/// Which push services a subscription may name. A subscription's endpoint is a URL a device hands the web host,
/// which then POSTs to it from the user's computer: without a bound, a paired device could aim those requests at
/// anything the computer reaches. So the endpoint must be <c>https</c> on the default port, name a host (never an
/// address), and be a known push service — the ones browsers that can install the phone's page use.
/// </summary>
internal sealed class PushEndpointPolicy(IReadOnlyList<string> hostSuffixes)
{
    public const int MaxEndpointLength = 1024;

    /// <summary>Chrome and Android (FCM), Firefox (autopush), Safari and iOS (APNs web push), Edge (WNS).</summary>
    public static PushEndpointPolicy Default { get; } = new([
        "fcm.googleapis.com",
        "android.googleapis.com",
        "push.services.mozilla.com",
        "push.apple.com",
        "notify.windows.com",
    ]);

    public bool Allows(string? endpoint)
    {
        if (endpoint is not { Length: > 0 and <= MaxEndpointLength }) return false;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) return false;
        if (uri.HostNameType != UriHostNameType.Dns) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        return hostSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));
    }
}

/// <summary>How one send went.</summary>
internal enum PushOutcome
{
    /// <summary>The push service took it (201).</summary>
    Delivered,
    /// <summary>The subscription is gone (404/410): it was deleted.</summary>
    Gone,
    /// <summary>Anything else: counted against the subscription, which Settings shows as failing.</summary>
    Failed,
}

/// <summary>
/// One push to one subscription (RFC 8030 + RFC 8291 + RFC 8292): the payload encrypted to the subscription,
/// <c>TTL</c>, <c>Urgency</c>, <c>Topic</c> (so a later message for the same item replaces an undelivered one), and
/// the VAPID authorization. Records the result on the subscription: 404/410 deletes it (the browser dropped it).
/// Never logs the endpoint, the keys or the payload — only the device id and the status.
/// </summary>
internal sealed class PushSender
{
    /// <summary>A push older than this is useless: the phone would be told of something long answered.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    /// <summary>How long a VAPID token is valid for (RFC 8292 allows at most 24 h).</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    /// <summary>The <c>sub</c> claim: a contact URI for the application server (RFC 8292 §2.1).</summary>
    public const string Subject = "https://github.com/standardbeagle/beagle-term";

    private readonly HttpClient _http;
    private readonly SessionStore _store;
    private readonly VapidKey _vapid;
    private readonly TimeProvider _time;
    private readonly PushEndpointPolicy _policy;
    private readonly SemaphoreSlim _concurrency = new(4, 4);

    public PushSender(HttpClient http, SessionStore store, VapidKey vapid, TimeProvider time, PushEndpointPolicy? policy = null)
    {
        _http = http;
        _store = store;
        _vapid = vapid;
        _time = time;
        _policy = policy ?? PushEndpointPolicy.Default;
    }

    public VapidKey Vapid => _vapid;
    public PushEndpointPolicy Policy => _policy;

    /// <summary>The Topic header for an item: a hash of its key, base64url, 22 characters (the limit is 32).</summary>
    public static string TopicFor(string itemKey) =>
        Base64Url.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(itemKey)).AsSpan(0, 16));

    /// <summary>Sends <paramref name="payloadJson"/> to <paramref name="s"/>. Never throws for a network failure.</summary>
    public async Task<(PushOutcome Outcome, int? Status)> SendAsync(WebPushSubscription s, string payloadJson, string topic,
        CancellationToken ct, TimeSpan? timeout = null)
    {
        if (s.VapidKeyId != _vapid.KeyId || !_policy.Allows(s.Endpoint)
            || Base64Url.Decode(s.P256dh) is not { } p256dh || Base64Url.Decode(s.Auth) is not { Length: WebPushCrypto.AuthSecretLength } auth)
        {
            _store.RecordWebPushResult(s.DeviceId, s.Endpoint, ok: false, status: null, _time.GetUtcNow().UtcDateTime);
            return (PushOutcome.Failed, null);
        }

        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var uri = new Uri(s.Endpoint);
            var audience = uri.GetLeftPart(UriPartial.Authority);
            var body = WebPushCrypto.Encrypt(WebPushCrypto.Utf8(payloadJson), p256dh, auth);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("TTL", ((int)Ttl.TotalSeconds).ToString());
            request.Headers.TryAddWithoutValidation("Urgency", "high");
            request.Headers.TryAddWithoutValidation("Topic", topic);
            request.Headers.TryAddWithoutValidation("Authorization",
                _vapid.Authorization(audience, _time.GetUtcNow() + TokenLifetime, Subject));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
            int status;
            try
            {
                using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
                status = (int)response.StatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                DiagnosticLog.Log($"[WebPush] {s.DeviceId}: send failed ({ex.GetType().Name})");
                _store.RecordWebPushResult(s.DeviceId, s.Endpoint, ok: false, status: null, _time.GetUtcNow().UtcDateTime);
                return (PushOutcome.Failed, null);
            }

            if (status is >= 200 and < 300)
            {
                _store.RecordWebPushResult(s.DeviceId, s.Endpoint, ok: true, status, _time.GetUtcNow().UtcDateTime);
                return (PushOutcome.Delivered, status);
            }
            if (status is (int)HttpStatusCode.NotFound or (int)HttpStatusCode.Gone)
            {
                _store.DeleteWebPushSubscription(s.DeviceId, s.Endpoint);
                DiagnosticLog.Log($"[WebPush] {s.DeviceId}: subscription gone ({status}); removed");
                return (PushOutcome.Gone, status);
            }
            DiagnosticLog.Log($"[WebPush] {s.DeviceId}: push service answered {status}");
            _store.RecordWebPushResult(s.DeviceId, s.Endpoint, ok: false, status, _time.GetUtcNow().UtcDateTime);
            return (PushOutcome.Failed, status);
        }
        finally
        {
            _concurrency.Release();
        }
    }
}
