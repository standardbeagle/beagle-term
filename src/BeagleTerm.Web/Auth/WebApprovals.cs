using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Store;

namespace BeagleTerm.Web.Auth;

/// <summary>Relays a verified consent answer to the session server that asked (<see cref="DaemonConsentRelay"/>).</summary>
internal interface IConsentRelay
{
    /// <summary>
    /// Answers the <c>UserConsent</c> question <paramref name="consentId"/> on <paramref name="ownerProcessId"/>, as the
    /// user on the paired device <paramref name="deviceId"/>, whose authenticator just verified them.
    /// </summary>
    Task<ConsentRelayResult> AnswerAsync(string ownerProcessId, string consentId, bool allow, string deviceId, CancellationToken ct);

    /// <summary>
    /// Answers the console prompt <paramref name="promptId"/> with a secret, as the user on the paired device
    /// <paramref name="deviceId"/>, whose authenticator just verified them for this prompt. The values are handed on and
    /// never kept or logged.
    /// </summary>
    Task<ConsentRelayResult> AnswerPromptAsync(string promptId, IReadOnlyDictionary<string, string>? values,
        IReadOnlyList<int>? choices, string deviceId, CancellationToken ct) =>
        Task.FromResult(new ConsentRelayResult(false, "unavailable"));
}

/// <summary>What the session server said: delivered, or why not (its <c>reason</c>, a fixed word).</summary>
internal readonly record struct ConsentRelayResult(bool Delivered, string? Reason = null);

/// <summary>The outcome of an approvals request: a payload for <c>200</c>, or a status and a fixed word.</summary>
internal readonly record struct ApprovalResult(int Status, string? Error, object? Value = null, TimeSpan RetryAfter = default)
{
    public static ApprovalResult Ok(object value) => new(200, null, value);
    public static ApprovalResult Fail(int status, string error, TimeSpan retryAfter = default) => new(status, error, null, retryAfter);
}

