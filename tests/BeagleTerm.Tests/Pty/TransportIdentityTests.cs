using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// One owner per transport decision.
///
/// <para>
/// A config's identity (kind, connection key, URI, label), the route from a session manager to its
/// bridge manager, and the by-key connection controls were each a <c>config switch</c> or a
/// downcast copied into several services, and the copies had drifted. These pin the single
/// answers, and — because the controls are default interface members — that the real managers
/// actually IMPLEMENT them rather than silently inheriting a no-op.
/// </para>
/// </summary>
public sealed class TransportIdentityTests
{
    public static TheoryData<TransportConfig, string, string?, string?, string> Identities => new()
    {
        { new LocalTransportConfig(), "local", "local", null, "local" },
        { new WslTransportConfig { Distro = "Ubuntu" }, "wsl", "Ubuntu", "wsl://Ubuntu", "Ubuntu" },
        // The default distro: keyed "default", named by a bare wsl:// (not wsl://default).
        { new WslTransportConfig(), "wsl", "default", "wsl://", "WSL" },
        { new WorkspaceTransportConfig { Hostname = "box", Port = 2222, Username = "me" },
            "workspace", "me@box:2222", "workspace://me@box:2222", "box" },
        // No session server behind these, so no connection key.
        { new SshTransportConfig { Hostname = "box", Port = 22, Username = "me" },
            "ssh", null, "ssh://me@box:22", "box" },
        { new DockerTransportConfig { Container = "web" }, "docker", null, "docker://web", "web" },
    };

    [Theory]
    [MemberData(nameof(Identities))]
    public void Config_AnswersItsOwnIdentity(
        TransportConfig config, string kind, string? key, string? uri, string label)
    {
        Assert.Equal(kind, config.Kind);
        Assert.Equal(key, config.ConnectionKey);
        Assert.Equal(uri, config.Uri);
        Assert.Equal(label, config.HostLabel);
    }

    [Fact]
    public void WorkspaceKey_FillsInTheCurrentUser_SoOneHostIsOneConnection()
        => Assert.Equal($"{Environment.UserName}@box:22",
            new WorkspaceTransportConfig { Hostname = "box" }.ConnectionKey);

    /// <summary>A config's URI must name the same connection when it is parsed back.</summary>
    [Theory]
    [InlineData("wsl://Ubuntu")]
    [InlineData("wsl://")]
    [InlineData("workspace://me@box.invalid:2222")]
    public void Uri_RoundTripsThroughParse(string uri)
    {
        var config = TransportConfig.Parse(uri, sshConfigPath: Path.Combine(Path.GetFullPath("/nonexistent"), "no-such-ssh-config"));

        Assert.NotNull(config);
        Assert.Equal(uri, config!.Uri);
    }

    // -- The route from a session manager to its bridge manager --------------

    private sealed class StubManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new NotSupportedException();
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    [Fact]
    public void ServingManager_IsTheLocalDaemon_ForAPsRemoteTab_AndNothingForLocalOrRawSsh()
    {
        var workspace = new StubManager();
        var wsl = new StubManager();
        var local = new StubManager();
        var resolver = new TransportResolver(new BridgeManagerSet(workspace, wsl, local));

        // psremote:// is opened and owned by the LOCAL daemon: a tab on it is served there...
        Assert.Same(local, resolver.GetServingManager(TransportConfig.Parse("psremote://srv?transport=wsman")));
        // ...while it is still not a REMOTE daemon (IsRemoteDaemon / GetBridgeManager).
        Assert.Null(resolver.GetBridgeManager(TransportConfig.Parse("psremote://srv?transport=wsman")));
        Assert.Same(workspace, resolver.GetServingManager(TransportConfig.Parse("workspace://u@h")));
        Assert.Same(wsl, resolver.GetServingManager(TransportConfig.Parse("wsl://Ubuntu")));
        // local:// is not a host a tab is opened on; ssh:// has no session server.
        Assert.Null(resolver.GetServingManager(new LocalTransportConfig()));
        Assert.Null(resolver.GetServingManager(TransportConfig.Parse("ssh://u@h")));
    }

