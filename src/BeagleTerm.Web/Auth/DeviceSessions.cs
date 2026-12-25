using BeagleTerm.App;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Store;

namespace BeagleTerm.Web.Auth;

/// <summary>
/// A signed-in device: what a valid cookie stands for. <paramref name="SessionId"/> names the session itself (a digest
/// of its token, never the token): what a per-session grant is kept under, so signing in again starts clean.
/// </summary>
internal sealed record DeviceSession(string DeviceId, string Label, IReadOnlyList<string> Scopes, DateTimeOffset ExpiresAt,
    string SessionId = "");

/// <summary>The outcome of a challenge or a sign-in.</summary>
internal readonly record struct SessionResult(int Status, string? Error, string? Value = null, DateTimeOffset ExpiresAt = default,
    DeviceSession? Session = null, TimeSpan RetryAfter = default);

/// <summary>
/// Device challenges and sessions (docs/design/web-client/W3-contract.md §2.3). A device asks for a nonce, signs
/// it with its non-extractable key, and gets a 12 h session whose token rides in an HttpOnly cookie. All in
/// memory and bounded: <see cref="MaxNoncesPerDevice"/> open nonces and <see cref="MaxSessionsPerDevice"/>
/// sessions per device (the oldest goes), 30 challenges a minute per device. Tokens and nonces are held by their
/// SHA-256 and never logged. A session is bound to its device: every validation reads the device table, so a
/// revoked device's cookie stops working on the very next request, wherever the revocation was written.
/// </summary>
internal sealed class DeviceSessions
{
    public const string CookieName = "__Host-bt_session";
    public const int MaxNoncesPerDevice = 4;
    public const int MaxSessionsPerDevice = 5;
    public const int MaxNoncesTotal = 1024;
    public static readonly TimeSpan NonceLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    /// <summary>How often a device's <c>last_seen_at</c> is written, at most.</summary>
    public static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(5);

