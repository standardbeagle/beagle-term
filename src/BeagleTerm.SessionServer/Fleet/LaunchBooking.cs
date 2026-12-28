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
/// <c>bctl serve run</c> / serve_run, the add-on supervisor (<c>launch: "addon"</c>, always) — or recognised without one: a static server or a serve-like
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
    /// <summary>
    /// A long-lived launch's own booking, for a starter that runs one copy under a stable name — the add-on supervisor
    /// (<c>launch: "addon"</c>): tman's <c>--name … --replace</c> ends a copy an earlier server left under tman, and the
    /// floor is the add-on's configured one. Null fields keep the defaults. With a restart rule tman starts the program again
    /// itself, and a live run of the name is left alone: tman refuses a second one.
    /// </summary>
    internal sealed record Service(string Name, double? Cores, int? MemoryMb, string? Restart = null, Addons.RecycleRules? Recycle = null)
    {
        private static readonly System.Text.RegularExpressions.Regex NamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,47}\z");

        /// <summary>The tman run name, scoped to this daemon's instance so two instances never replace each other's.</summary>
        internal string RunName(string instance) => $"beagleterm-{instance}-{Name}";

        /// <summary>
        /// From a spawn's <c>service</c> object; null when absent or out of bounds (then the defaults apply). The bounds are
        /// the add-on's (<see cref="Addons.AddonEntry.CoresInBounds"/>), which addons.kdl and addon.add refuse outside.
        /// </summary>
        internal static Service? From(System.Text.Json.JsonElement? value)
        {
            if (value is not { ValueKind: System.Text.Json.JsonValueKind.Object } v) return null;
            if (!v.TryGetProperty("name", out var n) || n.GetString() is not { } name || !NamePattern.IsMatch(name)) return null;
            double? cores = v.TryGetProperty("cores", out var c) && c.TryGetDouble(out var cd) && Addons.AddonEntry.CoresInBounds(cd) ? cd : null;
            int? mem = v.TryGetProperty("mem", out var m) && m.TryGetInt32(out var mi) && Addons.AddonEntry.MemoryInBounds(mi) ? mi : null;
            var restart = v.TryGetProperty("restart", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String && Addons.RestartRules.IsValid(r.GetString()) ? r.GetString() : null;
            var recycle = v.TryGetProperty("recycle", out var y) ? Addons.RecycleRules.Read(y).Rules : null;
            return new Service(name, cores, mem, restart, recycle);
        }
    }

    internal static bool IsLongLived(bool declared, string? cwd, string? program, IReadOnlyList<string>? args, ServeHost host) =>
        declared || ServeDetector.IsServer(cwd, program, args, host);
}
