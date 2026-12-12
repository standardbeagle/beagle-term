namespace BeagleTerm.Telemetry;

/// <summary>
/// Turns exact numbers into the coarse ranges the schema allows (<c>count</c>, <c>duration</c>). An
/// exact count of a day's sessions, or an exact startup time, says more about one machine than a
/// range does, and nothing we want to learn needs the exact figure.
/// </summary>
public static class Buckets
{
    /// <summary>A count as a range; null for zero or less (zero is never sent).</summary>
    public static string? Count(long n) => n switch
    {
        <= 0 => null,
        1 => "1",
        < 5 => "2-4",
        < 10 => "5-9",
        < 25 => "10-24",
        < 100 => "25-99",
        _ => "100+",
    };

    /// <summary>A duration as a range.</summary>
    public static string Duration(TimeSpan d)
    {
        var ms = d.TotalMilliseconds;
        if (double.IsNaN(ms) || ms < 250) return "<250ms";
        if (ms < 1000) return "250ms-1s";
        if (ms < 2000) return "1-2s";
        if (ms < 5000) return "2-5s";
        if (ms < 10_000) return "5-10s";
        if (ms < 30_000) return "10-30s";
        return "30s+";
    }
}
