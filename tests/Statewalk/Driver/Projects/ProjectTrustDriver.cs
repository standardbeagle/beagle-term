using BeagleTerm.SessionServer.Projects;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/project-trust-race.kdl: a real ProjectTrustStore over its file, answered twice at once.
///
/// Bindings: saysYes and saysNo = Record(trusted | declined) for the same config, parked at <c>trust.saving</c>;
/// yesSaved… and noSaved… = the rest of that call.
/// Observed: the store's own answer, and what a second store reads from the file.
/// </summary>
sealed class ProjectTrustDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "one-project-answered-twice";
    private const string Root = "/project", Point = "trust.saving";
    private static readonly string Hash = new('a', 64);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly string _path = Path.Combine(directory, "project-trust.json");
    private readonly Dictionary<string, Task> _answers = new(StringComparer.Ordinal);
    private ProjectTrustStore _store = null!;

    public Task<Reply?> StartAsync()
    {
        _store = new ProjectTrustStore(_path);
        foreach (var who in (string[])["yes", "no"]) _seams.Arm(who, Point);
        return Task.FromResult<Reply?>(null);
    }

    public void Dispose() => _seams.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "saysYes": return await SaysAsync("yes", ProjectTrustStore.Trusted);
            case "saysNo": return await SaysAsync("no", ProjectTrustStore.Declined);
            case "yesSaved" or "yesSavedOvertaken": return await SavedAsync("yes");
            case "noSaved" or "noSavedOvertaken": return await SavedAsync("no");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> SaysAsync(string who, string decision)
    {
        _answers[who] = SeamControl.Start(who, () => { _store.Record(Root, Hash, decision); return Task.CompletedTask; });
        return await _seams.UntilParkedAsync(who, Point) ? Reply.Done() : Reply.Fault($"the {who} never came to its save");
    }

    private async Task<Reply> SavedAsync(string who)
    {
        if (!_seams.Go(who)) return Reply.Fault($"the {who} was not on its way to its save");
        await _answers[who].WaitAsync(Bound);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Answer" => Decision(_store),
        "File" => Decision(new ProjectTrustStore(_path)),
        "Yes" or "No" => Reply.Ok(!_answers.TryGetValue(instance, out var answer) ? "Unsaid" : answer.IsCompleted ? "Saved" : "Given"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private static Reply Decision(ProjectTrustStore store) => Reply.Ok(store.DecisionFor(Root, Hash) switch
    {
        null => "None",
        ProjectTrustStore.Trusted => "Trusted",
        ProjectTrustStore.Declined => "Declined",
        var other => $"Other({other})",
    });
}
