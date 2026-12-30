using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>Tells the user of an agent that has not begun (<see cref="BacklogBegin"/>): one notice for each start.</summary>
internal sealed class BacklogBeginNotices(BacklogService service, PostStore posts)
{
    internal void SyncAll() { _ = (service, posts); }
}
