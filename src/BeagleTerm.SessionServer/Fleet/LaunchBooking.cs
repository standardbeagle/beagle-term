using BeagleTerm.SessionServer.Capabilities.Serve;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// Whether a launched command is long-lived — the one decision behind how it is booked in tman
/// (<see cref="FleetAllocations.WrapForQueue"/>). A long-lived launch never ends and is idle most of its life, so it is
/// booked as a service at a floor of nearly nothing (<c>--service --cores 0.05 --mem 64</c>), which tman raises from what
/// it measures; anything else is finite and keeps the booking tman measures for it. A served folder booked as a finite
/// run held 1 core and 1 GB of a 2-core queue for 35 hours, blocking builds behind it.
/// <para>
/// Long-lived is either declared by the starter — <c>process.spawn {longLived: true}</c>: <c>bctl op start --service</c>,
/// <c>bctl serve run</c> / serve_run, the add-on supervisor — or recognised without one: a static server or a serve-like
/// entry the detector offers for the folder (<see cref="ServeDetector.IsServer"/>). Every launch path asks here; no call
/// site decides its own booking.
/// </para>
/// <para>
/// A declaration skips tman's queue (a service never waits), so a build declared long-lived would start at once. It is
/// still booked at what tman measures for the command once it has history, and its provenance names who started it.
/// </para>
/// </summary>
internal static class LaunchBooking
{
    internal static bool IsLongLived(bool declared, string? cwd, string? program, IReadOnlyList<string>? args, ServeHost host) =>
        declared || ServeDetector.IsServer(cwd, program, args, host);
}
