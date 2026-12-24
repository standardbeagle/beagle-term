namespace BeagleTerm.Telemetry;

/// <summary>
/// The one switch for usage statistics as a feature of the product. While <see cref="Available"/> is
/// false a packaged build never asks, never shows the setting, and counts, stores and sends nothing,
/// in the window (<c>TelemetryPolicy</c>) and in the session server (<c>TelemetryRpcHandler</c>) alike.
/// An answer an earlier build stored is left exactly as it is, and is not acted on.
///
/// <para>
/// A constant of the build on purpose: no environment variable, setting or file turns it on. Development
/// builds can still run the consent flow with <c>BEAGLE_TELEMETRY=dry-run</c>, which never uses the network.
/// </para>
/// </summary>
public static class UsageStatistics
{
    public static readonly bool Available = false;
}
