using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window hears every host it is connected to because it is connected, not because a tab is there
/// (<see cref="HostLinks"/>, over the real backend, routes and forwarding).
/// </summary>
public sealed class HostLinksTests
{
    private const string Uri = "workspace://me@buildhost2:22";
    private static readonly TransportConfig Remote = TransportConfig.Parse(Uri)!;
    private static readonly string RemoteId = "host:" + Remote.ConnectionKey;

    private sealed class Rig : IDisposable
    {
        public readonly RecordingTransport Page = new();
        public readonly SessionTransportRegistry Registry = new();
        public readonly Manager Local = new();
        public readonly Manager Hosts = new();
        public readonly BridgeNotificationRouter Forwarding;
        public readonly DaemonDesktopBackend Backend;
        public readonly SessionManagerBridgeResolver Routes;
        private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = new();

        public Rig()
        {
            var sender = new MessageSender(Page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Forwarding = new BridgeNotificationRouter(sender,
                new Dictionary<string, string> { ["post.changed"] = "post:changed", ["server.shuttingDown"] = "sm:daemon-stopped" },
                hostWideMethods: new HashSet<string> { "post.changed", "server.shuttingDown" }, registry: Registry);
            var links = new HostLinks(Registry, sender, Forwarding.WireHost);
            links.Register((t, h) => _handlers[t] = h);
            Routes = new SessionManagerBridgeResolver(Local, null, Registry);
            new ProjectMessageHandler(sender, new BridgeRequestPipeline(Routes, Forwarding.WireIfNeeded, "test"), () => null)
                .Register((t, h) => _handlers[t] = h);
            Backend = new DaemonDesktopBackend((host, _) => Task.FromResult((host is null ? Local : Hosts).Up!), notify: sender.Send) { Links = links };
            Backend.Follow([Local, Hosts]);
        }

        public Task SendAsync(string type, string json) => _handlers[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);

        public List<JsonElement> Told(string type) => Page.Messages
            .Where(m => m.GetProperty("type").GetString() == type).Select(m => m.GetProperty("payload")).ToList();

        public void Dispose()
        {
            Backend.Dispose();
            Forwarding.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostTheWindowConnectsTo_IsLinked_AndItsPostsReachThePage_WithNoTabOnIt(bool local)
    {
        using var rig = new Rig();
        var bridge = new Bridge();
        (local ? rig.Local : rig.Hosts).Announce(local ? new LocalTransportConfig() : Remote, bridge);

        var id = local ? "host:local" : RemoteId;
        Assert.Equal(id, Assert.Single(rig.Told("host:linked")).GetProperty("sessionManagerId").GetString());

        await rig.SendAsync("post:list", $$"""{"correlationId":"c1","sessionManagerId":"{{id}}"}""");
        Assert.Contains("post.list", bridge.Asked);
        Assert.Equal(id, Assert.Single(rig.Told("post:list:result")).GetProperty("sessionManagerId").GetString());

        bridge.Raise("post.changed", """{"post":{"id":"q1"}}""");
        Assert.Equal(id, Assert.Single(rig.Told("post:changed")).GetProperty("sessionId").GetString());
        // It is no session manager: nothing that counts or addresses those sees it.
        Assert.Empty(rig.Registry.GetAll());
        Assert.Null(rig.Registry.DefaultSessionManagerId);
    }

    [Fact]
    public void WithTabsOnTheHost_AChangeIsToldOnce_AndTheServersStopOncePerTab()
    {
        using var rig = new Rig();
        var bridge = new Bridge();
        rig.Hosts.Announce(Remote, bridge);
        rig.Forwarding.WireIfNeeded(bridge, "sm-1");
        rig.Forwarding.WireIfNeeded(bridge, "sm-2");

        bridge.Raise("post.changed", """{"post":{"id":"q1"}}""");
        bridge.Raise("server.shuttingDown", """{"reason":"stop"}""");

        Assert.Equal(RemoteId, Assert.Single(rig.Told("post:changed")).GetProperty("sessionId").GetString());
        Assert.Equal(["sm-1", "sm-2"], rig.Told("sm:daemon-stopped").Select(p => p.GetProperty("sessionId").GetString()));
    }

    [Fact]
    public async Task WhenTheConnectionEnds_TheLinkGoes_AndARequestOnItIsRefused_NeverSentToThisComputer()
    {
        using var rig = new Rig();
        var mine = new Bridge();
        var bridge = new Bridge();
        rig.Local.Announce(new LocalTransportConfig(), mine);
        rig.Hosts.Announce(Remote, bridge);
        bridge.Drop();

        Assert.Equal(RemoteId, Assert.Single(rig.Told("host:unlinked")).GetProperty("sessionManagerId").GetString());
        Assert.False(rig.Routes.RouteFor(RemoteId).IsKnown);
        await rig.SendAsync("post:list", $$"""{"correlationId":"c1","sessionManagerId":"{{RemoteId}}"}""");
        Assert.Contains("not connected", Assert.Single(rig.Told("post:list:error")).GetProperty("error").GetString());
        Assert.DoesNotContain("post.list", mine.Asked);
        Assert.Equal(0, rig.Hosts.Connects + rig.Local.Connects);
    }

    [Fact]
    public void AConnectionThatReplacesOne_IsANewLink_WithNoUnlinkBetween()
    {
        using var rig = new Rig();
        var first = new Bridge();
        rig.Hosts.Announce(Remote, first);
        rig.Hosts.Announce(Remote, new Bridge());
        first.Drop();

        var epochs = rig.Told("host:linked").Select(p => p.GetProperty("epoch").GetInt64()).ToList();
        Assert.Equal(2, epochs.Distinct().Count());
        Assert.Empty(rig.Told("host:unlinked"));
        Assert.Single(rig.Registry.HostLinks);
    }

    [Fact]
    public void AConnectionThatEndedBeforeItWasHeardOf_LeavesNoLink()
    {
        using var rig = new Rig();
        rig.Hosts.Announce(Remote, new Bridge(), stillUp: false);
        Assert.Empty(rig.Registry.HostLinks);
        Assert.Empty(rig.Backend.LiveHosts);
    }

    [Fact]
    public async Task APageThatLoadsLater_AsksForTheLinks()
    {
        using var rig = new Rig();
        rig.Local.Announce(new LocalTransportConfig(), new Bridge());
        rig.Hosts.Announce(Remote, new Bridge());

        await rig.SendAsync("host:links", """{"correlationId":"c1"}""");

        var reply = Assert.Single(rig.Told("host:links:result"));
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal([RemoteId, "host:local"],
            reply.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("sessionManagerId").GetString()).OrderByDescending(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AHostUsedByAnotherSpellingThanItsConnections_IsListedOnce_ByTheNameThePageUses()
    {
        using var rig = new Rig();
        rig.Hosts.Announce(Remote, new Bridge());
        var connection = Assert.Single(rig.Backend.ConnectedHosts);

        var used = connection == "workspace://me@buildhost2" ? Uri : "workspace://me@buildhost2";
        await rig.Backend.GetLayoutAsync(used);
        Assert.Equal([used], rig.Backend.ConnectedHosts);
        Assert.Single(rig.Told("host:linked"));
    }

    [Fact]
    public async Task EveryConnectionAManagerMakes_IsAnnounced_OnceItIsUsable_TheOneAfterADropIncluded()
    {
        using var manager = new FakeHostManager();
        var usable = new ConcurrentQueue<bool>();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((ISessionBridgeManager)manager).BridgeConnected += (_, e) =>
        {
            usable.Enqueue(ReferenceEquals(manager.TryGetConnectedBridge(e.Config), e.Bridge));
            if (usable.Count == 2) second.TrySetResult();
        };

        var first = await manager.GetOrCreateAsync(new FakeHostConfig("box")).WaitAsync(TestTimeouts.Hang);
        Assert.Equal([true], usable);
        first.Drop();
        await second.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal([true, true], usable);
    }

    private sealed class Manager : ISessionBridgeManager
    {
        public ISessionBridge? Up;
        public int Connects;
        public event EventHandler<SessionBridgeConnectedEventArgs>? BridgeConnected;
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }

        public void Announce(TransportConfig config, ISessionBridge bridge, bool stillUp = true)
        {
            Up = stillUp ? bridge : null;
            BridgeConnected?.Invoke(this, new SessionBridgeConnectedEventArgs(config, bridge));
        }

        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => Up;
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref Connects);
            return Task.FromResult(Up!);
        }
        public void RemoveBridge(TransportConfig config) { }
    }

    private sealed class Bridge : ISessionBridge
    {
        private readonly ConcurrentQueue<string> _asked = new();
        public string[] Asked => [.. _asked];
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _asked.Enqueue(method);
            return Task.FromResult(new JsonRpcResponse(1L,
                JsonDocument.Parse("""{"daemonInstanceId":"d","rev":0,"desktops":[],"posts":[],"ok":true}""").RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Raise(string method, string json) =>
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, JsonDocument.Parse(json).RootElement.Clone()));
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("cut"));
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public IEnumerable<JsonElement> Messages => _messages.Select(m => JsonDocument.Parse(m).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
