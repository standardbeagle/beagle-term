using BeagleTerm.App.Transfers;
using System.Text.Json;
using BeagleTerm.Web.Auth;
using BeagleTerm.Web.Push;
using Microsoft.AspNetCore.Http;

namespace BeagleTerm.Web;

/// <summary>
/// <c>/api/*</c> (docs/design/web-client/W3-contract.md §2): pairing and device sign-in. Every POST needs the
/// exact Origin, a JSON content type and a body of at most <see cref="MaxBodyBytes"/>; every error is a fixed
/// word in <c>{"error": …}</c>. Nothing secret is logged, and nothing secret is ever read from a URL.
/// </summary>
internal sealed class WebApi
{
    public const int MaxBodyBytes = 16 * 1024;

    private readonly WebRequestPolicy _policy;
    private readonly WebAuth _auth;
    private readonly WebPushService? _push;

    public WebApi(WebRequestPolicy policy, WebAuth auth, WebPushService? push = null)
    {
        _policy = policy;
        _auth = auth;
        _push = push;
    }

    public async Task HandleAsync(HttpContext context, string path, string? origin)
    {
        var request = context.Request;
        var get = HttpMethods.IsGet(request.Method);
        var post = HttpMethods.IsPost(request.Method);
        if (!get && !post)
        {
            await ErrorAsync(context, 405, "method-not-allowed");
            return;
        }
        if (path == WebDownloads.StartPath)
        {
            await StartDownloadAsync(context, post, origin);
            return;
        }
        // A POST must say where it came from, exactly; a GET may come without an Origin (same-origin fetch).
        if (post ? origin is null || !_policy.OriginAllowed(origin) : !_policy.OriginAllowed(origin))
        {
            await ErrorAsync(context, 403, "bad-origin");
            return;
        }
        if (request.QueryString.HasValue)
        {
            await ErrorAsync(context, 400, "bad-request");
            return;
        }

        if (get)
        {
            if (path == "/api/session") await GetSessionAsync(context);
            else if (path == "/api/push") await PushAsync(context, path, default);
            else if (path == "/api/webauthn") await ApprovalsAsync(context, path, default, origin);
            else await ErrorAsync(context, 404, "not-found");
            return;
        }

        if (request.ContentType is not { } ct || !ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, 415, "unsupported-media-type");
            return;
        }
        if (request.ContentLength is > MaxBodyBytes)
        {
            await ErrorAsync(context, 413, "too-large");
            return;
        }
        using var body = await ReadBodyAsync(request, context.RequestAborted);
        if (body is null)
        {
            await ErrorAsync(context, request.ContentLength is > MaxBodyBytes ? 413 : 400, "bad-request");
            return;
        }
        var root = body.RootElement;
        switch (path)
        {
            case "/api/pair":
                await PairAsync(context, root);
                break;
            case "/api/pair/status":
                await PairStatusAsync(context, root);
                break;
            case "/api/session/challenge":
                await ChallengeAsync(context, root);
                break;
            case "/api/session":
                await SignInAsync(context, root, origin!);
                break;
            case "/api/push/subscribe":
            case "/api/push/unsubscribe":
            case "/api/push/settings":
                await PushAsync(context, path, root);
                break;
            case "/api/webauthn/register/options":
            case "/api/webauthn/register":
            case "/api/webauthn/forget":
            case "/api/consent/challenge":
            case "/api/consent/answer":
            case "/api/prompt/challenge":
            case "/api/prompt/answer":
                await ApprovalsAsync(context, path, root, origin!);
                break;
            case WebDownloads.BeginPath:
            case WebDownloads.StatusPath:
            case WebDownloads.CancelPath:
                await DownloadAsync(context, path, root);
                break;
            case "/api/session/end":
                var ending = request.Cookies[DeviceSessions.CookieName];
                var leaving = _auth.Sessions.Validate(ending);
                _auth.Sessions.End(ending);
                // After the end: a download begun meanwhile is either cut here or finds its session gone (DownloadAsync).
                if (leaving is not null) _auth.Downloads?.Cut(leaving.DeviceId);
                // Signing out ends what the session allowed: its "Type anyway" grants go with it.
                if (!string.IsNullOrEmpty(ending) && ending.Length <= 128)
                    _auth.Hub.Grants.ForgetSession(DeviceSessions.SessionIdOf(ending));
                context.Response.Headers.Append("Set-Cookie", ClearedCookie);
                context.Response.StatusCode = 204;
                break;
            default:
                await ErrorAsync(context, 404, "not-found");
                break;
        }
    }

    /// <summary>Asks for a file, how far it is, or its end. The bytes themselves come from <see cref="StartDownloadAsync"/>.</summary>
    private async Task DownloadAsync(HttpContext context, string path, JsonElement root)
    {
        if (await DownloaderAsync(context) is not { } asked) return;
        var (downloads, session) = asked;
        switch (path)
        {
            case WebDownloads.BeginPath:
                if (Str(root, "path") is not { Length: > 0 and <= WebDownloads.MaxPathChars } file
                    || Str(root, "processId") is { Length: > WebDownloads.MaxIdChars }
                    || Str(root, "sessionManagerId") is { Length: > WebDownloads.MaxIdChars })
                {
                    await ErrorAsync(context, 400, "bad-request");
                    return;
                }
                var begun = await downloads.BeginAsync(session, new DownloadTarget(file, Str(root, "processId"), Str(root, "sessionManagerId")),
                    context.RequestAborted);
                // Signed out while the host opened the file: the cut may have come before the download was there to be cut.
                if (_auth.Sessions.Validate(context.Request.Cookies[DeviceSessions.CookieName]) is null)
                {
                    downloads.Cancel(session.DeviceId, begun.Id);
                    await ErrorAsync(context, 401, "no-session");
                    return;
                }
                if (begun.Error is { } error) await JsonAsync(context, error == "busy" ? 429 : 409, new { error, message = begun.Message });
                else await JsonAsync(context, 200, new { id = begun.Id, token = begun.Token, name = begun.Name, size = begun.Size });
                return;
            case WebDownloads.CancelPath:
                downloads.Cancel(session.DeviceId, Str(root, "id"));
                context.Response.StatusCode = 204;
                return;
            default:
                if (downloads.StatusOf(session.DeviceId, Str(root, "id")) is { } status)
                    await JsonAsync(context, 200, new { state = status.State, sent = status.Sent, size = status.Size, error = status.Error, message = status.Message, asOf = status.AsOf });
                else await ErrorAsync(context, 404, "not-found");
                return;
        }
    }

    /// <summary>
    /// The file, to the browser's own download manager: a form POST, so its one-use token is in the body and never in a URL,
    /// the history or a Referer. This host's pages send no referrer, and a form then says <c>Origin: null</c>; so that is
    /// allowed here only, where the token (which only a request with the exact Origin can get), the SameSite=Strict cookie and
    /// <c>Sec-Fetch-Site</c> say who asks. A browser that asks again, or for a part, is refused: never a file cut short.
    /// </summary>
    private async Task StartDownloadAsync(HttpContext context, bool post, string? origin)
    {
        var request = context.Request;
        if (!post)
        {
            context.Response.Headers.Allow = "POST";
            await ErrorAsync(context, 405, "method-not-allowed");
            return;
        }
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if ((origin is not null and not "null" && !_policy.OriginAllowed(origin)) || site is not ("" or "same-origin"))
        {
            await ErrorAsync(context, 403, "bad-origin");
            return;
        }
        if (request.QueryString.HasValue || request.Headers.Range.Count > 0)
        {
            await ErrorAsync(context, 400, "bad-request");
            return;
        }
        if (await DownloaderAsync(context) is not { } asked) return;
        if (request.ContentType is not { } ct || !ct.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            await ErrorAsync(context, 415, "unsupported-media-type");
            return;
        }
        // One field, unescaped by nature: base64url letters.
        var body = new byte[WebDownloads.MaxFormBytes + 1];
        var n = await request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, context.RequestAborted);
        var form = n > WebDownloads.MaxFormBytes ? "" : System.Text.Encoding.ASCII.GetString(body, 0, n);
        if (!form.StartsWith("token=", StringComparison.Ordinal)
            || !await asked.Downloads.StreamAsync(context, asked.Session, form["token=".Length..]))
            await ErrorAsync(context, 410, "gone");
    }

    /// <summary>The device asking, when it is signed in and may transfer files; else answers the refusal and is null.</summary>
    private async Task<(WebDownloads Downloads, DeviceSession Session)?> DownloaderAsync(HttpContext context)
    {
        if (_auth.Downloads is not { } downloads) await ErrorAsync(context, 404, "not-found");
        else if (_auth.Sessions.Validate(context.Request.Cookies[DeviceSessions.CookieName]) is not { } session)
            await ErrorAsync(context, 401, "no-session");
        else if (!session.Scopes.Contains(DeviceGate.Files)) await ErrorAsync(context, 403, "scope");
        else return (downloads, session);
        return null;
    }

    private async Task PairAsync(HttpContext context, JsonElement root)
    {
        var key = root.TryGetProperty("publicKeyJwk", out var jwk) ? DeviceKey.FromJwk(jwk) : null;
        var start = _auth.Pairing.Start(Str(root, "code"), key, Str(root, "label"), PeerOf(context));
        if (start.Error is not null)
        {
            await ErrorAsync(context, start.Status, start.Error, start.RetryAfter);
            return;
        }
        await JsonAsync(context, 201, new { pairingId = start.PairingId, fingerprint = start.Fingerprint, expiresAt = start.ExpiresAt.ToString("o") });
    }

    private async Task PairStatusAsync(HttpContext context, JsonElement root)
    {
        if (_auth.Pairing.Status(Str(root, "pairingId")) is not { } state)
        {
            await ErrorAsync(context, 404, "unknown");
            return;
        }
        await JsonAsync(context, 200, state.State == "approved"
            ? new { state = state.State, deviceId = state.DeviceId, scopes = state.Scopes }
            : new { state = state.State });
    }

    private async Task ChallengeAsync(HttpContext context, JsonElement root)
    {
        var r = _auth.Sessions.Challenge(Str(root, "deviceId"));
        if (r.Error is not null)
        {
            await ErrorAsync(context, r.Status, r.Error, r.RetryAfter);
            return;
        }
        await JsonAsync(context, 200, new { nonce = r.Value, expiresAt = r.ExpiresAt.ToString("o") });
    }

    private async Task SignInAsync(HttpContext context, JsonElement root, string origin)
    {
        var r = _auth.Sessions.SignIn(Str(root, "deviceId"), Str(root, "nonce"), Str(root, "signature"), origin.ToLowerInvariant());
        if (r.Error is not null || r.Session is not { } s)
        {
            await ErrorAsync(context, r.Status, r.Error ?? "bad-request");
            return;
        }
        context.Response.Headers.Append("Set-Cookie",
            $"{DeviceSessions.CookieName}={r.Value}; Path=/; Max-Age={(int)DeviceSessions.SessionLifetime.TotalSeconds}; HttpOnly; Secure; SameSite=Strict");
        await JsonAsync(context, 200, Describe(s));
    }

    private async Task GetSessionAsync(HttpContext context)
    {
        if (_auth.Sessions.Validate(context.Request.Cookies[DeviceSessions.CookieName]) is not { } s)
        {
            await ErrorAsync(context, 401, "no-session");
            return;
        }
        await JsonAsync(context, 200, Describe(s));
    }

    /// <summary>
    /// <c>/api/push*</c> (W6): the device's own push subscription, for the device its cookie proves. <c>GET</c> tells
    /// the page the web host's public key and whether this device is subscribed; <c>subscribe</c> takes the browser's
    /// <c>PushSubscription.toJSON()</c> (<c>endpoint</c>, <c>keys.p256dh</c>, <c>keys.auth</c>) and the name opt-in;
    /// <c>settings</c> changes the opt-in; <c>unsubscribe</c> deletes it. The endpoint and keys are never logged.
    /// </summary>
    private async Task PushAsync(HttpContext context, string path, JsonElement root)
    {
        if (_push is null)
        {
            await ErrorAsync(context, 404, "not-found");
            return;
        }
        if (_auth.Sessions.Validate(context.Request.Cookies[DeviceSessions.CookieName]) is not { } session)
        {
            await ErrorAsync(context, 401, "no-session");
            return;
        }
        if (!session.Scopes.Contains(DeviceGate.Observe))
        {
            await ErrorAsync(context, 403, "forbidden");
            return;
        }
        var device = session.DeviceId;
        switch (path)
        {
            case "/api/push/subscribe":
            {
                var keys = root.TryGetProperty("keys", out var k) && k.ValueKind == JsonValueKind.Object ? k : default;
                var error = _push.Subscribe(device, Str(root, "endpoint"), Str(keys, "p256dh"), Str(keys, "auth"),
                    root.TryGetProperty("includeName", out var n) && n.ValueKind == JsonValueKind.True);
                if (error is not null)
                {
                    await ErrorAsync(context, error == "unknown-device" ? 401 : 400, error);
                    return;
                }
                break;
            }
            case "/api/push/unsubscribe":
                _push.Unsubscribe(device);
                break;
            case "/api/push/settings":
                if (!root.TryGetProperty("includeName", out var name) || name.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    await ErrorAsync(context, 400, "bad-request");
                    return;
                }
                if (!_push.SetIncludeName(device, name.ValueKind == JsonValueKind.True))
                {
                    await ErrorAsync(context, 409, "not-subscribed");
                    return;
                }
                break;
        }
        await JsonAsync(context, 200, _push.Describe(device));
    }

    /// <summary>
    /// <c>/api/webauthn*</c> and <c>/api/consent/*</c> (contract §2.5): the device's own authenticator, and answering a
    /// consent card with a fresh assertion. Every one needs a live session; the consent ones also need the
    /// <c>approve</c> scope, re-read from the device row on this very request (a revoked scope or device refuses at once).
    /// Nothing from the body is logged.
    /// </summary>
    private async Task ApprovalsAsync(HttpContext context, string path, JsonElement root, string? origin)
    {
        if (_auth.Sessions.Validate(context.Request.Cookies[DeviceSessions.CookieName]) is not { } session)
        {
            await ErrorAsync(context, 401, "no-session");
            return;
        }
        var approvals = _auth.Approvals;
        if (path == "/api/webauthn")
        {
            await JsonAsync(context, 200, approvals.Status(session, origin?.ToLowerInvariant()));
            return;
        }
        var o = origin!.ToLowerInvariant();
        var result = path switch
        {
            "/api/webauthn/register/options" => approvals.RegisterOptions(session, o),
            "/api/webauthn/register" => approvals.Register(session, o, Str(root, "clientDataJSON"), Str(root, "attestationObject")),
            "/api/webauthn/forget" => ApprovalResult.Ok(approvals.Forget(session)),
            "/api/consent/challenge" => approvals.ConsentChallenge(session, o, Str(root, "ownerProcessId"), Str(root, "id"),
                Str(root, "decision"), Str(root, "sessionManagerId")),
            "/api/prompt/challenge" => approvals.PromptChallenge(session, o, Str(root, "promptId"), Str(root, "sessionManagerId")),
            "/api/prompt/answer" => await approvals.PromptAnswerAsync(session, o, Str(root, "promptId"), Str(root, "sessionManagerId"),
                root, Str(root, "credentialId"), Str(root, "clientDataJSON"), Str(root, "authenticatorData"), Str(root, "signature"),
                context.RequestAborted),
            _ => await approvals.AnswerAsync(session, o, Str(root, "ownerProcessId"), Str(root, "id"), Str(root, "decision"),
                Str(root, "sessionManagerId"), Str(root, "credentialId"), Str(root, "clientDataJSON"), Str(root, "authenticatorData"),
                Str(root, "signature"), context.RequestAborted),
        };
        if (result.Error is not null)
        {
            await ErrorAsync(context, result.Status, result.Error, result.RetryAfter);
            return;
        }
        await JsonAsync(context, 200, result.Value!);
    }

    private static object Describe(DeviceSession s) =>
        new { deviceId = s.DeviceId, label = s.Label, scopes = s.Scopes, expiresAt = s.ExpiresAt.ToString("o") };

    internal static readonly string ClearedCookie = $"{DeviceSessions.CookieName}=; Path=/; Max-Age=0; HttpOnly; Secure; SameSite=Strict";

    /// <summary>
    /// The rate-limit key for a peer: the address <c>tailscale serve</c> forwards (its last <c>X-Forwarded-For</c>
    /// entry), else the socket's. Only a key: a forged header buys a fresh per-peer bucket, never past the
    /// overall limit.
    /// </summary>
    internal static string PeerOf(HttpContext context)
    {
        var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
        var last = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (last is { Length: > 0 and <= 64 }) return "f:" + last;
        return "a:" + (context.Connection.RemoteIpAddress?.ToString() ?? "?");
    }

    private static async Task<JsonDocument?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        var n = 0;
        while (n < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(n), ct);
            if (read == 0) break;
            n += read;
        }
        if (n == 0 || n > MaxBodyBytes) return null;
        try
        {
            var doc = JsonDocument.Parse(buffer.AsMemory(0, n), new JsonDocumentOptions { MaxDepth = 8 });
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Task JsonAsync(HttpContext context, int status, object body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(JsonSerializer.Serialize(body), context.RequestAborted);
    }

    private static Task ErrorAsync(HttpContext context, int status, string error, TimeSpan retryAfter = default)
    {
        if (status == 429) context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        return JsonAsync(context, status, new { error });
    }
}
