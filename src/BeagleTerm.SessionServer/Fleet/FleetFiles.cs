namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What the fleet's files (leases, resources, run history) share about how they are written.</summary>
internal static class FleetFiles
{
    /// <summary>
    /// Where this process stages a new copy of <paramref name="path"/> before renaming it over the file. Each writer
    /// serialises its own saves, but two daemons write the same files for a moment during a live upgrade (the outgoing
    /// one has not exited when the incoming one starts), and with one shared <c>.tmp</c> name one could truncate the
    /// other's stage mid-write and rename it over the file: a torn file, which the next start reads as empty (leases)
    /// or sets aside (run history). Each process stages under its own name.
    /// </summary>
    public static string StagePath(string path) =>
        path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
}
