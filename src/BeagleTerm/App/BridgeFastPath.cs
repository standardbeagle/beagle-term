namespace BeagleTerm.App;

/// <summary>
/// The switch for the bridge→frontend fast path: one parse per daemon line in
/// <c>SessionBridge</c>, and the hot output notifications written straight into their frontend
/// frame by <c>BridgeNotificationRouter</c> instead of being re-parsed into a dictionary and
/// serialized again. Both halves send what the slow path sends (pinned by
/// <c>BridgeFastPathEquivalenceTests</c>); the switch exists so a field regression on the output
/// path can be bisected without a rebuild: <c>BEAGLE_BRIDGE_FASTPATH=off</c> puts both back on the
/// original code.
/// </summary>
internal static class BridgeFastPath
{
    internal const string EnvVar = "BEAGLE_BRIDGE_FASTPATH";

    /// <summary>Read once, at first use. Components take an explicit override for tests.</summary>
    internal static bool Enabled { get; } = !IsOff(Environment.GetEnvironmentVariable(EnvVar));

    internal static bool IsOff(string? value) =>
        value is not null
        && (value.Equals("off", StringComparison.OrdinalIgnoreCase)
            || value.Equals("0", StringComparison.Ordinal)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase));
}
