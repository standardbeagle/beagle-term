using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

internal sealed partial class FleetAllocations
{
    /// <summary>How the run that <see cref="WrapForQueue"/> gave this label ended, by tman's own record; null when tman does not say.</summary>
    public Task<RunOutcome?> EndOfRunAsync(string label, CancellationToken ct) => TmanRunEnd.OfAsync(label, ct);
}

/// <summary>How a run of this host's tman ended, as tman has it on record: it knows of the limits it set and of the kernel's.</summary>
internal static class TmanRunEnd
{
    private static readonly TimeSpan Within = TimeSpan.FromSeconds(20);

    /// <param name="label">The run's <c>btop</c> label (<see cref="FleetAllocations.WrapForQueue"/>).</param>
    /// <returns>Null when tman does not say within a moment.</returns>
    public static async Task<RunOutcome?> OfAsync(string label, CancellationToken ct)
    {
        TmanRunListing? listing = null;
        var read = await TmanExec.StreamAsync(new LocalTmanTransport(Environment.MachineName), ["ls", "--all", "--json"],
            async (stdout, c) => listing = await TmanListingReader.ReadAsync(stdout, c).ConfigureAwait(false), Within, Within, ct).ConfigureAwait(false);
        if (listing is null) ServerLog.Log($"fleet: tman did not say how a run ended ({(read.TimedOut ? "no answer in time" : $"exit {read.ExitCode}")})");
        return listing?.Finished.FirstOrDefault(r => r.Labels.GetValueOrDefault("btop") == label)?.Outcome;
    }
}
