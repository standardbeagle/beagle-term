namespace XTerm;

/// <summary>
/// Where the emulator's notes about sequences it does not handle go ("Unknown OSC sequence: 7501").
/// Off by default: <see cref="Sink"/> is null and nothing is formatted. These were
/// <c>Debug.WriteLine</c>, which a Debug build on Linux and macOS sends to syslog when no debugger is
/// attached (about 680 journal lines a test run of the host app); the host decides now whether and
/// where they are written. Local divergence from the fork (see README, "Local modifications").
/// </summary>
public static class XTermTrace
{
    /// <summary>Receives each note. Null (the default): notes are dropped without being formatted, since callers write
    /// <c>XTermTrace.Sink?.Invoke($"...")</c> and a null-conditional call evaluates no argument.</summary>
    public static Action<string>? Sink { get; set; }
}