    private readonly SessionStore _store;
    private readonly TimeProvider _time;
    private readonly RateLimiter _challenges;
    private readonly object _lock = new();
    private readonly Dictionary<string, (string DeviceId, DateTimeOffset ExpiresAt)> _nonces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string DeviceId, DateTimeOffset ExpiresAt, DateTimeOffset IssuedAt, string SessionId)> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _touched = new(StringComparer.Ordinal);

    public DeviceSessions(SessionStore store, TimeProvider time)
    {
        _store = store;
        _time = time;
        _challenges = new RateLimiter(30, TimeSpan.FromMinutes(1), time);
    }

    /// <summary>
    /// The token of a request, by the cookie's exact name. ASP.NET's own collection does not tell capitals apart, and a script of a
    /// page on another port can set the name in another spelling: that one would count instead of ours, and the phone could not sign in any
    /// more. Some browsers may send a planted one under the exact name, so the first that is a session counts,
    /// however many there are: <see cref="CookieJar.MaxCookieChars"/> is the limit.
    /// </summary>
    public string? TokenIn(Microsoft.Extensions.Primitives.StringValues cookies)
    {
        const string Ours = CookieName + "=";
        var tokens = cookies.SelectMany(h => (h ?? "").Split(';', StringSplitOptions.TrimEntries))
            .Where(c => c.StartsWith(Ours, StringComparison.Ordinal)).Select(c => c[Ours.Length..]).ToArray();
        // None is live: still the one to end when the phone signs out.
        return tokens.FirstOrDefault(t => Validate(t) is not null) ?? tokens.FirstOrDefault();
    }

    /// <summary><c>POST /api/session/challenge</c>.</summary>
    public SessionResult Challenge(string? deviceId)
    {
        if (!IsDeviceId(deviceId)) return new SessionResult(400, "bad-request");
        if (!_challenges.TryTake(deviceId!, out var wait)) return new SessionResult(429, "rate-limited", RetryAfter: wait);
        if (_store.GetWebDevice(deviceId!) is not { IsActive: true }) return new SessionResult(401, "unknown-device");

        var now = _time.GetUtcNow();
        var nonce = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        var expires = now + NonceLifetime;
        lock (_lock)
        {
            PruneNonces(now);
            var mine = _nonces.Where(n => n.Value.DeviceId == deviceId).OrderBy(n => n.Value.ExpiresAt).ToList();
            for (var i = 0; i <= mine.Count - MaxNoncesPerDevice; i++) _nonces.Remove(mine[i].Key);
            if (_nonces.Count >= MaxNoncesTotal) return new SessionResult(429, "rate-limited", RetryAfter: NonceLifetime);
            _nonces[Hash(nonce)] = (deviceId!, expires);
        }
        return new SessionResult(200, null, nonce, expires);
    }

    /// <summary><c>POST /api/session</c>: a signed nonce becomes a session token.</summary>
    /// <param name="origin">The request's Origin header, already checked against the allowlist.</param>
    public SessionResult SignIn(string? deviceId, string? nonce, string? signature, string origin)
    {
        if (!IsDeviceId(deviceId) || string.IsNullOrEmpty(nonce) || nonce.Length > 64 || string.IsNullOrEmpty(signature))
            return new SessionResult(400, "bad-request");
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            // Single use whatever happens next: a nonce that was presented is gone.
            if (!_nonces.Remove(Hash(nonce), out var n) || n.DeviceId != deviceId || n.ExpiresAt <= now)
                return new SessionResult(401, "bad-nonce");
        }
        if (_store.GetWebDevice(deviceId!) is not { IsActive: true } device) return new SessionResult(401, "unknown-device");
        if (DeviceKey.FromCanonical(device.PublicKeyJwk) is not { } key
            || !key.Verify(DeviceKey.SessionMessage(nonce, origin), Base64Url.Decode(signature)))
            return new SessionResult(401, "bad-signature");

        var token = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        var expires = now + SessionLifetime;
        lock (_lock)
        {
            PruneSessions(now);
            var mine = _sessions.Where(s => s.Value.DeviceId == deviceId).OrderBy(s => s.Value.IssuedAt).ToList();
            for (var i = 0; i <= mine.Count - MaxSessionsPerDevice; i++) _sessions.Remove(mine[i].Key);
            _sessions[Hash(token)] = (deviceId!, expires, now, SessionIdOf(token));
        }
        Touch(deviceId!, force: true);
        DiagnosticLog.Log($"[WebSessions] signed in {deviceId}");
        return new SessionResult(200, null, token, expires, new DeviceSession(device.Id, device.Label, device.Scopes, expires, SessionIdOf(token)));
    }

    /// <summary>The session a cookie's token stands for, or null (unknown, expired, or its device revoked).</summary>
    public DeviceSession? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        var now = _time.GetUtcNow();
        string deviceId;
        DateTimeOffset expires;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(Hash(token), out var s)) return null;
            if (s.ExpiresAt <= now)
            {
                _sessions.Remove(Hash(token));
                return null;
            }
            (deviceId, expires) = (s.DeviceId, s.ExpiresAt);
        }
        if (_store.GetWebDevice(deviceId) is not { IsActive: true } device)
        {
            Forget(deviceId);
            return null;
        }
        Touch(deviceId, force: false);
        return new DeviceSession(device.Id, device.Label, device.Scopes, expires, SessionIdOf(token));
    }

    /// <summary>Whether a sign-in still stands. What outlives a request asks this; the device's own rights are the table's to say.</summary>
    public bool IsLive(string sessionId)
    {
        var now = _time.GetUtcNow();
        lock (_lock) return _sessions.Values.Any(s => s.SessionId == sessionId && s.ExpiresAt > now);
    }

    /// <summary><c>POST /api/session/end</c>.</summary>
    public void End(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return;
        lock (_lock) _sessions.Remove(Hash(token));
    }

    /// <summary>Drops every session and nonce of a device (revoked, expired).</summary>
    public void Forget(string deviceId)
    {
        lock (_lock)
        {
            foreach (var (k, v) in _sessions.ToArray()) if (v.DeviceId == deviceId) _sessions.Remove(k);
            foreach (var (k, v) in _nonces.ToArray()) if (v.DeviceId == deviceId) _nonces.Remove(k);
            _touched.Remove(deviceId);
        }
    }

    /// <summary>The sweep: expired nonces and sessions, idle rate-limit keys.</summary>
    public void Sweep()
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            PruneNonces(now);
            PruneSessions(now);
            foreach (var id in _touched.Keys.ToArray())
                if (!_sessions.Values.Any(s => s.DeviceId == id)) _touched.Remove(id);
        }
        _challenges.Prune();
    }

    /// <summary>The devices holding a live session (the sweep re-checks each against the table).</summary>
    public IReadOnlyList<string> DevicesWithSessions()
    {
        lock (_lock) return _sessions.Values.Select(s => s.DeviceId).Distinct().ToList();
    }

    internal int SessionCount { get { lock (_lock) return _sessions.Count; } }
    internal int NonceCount { get { lock (_lock) return _nonces.Count; } }

    private void Touch(string deviceId, bool force)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!force && _touched.TryGetValue(deviceId, out var at) && now - at < TouchEvery) return;
            _touched[deviceId] = now;
        }
        try { _store.TouchWebDevice(deviceId, now.UtcDateTime); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebSessions] last-seen not written for {deviceId}: {ex.GetType().Name}");
        }
    }

    private void PruneNonces(DateTimeOffset now)
    {
        foreach (var (k, v) in _nonces.ToArray()) if (v.ExpiresAt <= now) _nonces.Remove(k);
    }

    private void PruneSessions(DateTimeOffset now)
    {
        foreach (var (k, v) in _sessions.ToArray()) if (v.ExpiresAt <= now) _sessions.Remove(k);
    }

    internal static bool IsDeviceId(string? id) => id is { Length: 28 } && id.StartsWith("d_", StringComparison.Ordinal)
        && Crockford.IsLowercase(id[2..], 26);

    /// <summary>The id of the session a token stands for (<see cref="DeviceSession.SessionId"/>): a digest, never the token.</summary>
    public static string SessionIdOf(string token) => "s_" + Hash("session-id:" + token)[..32];

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