/// <summary>
/// Approving a consent card from the phone (docs/design/web-client/DESIGN.md, "Approvals"; W3-contract.md §2.5).
///
/// <para>
/// <b>Registration.</b> A signed-in device registers ONE platform credential (Face ID, a fingerprint) with
/// <c>userVerification: "required"</c>, under the RP ID of the origin it came in on (the ts.net name). The challenge is
/// single use and lives <see cref="RegistrationLifetime"/>; attestation is "none" — the public key is what is kept,
/// bound to the device row (<see cref="SessionStore.PutWebDeviceCredential"/>). Registering grants nothing: answering
/// still needs the device's <c>approve</c> scope, which only the desktop window gives.
/// </para>
/// <para>
/// <b>Answering.</b> Each answer needs a FRESH assertion. <see cref="ConsentChallenge"/> mints a challenge bound to the
/// device, the consent question (owner terminal + id) and the decision: <c>nonce(16) ‖ SHA-256("beagleterm-consent-v1\n"
/// device \n owner \n id \n decision)</c>, single use, <see cref="ChallengeLifetime"/>. <see cref="AnswerAsync"/>
/// recomputes it from what the request says it answers, so an assertion made for one question or one decision answers
/// no other; it then verifies the assertion (<see cref="WebAuthnVerifier.VerifyAssertion"/>: origin, RP ID, UP and UV,
/// signature, counter), advances the counter, and only then relays the answer to the session server as the remote
/// window, naming the device (<see cref="IConsentRelay"/>) — the daemon records who answered and refuses a remote
/// window's consent answer that names no verified device.
/// </para>
/// <para>
/// <b>What it never answers.</b> Only <c>UserConsent</c> questions (ids under <see cref="ConsentPrefix"/>) on THIS
/// computer's session server. A remote host's questions are refused (<c>remote-host</c>): DESIGN.md gives the phone
/// consent cards and is silent on a remote daemon's, so they stay at that computer, as in W5. Secrets and SSH
/// credential prompts are not consent questions and have no path here at all (<c>secret:*</c> / <c>auth:*</c> are
/// refused by the gate whatever the scope, and the store's secret approvals need the LOCAL window).
/// </para>
/// <para>
/// <b>Turning on agent chats.</b> <see cref="ScopeGrant"/>: the same fresh assertion turns on <see cref="GrantableScopes"/>
/// for the device it came from, if the computer gave that device <c>approve</c>.
/// </para>
/// <para>
/// Bounded and in memory: <see cref="MaxOpenPerDevice"/> open challenges per device, <see cref="MaxOpenTotal"/> in all,
/// <see cref="PerDevicePerMinute"/> challenges (of any kind) a minute per device. Challenges, credential ids,
/// assertions and signatures are never logged; logs carry the device id, the consent id and the decision.
/// </para>
/// </summary>
internal sealed class WebApprovals
{
    public const string ConsentDomain = "beagleterm-consent-v1";
    /// <summary>The domain a console prompt's challenge is bound under (<see cref="PromptChallengeBytes"/>).</summary>
    public const string PromptDomain = "beagleterm-prompt-v1";
    /// <summary>The domain a scope's challenge is bound under (<see cref="ScopeChallengeBytes"/>).</summary>
    public const string ScopeDomain = "beagleterm-scope-v1";
    /// <summary>The scopes a device may turn on for itself, with the user verified: agent chats, and nothing else.</summary>
    internal static readonly string[] GrantableScopes = [DeviceGate.Chats];
    /// <summary>The fields one secret prompt answer carries at most, and the characters one value may hold.</summary>
    public const int MaxPromptFields = 32;
    public const int MaxPromptValueChars = 64 * 1024;
    /// <summary>The session server's <c>UserConsent.IdPrefix</c>: the only questions answered here.</summary>
    public const string ConsentPrefix = "beagle-consent-";
    public const string RpName = "BeagleTerm";
    public const int MaxOpenPerDevice = 4;
    public const int MaxOpenTotal = 1024;
    public const int PerDevicePerMinute = 30;
    public static readonly TimeSpan RegistrationLifetime = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);

    private const int NonceBytes = 16;

    private readonly SessionStore _store;
    private readonly TimeProvider _time;
    private readonly RateLimiter _rate;
    private readonly object _lock = new();
    // Keyed by the hex SHA-256 of the challenge's random part; never the challenge itself.
    private readonly Dictionary<string, Open> _open = new(StringComparer.Ordinal);

    private sealed record Open(string Kind, string DeviceId, string RpId, DateTimeOffset ExpiresAt,
        byte[]? Challenge = null);

    public WebApprovals(SessionStore store, TimeProvider time, IConsentRelay? relay = null)
    {
        _store = store;
        _time = time;
        _rate = new RateLimiter(PerDevicePerMinute, TimeSpan.FromMinutes(1), time);
        Relay = relay;
    }

    /// <summary>Where a verified answer goes; null (no session server reachable) answers <c>unavailable</c>.</summary>
    public IConsentRelay? Relay { get; set; }

    /// <summary>
    /// Turns a scope on for a device that has <c>approve</c> as the row is written, and gives its open sockets the new
    /// scopes; false when it has not (or is gone).
    /// </summary>
    public Func<string, string, bool>? Grant { get; set; }

    /// <summary>The RP ID for an origin the policy already allowed: its host, without the port.</summary>
    internal static string? RpIdOf(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.IdnHost.ToLowerInvariant() : null;

    /// <summary><c>GET /api/webauthn</c>: whether this device has a credential (for this origin) and may approve.</summary>
    public object Status(DeviceSession session, string? origin)
    {
        var credential = _store.GetWebDeviceCredential(session.DeviceId);
        var rpId = origin is null ? null : RpIdOf(origin);
        return new
        {
            registered = credential is not null && (rpId is null || credential.RpId == rpId),
            approve = session.Scopes.Contains(DeviceGate.Approve),
            createdAt = credential?.CreatedAt.ToString("o"),
        };
    }

    /// <summary><c>POST /api/webauthn/register/options</c>: the <c>PublicKeyCredentialCreationOptions</c> to create with.</summary>
    public ApprovalResult RegisterOptions(DeviceSession session, string origin)
    {
        if (RpIdOf(origin) is not { } rpId) return ApprovalResult.Fail(400, "bad-request");
        if (!_rate.TryTake(session.DeviceId, out var wait)) return ApprovalResult.Fail(429, "rate-limited", wait);
        var challenge = RandomNumberGenerator.GetBytes(32);
        if (!TryOpen(challenge, new Open("register", session.DeviceId, rpId, _time.GetUtcNow() + RegistrationLifetime)))
            return ApprovalResult.Fail(429, "rate-limited", RegistrationLifetime);
        // The user handle names the device, not the person, and is not reversible to its id.
        var userId = SHA256.HashData(Encoding.UTF8.GetBytes("beagleterm-device\n" + session.DeviceId)).AsSpan(0, 16).ToArray();
        return ApprovalResult.Ok(new
        {
            challenge = Base64Url.Encode(challenge),
            rp = new { id = rpId, name = RpName },
            user = new { id = Base64Url.Encode(userId), name = session.Label, displayName = session.Label },
            pubKeyCredParams = new[] { new { type = "public-key", alg = CoseKey.Es256 }, new { type = "public-key", alg = CoseKey.Rs256 } },
            timeout = (int)RegistrationLifetime.TotalMilliseconds,
            attestation = "none",
            authenticatorSelection = new
            {
                authenticatorAttachment = "platform",
                userVerification = "required",
                residentKey = "discouraged",
                requireResidentKey = false,
            },
        });
    }

    /// <summary><c>POST /api/webauthn/register</c>: the authenticator's answer to <see cref="RegisterOptions"/>.</summary>
    public ApprovalResult Register(DeviceSession session, string origin, string? clientDataJson, string? attestationObject)
    {
        var clientData = Base64Url.Decode(clientDataJson, 4096);
        var attestation = Base64Url.Decode(attestationObject, 8192);
        if (clientData is null || attestation is null || RpIdOf(origin) is not { } rpId) return ApprovalResult.Fail(400, "bad-request");
        if (Take(clientData, "register", session.DeviceId) is not { } open) return ApprovalResult.Fail(401, "bad-challenge");
        if (open.ExpiresAt <= _time.GetUtcNow()) return ApprovalResult.Fail(401, "expired");
        if (open.RpId != rpId) return ApprovalResult.Fail(401, "bad-rp");

        var r = WebAuthnVerifier.VerifyRegistration(clientData, attestation, open.Challenge, origin, rpId);
        if (r.Error is not null)
        {
            DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} registration refused ({r.Error})");
            return ApprovalResult.Fail(r.Error == "unsupported-key" ? 400 : 401, r.Error);
        }
        var stored = new WebDeviceCredential(session.DeviceId, Base64Url.Encode(r.CredentialId!), Base64Url.Encode(r.Key!.Cose),
            r.Key.Alg, rpId, r.SignCount, _time.GetUtcNow().UtcDateTime, null);
        if (!_store.PutWebDeviceCredential(stored)) return ApprovalResult.Fail(401, "unknown-device");
        DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} registered an authenticator (alg {r.Key.Alg})");
        return ApprovalResult.Ok(new { registered = true, approve = session.Scopes.Contains(DeviceGate.Approve) });
    }

    /// <summary><c>POST /api/webauthn/forget</c>: the device drops its credential.</summary>
    public object Forget(DeviceSession session)
    {
        var removed = _store.DeleteWebDeviceCredential(session.DeviceId);
        if (removed) DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} forgot its authenticator");
        return new { registered = false, approve = session.Scopes.Contains(DeviceGate.Approve) };
    }

    /// <summary>
    /// <c>POST /api/consent/challenge</c>: a fresh challenge for answering ONE consent question ONE way, with the
    /// credential the assertion must come from.
    /// </summary>
    public ApprovalResult ConsentChallenge(DeviceSession session, string origin, string? owner, string? consentId, string? decision,
        string? sessionManagerId)
    {
        if (Refusal(session, owner, consentId, decision, sessionManagerId) is { } refused) return refused;
        return NewChallenge(session, origin, "consent", nonce => ConsentChallengeBytes(nonce, session.DeviceId, owner!, consentId!, decision!));
    }

    /// <summary>
    /// <c>POST /api/consent/answer</c>: verifies the assertion against the challenge the request's own question and
    /// decision imply, then relays the answer. Every refusal consumes the challenge: one try per Face ID.
    /// </summary>
    public async Task<ApprovalResult> AnswerAsync(DeviceSession session, string origin, string? owner, string? consentId, string? decision,
        string? sessionManagerId, string? credentialId, string? clientDataJson, string? authenticatorData, string? signature, CancellationToken ct)
    {
        if (Refusal(session, owner, consentId, decision, sessionManagerId) is { } refused) return refused;
        if (Verify(session, origin, "consent", nonce => ConsentChallengeBytes(nonce, session.DeviceId, owner!, consentId!, decision!),
                credentialId, clientDataJson, authenticatorData, signature) is { } no)
            return no == "bad-request" ? ApprovalResult.Fail(400, no) : Refused(no);

        if (Relay is not { } relay) return Refused("unavailable", 503);
        ConsentRelayResult relayed;
        try { relayed = await relay.AnswerAsync(owner!, consentId!, decision == "allow", session.DeviceId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebApprovals] relay failed: {ex.GetType().Name}");
            relayed = new ConsentRelayResult(false, "unavailable");
        }
        if (!relayed.Delivered)
        {
            var word = relayed.Reason is "no-surface" or "closed" or "no-action" ? "gone" : "unavailable";
            return Refused(word, word == "gone" ? 410 : 503);
        }
        DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} answered {consentId} on {owner}: {decision} (user verified)");
        return ApprovalResult.Ok(new { delivered = true, decision });

        ApprovalResult Refused(string word, int status = 401)
        {
            DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} {decision} on {consentId} refused ({word})");
            return ApprovalResult.Fail(status, word);
        }
    }

    /// <summary>
    /// <c>POST /api/prompt/challenge</c>: a fresh challenge for answering ONE console prompt whose answer is a secret
    /// (<c>Read-Host -AsSecureString</c>, <c>Get-Credential</c>). Needs the Full terminal scope — answering a shell's
    /// prompt is typing into it — and this device's registered authenticator: the scope says the phone may type into
    /// shells, the assertion says the person holding it is the user, now, for this prompt.
    /// </summary>
    public ApprovalResult PromptChallenge(DeviceSession session, string origin, string? promptId, string? sessionManagerId)
    {
        if (PromptRefusal(session, promptId, sessionManagerId) is { } refused) return refused;
        return NewChallenge(session, origin, "prompt", nonce => PromptChallengeBytes(nonce, session.DeviceId, promptId!));
    }

    /// <summary>
    /// <c>POST /api/prompt/answer</c>: verifies the assertion against the challenge the request's own prompt implies,
    /// then relays the answer — the secret — to the session server, naming the verified device. The values are read
    /// from the body, handed to the relay and dropped: never logged, never kept, never in a reply. Every refusal
    /// consumes the challenge.
    /// </summary>
    public async Task<ApprovalResult> PromptAnswerAsync(DeviceSession session, string origin, string? promptId, string? sessionManagerId,
        JsonElement body, string? credentialId, string? clientDataJson, string? authenticatorData, string? signature, CancellationToken ct)
    {
        if (PromptRefusal(session, promptId, sessionManagerId) is { } refused) return refused;
        if (PromptAnswerOf(body) is not { } answer) return ApprovalResult.Fail(400, "bad-request");
        if (Verify(session, origin, "prompt", nonce => PromptChallengeBytes(nonce, session.DeviceId, promptId!),
                credentialId, clientDataJson, authenticatorData, signature) is { } no)
            return no == "bad-request" ? ApprovalResult.Fail(400, no) : Refused(no);

        if (Relay is not { } relay) return Refused("unavailable", 503);
        ConsentRelayResult relayed;
        try { relayed = await relay.AnswerPromptAsync(promptId!, answer.Values, answer.Choices, session.DeviceId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebApprovals] prompt relay failed: {ex.GetType().Name}");
            relayed = new ConsentRelayResult(false, "unavailable");
        }
        if (!relayed.Delivered)
        {
            var (word, status) = relayed.Reason switch
            {
                "answered" => ("answered", 409),
                "prompt-gone" => ("gone", 410),
                "invalid" => ("invalid", 400),
                _ => ("unavailable", 503),
            };
            return Refused(word, status);
        }
        DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} answered console prompt {promptId} (user verified)");
        return ApprovalResult.Ok(new { delivered = true });

        ApprovalResult Refused(string word, int status = 401)
        {
            DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} answer to console prompt {promptId} refused ({word})");
            return ApprovalResult.Fail(status, word);
        }
    }

    /// <summary>
    /// A fresh challenge for one act of this device, whose bytes <paramref name="bind"/> makes from the random part, with
    /// the credential the assertion must come from.
    /// </summary>
    private ApprovalResult NewChallenge(DeviceSession session, string origin, string kind, Func<byte[], byte[]> bind)
    {
        if (RpIdOf(origin) is not { } rpId) return ApprovalResult.Fail(400, "bad-request");
        if (_store.GetWebDeviceCredential(session.DeviceId) is not { } credential || credential.RpId != rpId)
            return ApprovalResult.Fail(409, "not-registered");
        if (!_rate.TryTake(session.DeviceId, out var wait)) return ApprovalResult.Fail(429, "rate-limited", wait);

        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        if (!TryOpen(nonce, new Open(kind, session.DeviceId, rpId, _time.GetUtcNow() + ChallengeLifetime)))
            return ApprovalResult.Fail(429, "rate-limited", ChallengeLifetime);
        return ApprovalResult.Ok(new
        {
            challenge = Base64Url.Encode(bind(nonce)),
            rpId,
            allowCredentials = new[] { new { type = "public-key", id = credential.CredentialId } },
            userVerification = "required",
            timeout = (int)ChallengeLifetime.TotalMilliseconds,
        });
    }

    /// <summary>
    /// Verifies one assertion and uses up its challenge, whatever the outcome; null when the user was verified, else the
    /// refusal's word. <paramref name="bind"/> recomputes the challenge from what the request says it is for, so an
    /// assertion made for anything else fails here.
    /// </summary>
    private string? Verify(DeviceSession session, string origin, string kind, Func<byte[], byte[]> bind,
        string? credentialId, string? clientDataJson, string? authenticatorData, string? signature)
    {
        var clientData = Base64Url.Decode(clientDataJson, 4096);
        var authData = Base64Url.Decode(authenticatorData, 4096);
        var sig = Base64Url.Decode(signature, 2048);
        if (clientData is null || authData is null || sig is null || RpIdOf(origin) is not { } rpId) return "bad-request";

        if (Take(clientData, kind, session.DeviceId) is not { } open) return "bad-challenge";
        if (open.ExpiresAt <= _time.GetUtcNow()) return "expired";
        var expected = bind(open.Challenge!.AsSpan(0, NonceBytes).ToArray());
        if (open.RpId != rpId || !CryptographicOperations.FixedTimeEquals(expected, open.Challenge)) return "bad-challenge";
        if (_store.GetWebDeviceCredential(session.DeviceId) is not { } stored || stored.CredentialId != credentialId
            || Base64Url.Decode(stored.PublicKeyCose, 8192) is not { } cose || CoseKey.FromCose(cose) is not { } key)
            return "bad-credential";

        var credential = new WebAuthnCredential(Base64Url.Decode(stored.CredentialId, 4096)!, key, (uint)Math.Clamp(stored.SignCount, 0, uint.MaxValue), stored.RpId);
        var verdict = WebAuthnVerifier.VerifyAssertion(credential, clientData, authData, sig, expected, origin, rpId);
        if (verdict.Error is not null) return verdict.Error;
        return _store.AdvanceWebDeviceCredential(session.DeviceId, stored.CredentialId, stored.SignCount, verdict.SignCount, _time.GetUtcNow().UtcDateTime)
            ? null : "sign-count";
    }

    /// <summary>
    /// <c>POST /api/scope/challenge</c>: a fresh challenge for turning ONE scope on for this device, from the device.
    /// Only <see cref="GrantableScopes"/>, and only a device the computer gave <c>approve</c>: that is the user having
    /// said this phone may approve things with their Face ID. Every other scope is turned on at the computer only.
    /// </summary>
    public ApprovalResult ScopeChallenge(DeviceSession session, string origin, string? scope) =>
        ScopeRefusal(session, scope) ?? NewChallenge(session, origin, "scope", nonce => ScopeChallengeBytes(nonce, session.DeviceId, scope!));

    /// <summary>
    /// <c>POST /api/scope/grant</c>: verifies the assertion against the challenge the request's own scope implies, then
    /// turns that scope on. <c>approve</c> is read again as the row is written, so one taken away at the computer in
    /// between grants nothing, and a scope the computer turns off later is not turned on again by an old answer.
    /// </summary>
    public ApprovalResult ScopeGrant(DeviceSession session, string origin, string? scope, string? credentialId, string? clientDataJson,
        string? authenticatorData, string? signature)
    {
        if (ScopeRefusal(session, scope) is { } refused) return refused;
        var no = Verify(session, origin, "scope", nonce => ScopeChallengeBytes(nonce, session.DeviceId, scope!),
            credentialId, clientDataJson, authenticatorData, signature);
        if (no is null && Grant?.Invoke(session.DeviceId, scope!) != true) no = "forbidden";
        if (no is not null)
        {
            DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} turning on {scope} refused ({no})");
            return ApprovalResult.Fail(no switch { "bad-request" => 400, "forbidden" => 403, _ => 401 }, no);
        }
        DiagnosticLog.Log($"[WebApprovals] {session.DeviceId} turned on {scope} for itself (user verified)");
        return ApprovalResult.Ok(new { granted = true, scope });
    }

    /// <summary>The bytes the authenticator signs over (as its challenge) for turning on one scope.</summary>
    internal static byte[] ScopeChallengeBytes(byte[] nonce, string deviceId, string scope) =>
        Bound(nonce, $"{ScopeDomain}\n{deviceId}\n{scope}");

    private static ApprovalResult? ScopeRefusal(DeviceSession session, string? scope)
    {
        if (!session.Scopes.Contains(DeviceGate.Approve)) return ApprovalResult.Fail(403, "forbidden");
        return GrantableScopes.Contains(scope, StringComparer.Ordinal) ? null : ApprovalResult.Fail(403, "not-grantable");
    }

    private static byte[] Bound(byte[] nonce, string what) => [.. nonce, .. SHA256.HashData(Encoding.UTF8.GetBytes(what))];

    /// <summary>The bytes the authenticator signs over (as its challenge) for one console prompt answer.</summary>
    internal static byte[] PromptChallengeBytes(byte[] nonce, string deviceId, string promptId) =>
        Bound(nonce, $"{PromptDomain}\n{deviceId}\n{promptId}");

    /// <summary>
    /// The checks every console prompt request makes first: the Full terminal scope, this computer's session server
    /// (a remote host's secret prompt is answered at that computer, as a remote host's consent is), a prompt id's shape.
    /// </summary>
    private static ApprovalResult? PromptRefusal(DeviceSession session, string? promptId, string? sessionManagerId)
    {
        if (!session.Scopes.Contains(DeviceGate.Terminal)) return ApprovalResult.Fail(403, "forbidden");
        if (!string.IsNullOrEmpty(sessionManagerId)) return ApprovalResult.Fail(403, "remote-host");
        if (promptId is not { Length: 32 } || !promptId.All(char.IsAsciiHexDigitLower)) return ApprovalResult.Fail(400, "bad-request");
        return null;
    }

    /// <summary>A prompt answer's values (strings by field name) or choices (indexes), bounded; null when malformed.</summary>
    internal static (Dictionary<string, string>? Values, List<int>? Choices)? PromptAnswerOf(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        Dictionary<string, string>? values = null;
        List<int>? choices = null;
        if (body.TryGetProperty("values", out var v) && v.ValueKind != JsonValueKind.Null)
        {
            if (v.ValueKind != JsonValueKind.Object) return null;
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in v.EnumerateObject())
            {
                if (values.Count >= MaxPromptFields || p.Name.Length is 0 or > 128 || p.Value.ValueKind != JsonValueKind.String
                    || p.Value.GetString()!.Length > MaxPromptValueChars) return null;
                values[p.Name] = p.Value.GetString()!;
            }
        }
        if (body.TryGetProperty("choices", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() > 64) return null;
            choices = [];
            foreach (var e in c.EnumerateArray())
            {
                if (!e.TryGetInt32(out var i)) return null;
                choices.Add(i);
            }
        }
        return values is null && choices is null ? null : (values, choices);
    }

    /// <summary>The bytes the authenticator signs over (as its challenge) for one answer.</summary>
    internal static byte[] ConsentChallengeBytes(byte[] nonce, string deviceId, string owner, string consentId, string decision) =>
        Bound(nonce, $"{ConsentDomain}\n{deviceId}\n{owner}\n{consentId}\n{decision}");

    /// <summary>The checks every consent request makes before anything else: scope, question, decision, host.</summary>
    private static ApprovalResult? Refusal(DeviceSession session, string? owner, string? consentId, string? decision, string? sessionManagerId)
    {
        if (!session.Scopes.Contains(DeviceGate.Approve)) return ApprovalResult.Fail(403, "forbidden");
        // DESIGN.md is silent on a remote host's consent: it stays answerable only at that computer.
        if (!string.IsNullOrEmpty(sessionManagerId)) return ApprovalResult.Fail(403, "remote-host");
        if (!IsCleanId(owner) || !IsCleanId(consentId) || decision is not ("allow" or "deny")) return ApprovalResult.Fail(400, "bad-request");
        // Only a UserConsent question: never another of the session server's (overuse, auto-continue), never an agent's.
        if (!consentId!.StartsWith(ConsentPrefix, StringComparison.Ordinal) || !consentId[ConsentPrefix.Length..].All(char.IsAsciiDigit)
            || consentId.Length == ConsentPrefix.Length)
            return ApprovalResult.Fail(403, "not-consent");
        return null;
    }

    private static bool IsCleanId(string? id) =>
        id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    /// <summary>Records an open challenge; false when the device (or everyone) has too many.</summary>
    private bool TryOpen(byte[] keyMaterial, Open open)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            foreach (var (k, v) in _open.ToArray()) if (v.ExpiresAt <= now) _open.Remove(k);
            var mine = _open.Where(o => o.Value.DeviceId == open.DeviceId).OrderBy(o => o.Value.ExpiresAt).ToList();
            for (var i = 0; i <= mine.Count - MaxOpenPerDevice; i++) _open.Remove(mine[i].Key);
            if (_open.Count >= MaxOpenTotal) return false;
            _open[Key(keyMaterial)] = open with { Challenge = open.Kind == "register" ? keyMaterial : null };
        }
        return true;
    }

    /// <summary>
    /// Takes (single use, whatever happens next) the open challenge clientDataJSON names, when it is this device's and
    /// of this kind. A consent challenge's key is its random part; the binding is checked by the caller.
    /// </summary>
    private Open? Take(byte[] clientData, string kind, string deviceId)
    {
        byte[]? challenge;
        try
        {
            using var doc = JsonDocument.Parse(clientData, new JsonDocumentOptions { MaxDepth = 4 });
            challenge = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("challenge", out var c)
                && c.ValueKind == JsonValueKind.String ? Base64Url.Decode(c.GetString()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
        if (challenge is null) return null;
        var bound = kind is "consent" or "prompt" or "scope";
        var keyMaterial = bound ? (challenge.Length == NonceBytes + 32 ? challenge[..NonceBytes] : null) : challenge;
        if (keyMaterial is null) return null;
        lock (_lock)
        {
            if (!_open.Remove(Key(keyMaterial), out var open)) return null;
            if (open.Kind != kind || open.DeviceId != deviceId) return null;
            return bound ? open with { Challenge = challenge } : open;
        }
    }

    /// <summary>The sweep: expired challenges and idle rate-limit keys.</summary>
    public void Sweep()
    {
        var now = _time.GetUtcNow();
        lock (_lock)
            foreach (var (k, v) in _open.ToArray()) if (v.ExpiresAt <= now) _open.Remove(k);
        _rate.Prune();
    }

    /// <summary>Drops every open challenge of a device (revoked).</summary>
    public void Forget(string deviceId)
    {
        lock (_lock)
            foreach (var (k, v) in _open.ToArray()) if (v.DeviceId == deviceId) _open.Remove(k);
    }

    internal int OpenCount { get { lock (_lock) return _open.Count; } }

    private static string Key(byte[] material) => Convert.ToHexString(SHA256.HashData(material));
}

/// <summary>
/// Relays a verified answer to this computer's session server as the remote window (<c>surface.action</c> with
/// <c>approvedBy: {deviceId, method: "webauthn"}</c>), over the web host's own local bridge.
/// </summary>
internal sealed class DaemonConsentRelay(Func<CancellationToken, Task<BeagleTerm.Pty.Transport.ISessionBridge>> bridge) : IConsentRelay
{
    public async Task<ConsentRelayResult> AnswerAsync(string ownerProcessId, string consentId, bool allow, string deviceId, CancellationToken ct)
    {
        var b = await bridge(ct).ConfigureAwait(false);
        var response = await b.SendRequestAsync("surface.action", WindowDeclaration.Remote.Into(new Dictionary<string, object?>
        {
            ["ownerProcessId"] = ownerProcessId,
            ["id"] = consentId,
            ["actionId"] = allow ? "allow" : "deny",
            ["approvedBy"] = new Dictionary<string, object?> { ["deviceId"] = deviceId, ["method"] = "webauthn" },
        }), ct).ConfigureAwait(false);
        if (response.Error is { } error)
        {
            var reason = error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
                && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return new ConsentRelayResult(false, reason ?? "unavailable");
        }
        return new ConsentRelayResult(true);
    }

    public async Task<ConsentRelayResult> AnswerPromptAsync(string promptId, IReadOnlyDictionary<string, string>? values,
        IReadOnlyList<int>? choices, string deviceId, CancellationToken ct)
    {
        var b = await bridge(ct).ConfigureAwait(false);
        var args = WindowDeclaration.Remote.Into(new Dictionary<string, object?>
        {
            ["promptId"] = promptId,
            ["device"] = true,
            ["approvedBy"] = new Dictionary<string, object?> { ["deviceId"] = deviceId, ["method"] = "webauthn" },
        });
        if (values is not null) args["values"] = values;
        if (choices is not null) args["choices"] = choices;
        var response = await b.SendRequestAsync("sm.promptAnswer", args, ct).ConfigureAwait(false);
        if (response.Error is { } error)
        {
            var reason = error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
                && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return new ConsentRelayResult(false, reason ?? "unavailable");
        }
        return new ConsentRelayResult(true);
    }
}
