namespace BeagleTerm.Motion;

/// <summary>
/// How much the window may move. The page sets <c>data-motion</c> on its root from
/// this and every indicator styles by it; nothing in the page asks the OS or decides.
/// </summary>
internal enum MotionTier
{
    /// <summary>Rings turn while activity flows; everything animates as designed.</summary>
    Full = 0,
    /// <summary>Lit, never moving: a working ring holds its arc still, spinners stop. Colour still says the state.</summary>
    Calm = 1,
    /// <summary>No animation at all: rings become still state icons, told apart by shape as well as colour.</summary>
    Static = 2,
}

/// <summary>The user's Settings → Appearance → Motion. Their choice wins over every fact.</summary>
internal enum MotionPreference
{
    Auto,
    Always,
    Never,
}

/// <summary>How hot the machine says it is (macOS <c>NSProcessInfo.thermalState</c>); unknown elsewhere.</summary>
internal enum ThermalLevel
{
    Nominal,
    Fair,
    Serious,
    Critical,
}

/// <summary>
/// What the host knows about the machine right now, each null when it cannot tell (a platform without the API, a read
/// that failed). Unknown is never read as the bad case: a desktop with no battery is not "on battery".
/// </summary>
internal sealed record MotionFacts(
    bool? OnBattery = null,
    int? BatteryPercent = null,
    bool? PowerSaver = null,
    double? CpuPercent = null,
    double? CpuPressure = null,
    ThermalLevel? Thermal = null,
    bool? RemoteSession = null,
    bool? OsAnimationsOff = null)
{
    public static readonly MotionFacts None = new();
}

/// <summary>What the page alone can say: the user's setting and <c>prefers-reduced-motion</c>.</summary>
internal sealed record MotionPageFacts(MotionPreference Preference = MotionPreference.Auto, bool ReducedMotion = false);

internal static class MotionTierWire
{
    public static string Name(MotionTier tier) => tier switch
    {
        MotionTier.Calm => "calm",
        MotionTier.Static => "static",
        _ => "full",
    };

    public static MotionPreference ParsePreference(string? value) => value switch
    {
        "always" => MotionPreference.Always,
        "never" => MotionPreference.Never,
        _ => MotionPreference.Auto,
    };
}
