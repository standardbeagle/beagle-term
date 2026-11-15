namespace BeagleTerm.PowerShell;

/// <summary>
/// Process-wide facts about this process's PowerShell hosts: how many are alive, and when the
/// SDK last proved it works.
///
/// <para>
/// <see cref="LiveHosts"/> is reported by the daemon's <c>health</c>: a host is a runspace plus
/// its imported modules — tens of MB — and a count that only climbs is a leak read off a number.
/// <see cref="LastEvidenceTicks"/> is what lets the daemon's readiness probe stand down: a host
/// that just finished construction, or a pipeline that just completed, is stronger evidence the
/// SDK is healthy than a throwaway runspace opened on a timer, and opening that runspace every
/// few seconds was a measurable share of an idle daemon's allocation.
/// </para>
/// </summary>
public static class PowerShellActivity
{
    private static long _liveHosts;
    private static long _lastEvidenceTicks;

    /// <summary>Hosts constructed successfully and not yet disposed.</summary>
    public static long LiveHosts => Interlocked.Read(ref _liveHosts);

    /// <summary>
    /// <see cref="Environment.TickCount64"/> at the last positive evidence — a host constructed or a
    /// pipeline completed — or 0 when there has been none in this process.
    /// </summary>
    public static long LastEvidenceTicks => Interlocked.Read(ref _lastEvidenceTicks);

    /// <summary>
    /// <see cref="Environment.TickCount64"/> at the last host that finished construction, or 0. The
    /// narrower half of <see cref="LastEvidenceTicks"/>: a pipeline completing on a runspace built
    /// long ago says nothing about whether a NEW one can be built, so only this can show that a
    /// failed readiness probe has recovered.
    /// </summary>
    public static long LastConstructionTicks => Interlocked.Read(ref _lastConstructionTicks);

    private static long _lastConstructionTicks;

    internal static void HostConstructed()
    {
        Interlocked.Increment(ref _liveHosts);
        var now = Environment.TickCount64;
        Interlocked.Exchange(ref _lastEvidenceTicks, now);
        Interlocked.Exchange(ref _lastConstructionTicks, now);
    }

    internal static void HostDisposed() => Interlocked.Decrement(ref _liveHosts);

    /// <summary>A pipeline ran to completion (its own errors included: the engine worked).</summary>
    internal static void PipelineCompleted() => NoteEvidence();

    private static void NoteEvidence() => Interlocked.Exchange(ref _lastEvidenceTicks, Environment.TickCount64);
}
