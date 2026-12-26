using System.Numerics;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The one redaction of process tokens (<see cref="EnvVar"/>) in anything a terminal or a command shows.
///
/// <para>
/// A token is a terminal's identity (AGENTS.md, Security requirement 6), and a program can print its own:
/// <c>env</c>, <c>echo $BEAGLE_PROCESS_TOKEN</c>, a crash dump of its environment. Every path that sends
/// output out of the daemon goes through here, at two points and no others:
/// </para>
/// <list type="bullet">
/// <item>where output ENTERS the daemon — a PTY's or pipe's bytes in <see cref="Secrets.SecretRedactor"/>
/// (before the ring, the screen, the transcript and every observer see them), a runspace's strings in
/// <see cref="Secrets.SecretText"/> (before the console timeline, its notifications and <c>sm.getHistory</c>);</item>
/// <item>where a screen's text is READ OUT (<see cref="PtyScreen"/>: <c>process.preview</c>, <c>process.watch</c>,
/// an operation's tail, the activity prompt line), which also catches a token the stream could not see
/// whole — one drawn in pieces by cursor moves or split by colour changes, or wrapped across rows.</item>
/// </list>
/// <para>
/// Only LIVE tokens (issued, not yet revoked) are matched. A token-shaped string that is not one — a
/// revoked token, another daemon's, a hash, a key — is left alone: masking every 43-character base64url
/// run would mangle real output, and a token that no longer resolves proves nothing to anyone.
/// </para>
/// <para>
/// Cost is linear in the text and independent of how many tokens are live: a token is a run of 43
/// base64url characters, so the scan samples one position in every 43 and only looks closer where a
/// sample lands in such a run; a run 43 or longer (rare in terminal output) is checked by an 8-character
/// key lookup per position.
/// </para>
/// </summary>
internal static partial class ProcessTokens
{
    /// <summary>What a live token is replaced with.</summary>
    public const string Placeholder = "[beagle-process-token]";

    /// <summary>The length of every token: 32 random bytes as unpadded base64url.</summary>
    internal const int TokenChars = 43;

    /// <summary>The placeholder padded to a token's width, for a screen row, where columns must not move.</summary>
    private static readonly string s_screenMask = Placeholder.PadRight(TokenChars);

    private static readonly byte[] s_placeholderUtf8 = Encoding.UTF8.GetBytes(Placeholder);

    private static readonly bool[] s_tokenChar = BuildTokenChars();

