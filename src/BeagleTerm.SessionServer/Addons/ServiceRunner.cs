namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// tman, where it restarts services (<c>tman run --service --restart</c>): the supervisor decides when a run is started and
/// stopped, tman everything in between (docs/states/service-under-tman.md).
/// </summary>
internal interface IServiceRunner
{
    /// <summary>Whether a service started now is restarted by it. Once it has said so it stands: no answer takes nothing back.</summary>
    bool Restarts { get; }
    /// <summary>It answered a listing and can restart, and only its first poll is still out: a start waits that moment for it.</summary>
    bool RestartsSoon { get; }
    /// <summary>Whether it also recycles one started now by the rules it is given (<see cref="RecycleRules"/>).</summary>
    bool Recycles { get; }
    /// <summary>Whether a program started now goes under it: false for one that is started directly (it books its own work, or is an agent).</summary>
    bool Takes(string command, IReadOnlyList<string> args);
    /// <summary>This host has no tman now. A run it was given may live all the same, so only the user's own start goes past that.</summary>
    bool Missing { get; }
    /// <summary>The name a service's run has: this instance's, so two instances never meet.</summary>
    string RunName(string service);
    /// <summary>This host's service runs, those that ended in the last day too; null: no answer, which says nothing about what runs.</summary>
    Task<IReadOnlyList<ServiceRun>?> ListAsync(CancellationToken ct);
    /// <summary>Asks a run to stop and waits (bounded) for it; the program gets its grace first. False when that was not done.</summary>
    Task<bool> StopAsync(string runId, CancellationToken ct);
}

/// <summary>One run of a service, as its runner tells it.</summary>
/// <param name="Name">The run's name (<see cref="IServiceRunner.RunName"/>).</param>
/// <param name="Live">It runs, or waits to start the program again.</param>
/// <param name="ExitCode">What an ended run answered; null when nobody saw it.</param>
/// <param name="Cut">It was ended from outside (a signal, a hard kill), not by its program or its rule.</param>
/// <param name="CopyStartedAt">When the program was last started; null while it is the first copy, or that is not said.</param>
/// <param name="Supervised">Null for a run that was not asked to restart its program.</param>
internal sealed record ServiceRun(string Id, string Name, bool Live, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, int? ExitCode,
    bool CrashLoop, bool Cut, SupervisedRun? Supervised, DateTimeOffset? CopyStartedAt = null);

/// <param name="State">running, waiting-to-restart, stopping, recycling, crash-looping, stopped or ended.</param>
/// <param name="LastOutput">Not redacted: whoever shows or keeps it does that. So is <paramref name="LastExitReason"/>.</param>
internal sealed record SupervisedRun(string State, DateTimeOffset? RestartAt, int Crashes, DateTimeOffset? LastExitAt, int? LastExitCode, string? LastOutput,
    string? LastExitReason = null, int Recycles = 0, Recycled? LastRecycle = null, ServiceLeak? Leak = null)
{
    /// <summary>The last copy did not fail: it was ended to be started anew. tman writes both with one time.</summary>
    public bool WasRecycled => LastRecycle is { } r && r.At == LastExitAt;
}
