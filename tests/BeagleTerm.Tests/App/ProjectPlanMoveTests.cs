using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A move of the backlog as the page "Next days" makes it, through the window's real handler and the daemon's real backlog: it
/// is looked at, made with the order it was looked at on, and undone with what the move answered. In memory only.
/// </summary>
public sealed class ProjectPlanMoveTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("plan-move");
    private readonly RecordingTransport _transport = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly BacklogRpcHandler _backlog;
    private readonly FakeTimeProvider _time = Clock();

    public ProjectPlanMoveTests()
    {
        _backlog = NewBacklog(_temp.Path, _time);
        var bridge = new DaemonBridge(_backlog);
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var resolver = new SessionManagerBridgeResolver(new StubManager(bridge), new NoRemotes(), new SessionTransportRegistry());
        new ProjectPlanMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(bridge), resolver).Register((t, h) => _routes[t] = h);
    }

    public void Dispose() => _temp.Dispose();

    private static FakeTimeProvider Clock() => new(new DateTimeOffset(2026, 3, 11, 15, 20, 0, TimeSpan.Zero));

    /// <summary>A daemon's backlog in memory, with the projects orchard-api and tidepool.</summary>
    internal static BacklogRpcHandler NewBacklog(string dir, FakeTimeProvider? time = null)
    {
        time ??= Clock();
        var projects = new ProjectRegistry(null, time, home: Path.Combine(dir, "home"));
        foreach (var name in new[] { "orchard-api", "tidepool" })
            projects.Record("/w/" + name, new RepoIdentity(RepoIdentityStates.Repo, "/w/" + name, "/w/" + name, "main", false, "github.com/acme/" + name), opened: false);
        // One place, and nothing starts by itself: every item but the first waits for another.
        return new BacklogRpcHandler(new BacklogService(new BacklogStore(null), time, maxRunning: 1) { NudgeOnChange = false }, projects);
    }

    [Fact]
    public async Task AMove_IsLookedAt_Made_AndUndone()
    {
        var (a, b, c) = (await AddAsync("orchard-api", "a"), await AddAsync("orchard-api", "b"), await AddAsync("orchard-api", "c"));

        var seen = await LookAsync(new { id = c, beforeId = a });
        Assert.Equal([(c, 1, "earlier"), (a, 2, "later"), (b, 3, "later")], Rows(seen));
        // Where each was, for the page to say what changes.
        Assert.Equal([3, 1, 2], seen.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("was").GetProperty("place").GetInt32()));
        Assert.Equal([a, b, c], Order());

        var (type, made) = await SendAsync("plan:move", new { hostKey = "local", id = c, beforeId = a, order = seen.GetProperty("order").GetString() });
        Assert.Equal("plan:move:result", type);
        Assert.Equal([c, a, b], Order());

        var undo = made.GetProperty("undo").Deserialize<Dictionary<string, object>>()!;
        undo["hostKey"] = "local";
        (type, _) = await SendAsync("plan:move", undo);
        Assert.Equal("plan:move:result", type);
        Assert.Equal([a, b, c], Order());

        // Once is enough: the item is no longer where that move put it.
        (type, var again) = await SendAsync("plan:move", undo);
        Assert.Equal(("plan:move:error", "changed"), (type, again.GetProperty("code").GetString()));
        Assert.Equal([a, b, c], Order());
    }

    [Fact]
    public async Task AMoveLookedAtOnALineThatHasChangedSince_IsRefused_AndLeavesItAlone()
    {
        var (a, b) = (await AddAsync("orchard-api", "a"), await AddAsync("orchard-api", "b"));
        var order = (await LookAsync(new { id = b, position = "top" })).GetProperty("order").GetString();
        var c = await AddAsync("orchard-api", "c");

        var (type, refused) = await SendAsync("plan:move", new { hostKey = "local", id = b, position = "top", order });

        Assert.Equal(("plan:move:error", "changed"), (type, refused.GetProperty("code").GetString()));
        Assert.Equal([a, b, c], Order());
    }

    [Fact]
    public async Task AheadOfOtherProjects_IsAPriority_AndSaysWhoseWorkGetsLater()
    {
        var a = await AddAsync("orchard-api", "a");
        var x = await AddAsync("tidepool", "x");

        var seen = await LookAsync(new { id = x, position = "top", priority = "urgent" });

        Assert.Equal([(x, 1, "earlier"), (a, 2, "later")], Rows(seen));
        Assert.Equal(["tidepool", "orchard-api"], seen.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("projectName").GetString()));
        Assert.All(_backlog.Service.List(), i => Assert.Equal("normal", i.Priority));

        await SendAsync("plan:move", new { hostKey = "local", id = x, position = "top", priority = "urgent", order = seen.GetProperty("order").GetString() });
        Assert.Equal("urgent", _backlog.Service.List().Single(i => i.Id == x).Priority);
        Assert.Equal([(x, 1, null), (a, 2, null)], Rows(await LookAsync(null)));
    }

    private static IEnumerable<(string, int, string?)> Rows(JsonElement plan) => plan.GetProperty("items").EnumerateArray()
        .Select(i => (i.GetProperty("id").GetString()!, i.GetProperty("place").GetInt32(), i.TryGetProperty("effect", out var e) ? e.GetString() : null)).ToList();

    private IEnumerable<string> Order() => BacklogOrder.WithinProject(_backlog.Service.List()).Select(i => i.Id).ToList();

    private async Task<string> AddAsync(string project, string prompt)
    {
        // Two projects' items of the same moment go by their random ids.
        _time.Advance(TimeSpan.FromSeconds(1));
        var reply = await DaemonBridge.CallAsync(_backlog, "backlog.add", JsonSerializer.Serialize(new { project, prompt }), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return reply.Result!.Value.GetProperty("item").GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> LookAsync(object? move)
    {
        var (type, payload) = await SendAsync("plan:backlog", move is null ? (object)new { hostKey = "local" } : new { hostKey = "local", move });
        Assert.Equal("plan:backlog:result", type);
        return Assert.Single(payload.GetProperty("hosts").EnumerateArray()).GetProperty("result");
    }

    private async Task<(string Type, JsonElement Payload)> SendAsync(string type, object payload)
    {
        var before = _transport.Sent.Count;
        await _routes[type](JsonSerializer.SerializeToElement(payload)).WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(Assert.Single(_transport.Sent.Skip(before)));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    /// <summary>The daemon's own backlog handler behind the window's bridge: requests and answers cross as they do on the wire.</summary>
    internal sealed class DaemonBridge(BacklogRpcHandler backlog) : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default) =>
            CallAsync(backlog, method, JsonSerializer.Serialize(@params), ct);

        public static Task<JsonRpcResponse> CallAsync(BacklogRpcHandler backlog, string method, string args, CancellationToken ct) => CallAsync(backlog.HandleAsync, method, args, ct);

        public static async Task<JsonRpcResponse> CallAsync(Func<string, ServerClient, JsonRpcRequest, CancellationToken, Task> daemon, string method, string args, CancellationToken ct)
        {
            using var output = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
            client.TryDeclareWindow(); // as the window's bridge does when it subscribes
            var request = JsonRpcProtocol.TryParseRequest($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{args}}}")!;
            await daemon(method, client, request, ct);
            var reply = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement).First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
            return reply.TryGetProperty("error", out var e)
                ? new JsonRpcResponse(1L, null, new JsonRpcError(e.GetProperty("code").GetInt32(), e.GetProperty("message").GetString()!,
                    e.TryGetProperty("data", out var data) ? (JsonElement?)data : null))
                : new JsonRpcResponse(1L, reply.GetProperty("result"), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    internal sealed class StubManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public bool CanReportConnectedBridge => true;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => bridge;
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) =>
            Task.FromResult(bridge);
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    internal sealed class NoRemotes : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => null;
        public bool IsRemoteDaemon(TransportConfig? config) => false;
        public bool TriggerReconnect(string connectionKey) => false;
        public bool CancelConnect(string connectionKey) => false;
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
