using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What a daemon does at start about the posts of terminals that ended while none ran: the posts are in its database, and
/// no exit is ever reported for them.
/// </summary>
public sealed class GonePosterWiringTests
{
    [Fact]
    public async Task ADaemonThatFindsPostsOfTerminalsThatEnded_ClosesWhatNobodyHears_AndTellsTheWindows()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        var store = server.PostsForTests;
        string Posted(string kind, string effect) => store.Add(new Post("", Post.HostProjectKey, "host", kind, "info", null, null, "The nightly check", null, null,
            [new PostAction("go", "Go", effect)], new PostFrom("p-ended-" + Guid.NewGuid().ToString("N")[..8], "timer", null),
            default, default, null, null, Scope: Post.HostScope)).Post.Id;
        var asked = Posted("action", "event");
        var details = Posted("action", "open-file:/w/report.md");
        var update = Posted("update", "event");
        var told = new List<string>();
        var broadcast = store.Changed;
        store.Changed = p => { lock (told) told.Add(p.Id); broadcast?.Invoke(p); };

        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Equal(InboxRule.PosterGoneReason, store.Get(asked)!.Resolved?.Reason);
        Assert.Null(store.Get(details)!.Resolved);
        Assert.False(store.IsReplyable(store.Get(details)!));
        // Once each: a window is told of a change, not twice of the same one.
        lock (told) Assert.Equal(new[] { asked, details, update }.Order(), told.Order());
    }
}
