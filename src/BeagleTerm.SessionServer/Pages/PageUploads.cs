using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.SessionServer.Pages;

/// <summary>
/// Whole HTML pages on their way to the panel (docs/features/surfaces.md, Pages). A page with pictures is larger than one
/// request should be: a request that long holds up everything behind it on the same connection. So a program sends the
/// page in parts (<c>page.begin</c>, <c>page.part</c>) and then names the finished upload in its post
/// (<c>surface.post</c>, <c>surface.update</c>, <c>post.post</c>: <c>page</c>).
/// <para>
/// An upload belongs to the connection that began it, is checked against the size and SHA-256 declared at the start, and is
/// used once. Every bound is checked before memory is taken for it. An upload nobody finished or used goes when its
/// connection does, or after <see cref="IdleLimit"/>.
/// </para>
/// </summary>
internal sealed class PageUploads(TimeProvider? time = null)
{
    /// <summary>The largest page the panel takes, pictures included.</summary>
    internal const int MaxPageBytes = 16 * 1024 * 1024;
    /// <summary>The most bytes in one part.</summary>
    internal const int MaxPartBytes = 256 * 1024;
    internal const int MaxPerClient = 2;
    /// <summary>Declared bytes of every upload under way or not used yet.</summary>
    internal const long MaxStagedBytes = 64L * 1024 * 1024;
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(1);

    internal sealed record Refusal(string Message, string Reason);

    private sealed class Upload(string client, int bytes, string sha256, long now)
    {
        public readonly string Client = client;
        public readonly string Sha256 = sha256;
        public readonly byte[] Data = new byte[bytes];
        public int Received;
        public string? Html;
        public long Touched = now;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Dictionary<string, Upload> _uploads = new(StringComparer.Ordinal);

    internal static string Megabytes(long bytes) => bytes < 1024 * 1024
        ? $"{Math.Max(1, (bytes + 1023) / 1024)} KB"
        : (bytes / (1024.0 * 1024)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB";

    internal static string HashOf(byte[] utf8) => Convert.ToHexString(SHA256.HashData(utf8)).ToLowerInvariant();

    public (string? Id, Refusal? Refused) Begin(string client, long bytes, string? sha256)
    {
        if (bytes <= 0) return (null, new("The page is empty", "bad-page"));
        if (bytes > MaxPageBytes)
            return (null, new($"The page is {Megabytes(bytes)}; the panel takes up to {Megabytes(MaxPageBytes)}, pictures included. "
                + "Save its pictures smaller (WebP or JPEG at the size shown), or split it into two pages.", "too-large"));
        if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigitLower))
            return (null, new("'sha256' must be the page's SHA-256 in lower-case hex", "bad-page"));
        lock (_lock)
        {
            PruneLocked();
            if (_uploads.Values.Count(u => u.Client == client) >= MaxPerClient)
                return (null, new($"This connection already sends {MaxPerClient} pages; finish one first", "too-many"));
            if (_uploads.Values.Sum(u => (long)u.Data.Length) + bytes > MaxStagedBytes)
                return (null, new("Too many pages are being sent to this host at once; try again in a moment", "busy"));
            var id = "pg-" + Guid.NewGuid().ToString("N");
            _uploads[id] = new Upload(client, (int)bytes, sha256, _time.GetTimestamp());
            return (id, null);
        }
    }

    /// <summary>Adds the next part. Parts come in order; <paramref name="data"/> is the part in base64.</summary>
    public (int Received, bool Done, Refusal? Refused) Part(string client, string? id, long offset, string? data)
    {
        if (data is null || data.Length > (MaxPartBytes + 2) / 3 * 4)
            return (0, false, new($"A part holds up to {Megabytes(MaxPartBytes)}, in base64", "bad-part"));
        lock (_lock)
        {
            PruneLocked();
            if (id is null || !_uploads.TryGetValue(id, out var u) || u.Client != client) return (0, false, Unknown);
            if (u.Html is not null || offset != u.Received)
                return (u.Received, false, new($"The next part starts at {u.Received}", "bad-offset"));
            if (!Convert.TryFromBase64String(data, u.Data.AsSpan(u.Received), out var written) || written == 0)
                return (u.Received, false, new("The part is not base64, or runs past the size declared", "bad-part"));
            u.Received = u.Received + written;
            u.Touched = _time.GetTimestamp();
            if (u.Received < u.Data.Length) return (u.Received, false, null);
            if (HashOf(u.Data) != u.Sha256)
            {
                _uploads.Remove(id);
                return (u.Received, false, new("The page changed on the way (its SHA-256 differs); send it again", "bad-page"));
            }
            try { u.Html = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(u.Data); }
            catch (DecoderFallbackException) { }
            if (u.Html is null || u.Html.Contains('\0'))
            {
                _uploads.Remove(id);
                return (u.Received, false, new("The page is not UTF-8 text", "bad-page"));
            }
            return (u.Received, true, null);
        }
    }

    /// <summary>The finished page, or why there is none. It stays until <see cref="Used"/>, so a post refused for another reason can be sent again.</summary>
    public (string? Html, Refusal? Refused) Finished(string client, string? id)
    {
        lock (_lock)
        {
            PruneLocked();
            if (id is null || !_uploads.TryGetValue(id, out var u) || u.Client != client) return (null, Unknown);
            return u.Html is { } html ? (html, null)
                : (null, new($"Only {u.Received} of {u.Data.Length} bytes of the page have arrived", "unfinished"));
        }
    }

    public void Used(string? id) { lock (_lock) if (id is not null) _uploads.Remove(id); }

    public void ClientGone(string client)
    {
        lock (_lock)
            foreach (var id in _uploads.Where(x => x.Value.Client == client).Select(x => x.Key).ToList()) _uploads.Remove(id);
    }

    internal int CountForTest { get { lock (_lock) return _uploads.Count; } }

    private static readonly Refusal Unknown = new("No such page upload; begin it again", "no-upload");

    private void PruneLocked()
    {
        foreach (var id in _uploads.Where(x => _time.GetElapsedTime(x.Value.Touched) > IdleLimit).Select(x => x.Key).ToList())
            _uploads.Remove(id);
    }
}
