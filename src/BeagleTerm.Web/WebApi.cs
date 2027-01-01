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
        if (path.StartsWith(WebDownloads.FilePath, StringComparison.Ordinal))
        {
            await SendFileAsync(context, get, origin, _auth.Downloads is { } downloads
                ? session => downloads.SendAsync(context, session, path[WebDownloads.FilePath.Length..]) : null);
            return;
        }
        if (path.StartsWith(WebViews.FilePath, StringComparison.Ordinal))
        {
            await SendFileAsync(context, get, origin, _auth.Views is { } views
                ? session => views.SendAsync(context, session, path[WebViews.FilePath.Length..]) : null);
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
            else if (path == PagesPath) await PageAsync(context, path, default);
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
            case "/api/scope/challenge":
            case "/api/scope/grant":
                await ApprovalsAsync(context, path, root, origin!);
                break;
            case WebDownloads.BeginPath:
            case WebDownloads.StatusPath:
            case WebDownloads.CancelPath:
                await DownloadAsync(context, path, root);
                break;
            case WebViews.BeginPath:
            case WebViews.ClosePath:
                await ViewAsync(context, path, root);
                break;
            case PagesPath + "/open":
            case PagesPath + "/close":
                await PageAsync(context, path, root);
                break;
            case "/api/session/end":
                var ending = _auth.Sessions.TokenIn(request.Headers.Cookie);
                var leaving = _auth.Sessions.Validate(ending);
                _auth.Sessions.End(ending);
                // After the end: a download begun meanwhile is either cut here or finds its session gone (DownloadAsync).
                if (leaving is not null) _auth.CutFiles(leaving.DeviceId);
                else if (!string.IsNullOrEmpty(ending) && ending.Length <= 128)
                {
                    _auth.Downloads?.CutSession(DeviceSessions.SessionIdOf(ending));
                    _auth.Views?.CutSession(DeviceSessions.SessionIdOf(ending));
                }
                // Signing out ends what the session allowed: its "Type anyway" grants and its open page go with it.
                if (!string.IsNullOrEmpty(ending) && ending.Length <= 128)
                {
                    _auth.Hub.Grants.ForgetSession(DeviceSessions.SessionIdOf(ending));
                    _auth.Pages?.CutSession(DeviceSessions.SessionIdOf(ending));
                }
                context.Response.Headers.Append("Set-Cookie", ClearedCookie);
                context.Response.StatusCode = 204;
                break;
            default:
                await ErrorAsync(context, 404, "not-found");
                break;
        }
    }

    private const string PagesPath = "/api/pages";

    /// <summary>
    /// A dev server's page (<see cref="WebPages"/>): <c>GET</c> says whether this host opens them and which ones the device has;
    /// <c>open</c> answers with a link that works once; <c>close</c> ends it. Full terminal, which reaches the same ports by typing.
    /// </summary>
    private async Task PageAsync(HttpContext context, string path, JsonElement root)
    {
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is not { } session)
        {
            await ErrorAsync(context, 401, "no-session");
            return;
        }
        var pages = _auth.Pages is { Addresses.Count: > 0 } listening ? listening : null;
        if (path == PagesPath)
        {
            await JsonAsync(context, 200, new
            {
                available = pages is not null && session.Scopes.Contains(DeviceGate.Terminal),
                pages = (pages?.Of(session.DeviceId) ?? []).Select(m => new { id = m.Id, computer = m.Target.Computer, port = m.Target.Port, loaded = m.Loaded }),
            });
            return;
        }
        if (pages is null)
        {
            await ErrorAsync(context, 404, "not-found");
            return;
        }
        if (path == PagesPath + "/close")
        {
            pages.Close(session.DeviceId, Str(root, "id"));
            context.Response.StatusCode = 204;
            return;
        }
        if (!session.Scopes.Contains(DeviceGate.Terminal))
        {
            await ErrorAsync(context, 403, "scope");
            return;
        }
        // An id that is there but no text is not "no id", which would mean this computer.
        if (!root.TryGetProperty("port", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var port)
            || Str(root, "path") is not { } start
            || (root.TryGetProperty("sessionManagerId", out var sm) && sm.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            || Str(root, "sessionManagerId") is { Length: 0 or > WebDownloads.MaxIdChars })
        {
            await ErrorAsync(context, 400, "bad-request");
            return;
        }
        var opened = pages.Open(session, Str(root, "sessionManagerId"), port, start, Str(root, "over"));
        // Not refused, only not done yet: the phone names that page to the user, and asks again with its id.
        if (opened.InTheWay is { } place)
            await JsonAsync(context, 409, new { error = opened.Error, over = new { id = place.PageId, computer = place.Computer, port = place.Port } });
        else if (opened.Error is { } error) await ErrorAsync(context, error switch { "bad-request" => 400, "scope" => 403, _ => 409 }, error);
        else await JsonAsync(context, 200, new
        {
            id = opened.Id,
            link = opened.Address + WebPageRelay.TicketPath + opened.Ticket,
            computer = opened.Computer,
            port,
        });
    }

    /// <summary>Asks for a file, how far it is, or its end. The bytes themselves come from <see cref="StartDownloadAsync"/>.</summary>
    private async Task DownloadAsync(HttpContext context, string path, JsonElement root)
    {
        if (_auth.Downloads is not { } downloads)
        {
            await ErrorAsync(context, 404, "not-found");
            return;
        }
        if (await FilesSessionAsync(context) is not { } session) return;
        switch (path)
        {
            case WebDownloads.BeginPath:
                if (await TargetAsync(context, root) is not { } target) return;
                var begun = await downloads.BeginAsync(session, target, context.RequestAborted);
                // Signed out while the host opened the file: the cut may have come before the download was there to be cut.
                if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is null)
                {
                    downloads.Cancel(session.DeviceId, begun.Id);
                    await ErrorAsync(context, 401, "no-session");
                    return;
                }
                if (begun.Error is { } error) await JsonAsync(context, error == "busy" ? 429 : 409, new { error, message = begun.Message });
                else await JsonAsync(context, 200, new { id = begun.Id, link = begun.Link, name = begun.Name, size = begun.Size });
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

    /// <summary>Opens a file for the page to show, or closes it. The bytes themselves come from <see cref="SendFileAsync"/>.</summary>
    private async Task ViewAsync(HttpContext context, string path, JsonElement root)
    {
        if (_auth.Views is not { } views)
        {
            await ErrorAsync(context, 404, "not-found");
            return;
        }
        if (await FilesSessionAsync(context) is not { } session) return;
        if (path == WebViews.ClosePath)
        {
            views.Close(session.DeviceId, Str(root, "id"));
            context.Response.StatusCode = 204;
            return;
        }
        if (await TargetAsync(context, root) is not { } target) return;
        var begun = await views.BeginAsync(session, target, context.RequestAborted);
        // Signed out while the host opened the file: the cut may have come before the view was there to be cut.
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is null)
        {
            views.Close(session.DeviceId, begun.Id);
            await ErrorAsync(context, 401, "no-session");
            return;
        }
        if (begun.Error is { } error) await JsonAsync(context, error == "busy" ? 429 : 409, new { error, message = begun.Message });
        else await JsonAsync(context, 200, new { id = begun.Id, link = begun.Link, name = begun.Name, size = begun.Size, type = begun.Type });
    }

    /// <summary>The file a request names; else answers the refusal and is null.</summary>
    private static async Task<DownloadTarget?> TargetAsync(HttpContext context, JsonElement root)
    {
        if (Str(root, "path") is { Length: > 0 and <= WebDownloads.MaxPathChars } file
            && Str(root, "processId") is not { Length: > WebDownloads.MaxIdChars }
            && Str(root, "sessionManagerId") is not { Length: > WebDownloads.MaxIdChars })
            return new DownloadTarget(file, Str(root, "processId"), Str(root, "sessionManagerId"));
        await ErrorAsync(context, 400, "bad-request");
        return null;
    }

    /// <summary>
    /// The bytes of a file, to the browser's own download manager or to an element that shows it: a GET, the only request a browser
    /// repeats by itself, to go on after a lost connection or for another part. Its link alone opens nothing: the SameSite=Strict cookie of the device that asked for the file is looked at
    /// every time, and a request another site caused is refused (<c>Sec-Fetch-Site</c>, where the browser sends it; "none" is the
    /// user's own act, such as Resume in the browser's list). Nothing here allows another origin to read the answer.
    /// </summary>
    private async Task SendFileAsync(HttpContext context, bool get, string? origin, Func<DeviceSession, Task<(int Status, string Error)?>>? send)
    {
        var request = context.Request;
        if (!get)
        {
            context.Response.Headers.Allow = "GET";
            await ErrorAsync(context, 405, "method-not-allowed");
            return;
        }
        if (!_policy.OriginAllowed(origin))
        {
            await ErrorAsync(context, 403, "bad-origin");
            return;
        }
        if (request.QueryString.HasValue)
        {
            await ErrorAsync(context, 400, "bad-request");
            return;
        }
        if (send is null) await ErrorAsync(context, 404, "not-found");
        else if (await FilesSessionAsync(context) is { } session && await send(session) is { } refused)
            await ErrorAsync(context, refused.Status, refused.Error);
    }

    /// <summary>The device asking, when it is signed in and may transfer files; else answers the refusal and is null.</summary>
    private async Task<DeviceSession?> FilesSessionAsync(HttpContext context)
    {
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is not { } session)
            await ErrorAsync(context, 401, "no-session");
        else if (!session.Scopes.Contains(DeviceGate.Files)) await ErrorAsync(context, 403, "scope");
        else return session;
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
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is not { } s)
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
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is not { } session)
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
        if (_auth.Sessions.Validate(_auth.Sessions.TokenIn(context.Request.Headers.Cookie)) is not { } session)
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
            "/api/scope/challenge" => approvals.ScopeChallenge(session, o, Str(root, "scope")),
            "/api/scope/grant" => approvals.ScopeGrant(session, o, Str(root, "scope"), Str(root, "credentialId"), Str(root, "clientDataJSON"),
                Str(root, "authenticatorData"), Str(root, "signature")),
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

    /// <summary>
    /// <c>mayMovePlan</c> and <c>mayAnswerPrompt</c> are whether the gate lets this device send <c>plan:move</c> and
    /// <c>project:answerPrompt</c>, so no page has to know which scope that takes.
    /// </summary>
    private static object Describe(DeviceSession s) => new
    {
        deviceId = s.DeviceId, label = s.Label, scopes = s.Scopes, expiresAt = s.ExpiresAt.ToString("o"),
        mayMovePlan = DeviceGate.Lists(s.Scopes, "plan:move"),
        mayAnswerPrompt = DeviceGate.Lists(s.Scopes, "project:answerPrompt"),
    };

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
