using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The commands that wait for a run that holds room of its own in a machine's queue, queued or running, so the agent that waits for one
/// costs no place twice (backlog DESIGN.md §5.2). A run that joins no queue holds none, and is not one of them.
/// </summary>
internal static class BookedRunWaits
{
    internal static readonly IReadOnlyList<KnownWait> All =
    [
        new("a fleet run", a => BacklogWaitRule.Program(a) == "fleet-run" && Before(a) is { } own && !own.Contains("--unbooked-ok")),
        new("a tman run", IsTmanRun),
    ];

    /// <summary>tman's own commands. Any other first word names an alias to run.</summary>
    private static readonly HashSet<string> TmanCommands = new(StringComparer.Ordinal)
    {
        "list", "ls", "kill", "clean", "storage", "status", "init", "hold", "release", "watch", "queue", "predict", "prio", "start-now", "probe",
        "hook", "help", "version",
    };

    private static bool IsTmanRun(IReadOnlyList<string> args)
    {
        if (BacklogWaitRule.Program(args) != "tman" || args.Count < 2 || args[1].StartsWith('-') || TmanCommands.Contains(args[1])) return false;
        var own = Before(args) ?? args;
        return !own.Contains("--no-queue") && !own.Contains("--service");
    }

    /// <summary>The runner's own words: those before the command it is given, or null when it is given none.</summary>
    private static IReadOnlyList<string>? Before(IReadOnlyList<string> args)
    {
        for (var i = 1; i < args.Count; i++)
            if (args[i] == "--") return [.. args.Take(i)];
        return null;
    }
}
