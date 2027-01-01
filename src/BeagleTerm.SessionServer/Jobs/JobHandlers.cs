namespace BeagleTerm.SessionServer.Jobs;

/// <summary>What is done with the output of a job that ended one way. Whatever is not kept is removed.</summary>
/// <param name="ForRepair">It failed: the end of its screen, its logs, test reports and crash files are kept for whoever repairs it.</param>
/// <param name="Declared">What the job itself said it wants kept is.</param>
internal sealed record EndingHandler(bool ForRepair, bool Declared);

/// <summary>One handler for each <see cref="JobEnding"/>. All are required, so a set with one missing does not build.</summary>
internal sealed record JobHandlers
{
    public required EndingHandler Passed { get; init; }
    public required EndingHandler Failed { get; init; }
    public required EndingHandler Crashed { get; init; }
    public required EndingHandler TimedOut { get; init; }
    public required EndingHandler Cancelled { get; init; }
    public required EndingHandler TakenBack { get; init; }
    public required EndingHandler OutOfMemory { get; init; }
    public required EndingHandler Killed { get; init; }
    public required EndingHandler Lost { get; init; }
    public required EndingHandler CouldNotStart { get; init; }
    public required EndingHandler DiskFull { get; init; }

    private static readonly EndingHandler Repair = new(ForRepair: true, Declared: true);
    private static readonly EndingHandler Result = new(ForRepair: false, Declared: true);
    private static readonly EndingHandler Nothing = new(ForRepair: false, Declared: false);

    public static JobHandlers Default { get; } = new()
    {
        Passed = Result,
        Failed = Repair,
        Crashed = Repair,
        TimedOut = Repair,
        Cancelled = Nothing,
        TakenBack = Nothing, // it runs again and makes it anew
        OutOfMemory = Repair,
        Killed = Repair,
        Lost = Repair,
        CouldNotStart = Repair,
        DiskFull = Repair,
    };

    public EndingHandler For(JobEnding ending) => ending switch
    {
        JobEnding.Passed => Passed,
        JobEnding.Failed => Failed,
        JobEnding.Crashed => Crashed,
        JobEnding.TimedOut => TimedOut,
        JobEnding.Cancelled => Cancelled,
        JobEnding.TakenBack => TakenBack,
        JobEnding.OutOfMemory => OutOfMemory,
        JobEnding.Killed => Killed,
        JobEnding.Lost => Lost,
        JobEnding.CouldNotStart => CouldNotStart,
        JobEnding.DiskFull => DiskFull,
        _ => throw new ArgumentOutOfRangeException(nameof(ending), ending, "an ending without a handler"),
    };
}