    [Fact]
    public void RouteFor_SaysWhatItFound_AndAlwaysYieldsAUsableRoute()
    {
        var local = new StubManager();
        var wsl = new StubManager();
        var registry = new SessionTransportRegistry();
        registry.Register("sm-local", new LocalTransportConfig());
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        registry.Register("sm-raw-ssh", new SshTransportConfig { Hostname = "box" });
        var routes = new SessionManagerBridgeResolver(local, new TransportResolver(new StubManager(), wsl), registry);

        var remote = routes.RouteFor("sm-wsl");
        Assert.Same(wsl, remote.Manager);
        Assert.Equal(new WslTransportConfig { Distro = "Ubuntu" }, remote.Config);
        Assert.True(remote is { IsLocal: false, IsKnown: true, HasBridgeManager: true });

        Assert.True(routes.RouteFor("sm-local") is { IsLocal: true, IsKnown: true, HasBridgeManager: true });
        // No session manager named: the default (local) route, and nothing unknown about it.
        Assert.True(routes.RouteFor(null) is { IsLocal: true, IsKnown: true });

        // A NAMED id this backend never registered still routes locally (the local daemon may
        // well hold it after a backend restart) — but says it is a fallback, so a caller whose
        // answer would be read as proof can decline to give one.
        var unknown = routes.RouteFor("sm-stale");
        Assert.Same(local, unknown.Manager);
        Assert.True(unknown is { IsLocal: true, IsKnown: false });

        // Registered, but its transport has no session server.
        Assert.True(routes.RouteFor("sm-raw-ssh") is { IsLocal: true, IsKnown: true, HasBridgeManager: false });
    }

    [Fact]
    public void ManagerFor_IsNullOnlyForATransportWithNoSessionServer()
    {
        var local = new StubManager();
        var workspace = new StubManager();
        var routes = new SessionManagerBridgeResolver(
            local, new TransportResolver(workspace, new StubManager()), new SessionTransportRegistry());

        Assert.Same(local, routes.ManagerFor(new LocalTransportConfig()));
        Assert.Same(workspace, routes.ManagerFor(new WorkspaceTransportConfig { Hostname = "box" }));
        Assert.Null(routes.ManagerFor(new DockerTransportConfig { Container = "web" }));
    }

    // -- The by-key controls are real on the real managers --------------------

    /// <summary>
    /// The state event and the controls are default interface members, and a member declared on a
    /// derived class does not implement an interface listed on its base. If the SSH manager's
    /// overrides ever stopped reaching the interface, every caller would silently get the no-op
    /// default — no state forwarded, no disconnect — with nothing failing to compile.
    /// </summary>
    [Fact]
    public void SshManager_ThroughTheInterface_DisconnectsAndReportsIt()
    {
        using var concrete = new WorkspaceConnectionManager();
        ISessionBridgeManager manager = concrete;
        var states = new List<(string Key, ConnectionStateKind State)>();
        manager.ConnectionStateChanged += (_, e) => states.Add((e.ConnectionKey, e.State));

        manager.Disconnect("me@box:22");

        Assert.Equal([("me@box:22", ConnectionStateKind.Disconnected)], states);
    }

    [Fact]
    public void Resolver_AddressesTheManagersAsASet()
    {
        using var workspace = new WorkspaceConnectionManager();
        var resolver = new TransportResolver(workspace, new StubManager());
        var states = new List<ConnectionStateKind>();
        workspace.ConnectionStateChanged += (_, e) => states.Add(e.State);

        // Nobody owns this key: nothing is restarted, nothing was in flight to cancel.
        Assert.False(resolver.TriggerReconnect("nobody@nowhere:22"));
        Assert.False(resolver.CancelConnect("nobody@nowhere:22"));

        resolver.Disconnect("me@box:22");
        Assert.Equal([ConnectionStateKind.Disconnected], states);
    }
}
