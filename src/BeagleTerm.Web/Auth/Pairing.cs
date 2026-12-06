using BeagleTerm.App;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Store;

namespace BeagleTerm.Web.Auth;

/// <summary>Asks the user whether a new device may pair (the session server's approval card).</summary>
internal interface IDeviceApprover
{
    /// <summary>
    /// <c>allowed</c>, <c>denied</c>, <c>no-answer</c>, <c>busy</c> (too many cards open) or <c>unavailable</c>
    /// (the session server could not be asked). Anything but <c>allowed</c> is a refusal.
    /// </summary>
    Task<DeviceApproval> AskAsync(string label, string fingerprint, CancellationToken ct);
}

/// <summary>
/// The user's answer to a new device: the outcome word, and whether they also gave it the Full terminal scope
/// (typing into plain shells) or the approve scope (consent cards with Face ID / a fingerprint) on the card. Each is
/// off unless the user ticked it; meaningless unless allowed.
/// </summary>
internal readonly record struct DeviceApproval(string Outcome, bool FullTerminal = false, bool Approve = false)
{
    public static implicit operator DeviceApproval(string outcome) => new(outcome);
}

/// <summary>The outcome of <c>POST /api/pair</c>.</summary>
internal readonly record struct PairStart(int Status, string? Error, string? PairingId = null, string? Fingerprint = null,
    DateTimeOffset ExpiresAt = default, TimeSpan RetryAfter = default);

/// <summary>What <c>POST /api/pair/status</c> reports.</summary>
internal readonly record struct PairState(string State, string? DeviceId = null, IReadOnlyList<string>? Scopes = null);

/// <summary>
/// One-time pairing codes and the pairings they start (docs/design/web-client/W3-contract.md §2.1). Everything
/// here is in memory and bounded: at most <see cref="MaxCodes"/> unexpired codes, <see cref="MaxWaiting"/>
/// pairings waiting for the user, <see cref="MaxSettled"/> settled ones kept for their status. A code is 128
/// random bits, lives <see cref="CodeLifetime"/>, allows <see cref="MaxAttempts"/> pairings and is consumed by
/// the one that is approved. Codes are held by their SHA-256, never in the clear, and never logged.
/// </summary>
internal sealed class Pairing
{
    public const int MaxCodes = 8;
    public const int MaxWaiting = 4;
    public const int MaxSettled = 32;
    public const int MaxAttempts = 3;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ApprovalWindow = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan SettledRetention = TimeSpan.FromMinutes(5);
    public static readonly IReadOnlyList<string> DefaultScopes = [DeviceGate.Observe, DeviceGate.Respond];

    private readonly SessionStore _store;
    private readonly IDeviceApprover _approver;
    private readonly TimeProvider _time;
    private readonly RateLimiter _perPeer;
    private readonly RateLimiter _overall;
    private readonly object _lock = new();
    private readonly Dictionary<string, Code> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Entry> _pairings = new(StringComparer.Ordinal);

