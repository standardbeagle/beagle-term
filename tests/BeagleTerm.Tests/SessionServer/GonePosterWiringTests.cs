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

    [Fact]
    public async Task ANoticeOfAnAgentNobodyWaitsForAnyMore_IsToldToTheWindowsAsTakingNoReply()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        // The sweep at start is over: what follows is not its doing.
        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);
        var store = server.PostsForTests;
        var agent = "p-agent-" + Guid.NewGuid().ToString("N")[..8];
        var post = store.Add(new Post("", Post.HostProjectKey, "host", "update", "info", null, null, "Shall I go on?", null, null,
            [], new PostFrom(agent, "claude", "claude"), default, default, null, null, Scope: Post.HostScope)).Post.Id;
        // Put away while its agent ran: only the reply box is left, and nothing of it waits for the agent.
        var live = store.IsLive;
        store.IsLive = pid => pid == agent || live(pid);
        store.MarkRead([post], null, clear: true);
        store.IsLive = live;
        Assert.Null(store.Get(post)!.Resolved);
        var rows = new AgentConversations(store.OpenFile);
        rows.Take(agent, "claude:" + Guid.NewGuid(), "claude", null, DateTime.UtcNow, starting: false);
        Assert.True(rows.Save());
        bool? takesReply = null;
        var broadcast = store.Changed;
        store.Changed = p => { if (p.Id == post) takesReply = store.IsReplyable(p); broadcast?.Invoke(p); };

        server.FollowForTests.OnProcessesAdopted();
        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);

        Assert.False(server.FollowForTests.Knows(agent));
        Assert.False(takesReply);
    }

    /// <summary>A question an update asked in words stays when it is read, but not when nobody is left to hear the answer.</summary>
    [Fact]
    public async Task AQuestionInWordsReadOnceItsAgentIsGone_IsClosed_AndToldAsTakingNoReply()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await server.ConversationsSettledForTestsAsync().WaitAsync(TestTimeouts.Hang);
        var store = server.PostsForTests;
        var post = store.Add(new Post("", Post.HostProjectKey, "host", "update", "info", null, null, "Shall I go on?", null, null,
            [], new PostFrom("p-agent-" + Guid.NewGuid().ToString("N")[..8], "claude", "claude"), default, default, null, null, Scope: Post.HostScope)).Post.Id;
        bool? takesReply = null;
        var broadcast = store.Changed;
        store.Changed = p => { if (p.Id == post) takesReply = store.IsReplyable(p); broadcast?.Invoke(p); };

        store.MarkRead([post], null);

        Assert.Equal(InboxRule.PosterGoneReason, store.Get(post)!.Resolved?.Reason);
        Assert.False(takesReply);
    }
}
