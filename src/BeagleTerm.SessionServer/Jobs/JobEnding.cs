using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Jobs;

/// <summary>Every way a job can end. Each has a handler (<see cref="JobHandlers"/>): one added here does not build without it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobEnding>))]
internal enum JobEnding
{
    Passed,
    /// <summary>It ran and delivered its result, which is no good.</summary>
    Failed,
    Crashed,
    TimedOut,
    Cancelled,
    /// <summary>It makes room for more urgent work, or its server was replaced, and it runs again.</summary>
    TakenBack,
    OutOfMemory,
    /// <summary>Somebody killed it, and nobody says who.</summary>
    Killed,
    /// <summary>It went with its machine or server, or nobody saw how it ended.</summary>
    Lost,
    CouldNotStart,
    DiskFull,
}

internal static class JobEndings
{
    /// <summary>
    /// Which ending an outcome is. <paramref name="diskFull"/>: no room was left where it writes when it ended, which is then why it did
    /// not pass; what it says itself is as good as any other failure.
    /// </summary>
    public static JobEnding Of(RunOutcome outcome, bool diskFull = false) => (outcome.Outcome, outcome.Cause) switch
    {
        (RunOutcome.Passed, _) => JobEnding.Passed,
        (RunOutcome.Cancelled, _) => outcome.CancelledBy == RunOutcome.ByRelocated ? JobEnding.TakenBack : JobEnding.Cancelled,
        (RunOutcome.FailedVerdict, _) when diskFull => JobEnding.DiskFull,
        (RunOutcome.FailedVerdict, RunOutcome.Crashed) => JobEnding.Crashed,
        (RunOutcome.InfraFailed, "limit-max-time" or "limit-stall") => JobEnding.TimedOut,
        (RunOutcome.InfraFailed, "limit-mem") => JobEnding.OutOfMemory,
        (RunOutcome.InfraFailed, "limit-cpu" or "limit-culled") => JobEnding.Killed,
        (RunOutcome.InfraFailed, "lost") => JobEnding.Lost,
        (RunOutcome.InfraFailed, "no-room" or "queue-timeout" or "too-large" or "tool-missing" or "start-failed" or ProgramNeverRan.Cause) => JobEnding.CouldNotStart,
        (RunOutcome.Unknown, { } cause) when cause.StartsWith("killed", StringComparison.Ordinal) || cause.StartsWith("signal-", StringComparison.Ordinal) => JobEnding.Killed,
        (RunOutcome.FailedVerdict or RunOutcome.InfraFailed, _) => JobEnding.Failed,
        _ => JobEnding.Lost,
    };

    /// <summary><c>timed-out</c>.</summary>
    public static string Wire<T>(T value) where T : struct, Enum => JsonNamingPolicy.KebabCaseLower.ConvertName(value.ToString());
}
