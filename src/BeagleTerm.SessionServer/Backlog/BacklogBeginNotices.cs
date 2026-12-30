using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Tells the user of an agent that has not begun (<see cref="BacklogBegin"/>): one notice in the item's project for each start, taken
/// back once that agent begins or ends.
///
/// <para>The post is written before the item is told that it was given, so a crash between the two files loses nothing, and its key,
/// the item's and the terminal's, keeps the next look from posting again. A notice the user dismissed is not given anew.</para>
/// </summary>
internal sealed class BacklogBeginNotices(BacklogService service, PostStore posts)
{
    private static readonly string Prefix = PostRpcHandler.ReservedPrefix + "not-begun:";

    private static string KeyOf(BacklogItem item) => $"{Prefix}{item.Id}:{item.ProcessId}";

    /// <summary>Gives every notice that is owed and takes back those that are true no more. Called by the backlog's tick alone.</summary>
    internal void SyncAll()
    {
        if (!service.IsServing) return;
        try
        {
            var standing = service.Store.List().Where(i => i.NotBegun is not null).ToDictionary(KeyOf, StringComparer.Ordinal);
            var given = posts.List(filter: p => p.Key?.StartsWith(Prefix, StringComparison.Ordinal) == true);
            if (given.Where(p => !standing.ContainsKey(p.Key!)).Select(p => p.Id).ToList() is { Count: > 0 } over) posts.Dismiss(over, null, reason: Post.Withdrawn);
            foreach (var (key, item) in standing)
            {
                var notice = NoticeOf(item);
                // At another page by now: its words change, and it is no new notice.
                if (given.FirstOrDefault(p => p.Key == key) is { } there)
                {
                    if (there.Body != notice.Body) posts.Update(there.Id, p => p with { Body = notice.Body });
                }
                else if (!item.NotBegun!.Told) posts.Add(notice);
                if (item.NotBegun!.Told) continue;
                service.BeginNoticeGiven(item.Id, item.ProcessId!);
            }
        }
        catch (Exception ex) { ServerLog.Log($"backlog: the notices about agents that have not begun could not be kept ({ex.GetType().Name}: {ex.Message})"); }
    }

    private static Post NoticeOf(BacklogItem item)
    {
        var body = $"Its agent has done nothing since it started: {item.NotBegun!.Screen!.Text}.\n\nOpen its terminal to see to it. Until then it keeps its place among the running agents.";
        return new Post("", item.Project, item.ProjectName, "update", "warning", PostRpcHandler.ReservedPrefix + "not-begun", KeyOf(item), $"Not begun: {item.Title}", body, null, [],
            new PostFrom(null, "BeagleTerm", null), default, default, null, null, Demand: "blocked")
        { Work = new PostWork(item.Id, item.Source?.Ref) };
    }
}
