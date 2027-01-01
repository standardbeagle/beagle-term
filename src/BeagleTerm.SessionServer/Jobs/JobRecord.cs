using System.Text.Json.Serialization;
using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Jobs;

[JsonConverter(typeof(JsonStringEnumConverter<JobPhase>))]
internal enum JobPhase
{
    Running,
    /// <summary>It has ended, and its handler is at work or about to be tried again.</summary>
    Ending,
    /// <summary>Its handler is done: what is kept is with the record, and nothing else is left.</summary>
    Settled,
    /// <summary>Its handler failed each time. Something is left, and that is our fault.</summary>
    Stuck,
}

/// <param name="Name">By its path in the job's result.</param>
internal sealed record KeptFile(string Name, long Bytes);

/// <summary>
/// A job (an operation started as one) from before it starts until nobody needs its output any more, as it is on disk. Never its
/// command line, which can hold a password.
/// </summary>
/// <param name="Name">The program's name.</param>
/// <param name="Folder">Its own temporary folder.</param>
/// <param name="By">The server whose job it is: that one sees it end.</param>
internal sealed record JobRecord(string ProcessId, string Name, string Cwd, string Folder, DateTimeOffset StartedAt, ProcessIdentity By)
{
    public JobDeclaration Output { get; init; } = JobDeclaration.None;
    /// <summary>The label of the tman run it is in, which says why it was ended; null when it is in none.</summary>
    public string? TmanRun { get; init; }

    public JobPhase Phase { get; init; }
    public JobEnding? Ending { get; init; }
    public RunOutcome? Outcome { get; init; }
    /// <summary>How its operation ended (<see cref="OperationStore.States"/>), with the two below, to answer for it after a restart.</summary>
    public string? State { get; init; }
    public int? ExitCode { get; init; }
    public OperationStore.Cut? Cut { get; init; }
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>How often its handler has failed.</summary>
    public int Tries { get; init; }
    public string? Problem { get; init; }
    public IReadOnlyList<KeptFile> Kept { get; init; } = [];
    /// <summary>How many files were to be kept and were too large for it.</summary>
    public int LeftOut { get; init; }

    /// <summary>The one place that says what may follow what.</summary>
    public JobRecord To(JobPhase next) => (Phase, next) switch
    {
        (JobPhase.Running, JobPhase.Ending) or
        (JobPhase.Ending, JobPhase.Ending or JobPhase.Settled or JobPhase.Stuck) or
        (JobPhase.Stuck, JobPhase.Ending) => this with { Phase = next },
        _ => throw new InvalidOperationException($"a job that is {Phase} can't become {next}"),
    };

    private const string FolderPrefix = "bj-";

    /// <summary>A name for the temporary folder of a job: short, for the sockets in it.</summary>
    public static string NewFolderName() => FolderPrefix + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Whether it can be one that <see cref="JobKeeper"/> wrote. What is removed goes by it, so a damaged one counts as none.</summary>
    [JsonIgnore]
    public bool AddsUp =>
        Name is not null && By is not null && Output is { Keep: not null, Remove: not null } && Kept is not null
        && Cwd is not null && Path.IsPathFullyQualified(Cwd)
        && Folder is not null && Path.IsPathFullyQualified(Folder) && Path.GetFileName(Folder) is { Length: 11 } name
        && name.StartsWith(FolderPrefix, StringComparison.Ordinal) && name[FolderPrefix.Length..].All(char.IsAsciiHexDigitLower)
        && (Ending is null || Enum.IsDefined(Ending.Value)) && Tries >= 0
        && Phase switch
        {
            JobPhase.Running => true,
            JobPhase.Ending => Outcome is not null && Tries < JobKeeper.Tries.Count,
            JobPhase.Settled or JobPhase.Stuck => Outcome is not null && Ending is not null,
            _ => false,
        };

    [JsonIgnore] public bool Open => Phase is JobPhase.Running or JobPhase.Ending;
    [JsonIgnore] public long KeptBytes => Kept.Sum(f => f.Bytes);
}
