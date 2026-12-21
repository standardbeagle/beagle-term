using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Messaging;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host's own router attaches the phone courier to this computer's session server and to every host it watches. Were that lost,
/// messages would only wait, and nobody would see why. The router is the real one with the web host's options; its database, bridges and
/// key are the test's.
/// </summary>
[Collection("ConnectionManagerSingleton")]
public sealed class RemoteRouterCourierTests
{
    private static readonly string Key = new('7', 64);
    private static readonly string HomeId = "h-" + new string('a', 32), BoxId = "h-" + new string('b', 32);

    [Fact]
    public async Task TheRemoteRouter_CarriesBetweenThisComputerAndAWatchedHost()
    {
        using var store = TempStore.Create();
        store.UpsertConnectionProfile(new ConnectionProfile { Id = "p1", Name = "box", TransportKind = "ssh", Hostname = "box", Username = "me" });
        using Daemon home = new(HomeId), box = new(BoxId);
        using var sessions = new SessionManager();
        await using var router = new MessageRouter(new NoTransport(), sessions, attention: null, WebHost.RouterOptions,
            new MessageRouter.Seams(store, _ => Task.FromResult<ISessionBridge?>(home), _ => new Manager(box), () => Key));
        await using var homeDaemon = new HomeDaemon(_ => Task.FromResult<ISessionBridge>(home), () => HomeKind.Local);
        using var registration = new WebHostRegistration(_ => throw new InvalidOperationException("not asked"), () => "");
        WebHost.WireHome(homeDaemon, router, registration);
        await homeDaemon.GetAsync(CancellationToken.None);

        // Each is asked what waits for the other, which takes both being attached, as a remote window with its own proof.
        await EventWaiters.WaitForConditionAsync(() => home.AskedFor(BoxId) && box.AskedFor(HomeId), TestTimeouts.Hang, "both are asked what waits for the other");
        foreach (var daemon in new[] { home, box })
        {
            var said = daemon.Introductions.Last();
            Assert.True(said.GetProperty("remote").GetBoolean());
            Assert.Equal(CourierProof.For(Key, daemon.HostId), said.GetProperty("proof").GetString());
        }
    }

    /// <summary>The web host ends its router last of all: no message is still being carried when that returns.</summary>
    [Fact]
    public async Task TheRemoteRouterIsDisposed_OnceNothingIsBeingCarried()
    {
        using var store = TempStore.Create();
        using Daemon home = new(HomeId) { Hold = new() };
        using var sessions = new SessionManager();
        var router = new MessageRouter(new NoTransport(), sessions, attention: null, WebHost.RouterOptions,
            new MessageRouter.Seams(store, _ => Task.FromResult<ISessionBridge?>(home), _ => new Manager(home), () => Key));
        await using var homeDaemon = new HomeDaemon(_ => Task.FromResult<ISessionBridge>(home), () => HomeKind.Local);
        using var registration = new WebHostRegistration(_ => throw new InvalidOperationException("not asked"), () => "");
        WebHost.WireHome(homeDaemon, router, registration);
        await homeDaemon.GetAsync(CancellationToken.None);
        await EventWaiters.WaitForConditionAsync(() => home.Introductions.Any(), TestTimeouts.Hang, "the courier asks home who it is");

        var closing = router.DisposeAsync().AsTask();
        await Task.WhenAny(closing, Task.Delay(200));
        Assert.False(closing.IsCompleted, "the router was disposed with a pass still running");
        home.Hold.SetResult();
        await closing.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>
    /// A bridge that keeps a cancelled request past the courier's wait: the courier ends all the same and names what is still held, and
    /// the bridge's own end of that request afterwards (it fails it, as a disposed bridge does) reaches no one and leaves nothing tracked.
    /// </summary>
    [Fact]
    public async Task ACourierThatCannotWait_NamesTheHeldRequest_AndItsLaterEndIsHarmless()
    {
        using Daemon home = new(HomeId) { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var courier = new DeliveryCourier(WindowDeclaration.Remote, "here") { StopWait = TimeSpan.FromMilliseconds(100) };
        try
        {
            courier.Attach(null, home);
            await EventWaiters.WaitForConditionAsync(() => home.Introductions.Any(), TestTimeouts.Hang, "the courier asks home who it is");

            await courier.DisposeAsync().AsTask().WaitAsync(TestTimeouts.Hang);
            Assert.StartsWith("delivery.courier on ", courier.StillRunning());

            home.Hold.SetException(new ObjectDisposedException("bridge"));
            await EventWaiters.WaitForConditionAsync(() => courier.StillRunning() == "", TestTimeouts.Hang, "the failed request is no longer tracked");
        }
        finally { home.Hold.TrySetResult(); }
    }

    /// <summary>A session server as far as a courier needs one: it has an id, and nothing waits.</summary>
    private sealed class Daemon(string hostId) : ISessionBridge
    {
        private readonly ConcurrentQueue<(string Method, JsonElement Params)> _calls = new();
        public string HostId => hostId;
        /// <summary>The courier's first call is answered only then, whatever it was cancelled for.</summary>
        public TaskCompletionSource? Hold { get; init; }
        public string Host => "box";
        public IEnumerable<JsonElement> Introductions => _calls.Where(c => c.Method == "delivery.courier").Select(c => c.Params);
        public bool AskedFor(string toHost) => _calls.Any(c => c.Method == "delivery.pending" && c.Params.GetProperty("toHost").GetString() == toHost);

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _calls.Enqueue((method, JsonSerializer.SerializeToElement(@params)));
            if (method == "delivery.courier" && Hold is { } hold) await hold.Task.WaitAsync(TestTimeouts.Hang, CancellationToken.None);
            object? result = method switch
            {
                "server.capabilities" => new { features = new[] { BeagleTerm.App.RemoteAccess.RemoteHostWatch.RemoteWindowFeature, "msg.send.whenReady" } },
                "health" => new { status = "ok", hostName = "box" },
                "delivery.courier" => new { hostId, daemonInstanceId = "i-" + hostId },
                "delivery.pending" => new { floor = 0, items = Array.Empty<object>() },
                _ => null,
            };
            return result is null ? new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found"))
                : new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(result), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class Manager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public RemoteConnectPolicy ConnectPolicy => RemoteConnectPolicy.AttachOnly;
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) =>
            Task.FromResult(bridge);
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class NoTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
