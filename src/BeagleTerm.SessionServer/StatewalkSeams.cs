#if STATEWALK_SEAMS
namespace BeagleTerm.SessionServer;

/// <summary>
/// Pause points for the statewalk driver's concurrency models (tests/Statewalk/models/*-race.kdl). Each call
/// site names one atomic step of a handler, the place where another thread can run between two of them, and
/// the driver parks the thread that reaches an armed point until it says go — so an interleaving the models
/// name happens exactly, every time, with no load and no sleeps.
///
/// <para>
/// This file, and every call to it (each inside <c>#if STATEWALK_SEAMS</c>), exists only in the
/// <c>Statewalk</c> build configuration (BeagleTerm.SessionServer.csproj). Debug, Release and every package
/// contain neither the type nor a disabled check; StatewalkSeamsAbsentTests and scripts/verify-package.ps1
/// fail if either ever appears.
/// </para>
/// </summary>
internal static class StatewalkSeams
{
    /// <summary>Called on the thread that reached <c>point</c>; it may block that thread. Set by the driver.</summary>
    public static Action<string>? Reached { get; set; }

    public static void At(string point) => Reached?.Invoke(point);
}
#endif
