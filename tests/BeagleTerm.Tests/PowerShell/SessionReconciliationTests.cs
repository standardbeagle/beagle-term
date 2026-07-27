using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Tests for post-reconnect session reconciliation:
/// - BridgeSessionContext.ConnectionKey exposure
/// - SessionContextManager.GetSessionsByConnectionKey
/// </summary>
public class SessionReconciliationTests : IDisposable
{
    private readonly SessionManager _sessionManager;
    private readonly FakeBridgeManager _workspaceBridgeManager;
    private readonly FakeBridgeManager _wslBridgeManager;
    private readonly SessionContextManager _manager;

    public SessionReconciliationTests()
    {
        _sessionManager = new SessionManager();
        _workspaceBridgeManager = new FakeBridgeManager();
        _wslBridgeManager = new FakeBridgeManager();
        _manager = new SessionContextManager(_sessionManager, _workspaceBridgeManager, _wslBridgeManager);
    }

    public void Dispose()
    {
        _manager.Dispose();
        _sessionManager.Dispose();
    }

    // --- BridgeSessionContext.ConnectionKey ---

    [Fact]
    public void ConnectionKey_WorkspaceSession_MatchesExpectedFormat()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 22, Username = "alice" };
        _manager.RegisterBridgeSession("ws-1", config);

        var context = _manager.GetContext("ws-1") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal("alice@devbox:22", context!.ConnectionKey);
    }

    [Fact]
    public void ConnectionKey_WorkspaceSession_UsesEnvUserWhenUsernameNull()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 2222 };
        _manager.RegisterBridgeSession("ws-2", config);

        var context = _manager.GetContext("ws-2") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal($"{Environment.UserName}@devbox:2222", context!.ConnectionKey);
    }

    [Fact]
    public void ConnectionKey_WslSession_MatchesDistro()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("wsl-1", config);

        var context = _manager.GetContext("wsl-1") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal("Ubuntu", context!.ConnectionKey);
    }

    [Fact]
    public void ConnectionKey_WslSession_DefaultDistro()
    {
        var config = new WslTransportConfig { Distro = null };
        _manager.RegisterBridgeSession("wsl-2", config);

        var context = _manager.GetContext("wsl-2") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal("default", context!.ConnectionKey);
    }

    // --- GetSessionsByConnectionKey ---

    [Fact]
    public void GetSessionsByConnectionKey_ReturnsMatchingSessions()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 22, Username = "alice" };
        _manager.RegisterBridgeSession("s1", config);
        _manager.RegisterBridgeSession("s2", config);

        var sessions = _manager.GetSessionsByConnectionKey("alice@devbox:22");
        Assert.Equal(2, sessions.Count);
        Assert.Contains(sessions, s => s.Id == "s1");
        Assert.Contains(sessions, s => s.Id == "s2");
    }

    [Fact]
    public void GetSessionsByConnectionKey_ReturnsEmptyForUnknownKey()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 22, Username = "alice" };
        _manager.RegisterBridgeSession("s1", config);

        var sessions = _manager.GetSessionsByConnectionKey("bob@other:22");
        Assert.Empty(sessions);
    }

    [Fact]
    public void GetSessionsByConnectionKey_DoesNotReturnDifferentConnectionSessions()
    {
        var config1 = new WorkspaceTransportConfig { Hostname = "host-a", Port = 22, Username = "alice" };
        var config2 = new WorkspaceTransportConfig { Hostname = "host-b", Port = 22, Username = "alice" };

        _manager.RegisterBridgeSession("s1", config1);
        _manager.RegisterBridgeSession("s2", config2);

        var sessionsA = _manager.GetSessionsByConnectionKey("alice@host-a:22");
        Assert.Single(sessionsA);
        Assert.Equal("s1", sessionsA[0].Id);

        var sessionsB = _manager.GetSessionsByConnectionKey("alice@host-b:22");
        Assert.Single(sessionsB);
        Assert.Equal("s2", sessionsB[0].Id);
    }

    [Fact]
    public void GetSessionsByConnectionKey_ReturnsEmptyAfterUnregister()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 22, Username = "alice" };
        _manager.RegisterBridgeSession("s1", config);
        _manager.UnregisterSession("s1");

        var sessions = _manager.GetSessionsByConnectionKey("alice@devbox:22");
        Assert.Empty(sessions);
    }

    [Fact]
    public void GetSessionsByConnectionKey_ThrowsOnNull()
    {
        Assert.Throws<ArgumentNullException>(() =>
            _manager.GetSessionsByConnectionKey(null!));
    }

    [Fact]
    public void GetSessionsByConnectionKey_MixedWorkspaceAndWsl()
    {
        var wsConfig = new WorkspaceTransportConfig { Hostname = "devbox", Port = 22, Username = "alice" };
        var wslConfig = new WslTransportConfig { Distro = "Ubuntu" };

        _manager.RegisterBridgeSession("ws-1", wsConfig);
        _manager.RegisterBridgeSession("wsl-1", wslConfig);

        var wsSessions = _manager.GetSessionsByConnectionKey("alice@devbox:22");
        Assert.Single(wsSessions);
        Assert.Equal("ws-1", wsSessions[0].Id);

        var wslSessions = _manager.GetSessionsByConnectionKey("Ubuntu");
        Assert.Single(wslSessions);
        Assert.Equal("wsl-1", wslSessions[0].Id);
    }

    [Fact]
    public void GetSessionsByConnectionKey_AfterUnregisterAll_ReturnsEmpty()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 22, Username = "alice" };
        _manager.RegisterBridgeSession("s1", config);
        _manager.RegisterBridgeSession("s2", config);

        _manager.UnregisterAll();

        var sessions = _manager.GetSessionsByConnectionKey("alice@devbox:22");
        Assert.Empty(sessions);
    }
}