    private sealed class Code(DateTimeOffset expiresAt)
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public int Attempts;
        public bool Waiting;
        public bool Used;
    }

    private sealed class Entry(string codeHash, DateTimeOffset expiresAt)
    {
        public string CodeHash { get; } = codeHash;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public volatile string State = "pending";
        public string? DeviceId;
        public IReadOnlyList<string> Scopes = DefaultScopes;
        public DateTimeOffset? SettledAt;
        public Task Done = Task.CompletedTask;
    }

    public Pairing(SessionStore store, IDeviceApprover approver, TimeProvider time)
    {
        _store = store;
        _approver = approver;
        _time = time;
        _perPeer = new RateLimiter(5, TimeSpan.FromMinutes(1), time);
        _overall = new RateLimiter(30, TimeSpan.FromMinutes(1), time);
    }

    /// <summary>A fresh code (26 lowercase Crockford characters), or null when <see cref="MaxCodes"/> are unexpired.</summary>
    public (string Code, DateTimeOffset ExpiresAt)? CreateCode()
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            PruneCodes(now);
            if (_codes.Count >= MaxCodes) return null;
            var code = Crockford.Random(16);
            var expires = now + CodeLifetime;
            _codes[Hash(code)] = new Code(expires);
            return (code, expires);
        }
    }

    /// <summary><c>POST /api/pair</c>. <paramref name="peer"/> is only a rate-limit key.</summary>
    public PairStart Start(string? code, DeviceKey? key, string? label, string peer)
    {
        if (!_perPeer.TryTake(peer, out var wait) || !_overall.TryTake("*", out wait))
            return new PairStart(429, "rate-limited", RetryAfter: wait);
        var cleanLabel = CleanLabel(label);
        if (code is null || key is null || cleanLabel is null || !Crockford.IsLowercase(code, 26))
            return code is not null && key is not null && cleanLabel is not null
                ? new PairStart(403, "bad-code")
                : new PairStart(400, "bad-request");

        var now = _time.GetUtcNow();
        var codeHash = Hash(code);
        Entry entry;
        string pairingId;
        lock (_lock)
        {
            PruneCodes(now);
            if (!_codes.TryGetValue(codeHash, out var c) || c.Used || c.Attempts >= MaxAttempts)
                return new PairStart(403, "bad-code");
            if (c.Waiting) return new PairStart(409, "busy");
            if (_pairings.Values.Count(p => p.State == "pending") >= MaxWaiting) return new PairStart(409, "busy");
            if (_store.ListWebDevices().Count(d => d.IsActive) >= SessionStore.MaxActiveWebDevices)
                return new PairStart(503, "too-many-devices");
            c.Attempts++;
            c.Waiting = true;
            PruneSettled(now);
            pairingId = Base64Url.Encode(RandomNumberGenerator.GetBytes(16));
            entry = new Entry(codeHash, now + ApprovalWindow);
            _pairings[pairingId] = entry;
        }

        var fingerprint = key.Fingerprint;
        entry.Done = Task.Run(() => ApproveAsync(entry, key, cleanLabel, fingerprint));
        return new PairStart(201, null, pairingId, fingerprint, entry.ExpiresAt);
    }

    private async Task ApproveAsync(Entry entry, DeviceKey key, string label, string fingerprint)
    {
        string outcome;
        var fullTerminal = false;
        var approve = false;
        try
        {
            using var cts = new CancellationTokenSource(ApprovalWindow + TimeSpan.FromSeconds(10), _time);
            var approval = await _approver.AskAsync(label, fingerprint, cts.Token).ConfigureAwait(false);
            outcome = approval.Outcome;
            fullTerminal = approval.FullTerminal;
            approve = approval.Approve;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebPairing] approval could not be asked: {ex.GetType().Name}");
            outcome = "unavailable";
        }

        string state = outcome switch { "allowed" => "approved", "no-answer" => "expired", _ => "denied" };
        string? deviceId = null;
        IReadOnlyList<string> scopes = state != "approved" ? DefaultScopes
            : [.. DefaultScopes, .. fullTerminal ? new[] { DeviceGate.Terminal } : [], .. approve ? new[] { DeviceGate.Approve } : []];
        if (state == "approved")
        {
            var now = _time.GetUtcNow().UtcDateTime;
            deviceId = "d_" + Crockford.Random(16);
            var device = new WebDevice(deviceId, label, key.Canonical, fingerprint, scopes, now, now, null, null);
            if (!_store.AddWebDevice(device))
            {
                state = "denied";
                deviceId = null;
            }
        }
        DiagnosticLog.Log($"[WebPairing] pairing {state}{(deviceId is null ? "" : " as " + deviceId)}");

        lock (_lock)
        {
            if (_codes.TryGetValue(entry.CodeHash, out var c))
            {
                c.Waiting = false;
                if (state == "approved") c.Used = true;
            }
            entry.DeviceId = deviceId;
            entry.Scopes = scopes;
            entry.SettledAt = _time.GetUtcNow();
            entry.State = state;
        }
    }

    /// <summary><c>POST /api/pair/status</c>; null for an id that is unknown (or settled and forgotten).</summary>
    public PairState? Status(string? pairingId)
    {
        if (pairingId is null || pairingId.Length > 64 || !_pairings.TryGetValue(pairingId, out var e)) return null;
        lock (_lock)
        {
            return e.State == "approved"
                ? new PairState("approved", e.DeviceId, e.Scopes)
                : new PairState(e.State);
        }
    }

    /// <summary>The sweep: expired codes, and settled pairings past their retention.</summary>
    public void Sweep()
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            PruneCodes(now);
            PruneSettled(now);
        }
        _perPeer.Prune();
        _overall.Prune();
    }

    /// <summary>Test seam: waits for every approval in flight.</summary>
    internal Task WhenSettled() => Task.WhenAll(_pairings.Values.Select(p => p.Done));

    internal int CodeCount { get { lock (_lock) return _codes.Count; } }
    internal int PairingCount => _pairings.Count;

    private void PruneCodes(DateTimeOffset now)
    {
        foreach (var (hash, c) in _codes.ToArray())
            if (!c.Waiting && (c.ExpiresAt <= now || c.Used || c.Attempts >= MaxAttempts)) _codes.Remove(hash);
    }

    private void PruneSettled(DateTimeOffset now)
    {
        foreach (var (id, e) in _pairings.ToArray())
            if (e.SettledAt is { } at && now - at >= SettledRetention) _pairings.TryRemove(id, out _);
        // Oldest settled first, past the cap.
        var settled = _pairings.Where(p => p.Value.SettledAt is not null).OrderBy(p => p.Value.SettledAt).ToList();
        for (var i = 0; i < settled.Count - MaxSettled; i++) _pairings.TryRemove(settled[i].Key, out _);
    }

    private static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    /// <summary>1–40 characters, control characters and markup removed; null when nothing is left.</summary>
    internal static string? CleanLabel(string? label)
    {
        if (label is null) return null;
        var t = new string(label.Where(c => !char.IsControl(c) && c is not ('<' or '>' or '*' or '_' or '`' or '[' or ']')).ToArray()).Trim();
        if (t.Length > 40) t = t[..40].TrimEnd();
        return t.Length == 0 ? null : t;
    }
}
