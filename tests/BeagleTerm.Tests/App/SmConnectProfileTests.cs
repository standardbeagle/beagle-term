using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// An <c>sm:connect</c> that names a saved profile is served by the PROFILE. It used to be served
/// by the URI the page derived from <c>profile:connecting</c> — a lossy summary with no auth
/// method, no identity files and no alias — so a key-file or password-only profile connected as
/// an agent connect, and a restore did the same from the persisted URI.
/// </summary>
public sealed class SmConnectProfileTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly SessionTransportRegistry _registry = new();
    private readonly CapturingManager _workspaceManager = new();
    private readonly SessionStore _store = TempStore.Create();
    private readonly SmHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public SmConnectProfileTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new SmHandler(sender, new CapturingManager(), new Resolver(_workspaceManager), _registry, _store);
        _handler.Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _handler.Dispose();
        _store.Dispose();
    }

    private Task Connect(string payloadJson)
        => _routes["sm:connect"](JsonDocument.Parse(payloadJson).RootElement).WaitAsync(TestTimeouts.Hang);

    private List<(string Type, JsonElement Payload)> Messages() => _transport.Snapshot().Select(raw =>
    {
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }).ToList();

    private JsonElement Single(string type) => Assert.Single(Messages(), m => m.Type == type).Payload;

    private void Save(ConnectionProfile profile) => _store.UpsertConnectionProfile(profile);

    private static ConnectionProfile Ssh(string id, Func<ConnectionProfile, ConnectionProfile>? tweak = null)
    {
        var now = DateTime.UtcNow;
        var profile = new ConnectionProfile
        {
            Id = id,
            Name = "Build box",
            TransportKind = "ssh",
            Hostname = "10.20.30.40",
            Port = 22,
            Username = "deploy",
            CreatedAt = now,
            UpdatedAt = now,
        };
        return tweak is null ? profile : tweak(profile);
    }

    [Fact]
    public async Task AProfileConnect_UsesTheProfilesPolicy_NotTheUrisReparse()
    {
        // A hand-made profile: its policy is the user's. (An IMPORTED one connects under its Host
        // block's policy, whatever an earlier import stored — SshConfigAuthPolicyTests.)
        Save(Ssh("p-key", p => p with
        {
            AuthMethod = "keyfile",
            IdentityFiles = @"D:\keys\deploy-ed25519",
        }));
        _workspaceManager.NextResult = """{ "sessionManagerId": "sm-1", "daemonInstanceId": "d-1" }""";

        // The URI the page sends is what a reparse would have used: it carries none of the policy.
        await Connect("""
            { "connectionKind": "ssh", "connectionUri": "workspace://deploy@10.20.30.40:22",
              "profileId": "p-key", "sessionKey": "proc-1", "correlationId": "c1" }
            """);

        var config = Assert.IsType<WorkspaceTransportConfig>(Assert.Single(_workspaceManager.Configs));
        Assert.Equal(SshAuthMethod.KeyFile, config.AuthMethod);
        Assert.Equal([@"D:\keys\deploy-ed25519"], config.IdentityFiles);
        Assert.Equal("10.20.30.40", config.Hostname);
        Assert.Null(config.HostAlias);
        // The session is registered under the profile's config, so every later request routes on it.
        Assert.True(_registry.TryGet("sm-1", out var registered));
        Assert.Equal(config, registered);

        var reply = Single("sm:connected");
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal("p-key", reply.GetProperty("profileId").GetString());
        Assert.Equal("deploy@10.20.30.40:22", reply.GetProperty("connectionKey").GetString());
    }

    [Fact]
    public async Task APasswordOnlyProfile_ReachesTheBridgeAsPasswordOnly()
    {
        Save(Ssh("p-pw", p => p with { AuthMethod = "password" }));
        _workspaceManager.NextResult = """{ "sessionManagerId": "sm-2" }""";

        await Connect("""{ "connectionKind": "ssh", "profileId": "p-pw", "sessionKey": "k", "correlationId": "c1" }""");

        var config = Assert.IsType<WorkspaceTransportConfig>(Assert.Single(_workspaceManager.Configs));
        Assert.Equal(SshAuthMethod.Password, config.AuthMethod);
        Assert.Null(config.IdentityFiles);
    }

    [Fact]
    public async Task AProfileThatNoLongerExists_IsRefused_NeverConnectedByItsUri()
    {
        await Connect("""
            { "connectionKind": "ssh", "connectionUri": "workspace://deploy@10.20.30.40:22",
              "profileId": "p-gone", "correlationId": "c1" }
            """);

        Assert.Empty(_workspaceManager.Configs);
        var error = Single("sm:error");
        Assert.Equal("c1", error.GetProperty("correlationId").GetString());
        Assert.Contains("no longer exists", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AProfileThatCannotConnect_IsRefusedWithTheReason()
    {
        // Written past the service's validation (an older build, a hand edit): no hostname.
        Save(Ssh("p-bad", p => p with { Hostname = null }));

        await Connect("""{ "connectionKind": "ssh", "profileId": "p-bad", "correlationId": "c1" }""");

        Assert.Empty(_workspaceManager.Configs);
        var error = Single("sm:error").GetProperty("error").GetString();
        Assert.Contains("Build box", error);
        Assert.Contains("requires a hostname", error);
    }

    [Fact]
    public async Task ADockerProfile_IsRefusedWithTheReason_NotAsAnUnknownUri()
    {
        var now = DateTime.UtcNow;
        Save(new ConnectionProfile
        {
            Id = "p-docker", Name = "web", TransportKind = "docker", Container = "web-1",
            CreatedAt = now, UpdatedAt = now,
        });

        await Connect("""{ "connectionKind": "docker", "connectionUri": "docker://web-1", "profileId": "p-docker", "correlationId": "c1" }""");

        Assert.Empty(_workspaceManager.Configs);
        var error = Single("sm:error").GetProperty("error").GetString();
        Assert.Contains("cannot be opened yet", error);
        Assert.Contains("docker exec", error);
    }

    [Fact]
    public async Task AnUnreachableHost_IsAnsweredOnTheConnectsErrorChannel_WithoutInternals()
    {
        Save(Ssh("p-down"));
        _workspaceManager.Fail = new IOException("connect ECONNREFUSED 10.20.30.40:22 (internal detail)");

        await Connect("""{ "connectionKind": "ssh", "profileId": "p-down", "correlationId": "c1" }""");

        var error = Single("sm:error");
        Assert.Equal("c1", error.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("internal detail", error.GetProperty("error").GetString());
        Assert.False(_registry.TryGet("sm-1", out _));
    }

    // The page keys a process that has not connected — or failed to — by the URI it asked with,
    // and cannot resolve that URI the way the backend does (default user, default port, alias).
    // Every progress report and failure therefore carries the config's own key with that URI.
    [Fact]
    public async Task ConnectProgress_CarriesTheConfigsConnectionKey_AndTheUriItAnswers()
    {
        _workspaceManager.Stage = "bootstrap:probe";
        _workspaceManager.NextResult = """{ "sessionManagerId": "sm-4" }""";

        await Connect("""{ "connectionKind": "ssh", "connectionUri": "workspace://u@h", "correlationId": "c1" }""");

        var progress = Single("sm:connecting");
        Assert.Equal("c1", progress.GetProperty("correlationId").GetString());
        Assert.Equal("bootstrap:probe", progress.GetProperty("stage").GetString());
        // The URI named no port; the key the connection's state is reported under does.
        Assert.Equal("u@h:22", progress.GetProperty("connectionKey").GetString());
        Assert.Equal("workspace://u@h", progress.GetProperty("connectionUri").GetString());
    }

    [Fact]
    public async Task AFailedConnect_CarriesTheConfigsConnectionKey_SoTheFailedTileCanBeFound()
    {
        _workspaceManager.Fail = new IOException("refused");

        await Connect("""{ "connectionKind": "ssh", "connectionUri": "workspace://u@h", "correlationId": "c1" }""");

        var error = Single("sm:error");
        Assert.Equal("c1", error.GetProperty("correlationId").GetString());
        Assert.Equal("u@h:22", error.GetProperty("connectionKey").GetString());
        Assert.Equal("workspace://u@h", error.GetProperty("connectionUri").GetString());
    }

    [Fact]
    public async Task AConnectWithoutAProfile_IsStillServedByItsUri()
    {
        _workspaceManager.NextResult = """{ "sessionManagerId": "sm-3" }""";

        await Connect("""{ "connectionKind": "ssh", "connectionUri": "workspace://u@h:22", "correlationId": "c1" }""");

        var config = Assert.IsType<WorkspaceTransportConfig>(Assert.Single(_workspaceManager.Configs));
        Assert.Equal(SshAuthMethod.Agent, config.AuthMethod);
        Assert.False(Single("sm:connected").TryGetProperty("profileId", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectSaysThatItIsAWindows(bool remote)
    {
        using var handler = new SmHandler(new MessageSender(_transport, new JsonSerializerOptions()), new CapturingManager(),
            new Resolver(_workspaceManager), _registry, _store) { Window = BeagleTerm.App.WindowDeclaration.For(remote) };
        handler.Register((type, h) => _routes[type] = h);
        _workspaceManager.NextResult = """{ "sessionManagerId": "sm-w" }""";

        await Connect("""{ "connectionKind": "ssh", "connectionUri": "workspace://u@h:22", "correlationId": "c1" }""");

        var sent = Assert.Single(_workspaceManager.Connects);
        Assert.True(sent.GetProperty("window").GetBoolean());
        Assert.Equal(remote, sent.TryGetProperty("remote", out _));
    }

    [Fact]
    public async Task WithoutAStore_AProfileConnectIsRefused()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var handler = new SmHandler(sender, new CapturingManager(), new Resolver(_workspaceManager), _registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);

        await routes["sm:connect"](JsonDocument.Parse(
            """{ "connectionKind": "ssh", "profileId": "p1", "correlationId": "c1" }""").RootElement)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Empty(_workspaceManager.Configs);
        Assert.Equal("c1", Single("sm:error").GetProperty("correlationId").GetString());
    }

    // -- Stubs ----------------------------------------------------------------

    /// <summary>Records the config each connect asked for; answers sm.connect with <see cref="NextResult"/>.</summary>
    private sealed class CapturingManager : ISessionBridgeManager
    {
        public ConcurrentQueue<TransportConfig> Configs { get; } = new();
        public ConcurrentQueue<JsonElement> Connects { get; } = new();
        public string NextResult { get; set; } = """{ "sessionManagerId": "sm-x" }""";
        public Exception? Fail { get; set; }
        public string? Stage { get; set; }

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            if (Stage is { } stage) progress?.Report(new ConnectionProgress(stage, "Working..."));
            if (Fail is { } fail) return Task.FromException<ISessionBridge>(fail);
            Configs.Enqueue(config);
            return Task.FromResult<ISessionBridge>(new Bridge(NextResult, Connects));
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class Bridge(string result, ConcurrentQueue<JsonElement> connects) : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            // Only sm.connect carries the session; capability negotiation gets an empty answer.
            var body = method == "sm.connect" ? result : "{}";
            if (method == "sm.connect") connects.Enqueue(JsonSerializer.SerializeToElement(@params));
            return Task.FromResult(new JsonRpcResponse(1L, JsonDocument.Parse(body).RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    /// <summary>Workspace configs have a session server; docker ones do not (as in production).</summary>
    private sealed class Resolver(ISessionBridgeManager workspace) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config)
        {
            // A config path that does not exist: the developer's ~/.ssh/config is never read.
            config = TransportConfig.Parse(host,
                sshConfigPath: Path.Combine("/nonexistent", "beagle-no-ssh-config", Guid.NewGuid().ToString("N")));
            return config is not null;
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config is WorkspaceTransportConfig ? workspace : null;

        public bool IsRemoteDaemon(TransportConfig? config) => config is WorkspaceTransportConfig;
        public bool TriggerReconnect(string connectionKey) => false;
        public bool CancelConnect(string connectionKey) => false;
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
