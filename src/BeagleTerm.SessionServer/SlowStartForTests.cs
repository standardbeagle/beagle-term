namespace BeagleTerm.SessionServer;

/// <summary>
/// E2E only: a machine too busy to start a session server quickly. <see cref="EnvVar"/> in the daemon's
/// environment names a file (an absolute path) that says how many milliseconds to add before the
/// server serves (<c>start=</c>), and how long after the server's start its first PowerShell sessions are ready
/// (<c>session=</c>: the cost is paid once per process, so later ones are not slowed). Read each time, so a spec can slow
/// down only the server that follows a crash.
/// </summary>
internal static class SlowStartForTests
{
    internal const string EnvVar = "BEAGLE_E2E_SLOW_START";

    internal static TimeSpan Start => Read("start");
    internal static TimeSpan Session
    {
        get
        {
            if (Read("session") is var wanted && wanted <= TimeSpan.Zero) return TimeSpan.Zero;
            var left = wanted - (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>The file the variable names, or null.</summary>
    internal static string? FileFrom(string? value) => Path.IsPathFullyQualified(value ?? "") ? value : null;

    private static TimeSpan Read(string key)
    {
        if (FileFrom(Environment.GetEnvironmentVariable(EnvVar)) is not { } file) return TimeSpan.Zero;
        try
        {
            var line = File.ReadLines(file).FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal));
            return line is not null && int.TryParse(line.AsSpan(key.Length + 1), out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        }
        catch (IOException) { return TimeSpan.Zero; }
    }
}