    private static bool[] BuildTokenChars()
    {
        var table = new bool[128];
        foreach (var c in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") table[c] = true;
        return table;
    }

    /// <summary>The live tokens, indexed for the scan. Immutable; replaced whole when a token is issued or revoked.</summary>
    private sealed class Matcher
    {
        public static readonly Matcher Empty = new([]);

        private readonly Dictionary<ulong, string[]> _byKey8 = new();
        private readonly Dictionary<uint, string[]> _byKey4 = new();

        public Matcher(IEnumerable<string> tokens)
        {
            foreach (var token in tokens)
            {
                if (token.Length != TokenChars) continue;
                Add(_byKey8, Key8(token.AsSpan()), token);
                Add(_byKey4, Key4(token.AsSpan()), token);
            }
        }

        public bool IsEmpty => _byKey8.Count == 0;

        public bool Has(string token) =>
            token.Length == TokenChars && _byKey8.TryGetValue(Key8(token.AsSpan()), out var all) && all.Contains(token);

        /// <summary>Whether <paramref name="window"/> (exactly <see cref="TokenChars"/> long) is a live token.</summary>
        public bool Matches<T>(ReadOnlySpan<T> window) where T : unmanaged, IBinaryInteger<T>
        {
            if (!_byKey8.TryGetValue(Key8(window), out var candidates)) return false;
            foreach (var token in candidates)
                if (SameChars(window, token)) return true;
            return false;
        }

        /// <summary>Whether some live token begins with <paramref name="prefix"/> (4 to 42 characters).</summary>
        public bool IsPrefix<T>(ReadOnlySpan<T> prefix) where T : unmanaged, IBinaryInteger<T>
        {
            if (!_byKey4.TryGetValue(Key4(prefix), out var candidates)) return false;
            foreach (var token in candidates)
                if (SameChars(prefix, token)) return true;
            return false;
        }

        private static void Add<TKey>(Dictionary<TKey, string[]> map, TKey key, string token) where TKey : notnull =>
            map[key] = map.TryGetValue(key, out var existing) ? [.. existing, token] : [token];
    }

    private static readonly object s_matcherGate = new();
    private static Matcher s_matcher = Matcher.Empty;

    /// <summary>Whether any token is live — when none is, every redaction here returns its input untouched.</summary>
    internal static bool AnyLive => !Volatile.Read(ref s_matcher).IsEmpty;

    private static void TrackLive(string token)
    {
        if (Volatile.Read(ref s_matcher).Has(token)) return;
        Rebuild();
    }

    private static void UntrackLive() => Rebuild();

    // Under one lock and from the map as it is NOW, so the last rebuild always reflects every issue and
    // revoke that preceded it, whatever order two threads arrive in.
    private static void Rebuild()
    {
        lock (s_matcherGate) Volatile.Write(ref s_matcher, new Matcher(s_processByToken.Keys.Concat(s_processByQuestionToken.Keys)));
    }

    // ---- strings: a runspace's output, a screen's rows -------------------------------------------------

    /// <summary><paramref name="text"/> with every live token replaced by <see cref="Placeholder"/>; the same instance when none.</summary>
    public static string Redact(string text)
    {
        var m = Volatile.Read(ref s_matcher);
        if (m.IsEmpty || text.Length < TokenChars) return text;
        if (FindAll(m, text.AsSpan()) is not { } hits) return text;
        var sb = new StringBuilder(text.Length);
        var last = 0;
        foreach (var at in hits)
        {
            sb.Append(text, last, at - last).Append(Placeholder);
            last = at + TokenChars;
        }
        return sb.Append(text, last, text.Length - last).ToString();
    }

    /// <summary>Where <paramref name="text"/> has live tokens, each <see cref="TokenChars"/> long.</summary>
    internal static IReadOnlyList<int> LiveIn(ReadOnlySpan<char> text)
    {
        var m = Volatile.Read(ref s_matcher);
        return m.IsEmpty || text.Length < TokenChars ? [] : FindAll(m, text) ?? [];
    }

    /// <summary>Whether <paramref name="text"/> carries a live token.</summary>
    public static bool ContainsLive(ReadOnlySpan<char> text)
    {
        var m = Volatile.Read(ref s_matcher);
        return !m.IsEmpty && text.Length >= TokenChars && FindAll(m, text) is not null;
    }

    /// <summary>
    /// Masks every live token in <paramref name="text"/> in place with the placeholder padded to the token's
    /// width, so a screen row keeps its columns. True when anything was masked.
    /// </summary>
    internal static bool MaskInPlace(Span<char> text)
    {
        var m = Volatile.Read(ref s_matcher);
        if (m.IsEmpty || text.Length < TokenChars) return false;
        if (FindAll(m, (ReadOnlySpan<char>)text) is not { } hits) return false;
        foreach (var at in hits) s_screenMask.AsSpan().CopyTo(text[at..]);
        return true;
    }

    // ---- bytes: one PTY or pipe stream (Secrets.SecretRedactor) -------------------------------------------

    /// <summary><paramref name="data"/> with every live token replaced, or null when it holds none.</summary>
    internal static byte[]? RedactBytes(ReadOnlySpan<byte> data)
    {
        var m = Volatile.Read(ref s_matcher);
        if (m.IsEmpty || data.Length < TokenChars) return null;
        if (FindAll(m, data) is not { } hits) return null;
        var output = new byte[data.Length + hits.Count * (s_placeholderUtf8.Length - TokenChars)];
        int from = 0, to = 0;
        foreach (var at in hits)
        {
            data[from..at].CopyTo(output.AsSpan(to));
            to += at - from;
            s_placeholderUtf8.CopyTo(output.AsSpan(to));
            to += s_placeholderUtf8.Length;
            from = at + TokenChars;
        }
        data[from..].CopyTo(output.AsSpan(to));
        return output;
    }

    /// <summary>
    /// How many bytes at the end of <paramref name="data"/> are the start of a live token (at least
    /// <paramref name="minimum"/>), to be held back until the next read completes it; 0 for none.
    /// </summary>
    internal static int HeldTailLength(ReadOnlySpan<byte> data, int minimum)
    {
        var m = Volatile.Read(ref s_matcher);
        if (m.IsEmpty) return 0;
        var runStart = data.Length;
        while (runStart > 0 && data.Length - runStart < TokenChars - 1 && IsTokenChar(data[runStart - 1])) runStart--;
        for (var at = runStart; data.Length - at >= minimum; at++)
            if (m.IsPrefix(data[at..])) return data.Length - at;
        return 0;
    }

    /// <summary>
    /// When the end of the output already released (<paramref name="released"/>, its trailing token
    /// characters, at most 42) began a live token that <paramref name="data"/> completes, how many leading
    /// bytes of <paramref name="data"/> are the rest of it; 0 for none. A token split by a read whose first
    /// part was too short to hold back still loses everything after those few characters.
    /// </summary>
    internal static int ContinuationLength(ReadOnlySpan<byte> released, ReadOnlySpan<byte> data)
    {
        var m = Volatile.Read(ref s_matcher);
        if (m.IsEmpty || released.IsEmpty) return 0;
        Span<byte> window = stackalloc byte[TokenChars];
        for (var at = 0; at < released.Length; at++)
        {
            var head = released.Length - at;
            var need = TokenChars - head;
            if (need <= 0 || need > data.Length) continue;
            var rest = data[..need];
            if (rest.IndexOfAnyExcept(TokenCharBytes) >= 0) continue;
            released[at..].CopyTo(window);
            rest.CopyTo(window[head..]);
            if (m.Matches((ReadOnlySpan<byte>)window)) return need;
        }
        return 0;
    }

    /// <summary>The trailing token characters of <paramref name="data"/>, at most 42 — the context <see cref="ContinuationLength"/> reads.</summary>
    internal static ReadOnlySpan<byte> TrailingRun(ReadOnlySpan<byte> data)
    {
        var start = data.Length;
        while (start > 0 && data.Length - start < TokenChars - 1 && IsTokenChar(data[start - 1])) start--;
        return data[start..];
    }

    internal static readonly System.Buffers.SearchValues<byte> TokenCharBytes =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"u8);

    // ---- the scan -------------------------------------------------------------------------------------

    /// <summary>
    /// The start of every live token in <paramref name="s"/>, left to right, non-overlapping; null for none.
    /// Every window of <see cref="TokenChars"/> holds exactly one sample position (every 43rd), so a sample
    /// that is not a token character rules out every token through it, and the scan touches about one
    /// character in 43 of ordinary text.
    /// </summary>
    private static List<int>? FindAll<T>(Matcher m, ReadOnlySpan<T> s) where T : unmanaged, IBinaryInteger<T>
    {
        List<int>? hits = null;
        var q = TokenChars - 1;
        while (q < s.Length)
        {
            ScanProbesForTest++;
            if (!IsTokenChar(s[q]))
            {
                q += TokenChars;
                continue;
            }
            var a = q;
            while (a > 0 && IsTokenChar(s[a - 1])) a--;
            var b = q + 1;
            while (b < s.Length && IsTokenChar(s[b])) b++;
            for (var p = a; p + TokenChars <= b;)
            {
                ScanProbesForTest++;
                if (m.Matches(s.Slice(p, TokenChars)))
                {
                    (hits ??= []).Add(p);
                    p += TokenChars;
                }
                else p++;
            }
            // s[b] ends the run, so the next token starts after it and covers b + 43.
            q = b + TokenChars;
        }
        return hits;
    }

    /// <summary>Test seam: positions the scan has looked at on this thread (samples and window lookups).</summary>
    [ThreadStatic] internal static long ScanProbesForTest;

    internal static bool IsTokenChar<T>(T c) where T : unmanaged, IBinaryInteger<T>
    {
        var v = uint.CreateTruncating(c);
        return v < 128 && s_tokenChar[v];
    }

    private static ulong Key8<T>(ReadOnlySpan<T> s) where T : unmanaged, IBinaryInteger<T>
    {
        ulong key = 0;
        for (var i = 0; i < 8; i++) key = (key << 8) | (byte)uint.CreateTruncating(s[i]);
        return key;
    }

    private static uint Key4<T>(ReadOnlySpan<T> s) where T : unmanaged, IBinaryInteger<T>
    {
        uint key = 0;
        for (var i = 0; i < 4; i++) key = (key << 8) | (byte)uint.CreateTruncating(s[i]);
        return key;
    }

    private static bool SameChars<T>(ReadOnlySpan<T> s, string token) where T : unmanaged, IBinaryInteger<T>
    {
        if (s.Length > token.Length) return false;
        for (var i = 0; i < s.Length; i++)
            if (uint.CreateTruncating(s[i]) != token[i]) return false;
        return true;
    }
}
