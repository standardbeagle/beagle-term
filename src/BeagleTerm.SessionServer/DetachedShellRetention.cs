using System.Collections.Concurrent;
using System.Globalization;

namespace BeagleTerm.SessionServer;

/// <summary>
/// How long a detached shell that a user owns is kept, and the record of any that were not.
///
/// <para>
/// A session manager connected with a <c>sessionKey</c> is a user's shell: the GUI sends the
/// persisted process id of a desktop pane, so the manager IS that pane's runspace — its variables,
/// functions, environment and working directory, none of which the transcript can rebuild. The
/// abandonment sweep used to dispose it ten minutes after the GUI went away unless something was
/// running, which turned "close the laptop over lunch" into a silently empty shell. Such a manager
/// is now kept until it is explicitly shut down (<c>sm.stop</c>, <c>sm.disconnect</c>, a desktop
/// shutdown). Keyless managers (<c>uri:</c> index keys) are nobody's pane and keep the short
/// sweep.
/// </para>
///
/// <para>
/// A limit can still be set — <see cref="EnvVar"/>, in hours — for a host where an unbounded
/// number of idle runspaces is the worse failure. When it expires a shell, the loss is recorded
/// against the index key and reported on the next <c>sm.connect</c> under that key
/// (<c>shellExpired</c> in the reply, and a System entry on the new console's timeline), so a
/// fresh runspace is never presented as the one the user left.
/// </para>
/// </summary>
internal sealed class DetachedShellRetention
{
    /// <summary>Hours a detached, idle, user-owned shell is kept. Unset, empty, <c>0</c> or <c>off</c>: until shut down.</summary>
    public const string EnvVar = "BEAGLE_DETACHED_SHELL_RETENTION_HOURS";

    /// <summary>Most expiry records held for reporting; the oldest go first beyond this.</summary>
    internal const int MaxRecords = 256;

    private readonly ConcurrentDictionary<string, ShellExpiry> _expired = new(StringComparer.Ordinal);

    public DetachedShellRetention(TimeSpan? limit) => Limit = limit;

    /// <summary>Reads <see cref="EnvVar"/> once.</summary>
    public static DetachedShellRetention FromEnvironment()
        => new(ParseLimit(Environment.GetEnvironmentVariable(EnvVar)));

    /// <summary>
    /// The configured limit, or null to keep a user's shell until it is shut down. Settable as a
    /// test seam; production reads it once at daemon start.
    /// </summary>
    public TimeSpan? Limit { get; set; }

    /// <summary>
    /// Parses a retention in hours. Anything that is not a positive number means "no limit": a
    /// typo must never turn into a shorter retention than the user asked for.
    /// </summary>
    public static TimeSpan? ParseLimit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        if (text.Equals("off", StringComparison.OrdinalIgnoreCase)) return null;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)
            || double.IsNaN(hours) || double.IsInfinity(hours) || hours <= 0)
            return null;
        return TimeSpan.FromHours(Math.Min(hours, TimeSpan.MaxValue.TotalHours / 2));
    }

    /// <summary>
    /// Whether a user-owned shell detached at <paramref name="detachedAt"/> has outlived the
    /// configured limit at <paramref name="now"/>. Always false with no limit.
    /// </summary>
    public bool HasExpired(DateTime detachedAt, DateTime now)
        => Limit is { } limit && now - detachedAt >= limit;

    /// <summary>Records that the shell under <paramref name="indexKey"/> was disposed by the limit.</summary>
    public void RecordExpired(string indexKey, DateTime detachedAt, DateTime expiredAt)
    {
        _expired[indexKey] = new ShellExpiry(detachedAt, expiredAt, Limit ?? TimeSpan.Zero);
        while (_expired.Count > MaxRecords)
        {
            var oldest = _expired.MinBy(kv => kv.Value.ExpiredAt);
            if (oldest.Key is null) break;
            _expired.TryRemove(oldest);
        }
    }

    /// <summary>Removes and returns the expiry recorded for <paramref name="indexKey"/>, if any.</summary>
    public ShellExpiry? TakeExpired(string indexKey)
        => _expired.TryRemove(indexKey, out var expiry) ? expiry : null;

    /// <summary>Drops any expiry recorded for <paramref name="indexKey"/> (the user shut it down).</summary>
    public void Forget(string indexKey) => _expired.TryRemove(indexKey, out _);
}

/// <summary>A user-owned shell the retention limit disposed while nobody was attached.</summary>
internal sealed record ShellExpiry(DateTime DetachedAt, DateTime ExpiredAt, TimeSpan Limit);
