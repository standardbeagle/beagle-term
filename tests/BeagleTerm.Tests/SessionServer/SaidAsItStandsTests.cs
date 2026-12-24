using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What the windows are told last of a desktop or a post is how it stands (<see cref="DesktopChangeFeed"/>, <see cref="PostFeed"/>).
/// Two clients change one thing at once: the first change is made, the second is made and announced, and only then is the first
/// announced. tests/Statewalk/models/checked/said-as-it-stands.kdl.
/// </summary>
public sealed class SaidAsItStandsTests : IAsyncLifetime
{
    private readonly Daemon _daemon = Daemon.CreateIsolatedForTests();
    private DaemonWireClient _window = null!, _first = null!, _second = null!;

    public async Task InitializeAsync()
    {
        await _daemon.StartAsync();
        _window = await DaemonWireClient.ConnectAsync(_daemon);
        _first = await DaemonWireClient.ConnectAsync(_daemon);
        _second = await DaemonWireClient.ConnectAsync(_daemon);
        Result(await _window.RequestAsync("desktop.subscribe", new { window = true }));
        Result(await _first.RequestAsync("desktop.create", new { id = "d1", name = "start" }));
        Result(await _first.RequestAsync("desktop.create", new { id = "d2", name = "other" }));
    }

    public async Task DisposeAsync()
    {
        await _first.DisposeAsync();
        await _second.DisposeAsync();
        await _window.DisposeAsync();
        await _daemon.DisposeAsync();
    }

    private static JsonElement Result(JsonElement reply) => LiveUpgradeTests.Result(reply, "request");

    private static JsonElement Params(JsonElement notification) => notification.GetProperty("params");

    /// <summary>The changes the window was told, once it has the first client's: the one announced last.</summary>
    private async Task<JsonElement[]> ToldAsync(string requestId)
    {
        await _window.WaitForNotificationAsync("desktop.changed", match: n =>
            Params(n).GetProperty("origin").TryGetProperty("requestId", out var asked) && asked.GetString() == requestId);
        return [.. _window.Notifications().Where(n => DaemonWireClient.MethodOf(n) == "desktop.changed").Select(Params)];
    }

    private void WhenFirstIsAboutToAnnounce(string op, Func<Task> second)
    {
        var desktops = (DesktopRpcHandler)typeof(Daemon).GetField("_desktopHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_daemon)!;
        desktops.AnnouncingForTest = announced =>
        {
            if (announced != op) return;
            desktops.AnnouncingForTest = null;
            Assert.True(second().Wait(TestTimeouts.Hang), "the second change was not made");
        };
    }

    [Fact]
    public async Task ADesktopRenamedByTwoClientsAtOnce_IsLastSaidWithTheNameItHas()
    {
        WhenFirstIsAboutToAnnounce("rename", async () =>
            Result(await _second.RequestAsync("desktop.rename", new { id = "d1", name = "second", originRequestId = "r-2" })));

        Result(await _first.RequestAsync("desktop.rename", new { id = "d1", name = "first", originRequestId = "r-1" }));

        var last = (await ToldAsync("r-1")).MaxBy(p => p.GetProperty("rev").GetInt64());
        Assert.Equal("second", Assert.Single(last.GetProperty("desktops").EnumerateArray().ToArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task ADesktopShutDownWhileItIsRenamed_IsNotSaidToStandAgain()
    {
        WhenFirstIsAboutToAnnounce("rename", async () =>
            Result(await _second.RequestAsync("desktop.shutdown", new { id = "d1", originRequestId = "r-2" })));

        Result(await _first.RequestAsync("desktop.rename", new { id = "d1", name = "first", originRequestId = "r-1" }));

        var told = await ToldAsync("r-1");
        var gone = told.Single(p => p.GetProperty("op").GetString() == "shutdown").GetProperty("rev").GetInt64();
        Assert.DoesNotContain(told.Where(p => p.GetProperty("rev").GetInt64() > gone)
            .SelectMany(p => p.GetProperty("desktops").EnumerateArray()), d => d.GetProperty("id").GetString() == "d1");
    }

    [Fact]
    public void APostAnsweredAsItIsMarkedRead_IsLastSaidAnswered()
    {
        var posts = (PostRpcHandler)typeof(Daemon).GetField("_noticeHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_daemon)!;
        var (post, _) = posts.Store.Add(new Post("", "unfiled:", "Other", "action", "info", null, null, "Which?", null, null, [],
            new PostFrom(null, null, null), default, default, null, null, Ask: new PostAsk([new("a", "A", null)], [], false, true)));
        var said = new List<JsonElement>();
        Assert.True(posts.Feed.Subscribe("w", line => { lock (said) said.Add(JsonDocument.Parse(line).RootElement.Clone()); return Task.CompletedTask; }));
        var announce = posts.Store.Changed!;
        posts.Store.Changed = p =>
        {
            posts.Store.Changed = announce;
            Assert.NotNull(posts.Store.RecordAnswer(post.Id, new PostAnswer("answer", ["a"], null, null, "event", DateTime.UtcNow)));
            announce(p);
        };

        posts.Store.MarkRead([post.Id], null);

        Assert.True(SpinWait.SpinUntil(() => { lock (said) return said.Count >= 2; }, TestTimeouts.Hang), "the window was not told twice");
        lock (said)
            Assert.Equal(Post.Answered, Params(said.MaxBy(n => Params(n).GetProperty("rev").GetInt64())).GetProperty("post").GetProperty("state").GetString());
    }
}
