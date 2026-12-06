using System.Text.Json;
using BeagleTerm.Web.Auth;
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

    public WebApi(WebRequestPolicy policy, WebAuth auth)
    {
        _policy = policy;
        _auth = auth;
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
            case "/api/session/end":
                _auth.Sessions.End(request.Cookies[DeviceSessions.CookieName]);
                context.Response.Headers.Append("Set-Cookie", ClearedCookie);
                context.Response.StatusCode = 204;
                break;
            default:
                await ErrorAsync(context, 404, "not-found");
                break;
        }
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
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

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
