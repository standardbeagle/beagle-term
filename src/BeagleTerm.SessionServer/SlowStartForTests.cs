namespace BeagleTerm.SessionServer;

/// <summary>
/// E2E only: a machine too busy to start a session server quickly. With <see cref="EnvVar"/>=1 in the daemon's
/// environment, the file <see cref="FileName"/> in the temp directory says how many milliseconds to add before the
/// server serves (<c>start=</c>) and to each PowerShell session it builds (<c>session=</c>). Read each time, so a spec
/// can slow down only the server that follows a crash.
/// </summary>
internal static class SlowStartForTests
{
    internal const string EnvVar = "BEAGLE_E2E_SLOW_START";
    internal const string FileName = "beagle-e2e-slow-start";

    internal static TimeSpan Start => Read("start");
    internal static TimeSpan Session => Read("session");

    private static TimeSpan Read(string key)
    {
        if (Environment.GetEnvironmentVariable(EnvVar) != "1") return TimeSpan.Zero;
        try
        {
            var line = File.ReadLines(Path.Combine(Path.GetTempPath(), FileName)).FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal));
            return line is not null && int.TryParse(line.AsSpan(key.Length + 1), out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;
        }
        catch (IOException) { return TimeSpan.Zero; }
    }
}
