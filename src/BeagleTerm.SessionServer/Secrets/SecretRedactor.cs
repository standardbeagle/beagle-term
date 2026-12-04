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

    // The trailing token characters of what was last released (at most 42), so a process token whose
    // first few characters went out in one read is still caught in the next (ProcessTokens.ContinuationLength).
    private readonly byte[] _released = new byte[ProcessTokens.TokenChars - 1];
    private int _releasedLength;

    /// <summary>Whether bytes are being held for the next chunk.</summary>
    public bool HasHeld => _held.Length > 0;

    /// <summary>
    /// The bytes of <paramref name="chunk"/> (after anything held) to pass on, redacted; may hold a
    /// tail back. Returns <paramref name="chunk"/> itself, allocation-free, when there is nothing to
    /// redact and nothing held. Live process tokens (<see cref="ProcessTokens"/>) are replaced here too,
    /// in the same pass: this is where a terminal's output enters the daemon, so it is the one place
    /// that covers the ring, the screen, a pipe's transcript and every observer at once.
    /// </summary>
    public ReadOnlySpan<byte> Process(RedactionSet set, ReadOnlySpan<byte> chunk)
    {
        var tokens = ProcessTokens.AnyLive;
        if (set.IsEmpty && !tokens)
        {
            _releasedLength = 0;
            if (_held.Length == 0) return chunk;
            var joined = Concat(_held, chunk);
            _held = [];
            return joined;
        }

        var data = _held.Length == 0 ? chunk : Concat(_held, chunk);
        _held = [];
        ReadOnlySpan<byte> result = data;
        if (!set.IsEmpty)
        {
            var output = Replace(set, data, out var changed);
            if (changed) result = output;
        }

        if (tokens) result = RedactTokens(result);
        var hold = HeldTailLength(set, result);
        if (tokens) hold = Math.Max(hold, ProcessTokens.HeldTailLength(result, MinHeldPrefix));
        if (hold > 0)
        {
            _held = result[^hold..].ToArray();
            result = result[..^hold];
        }
        Remember(result);
        return result;
    }

    /// <summary>Releases what is held (no next chunk came), redacting it on its own.</summary>
    public byte[] Flush(RedactionSet set)
    {
        if (_held.Length == 0) return [];
        var held = _held;
        _held = [];
        var output = Replace(set, held, out var changed);
        var result = RedactTokens(changed ? output : held).ToArray();
        Remember(result);
        return result;
    }

    /// <summary>Live process tokens replaced, including the rest of one the previous release began.</summary>
    private ReadOnlySpan<byte> RedactTokens(ReadOnlySpan<byte> data)
    {
        var continued = ProcessTokens.ContinuationLength(_released.AsSpan(0, _releasedLength), data);
        if (continued > 0) data = Concat(Encoding.UTF8.GetBytes(ProcessTokens.Placeholder), data[continued..]);
        return ProcessTokens.RedactBytes(data) is { } redacted ? redacted : data;
    }

    private void Remember(ReadOnlySpan<byte> released)
    {
        if (released.IsEmpty) return;
        var run = ProcessTokens.TrailingRun(released);
        if (run.Length == released.Length && _releasedLength + run.Length <= _released.Length)
        {
            // The whole release continues the previous run (a token arriving a few bytes at a time).
            run.CopyTo(_released.AsSpan(_releasedLength));
            _releasedLength += run.Length;
            return;
        }
        if (run.Length == released.Length)
        {
            // Still one run, now longer than a token's head can be: keep its last 42 bytes.
            var keep = _released.Length;
            var combined = Concat(_released.AsSpan(0, _releasedLength).ToArray(), run);
            combined.AsSpan(combined.Length - keep).CopyTo(_released);
            _releasedLength = keep;
            return;
        }
        run.CopyTo(_released);
        _releasedLength = run.Length;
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
        if (set.IsEmpty) return 0;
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
