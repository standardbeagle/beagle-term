using BeagleTerm.App;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for <see cref="TransportResolver"/> — verifies URI parsing,
/// bridge manager resolution, and remote daemon detection.
/// </summary>
public class TransportResolverTests
{
    private readonly StubBridgeManager _workspaceManager = new();
    private readonly StubBridgeManager _wslManager = new();
    private readonly TransportResolver _resolver;

    public TransportResolverTests()
    {
        _resolver = new TransportResolver(_workspaceManager, _wslManager);
    }

    // ---- TryParse ----

    [Fact]
    public void TryParse_NullHost_ReturnsTrue_NullConfig()
    {
        var result = _resolver.TryParse(null, out var config);
        Assert.True(result);
        Assert.Null(config);
    }

    [Fact]
    public void TryParse_LocalHost_ReturnsTrue_NullConfig()
    {
        var result = _resolver.TryParse("local", out var config);
        Assert.True(result);
        Assert.Null(config);
    }

    [Fact]
    public void TryParse_WorkspaceUri_ReturnsWorkspaceConfig()
    {
        var result = _resolver.TryParse("workspace://user@host", out var config);
        Assert.True(result);
        Assert.IsType<WorkspaceTransportConfig>(config);
        var ws = (WorkspaceTransportConfig)config!;
        Assert.Equal("host", ws.Hostname);
        Assert.Equal("user", ws.Username);
    }

    [Fact]
    public void TryParse_WslUri_ReturnsWslConfig()
    {
        var result = _resolver.TryParse("wsl://Ubuntu", out var config);
        Assert.True(result);
        Assert.IsType<WslTransportConfig>(config);
        var wsl = (WslTransportConfig)config!;
        Assert.Equal("Ubuntu", wsl.Distro);
    }

    [Fact]
    public void TryParse_DockerUri_ReturnsDockerConfig()
    {
        var result = _resolver.TryParse("docker://mycontainer", out var config);
        Assert.True(result);
        Assert.IsType<DockerTransportConfig>(config);
    }

    [Fact]
    public void TryParse_InvalidUri_ReturnsFalse()
    {
        // "http://foo" is not a recognized scheme and not a valid SSH alias
        var result = _resolver.TryParse("http://google.com", out var config);
        Assert.False(result);
        Assert.Null(config);
    }

    [Fact]
    public void TryParse_SshUri_ReturnsSshConfig()
    {
        var result = _resolver.TryParse("ssh://user@myhost", out var config);
        Assert.True(result);
        Assert.IsType<SshTransportConfig>(config);
    }

    // ---- GetBridgeManager ----

    [Fact]
    public void GetBridgeManager_NullConfig_ReturnsNull()
    {
        var manager = _resolver.GetBridgeManager(null);
        Assert.Null(manager);
    }

    [Fact]
    public void GetBridgeManager_WorkspaceConfig_ReturnsWorkspaceManager()
    {
        var config = new WorkspaceTransportConfig { Hostname = "host" };
        var manager = _resolver.GetBridgeManager(config);
        Assert.Same(_workspaceManager, manager);
    }

    [Fact]
    public void GetBridgeManager_WslConfig_ReturnsWslManager()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var manager = _resolver.GetBridgeManager(config);
        Assert.Same(_wslManager, manager);
    }

    [Fact]
    public void GetBridgeManager_SshConfig_ReturnsNull()
    {
        var config = new SshTransportConfig { Hostname = "host" };
        var manager = _resolver.GetBridgeManager(config);
        Assert.Null(manager);
    }

    [Fact]
    public void GetBridgeManager_DockerConfig_ReturnsNull()
    {
        var config = new DockerTransportConfig { Container = "c" };
        var manager = _resolver.GetBridgeManager(config);
        Assert.Null(manager);
    }

    // ---- IsRemoteDaemon ----

    [Fact]
    public void IsRemoteDaemon_NullConfig_ReturnsFalse()
    {
        Assert.False(_resolver.IsRemoteDaemon(null));
    }

    [Fact]
    public void IsRemoteDaemon_WorkspaceConfig_ReturnsTrue()
    {
        var config = new WorkspaceTransportConfig { Hostname = "host" };
        Assert.True(_resolver.IsRemoteDaemon(config));
    }

    [Fact]
    public void IsRemoteDaemon_WslConfig_ReturnsTrue()
    {
        var config = new WslTransportConfig();
        Assert.True(_resolver.IsRemoteDaemon(config));
    }

    [Fact]
    public void IsRemoteDaemon_SshConfig_ReturnsFalse()
    {
        var config = new SshTransportConfig { Hostname = "host" };
        Assert.False(_resolver.IsRemoteDaemon(config));
    }

    [Fact]
    public void IsRemoteDaemon_DockerConfig_ReturnsFalse()
    {
        var config = new DockerTransportConfig { Container = "c" };
        Assert.False(_resolver.IsRemoteDaemon(config));
    }

    // ---- TriggerReconnect ----

    [Fact]
    public void TriggerReconnect_KeyNoWorkspaceManagerOwns_ReturnsFalseSoCallerStillAcquires()
    {
        // The resolver must reach the WSL branch (cancel the old bootstrap) for a key the
        // workspace manager does not know, and must NOT report "reconnect under way" — the
        // caller (SmHandler) only acquires a bridge itself when this returns false.
        using var workspace = new WorkspaceConnectionManager();
        using var wsl = new WslConnectionManager();
        var resolver = new TransportResolver(workspace, wsl);

        Assert.False(resolver.TriggerReconnect("wsl://Ubuntu-test-not-connected"));
    }

    // ---- Stub ----

    private sealed class StubBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new NotSupportedException();
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>
    /// The window's "Start it again" arrives as a reconnect of the key <c>local</c>. The resolver asked the remote
    /// managers only, so the button did nothing (found by windows-crash-loop.spec.ts killing the real server).
    /// </summary>
    [Fact]
    public async Task TriggerReconnect_OfThisComputersKey_ReachesItsManager()
    {
        var started = 0;
        using var local = new LocalSessionBridgeManager
        {
            BackoffMs = [1, 1, 1],
            BridgeFactory = _ => { Interlocked.Increment(ref started); return Task.FromResult<ISessionBridge?>(null); },
        };
        var resolver = new TransportResolver(new BridgeManagerSet(_workspaceManager, _wslManager, local));

        Assert.True(resolver.TriggerReconnect(TransportConfig.LocalConnectionKey));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref started) == 0 && sw.Elapsed < Helpers.TestTimeouts.Hang) await Task.Delay(10);
        Assert.True(Volatile.Read(ref started) > 0, "the local manager was asked to start its server");
        Assert.False(resolver.TriggerReconnect("nobody@nowhere:22"));
    }
}
