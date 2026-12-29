using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Mosh;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's part of a Mosh connection: only when the session server says it has no session does it sign in to the host, and
/// what it started there goes to the session server in one request and nowhere else.
/// </summary>
public sealed class MoshConnectRelayTests : IDisposable
{
    private static readonly byte[] Key = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
    private static readonly string KeyText = Convert.ToBase64String(Key);

    private readonly SessionStore _store = TempStore.Create();
    private readonly SessionTransportRegistry _registry = new();
    private readonly Transport _transport = new();
    private readonly Bridge _bridge = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = [];
    private readonly List<string?> _started = [];
    private readonly SmHandler _connect;
    private readonly ProcessHandler _process;
    private MoshStart? _last;
    private Exception? _fails;

    public MoshConnectRelayTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var manager = new BridgeManager(_bridge);
        _connect = new SmHandler(sender, manager, new Resolver(), _registry, _store) { StartMosh = Start };
        _process = new ProcessHandler(sender, manager, _registry) { StartMosh = Start };
        _connect.Register((type, handler) => _routes[type] = handler);
        _process.Register((type, handler) => _routes[type] = handler);
        _registry.Register("sm-mosh", TransportConfig.Parse("mosh://dev@devbox")!);
    }

    public void Dispose()
    {
        _connect.Dispose();
        _process.Dispose();
        _store.Dispose();
    }

    private Task<MoshStart> Start(MoshTransportConfig config, string? line, IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        Assert.Equal("devbox", config.HostLabel);
        _started.Add(line);
        if (_fails is { } fails) return Task.FromException<MoshStart>(fails);
        return Task.FromResult(_last = new MoshStart([new IPEndPoint(IPAddress.Loopback, 60001)], [.. Key]));
    }

    private Task Connect() => _routes["sm:connect"](JsonSerializer.SerializeToElement(new
    {
        connectionKind = "mosh", connectionUri = "mosh://dev@devbox", sessionKey = "tab-1", correlationId = "c1",
    })).WaitAsync(TestTimeouts.Hang);

    private Task Spawn(object request) => _routes["process:spawn"](JsonSerializer.SerializeToElement(request)).WaitAsync(TestTimeouts.Hang);

    private JsonElement Only(string type) =>
        Assert.Single(_transport.Messages.Select(m => JsonDocument.Parse(m).RootElement), m => m.GetProperty("type").GetString() == type).GetProperty("payload");

    private void AssertNoKeyInWindow()
    {
        Assert.All(_transport.Messages, m => Assert.DoesNotContain(KeyText.TrimEnd('='), m));
        if (_last is { } last) Assert.All(last.Key, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task A_new_session_gets_a_server_and_a_waiting_one_none()
    {
        await Connect();
        Assert.Equal([null], _started);
        var sent = _bridge.Of("sm.connect");
        Assert.Equal(2, sent.Count);
        Assert.False(sent[0].TryGetProperty("mosh", out _));
        Assert.Equal(KeyText, sent[1].GetProperty("mosh").GetProperty("key").GetString());
        Only("sm:connected");
        AssertNoKeyInWindow();

        _bridge.NeedsServer = false;
        await Connect();
        Assert.Single(_started);
    }

    [Fact]
    public async Task Without_a_mosh_server_there_the_window_hears_what_to_do_and_gets_ssh_offered()
    {
        var problem = new HostSetupProblem(HostSetupKind.MoshServerMissing, "mosh-server is not installed there", "sudo apt-get install -y mosh", null) { SshUri = "workspace://dev@devbox" };
        _fails = ConnectionFailedException.HostSetupNeeded(problem, problem.Reason, "mosh:start", "devbox");
        await Connect();
        var setup = Only("sm:error").GetProperty("setup");
        Assert.Equal(("moshservermissing", "workspace://dev@devbox"), (setup.GetProperty("kind").GetString(), setup.GetProperty("sshUri").GetString()));
        Assert.Single(_bridge.Of("sm.connect"));
    }

    [Fact]
    public async Task Where_UDP_is_blocked_the_session_servers_words_come_through()
    {
        var blocked = MoshServerLaunch.UdpBlocked(60001, "workspace://dev@devbox");
        _bridge.Refusal = new JsonRpcError(JsonRpcProtocol.InternalError, blocked.Sentence("devbox"), JsonSerializer.SerializeToElement(new { setup = blocked.ForClient() }));
        await Connect();
        var error = Only("sm:error");
        Assert.Equal("moshudpblocked", error.GetProperty("setup").GetProperty("kind").GetString());
        Assert.Contains("60001", error.GetProperty("error").GetString());
        AssertNoKeyInWindow();
    }

    [Fact]
    public async Task A_line_gets_a_server_that_runs_it()
    {
        await Spawn(new { sessionManagerId = "sm-mosh", command = "sh", args = new[] { "-c", "make && ls" }, cols = 80, rows = 24, correlationId = "c2", cwdOf = "p-0" });
        Assert.Equal(["make && ls"], _started);
        var sent = _bridge.Of("process.spawn");
        Assert.Equal("{}", sent[0].GetProperty("remote").GetRawText());
        Assert.Equal(KeyText, sent[1].GetProperty("remote").GetProperty("mosh").GetProperty("key").GetString());
        Assert.All(sent, s => Assert.False(s.TryGetProperty("cwdOf", out _)));
        AssertNoKeyInWindow();
    }

    [Fact]
    public async Task A_line_that_gets_no_server_is_an_error_of_that_start()
    {
        _fails = new ConnectionFailedException(ConnectionFailureReason.AuthFailed, detail: "a detail for the log", stage: "ssh:auth", host: "devbox");
        await Spawn(new { sessionManagerId = "sm-mosh", command = "htop", cols = 80, rows = 24, correlationId = "c2" });
        var error = Only("process:error");
        Assert.Equal("c2", error.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("a detail for the log", error.GetRawText());
    }

    /// <summary>Answers as the session server does: without a started mosh-server it asks for one.</summary>
    private sealed class Bridge : ISessionBridge
    {
        private readonly ConcurrentQueue<(string Method, JsonElement Params)> _sent = new();
        public bool NeedsServer = true;
        public JsonRpcError? Refusal;
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public List<JsonElement> Of(string method) => [.. _sent.Where(s => s.Method == method).Select(s => s.Params)];

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var sent = JsonSerializer.SerializeToElement(@params);
            _sent.Enqueue((method, sent));
            if (method is not ("sm.connect" or "process.spawn")) return Task.FromResult(new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement.Clone(), null));
            var given = sent.TryGetProperty("mosh", out _) || sent.TryGetProperty("remote", out var remote) && remote.TryGetProperty("mosh", out _);
            var error = NeedsServer && !given ? new JsonRpcError(JsonRpcProtocol.MoshStartRequired, "needs a mosh-server") : Refusal;
            return Task.FromResult(error is null
                ? new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(new { sessionManagerId = "sm-new", processId = "p-1" }), null)
                : new JsonRpcResponse(1L, null, error));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Transport : IMessageTransport
    {
        public readonly ConcurrentQueue<string> Messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class BridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) =>
            Task.FromResult(bridge);
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class Resolver : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config)
        {
            // A config path that does not exist: the developer's ~/.ssh/config is never read.
            config = TransportConfig.Parse(host,
                sshConfigPath: Path.Combine("/nonexistent", "beagle-no-ssh-config", Guid.NewGuid().ToString("N")));
            return config is not null;
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => null; // this computer's session server

        public bool IsRemoteDaemon(TransportConfig? config) => config is WorkspaceTransportConfig;
        public bool TriggerReconnect(string connectionKey) => false;
        public bool CancelConnect(string connectionKey) => false;
    }
}
