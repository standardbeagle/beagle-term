using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>The window's messages about the user's goals (<c>goal:*</c>): what leaves for the session server, to the letter, and what comes back.</summary>
public sealed class ProjectGoalMessageHandlerTests : IDisposable
{
    private readonly RecordingTransport _page = new();
    private readonly ScriptBridge _local = new();
    private readonly GoalCarrier _carrier = new(() => { });
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = [];

    public ProjectGoalMessageHandlerTests()
    {
        var sender = new MessageSender(_page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var routes = new SessionManagerBridgeResolver(new ProjectPlanMoveTests.StubManager(_local), new ProjectPlanMoveTests.NoRemotes(), new SessionTransportRegistry());
        new ProjectGoalMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_local), routes) { Carrier = _carrier }.Register((t, h) => _routes[t] = h);
    }

    public void Dispose() => _carrier.Dispose();

    private async Task<(string Type, JsonElement Payload)> SendAsync(string type, string json)
    {
        await _routes[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(Assert.Single(_page.Sent));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    /// <summary>A day or a choice of "none" is written out: left out, the session server refuses the request.</summary>
    [Theory]
    [InlineData("goal:create", """{"title":"Harvest","dueOn":null}""", "goal.create", """{"title":"Harvest","dueOn":null,"window":true}""")]
    [InlineData("goal:create", """{"title":"Harvest","dueOn":"2027-01-15"}""", "goal.create", """{"title":"Harvest","dueOn":"2027-01-15","window":true}""")]
    [InlineData("goal:edit", """{"id":"g1","revision":3,"dueOn":null,"title":"Pears"}""", "goal.edit", """{"id":"g1","revision":3,"dueOn":null,"title":"Pears","window":true}""")]
    [InlineData("goal:edit", """{"id":"g1","revision":3,"dueOn":"2027-01-15","state":"done"}""", "goal.edit", """{"id":"g1","revision":3,"dueOn":"2027-01-15","state":"done","window":true}""")]
    [InlineData("goal:delete", """{"id":"g1","revision":3}""", "goal.delete", """{"id":"g1","revision":3,"window":true}""")]
    [InlineData("goal:restore", """{"id":"g1","revision":4}""", "goal.restore", """{"id":"g1","revision":4,"window":true}""")]
    [InlineData("goal:link", """{"id":"g1","project":"web","piece":"pr:4","seen":null}""", "goal.link", """{"id":"g1","project":"web","piece":"pr:4","seen":null,"window":true}""")]
    [InlineData("goal:link", """{"id":"g1","project":"web","piece":"pr:4","seen":"v7"}""", "goal.link", """{"id":"g1","project":"web","piece":"pr:4","seen":"v7","window":true}""")]
    [InlineData("goal:unlink", """{"project":"web","piece":"pr:4","seen":"v7"}""", "goal.unlink", """{"project":"web","piece":"pr:4","seen":"v7","window":true}""")]
    [InlineData("goal:take", """{"suggestion":"s1","seen":null}""", "goal.take", """{"suggestion":"s1","seen":null,"window":true}""")]
    [InlineData("goal:refuse", """{"suggestion":"s1"}""", "goal.refuse", """{"suggestion":"s1","window":true}""")]
    [InlineData("piece:correct", """{"project":"web","piece":"branch:topic","part":"pr:4","belongs":false,"seen":"v7"}""", "piece.correct", """{"project":"web","piece":"branch:topic","part":"pr:4","belongs":false,"seen":"v7","window":true}""")]
    [InlineData("piece:correct", """{"project":"web","piece":"branch:topic","part":"pr:4","belongs":null,"seen":null}""", "piece.correct", """{"project":"web","piece":"branch:topic","part":"pr:4","belongs":null,"seen":null,"window":true}""")]
    [InlineData("piece:correct", """{"project":"web","piece":"branch:topic","part":"pr:4","belongs":null,"seen":null,"again":[{"piece":"pr:4","later":1}]}""", "piece.correct", """{"project":"web","piece":"branch:topic","part":"pr:4","belongs":null,"seen":null,"again":[{"piece":"pr:4","later":1}],"window":true}""")]
    public async Task AChange_LeavesToTheLetter(string type, string asked, string method, string sent)
    {
        _local.Answer = new(1L, JsonDocument.Parse("""{"goals":[],"links":[]}""").RootElement.Clone(), null);
        var (reply, _) = await SendAsync(type, asked[..^1] + ""","hostKey":"local","correlationId":"c1","surplus":1}""");
        Assert.Equal(type + ":result", reply);
        Assert.Equal((method, sent), Assert.Single(_local.Requests));
    }

    [Theory]
    [InlineData("goal:create", """{"hostKey":"local","title":"Harvest"}""")]
    [InlineData("goal:edit", """{"hostKey":"local","id":"g1","revision":3,"title":"Pears"}""")]
    [InlineData("goal:edit", """{"hostKey":"local","id":"g1","revision":"3","dueOn":null}""")]
    [InlineData("goal:edit", """{"hostKey":"local","id":"g1","revision":3,"dueOn":null,"state":7}""")]
    [InlineData("goal:link", """{"hostKey":"local","id":"g1","project":"web","piece":"pr:4"}""")]
    [InlineData("goal:unlink", """{"hostKey":"local","project":"web","piece":"pr:4"}""")]
    [InlineData("goal:take", """{"hostKey":"local","suggestion":"s1"}""")]
    [InlineData("goal:delete", """{"hostKey":"local","id":"","revision":1}""")]
    [InlineData("goal:delete", """{"id":"g1","revision":1}""")]
    [InlineData("goal:history", """{"project":"web"}""")]
    [InlineData("piece:correct", """{"hostKey":"local","project":"web","piece":"pr:4","part":"task:t1","seen":null}""")]
    [InlineData("piece:correct", """{"hostKey":"local","project":"web","piece":"pr:4","part":"task:t1","belongs":"no","seen":null}""")]
    [InlineData("piece:correct", """{"hostKey":"local","project":"web","piece":"pr:4","part":"task:t1","belongs":true}""")]
    [InlineData("piece:correct", """{"hostKey":"local","project":"web","piece":"pr:4","part":"task:t1","belongs":null,"seen":null,"again":"all"}""")]
    public async Task ARequestThatDoesNotSayAll_GoesNowhere(string type, string asked)
    {
        var (reply, payload) = await SendAsync(type, asked);
        Assert.Equal(type + ":error", reply);
        Assert.Equal("bad-request", payload.GetProperty("code").GetString());
        Assert.Empty(_local.Requests);
    }

    [Fact]
    public async Task WhatWasWritten_ComesBackAsItCame()
    {
        const string link = """{"project":"web","piece":"pr:4","goalId":null,"revision":2,"changedAt":5,"version":"v2","later":{"added":1}}""";
        _local.Answer = new(1L, JsonDocument.Parse($$"""{"goals":[],"links":[{{link}}]}""").RootElement.Clone(), null);
        var (_, payload) = await SendAsync("goal:unlink", """{"hostKey":"local","project":"web","piece":"pr:4","seen":"v1","correlationId":"c1"}""");
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("local", payload.GetProperty("hostKey").GetString());
        Assert.Equal(link, Assert.Single(payload.GetProperty("links").EnumerateArray()).GetRawText());
        Assert.Equal(0, payload.GetProperty("behind").GetArrayLength());
    }

    /// <summary>It stays on its host: no other one is asked, or told that something may have changed.</summary>
    [Fact]
    public async Task ACorrection_ComesBackAsItCame_AndIsCarriedNowhere()
    {
        const string said = """{"project":"web","part":"pr:4","piece":"branch:topic","belongs":false,"at":5,"version":"v2"}""";
        const string asked = """{"hostKey":"local","project":"web","piece":"branch:topic","part":"pr:4","belongs":false,"seen":null}""";
        _local.Answer = new(1L, JsonDocument.Parse($$"""{"set":{{said}},"removed":[]}""").RootElement.Clone(), null);
        var (_, payload) = await SendAsync("piece:correct", asked);
        Assert.Equal(said, payload.GetProperty("set").GetRawText());
        Assert.Equal(0, payload.GetProperty("removed").GetArrayLength());
        _page.Sent.Clear();
        _local.Throws = new IOException("cut");
        Assert.Equal("no-word", (await SendAsync("piece:correct", asked)).Payload.GetProperty("code").GetString());
        Assert.All(_local.Requests, r => Assert.Equal("piece.correct", r.Method));
        Assert.Empty(_carrier.Behind());
    }

    /// <summary>Somebody was faster: the page gets the goal as it is now, and the daemon's own sentence.</summary>
    [Fact]
    public async Task ARefusalWithAReason_CarriesItsSentence_AndWhatIsThereNow()
    {
        _local.Answer = new(1L, null, new JsonRpcError(JsonRpcProtocol.InvalidParams, "The goal was changed meanwhile",
            JsonDocument.Parse("""{"reason":"changed","goal":{"id":"g1","title":"Pears","revision":4}}""").RootElement.Clone()));
        var (type, payload) = await SendAsync("goal:delete", """{"hostKey":"local","id":"g1","revision":3}""");
        Assert.Equal("goal:delete:error", type);
        Assert.Equal("changed", payload.GetProperty("code").GetString());
        Assert.Equal("The goal was changed meanwhile", payload.GetProperty("error").GetString());
        Assert.Contains("\"revision\":4", payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnErrorWithoutAReason_SaysNothingOfTheHost()
    {
        _local.Answer = new(1L, null, new JsonRpcError(-32603, "/w/secret/goals.db is locked"));
        var (_, payload) = await SendAsync("goal:delete", """{"hostKey":"local","id":"g1","revision":3}""");
        Assert.Equal("failed", payload.GetProperty("code").GetString());
        Assert.DoesNotContain("secret", payload.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOlderHost_AHostThatIsAway_AndNoWord_AreToldApart()
    {
        _local.Answer = new(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"));
        Assert.Equal("unsupported", (await SendAsync("goal:delete", """{"hostKey":"local","id":"g1","revision":3}""")).Payload.GetProperty("code").GetString());
        _page.Sent.Clear();
        Assert.Equal("not-connected", (await SendAsync("goal:delete", """{"hostKey":"me@cellar:22","id":"g1","revision":3}""")).Payload.GetProperty("code").GetString());
        _page.Sent.Clear();
        _local.Throws = new IOException("cut");
        Assert.Equal("no-word", (await SendAsync("goal:delete", """{"hostKey":"local","id":"g1","revision":3}""")).Payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheList_IsEveryHostsAnswer_AndWhoIsBehind()
    {
        _local.Answer = new(1L, JsonDocument.Parse("""{"at":1,"state":"ok","goals":[{"goal":{"id":"g1"}}]}""").RootElement.Clone(), null);
        var (type, payload) = await SendAsync("goal:list", "{}");
        Assert.Equal("goal:list:result", type);
        var host = Assert.Single(payload.GetProperty("hosts").EnumerateArray());
        Assert.Equal("g1", host.GetProperty("result").GetProperty("goals")[0].GetProperty("goal").GetProperty("id").GetString());
        Assert.Equal(0, payload.GetProperty("behind").GetArrayLength());
        // With the deleted ones: a host that has not heard of a deletion still lists the goal.
        Assert.Equal(("project.goals", """{"deleted":true}"""), Assert.Single(_local.Requests));
    }

    private sealed class ScriptBridge : ISessionBridge
    {
        public JsonRpcResponse Answer { get; set; } = new(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"));
        public Exception? Throws { get; set; }
        public ConcurrentQueue<(string Method, string Params)> Requests { get; } = new();
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Requests.Enqueue((method, JsonSerializer.Serialize(@params)));
            return Throws is { } no ? Task.FromException<JsonRpcResponse>(no) : Task.FromResult(Answer);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Sent.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
