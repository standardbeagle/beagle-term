namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The user's own <c>agy</c>, for when the Claude account would run out. It reads the copy of the code and nothing else (<see cref="ReadOnlyAgy"/>).
/// </summary>
/// <param name="leading">Arguments before the CLI's own: the script, when the executable is its interpreter.</param>
internal sealed class AgyPlanWriter(string executable, TimeProvider? time = null, string[]? leading = null) : IPlanWriter
{
    internal const string Model = "gemini-4-neon-high";
    internal const string AgentName = "beagle-planner";
    private readonly ReadOnlyAgy _agy = new(executable, "backlog plan", "planning agent", leading);

    /// <summary>Null, said once in the log, on a host where it can't be used.</summary>
    internal static AgyPlanWriter? Detect()
    {
        var (path, why) = ReadOnlyAgy.Find();
        ServerLog.Log($"backlog: when the Claude account is short, plans are {(path is not null ? $"written by agy ({Model})" : $"not written ({why})")}");
        return path is null ? null : new AgyPlanWriter(path);
    }

    public async Task<PlanAnswer> WriteAsync(PlanRequest request, string folder, string commit, CancellationToken ct)
    {
        var (text, why, use, begun) = await AskAsync(folder, ClaudePlanWriter.SystemPrompt, ClaudePlanWriter.Question(request), ct, request.Pictures?.Folder).ConfigureAwait(false);
        if (text is null) return new(null, why, use, begun);
        var (plan, problem) = ClaudePlanWriter.Read(text, commit, (time ?? TimeProvider.System).GetUtcNow().UtcDateTime, Model);
        return new(plan, problem, use);
    }

    public async Task<OverviewAnswer> LookOverAsync(OverviewRequest request, string folder, CancellationToken ct)
    {
        var (text, why, use, begun) = await AskAsync(folder, BacklogOverview.SystemPrompt, BacklogOverview.Question(request), ct).ConfigureAwait(false);
        if (text is null) return new(null, why, use, begun);
        var notes = BacklogOverview.Read(text, request);
        return new(notes, notes is null ? "The planning agent's answer was not an overview" : null, use);
    }

    private Task<(string? Text, string? Problem, PlanUse? Use, bool Begun)> AskAsync(string copy, string system, string question, CancellationToken ct, string? pictures = null) =>
        _agy.AskAsync(new(AgentName, Model, Instructions(copy, system, pictures), question, copy, pictures), ct);

    internal static List<string> Arguments(string copy, string own, string? pictures = null) => ReadOnlyAgy.Arguments(AgentName, Model, own, copy, pictures);

    internal static string AgentFile(string copy, string system, string? pictures = null) => ReadOnlyAgy.AgentFile(AgentName, Instructions(copy, system, pictures));

    /// <summary>The budget is what gets an answer in time: without it, it read on for as long as it was let.</summary>
    private static string Instructions(string copy, string system, string? pictures) =>
        $"""
        {system}
        The repository is in {copy}; read its files by absolute path. You cannot search it: files.txt, in the folder you are in, names every file, one path per line. Read at most 25 files, and of a long file only the lines you need: you have ten minutes, and an answer that comes later is lost. You can read nothing outside {(pictures is null ? "these two folders" : $"these two folders and {pictures}, which has the pictures attached to the task")}, and trying to ends your work without an answer: when the task names a file anywhere else, do not open it: what could be read of it is in question.txt. When you know enough, answer.
        """;
}
