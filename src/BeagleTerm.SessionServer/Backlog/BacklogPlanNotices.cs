using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Tells the user, who asked for it as they added an item, that its planning ended: with a plan, with questions, or without either
/// (<see cref="BacklogItem.NotifyOnPlan"/>). One notice in the item's project, once.
///
/// <para>The post is written before the item forgets that it owes one, so a crash between the two files loses nothing, and the
/// item's own key keeps the next look from posting again.</para>
///
/// <para>Its lock is let go before the item is changed: that is told to <see cref="BacklogPlanQuestions"/>, which has a lock of its own.</para>
/// </summary>
internal sealed class BacklogPlanNotices(BacklogService service, PostStore posts)
{
    private const int MaxAboutChars = 1000;

    private readonly object _lock = new();

    internal static string KeyOf(string itemId) => $"{PostRpcHandler.ReservedPrefix}planned:{itemId}";

    /// <summary>Gives every notice that is owed.</summary>
    internal void SyncAll()
    {
        if (!service.IsServing) return;
        foreach (var id in service.Store.List().Where(i => i.NotifyOnPlan).Select(i => i.Id).ToList()) Sync(id);
    }

    /// <summary>Gives the notice about one item, when it is owed. Says so in the log when it can't: the next look tries again.</summary>
    internal void Sync(string itemId)
    {
        try
        {
            lock (_lock)
            {
                if (!service.IsServing || service.Store.Get(itemId) is not { } item || !service.OwesPlanNotice(item)) return;
                var key = KeyOf(itemId);
                if (posts.List(filter: p => p.Key == key && p.ProjectKey == item.Project).Count == 0) posts.Add(NoticeOf(item));
            }
            service.PlanNoticeGiven(itemId);
        }
        catch (Exception ex) { ServerLog.Log($"backlog: the notice about the plan of {itemId} could not be given ({ex.GetType().Name}: {ex.Message})"); }
    }

    private Post NoticeOf(BacklogItem item)
    {
        var (severity, title, body) = Said(item);
        return new Post("", item.Project, item.ProjectName, "update", severity, PostRpcHandler.ReservedPrefix + "planned", KeyOf(item.Id), title, body, null, [],
            new PostFrom(null, "BeagleTerm", null), default, default, null, null, Demand: "outcome")
        { Work = new PostWork(item.Id, item.Source?.Ref) };
    }

    private (string Severity, string Title, string Body) Said(BacklogItem item)
    {
        if (item.PlanProblem is { } problem) return ("warning", $"Not planned: {item.Title}", problem);
        var plan = item.Plan!;
        var summary = plan.Summary.Length > MaxAboutChars ? plan.Summary[..MaxAboutChars].TrimEnd() + "…" : plan.Summary;
        if (plan.Questions.Count > 0 && !item.PlanAnswered)
            return ("info", $"{(plan.Questions.Count == 1 ? "The plan has a question" : $"The plan has {plan.Questions.Count} questions")}: {item.Title}", summary);
        return ("info", $"Planned: {item.Title}", $"{summary}\n\n{item.State switch
        {
            BacklogStates.Entered => "It is not ready to run yet. The project's page says what it waits for.",
            BacklogStates.Ready => "It is ready to run.",
            _ => "Its agent was started.",
        }}");
    }
}
