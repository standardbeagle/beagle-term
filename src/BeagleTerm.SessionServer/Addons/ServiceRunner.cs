namespace BeagleTerm.SessionServer.Addons;

/// <summary>Whether a program on this host keeps services running itself.</summary>
internal enum RunnerMode
{
    /// <summary>No: the supervisor restarts them.</summary>
    None,
    /// <summary>Not heard yet. A copy of an earlier server's may run under it, so nothing is started now.</summary>
    Unknown,
    /// <summary>Yes: it starts a service again inside one run, and says what became of the run.</summary>
    Ready,
}

/// <summary>
/// tman, where it restarts services (<c>tman run --service --restart</c>): the supervisor decides when a run is started and
/// stopped, tman everything in between (docs/states/service-under-tman.md).
/// </summary>
internal interface IServiceRunner
{
    RunnerMode Mode { get; }
    /// <summary>The name a service's run has: this instance's, so two instances never meet.</summary>
    string RunName(string service);
    /// <summary>This host's service runs, those that ended in the last day too; null: no answer, which says nothing about what runs.</summary>
    Task<IReadOnlyList<ServiceRun>?> ListAsync(CancellationToken ct);
    /// <summary>Asks a run to stop and waits (bounded) for it; the program gets its grace first.</summary>
    Task StopAsync(string runId, CancellationToken ct);
}

/// <summary>One run of a service, as its runner tells it.</summary>
/// <param name="Name">The run's name (<see cref="IServiceRunner.RunName"/>).</param>
/// <param name="Live">It runs, or waits to start the program again.</param>
/// <param name="ExitCode">What an ended run answered; null when nobody saw it.</param>
/// <param name="Cut">It was ended from outside (a signal, a hard kill), not by its program or its rule.</param>
/// <param name="Supervised">Null for a run that was not asked to restart its program.</param>
internal sealed record ServiceRun(string Id, string Name, bool Live, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, int? ExitCode,
    bool CrashLoop, bool Cut, SupervisedRun? Supervised);

/// <param name="State">running, waiting-to-restart, stopping, recycling, crash-looping, stopped or ended.</param>
/// <param name="LastOutput">Not redacted: whoever shows or keeps it does that.</param>
internal sealed record SupervisedRun(string State, DateTimeOffset? RestartAt, int Crashes, DateTimeOffset? LastExitAt, int? LastExitCode, string? LastOutput);
