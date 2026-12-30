using BeagleTerm.SessionServer.Containers;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>This host's live runs and holds, as tman lists them, for the duty that stops idle containers (<see cref="ContainerIdleStop.LiveRuns"/>).</summary>
internal static class TmanLiveRuns
{
    /// <summary>
    /// Null when they can't be read, and also when tman does not start: a service's PATH may lack it where the terminals' has it,
    /// so "no tman" is no proof that nothing runs. Only a container that names a run or a repository waits on this.
    /// </summary>
    public static async Task<IReadOnlyList<LiveRun>?> ReadAsync(CancellationToken ct)
    {
        var local = new LocalTmanTransport(Environment.MachineName);
        var r = await TmanExec.RunAsync(local, ["ls", "--json"], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        return r is { ExitCode: 0, TimedOut: false, StartFailed: false } && TmanJson.ParseLs(r.Stdout) is { } runs
            ? [.. runs.Select(e => new LiveRun(e.Id, e.Labels, e.RunnerPid))]
            : null;
    }
}
