using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.AcpMcp;

/// <summary>
/// An <c>/acp</c> agent that asks on a card and waits for the answer is waiting on the user: its chat says so to every window,
/// with the question, for as long as the wait is open. It said "working", because the wait was marked on a terminal only.
/// </summary>
public sealed partial class AcpCardWaitTests : IAsyncLifetime
{
    private const string Question = "Which database?";

    private readonly string _session = Guid.NewGuid().ToString();
    private Daemon _server = null!;
    private AcpRpcHandler _chats = null!;
    private string _token = null!;
    private DaemonWireClient _window = null!;
    private DaemonWireClient _agent = null!;

    public async Task InitializeAsync()
    {
        _server = Daemon.CreateIsolatedForTests();
        await _server.StartAsync();
        _chats = (AcpRpcHandler)typeof(Daemon).GetField("_acpHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!;
        // A chat as acp.create leaves it, without an agent process: its identity, and the entry a window attaches to.
        _token = AgentChatCallers.Begin(_session, "Antigravity chat", "agy", null);
        _chats.SeedAttachedJournalSessionForTest(_session, "a-window-that-went");
        _chats.MarkCreatedForTest(_session);
        _window = await DaemonWireClient.ConnectAsync(_server);
        Result(await _window.RequestAsync("client.supersede", new { clientIds = Array.Empty<string>(), window = true }));
        _agent = await DaemonWireClient.ConnectAsync(_server);
        Assert.Null(WaitingOn(await AttachAsync()));
    }

    public async Task DisposeAsync()
    {
        AgentChatCallers.End(_session);
        await _agent.DisposeAsync();
        await _window.DisposeAsync();
        await _server.DisposeAsync();
    }

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException(reply.GetRawText());

    private static string? WaitingOn(JsonElement notification) =>
        notification.GetProperty("params").TryGetProperty("waitingOn", out var q) ? q.GetString() : null;

    /// <summary>A window opens the chat, or reloads: what the daemon states as live at the end.</summary>
    private async Task<JsonElement> AttachAsync()
    {
        Result(await _window.RequestAsync("acp.attach", new { sessionId = _session }));
        return await _window.WaitForNotificationAsync("acp.attached");
    }

    /// <summary>The next thing the window hears about what the chat waits on.</summary>
    private async Task<string?> HeardAsync() => WaitingOn(await _window.WaitForNotificationAsync("acp.waitingOn"));

    private async Task<string> AskAsync(string title = Question) =>
        Result(await _agent.RequestAsync("notice.post", new
        {
            callerToken = _token, scope = "host", kind = "action", title,
            question = new { options = new[] { new { id = "pg", label = "Postgres" }, new { id = "sqlite", label = "SQLite" } } },
        })).GetProperty("post").GetProperty("id").GetString()!;

    private int Wait(DaemonWireClient on, string id, int timeoutMs = 600_000) =>
        on.Send("notice.waitAction", new { callerToken = _token, id, timeoutMs });

    private string StateInTheLedger() => Assert.Single(_chats.LiveChats()).State;

    private async Task<(int All, bool OnCard)> WaitingInTheListAsync()
    {
        var chat = Assert.Single(Result(await _window.RequestAsync("acp.list")).GetProperty("sessions").EnumerateArray());
        return (chat.GetProperty("waiting").GetInt32(), chat.GetProperty("waitsOnCard").GetBoolean());
    }

    [Fact]
    public async Task WhileItsAgentWaitsForTheAnswer_TheChatNeedsTheUser_AndAWindowThatComesMeanwhileHearsIt()
    {
        var id = await AskAsync();
        // The question is open, and nobody waits on it.
        Assert.Null(WaitingOn(await AttachAsync()));
        Assert.NotEqual(ActivityClassifier.NeedsInput, StateInTheLedger());

        var waiting = Wait(_agent, id);
        Assert.Equal(Question, await HeardAsync());
        Assert.Equal(Question, WaitingOn(await AttachAsync()));
        Assert.Equal(ActivityClassifier.NeedsInput, StateInTheLedger());
        Assert.Equal((1, true), await WaitingInTheListAsync());

        Result(await _window.RequestAsync("post.answer", new { id, choices = new[] { "pg" } }));
        Assert.Equal("pg", Result(await _agent.AwaitReplyAsync(waiting)).GetProperty("answer").GetProperty("choice").GetString());
        Assert.Null(await HeardAsync());
        Assert.Null(WaitingOn(await AttachAsync()));
        Assert.Equal((0, false), await WaitingInTheListAsync());
    }

    [Theory]
    [InlineData("timed out")]
    [InlineData("dismissed")]
    [InlineData("withdrawn")]
    [InlineData("put off")]
    [InlineData("caller gone")]
    [InlineData("agent exited")]
    public async Task TheChatNeedsTheUserNoLonger_WhenTheWaitIs(string over)
    {
        var id = await AskAsync();
        await using var waiter = await DaemonWireClient.ConnectAsync(_server);
        Wait(waiter, id, over == "timed out" ? 50 : 600_000);
        Assert.Equal(Question, await HeardAsync());

        switch (over)
        {
            case "dismissed": Result(await _window.RequestAsync("post.dismiss", new { ids = new[] { id } })); break;
            case "withdrawn": Result(await _agent.RequestAsync("notice.withdraw", new { callerToken = _token, id })); break;
            case "put off": Result(await _window.RequestAsync("post.snooze", new { ids = new[] { id }, until = DateTimeOffset.UtcNow.AddHours(1).ToString("o") })); break;
            case "caller gone": waiter.HangUp(); break;
            case "agent exited": _chats.SimulateAgentExitedForTest(_session); break;
        }

        Assert.Null(await HeardAsync());
        if (over != "put off") return;
        // A wait on a question the user has put off is none on them.
        Result(await _agent.AwaitReplyAsync(Wait(_agent, id, 50)));
        Assert.DoesNotContain(_window.Notifications().SkipWhile(n => DaemonWireClient.MethodOf(n) != "acp.waitingOn").Skip(1),
            n => DaemonWireClient.MethodOf(n) == "acp.waitingOn" && WaitingOn(n) is not null);
    }
}
