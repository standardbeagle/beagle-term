using System.Text;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The values output is redacted for, as bytes, and what each one is replaced with. Immutable: the
/// lease cache builds a new one whenever what it holds changes, and a stream's redactor notices by
/// reference.
/// </summary>
internal sealed class RedactionSet
{
    public static RedactionSet Empty { get; } = new([]);

    internal readonly (byte[] Needle, byte[] Replacement)[] Patterns;
    internal readonly int LongestNeedle;

    private RedactionSet((byte[] Needle, byte[] Replacement)[] patterns)
    {
        Patterns = patterns;
        LongestNeedle = patterns.Length == 0 ? 0 : patterns.Max(p => p.Needle.Length);
    }

    public bool IsEmpty => Patterns.Length == 0;

    /// <summary>
    /// The plain value and its URL-encoded form, for every lease long enough to redact safely
    /// (<see cref="SecretRules.MinRedactedLength"/>). Longest first, so a value that contains another
    /// is replaced whole.
    /// </summary>
    public static RedactionSet From(IEnumerable<SecretLease> leases)
    {
        var patterns = new List<(byte[], byte[])>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lease in leases)
        {
            if (lease.Value.Length < SecretRules.MinRedactedLength) continue;
            var replacement = Encoding.UTF8.GetBytes($"‹secret:{lease.Name}›");
            foreach (var form in new[] { lease.Value, Uri.EscapeDataString(lease.Value) })
                if (seen.Add(form)) patterns.Add((Encoding.UTF8.GetBytes(form), replacement));
        }
        return patterns.Count == 0
            ? Empty
            : new RedactionSet([.. patterns.OrderByDescending(p => p.Item1.Length)]);
    }
}

/// <summary>
/// Replaces held secret values in ONE output stream before the ring, the screen and the transcript see
/// it (SPEC §7.1). Stateful, because a value can be split across two reads: a chunk's tail that is the
/// start of a value (<see cref="MinHeldPrefix"/> bytes or more) is held back and joined to the next
/// chunk, or released by <see cref="Flush"/> when no next chunk comes. Not thread-safe — the caller
/// serialises (the pump's lock).
/// </summary>
/// <remarks>
/// Defence in depth, not a guarantee: a program that transforms a value before printing it is not
/// caught, and a split that leaves fewer than <see cref="MinHeldPrefix"/> bytes of the value in the
/// first chunk shows those bytes. Holding every byte that could begin a value would hold an
/// interactive echo on every keystroke.
/// </remarks>
internal sealed class SecretRedactor
{
    /// <summary>The shortest chunk tail worth holding back as a possible start of a value.</summary>
    internal const int MinHeldPrefix = 4;

    private byte[] _held = [];

    /// <summary>Whether bytes are being held for the next chunk.</summary>
    public bool HasHeld => _held.Length > 0;

    /// <summary>
    /// The bytes of <paramref name="chunk"/> (after anything held) to pass on, redacted; may hold a
    /// tail back. Returns <paramref name="chunk"/> itself, allocation-free, when there is nothing to
    /// redact and nothing held.
    /// </summary>
    public ReadOnlySpan<byte> Process(RedactionSet set, ReadOnlySpan<byte> chunk)
    {
        if (set.IsEmpty)
        {
            if (_held.Length == 0) return chunk;
            var joined = Concat(_held, chunk);
            _held = [];
            return joined;
        }

        var data = _held.Length == 0 ? chunk : Concat(_held, chunk);
        _held = [];
        var output = Replace(set, data, out var changed);
        ReadOnlySpan<byte> result = changed ? output : data;

        var hold = HeldTailLength(set, result);
        if (hold > 0)
        {
            _held = result[^hold..].ToArray();
            result = result[..^hold];
        }
        return result;
    }

    /// <summary>Releases what is held (no next chunk came), redacting it on its own.</summary>
    public byte[] Flush(RedactionSet set)
    {
        if (_held.Length == 0) return [];
        var held = _held;
        _held = [];
        var output = Replace(set, held, out var changed);
        return changed ? output : held;
    }

    private static byte[] Replace(RedactionSet set, ReadOnlySpan<byte> data, out bool changed)
    {
        changed = false;
        if (data.Length == 0) return [];
        byte[]? current = null;
        foreach (var (needle, replacement) in set.Patterns)
        {
            ReadOnlySpan<byte> source = current ?? data;
            var at = source.IndexOf(needle);
            if (at < 0) continue;
            var sb = new List<byte>(source.Length);
            while (at >= 0)
            {
                sb.AddRange(source[..at]);
                sb.AddRange(replacement);
                source = source[(at + needle.Length)..];
                at = source.IndexOf(needle);
            }
            sb.AddRange(source);
            current = [.. sb];
            changed = true;
        }
        return current ?? [];
    }

    /// <summary>The longest suffix (≥ <see cref="MinHeldPrefix"/>) of <paramref name="data"/> that begins some value.</summary>
    private static int HeldTailLength(RedactionSet set, ReadOnlySpan<byte> data)
    {
        var max = Math.Min(data.Length, set.LongestNeedle - 1);
        for (var len = max; len >= MinHeldPrefix; len--)
        {
            var tail = data[^len..];
            foreach (var (needle, _) in set.Patterns)
                if (needle.Length > len && needle.AsSpan(0, len).SequenceEqual(tail)) return len;
        }
        return 0;
    }

    private static byte[] Concat(byte[] a, ReadOnlySpan<byte> b)
    {
        var result = new byte[a.Length + b.Length];
        a.CopyTo(result, 0);
        b.CopyTo(result.AsSpan(a.Length));
        return result;
    }
}
