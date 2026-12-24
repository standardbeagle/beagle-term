using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// One in-process <see cref="SessionManager"/> for the class, holding at most one session, built on
/// first use. Three tests need a session the in-process manager KNOWS (their claim is that knowing
/// it is not the same as the context manager being able to route it), and a <see cref="Session"/>
/// is a whole PowerShell host. They each built their own; none of them changes it, and every test
/// still gets a fresh <see cref="SessionContextManager"/>, which is where all registration lives.
/// </summary>
public sealed class InProcessSessionFixture : IDisposable
{
    private readonly Lazy<Session> _session;

    public SessionManager SessionManager { get; } = new();

    public InProcessSessionFixture() => _session = new(() => SessionManager.CreateSession("in-process"));

    /// <summary>A session the in-process <see cref="SessionManager"/> holds. Built on first use.</summary>
    public Session Session => _session.Value;

    public void Dispose() => SessionManager.Dispose();
}

public class SessionContextManagerTests : IClassFixture<InProcessSessionFixture>, IDisposable
{
    private readonly InProcessSessionFixture _inProcess;
    private readonly SessionManager _sessionManager;
    private readonly FakeBridgeManager _workspaceBridgeManager;
    private readonly FakeBridgeManager _wslBridgeManager;
    private readonly SessionContextManager _manager;

    public SessionContextManagerTests(InProcessSessionFixture inProcess)
    {
        _inProcess = inProcess;
        _sessionManager = inProcess.SessionManager;
        _workspaceBridgeManager = new FakeBridgeManager();
        _wslBridgeManager = new FakeBridgeManager();
        _manager = new SessionContextManager(_workspaceBridgeManager, _wslBridgeManager);
    }

    // The SessionManager is the fixture's and outlives this test.
    public void Dispose() => _manager.Dispose();

    // --- Constructor validation ---

    [Fact]
    public void Constructor_ThrowsOnNullWorkspaceBridgeManager()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new SessionContextManager(null!, _wslBridgeManager));
    }

    [Fact]
    public void Constructor_ThrowsOnNullWslBridgeManager()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new SessionContextManager(_workspaceBridgeManager, null!));
    }

    // --- RegisterBridgeSession ---

    [Fact]
    public void RegisterBridgeSession_TracksWslSession()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("wsl-1", config);

        Assert.True(_manager.IsRegistered("wsl-1"));
    }

    [Fact]
    public void RegisterBridgeSession_TracksWorkspaceSession()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox" };
        _manager.RegisterBridgeSession("ws-1", config);

        Assert.True(_manager.IsRegistered("ws-1"));
    }

    [Fact]
    public void RegisterBridgeSession_ThrowsOnNullSessionId()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        Assert.Throws<ArgumentNullException>(() => _manager.RegisterBridgeSession(null!, config));
    }

    [Fact]
    public void RegisterBridgeSession_ThrowsOnNullConfig()
    {
        Assert.Throws<ArgumentNullException>(() => _manager.RegisterBridgeSession("s1", null!));
    }

    [Fact]
    public void RegisterBridgeSession_OverwritesPreviousRegistration()
    {
        var config1 = new WslTransportConfig { Distro = "Ubuntu" };
        var config2 = new WslTransportConfig { Distro = "Debian" };

        _manager.RegisterBridgeSession("s1", config1);
        _manager.RegisterBridgeSession("s1", config2);

        Assert.True(_manager.IsRegistered("s1"));

        var context = _manager.GetContext("s1") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal("Debian", context!.Host);
    }

    [Fact]
    public void RegisterBridgeSession_SameConnectionTwice_ReusesSameContext()
    {
        // Two GUI processes that share one sessionManagerId (the restore loop reuses
        // an existing SM for same-host processes) register the same sessionId twice
        // with the SAME connection. Registration must be idempotent — reuse the
        // existing context rather than overwrite it without disposing (which leaked
        // the prior context's execution queue + bridge subscription).
        _manager.RegisterBridgeSession("shared-1", new WslTransportConfig { Distro = "Ubuntu" });
        var first = _manager.GetContext("shared-1");

        _manager.RegisterBridgeSession("shared-1", new WslTransportConfig { Distro = "Ubuntu" });
        var second = _manager.GetContext("shared-1");

        Assert.Same(first, second);
        // And no duplicate context accumulated for that connection.
        Assert.Single(_manager.GetSessionsByConnectionKey("Ubuntu"));
    }

    // --- UnregisterSession ---

    [Fact]
    public void UnregisterSession_RemovesRemoteSession()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);

        _manager.UnregisterSession("s1");

        Assert.False(_manager.IsRegistered("s1"));
    }

    [Fact]
    public void UnregisterSession_NoOpForUnknownSession()
    {
        _manager.UnregisterSession("nonexistent");
    }

    [Fact]
    public void UnregisterSession_ThrowsOnNullSessionId()
    {
        Assert.Throws<ArgumentNullException>(() => _manager.UnregisterSession(null!));
    }

    // --- IsRegistered ---

    [Fact]
    public void IsRegistered_ReturnsFalseForUnregisteredLocalSession()
    {
        var session = _inProcess.Session;
        Assert.False(_manager.IsRegistered(session.Id));
    }

    [Fact]
    public void IsRegistered_ReturnsFalseForUnknownSession()
    {
        Assert.False(_manager.IsRegistered("unknown-id"));
    }

    [Fact]
    public void IsRegistered_ThrowsOnNullSessionId()
    {
        Assert.Throws<ArgumentNullException>(() => _manager.IsRegistered(null!));
    }

    // --- GetContext ---

    [Fact]
    public void GetContext_ReturnsRemoteForRegisteredSession()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("remote-1", config);

        var context = _manager.GetContext("remote-1");

        Assert.IsType<BridgeSessionContext>(context);
        Assert.Equal("remote-1", context.Id);
    }

    [Fact]
    public void GetContext_ThrowsForUnregisteredSession()
    {
        var session = _inProcess.Session;

        Assert.Throws<InvalidOperationException>(() => _manager.GetContext(session.Id));
    }

    [Fact]
    public void GetContext_ThrowsForUnknownSession()
    {
        Assert.Throws<InvalidOperationException>(() => _manager.GetContext("nonexistent-id"));
    }

    [Fact]
    public void GetContext_RemoteTakesPriorityOverLocal()
    {
        // Create a local session, then register same ID as remote
        var session = _inProcess.Session;
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession(session.Id, config);

        var context = _manager.GetContext(session.Id);

        Assert.IsType<BridgeSessionContext>(context);
    }

    [Fact]
    public void GetContext_ThrowsOnNullSessionId()
    {
        Assert.Throws<ArgumentNullException>(() => _manager.GetContext(null!));
    }

    // --- TryGetContext ---

    [Fact]
    public void TryGetContext_ReturnsContextForRegisteredSession()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);

        var context = _manager.TryGetContext("s1");

        Assert.NotNull(context);
        Assert.IsType<BridgeSessionContext>(context);
    }

    [Fact]
    public void TryGetContext_ReturnsNullForUnknownSession()
    {
        var context = _manager.TryGetContext("unknown");
        Assert.Null(context);
    }

    [Fact]
    public void TryGetContext_ThrowsOnNullSessionId()
    {
        Assert.Throws<ArgumentNullException>(() => _manager.TryGetContext(null!));
    }

    // --- GetLocalContext ---

    [Fact]
    public void GetLocalContext_ThrowsWhenNoSessionsRegistered()
    {
        Assert.Throws<InvalidOperationException>(() => _manager.GetLocalContext());
    }

    // --- GetContextForSession ---

    [Fact]
    public void GetContextForSession_ReturnsSpecificSessionWhenProvided()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);

        var context = _manager.GetContextForSession("s1");

        Assert.IsType<BridgeSessionContext>(context);
        Assert.Equal("s1", context.Id);
    }

    [Fact]
    public void GetContextForSession_UnknownId_ThrowsRatherThanFallingBackToLocal()
    {
        // A request that NAMES a session must never be answered by a different one. This used
        // to return the local context, so file:read for a torn-down WSL session read the GUI
        // machine's disk and reported success.
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);

        var ex = Assert.Throws<UnknownSessionException>(() => _manager.GetContextForSession("nope"));
        Assert.Equal("nope", ex.SessionId);
    }

    [Fact]
    public void GetContextForSession_NullId_MeansLocal()
    {
        // Null is "the local session", not "any session": with a remote registered and no local
        // one, the answer is the local-context failure, not the remote context.
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);

        var ex = Assert.Throws<InvalidOperationException>(() => _manager.GetContextForSession(null));
        Assert.IsNotType<UnknownSessionException>(ex);
        Assert.IsNotType<UnknownSessionException>(
            Assert.Throws<InvalidOperationException>(() => _manager.GetContextForSession("  ")));
    }

    [Fact]
    public void GetContextForSession_ResolvesSessionManagerAlias()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("sm-1", config);

        Assert.Same(_manager.GetContext("sm-1"), _manager.GetContextForSession("sm-1"));
    }

    // --- Dispose ---

    [Fact]
    public void Dispose_CleansUpRemoteContexts()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);
        _manager.RegisterBridgeSession("s2", config);

        _manager.Dispose();

        Assert.False(_manager.IsRegistered("s1"));
        Assert.False(_manager.IsRegistered("s2"));
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        _manager.Dispose();
        _manager.Dispose();
    }

    [Fact]
    public void Dispose_ThrowsObjectDisposedOnRegister()
    {
        _manager.Dispose();

        var config = new WslTransportConfig { Distro = "Ubuntu" };
        Assert.Throws<ObjectDisposedException>(() => _manager.RegisterBridgeSession("s1", config));
    }

    [Fact]
    public void Dispose_ThrowsObjectDisposedOnGetContext()
    {
        _manager.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _manager.GetContext("s1"));
    }

    [Fact]
    public void Dispose_ThrowsObjectDisposedOnGetLocalContext()
    {
        _manager.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _manager.GetLocalContext());
    }

    [Fact]
    public void Dispose_ThrowsObjectDisposedOnGetContextForSession()
    {
        _manager.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _manager.GetContextForSession(null));
    }

    // --- Thread safety (basic concurrency test) ---

    [Fact]
    public async Task ConcurrentRegistrationAndLookup_DoesNotThrow()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var tasks = new List<Task>();

        for (var i = 0; i < 50; i++)
        {
            var id = $"session-{i}";
            tasks.Add(Task.Run(() =>
            {
                _manager.RegisterBridgeSession(id, config);
                _ = _manager.IsRegistered(id);
                _ = _manager.GetContext(id);
            }));
        }

        await Task.WhenAll(tasks);

        for (var i = 0; i < 50; i++)
            Assert.True(_manager.IsRegistered($"session-{i}"));
    }

    [Fact]
    public async Task ConcurrentUnregister_DoesNotThrow()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };

        for (var i = 0; i < 50; i++)
            _manager.RegisterBridgeSession($"session-{i}", config);

        var tasks = new List<Task>();
        for (var i = 0; i < 50; i++)
        {
            var id = $"session-{i}";
            tasks.Add(Task.Run(() => _manager.UnregisterSession(id)));
        }

        await Task.WhenAll(tasks);

        for (var i = 0; i < 50; i++)
            Assert.False(_manager.IsRegistered($"session-{i}"));
    }

    // --- Bridge manager routing ---

    [Fact]
    public void GetContext_WorkspaceUsesWorkspaceBridgeManager()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox" };
        _manager.RegisterBridgeSession("ws-1", config);

        var context = _manager.GetContext("ws-1") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal("devbox", context!.Host);
    }

    [Fact]
    public void GetContext_WslUsesWslBridgeManager()
    {
        var config = new WslTransportConfig { Distro = "Arch" };
        _manager.RegisterBridgeSession("wsl-1", config);

        var context = _manager.GetContext("wsl-1") as BridgeSessionContext;
        Assert.NotNull(context);
        Assert.Equal("Arch", context!.Host);
    }

    // --- UnregisterAll ---

    [Fact]
    public void UnregisterAll_ClearsAllSessions()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _manager.RegisterBridgeSession("s1", config);
        _manager.RegisterBridgeSession("s2", config);

        _manager.UnregisterAll();

        Assert.False(_manager.IsRegistered("s1"));
        Assert.False(_manager.IsRegistered("s2"));
    }

    // --- Aliases + bound sessions (closeAllSessions / replace-on-register support) ---

    [Fact]
    public void TryGetAliasedSessionId_ReturnsFalseForUnknown()
    {
        Assert.False(_manager.TryGetAliasedSessionId("nope", out _));
    }

    [Fact]
    public async Task RegisterLocalBridgeSession_AliasRoundTripsAndClearsOnUnregister()
    {
        using var sessionManager = new SessionManager();
        var (manager, _) = await CreateLocalBackedManager(sessionManager);
        using (manager)
        {
            manager.RegisterLocalBridgeSession("sess-1", "sm-1");

            Assert.True(manager.TryGetAliasedSessionId("sm-1", out var aliased));
            Assert.Equal("sess-1", aliased);

            manager.UnregisterSession("sess-1");
            Assert.False(manager.TryGetAliasedSessionId("sm-1", out _));
        }
    }

    [Fact]
    public async Task GetBoundSessions_OnlyListsContextsBoundToABridge()
    {
        using var sessionManager = new SessionManager();
        var (manager, bridge) = await CreateLocalBackedManager(sessionManager);
        using (manager)
        {
            manager.RegisterLocalBridgeSession("sess-1", "sm-1");

            // Registration alone must not acquire a bridge: closeAllSessions enumerates this
            // list to send sm.disconnect, and acquiring here would CONNECT one mid-teardown.
            Assert.Empty(manager.GetBoundSessions());

            var ctx = Assert.IsType<BridgeSessionContext>(manager.GetContext("sm-1"));
            await ctx.GetSessionBridgeAsync();

            var entry = Assert.Single(manager.GetBoundSessions());
            Assert.Equal("sm-1", entry.SessionManagerId);
            Assert.Same(bridge, entry.Bridge);
        }
    }

    // --- A connected session manager nobody opened a session for (a terminal tile's) ---

    private static readonly WslTransportConfig Tile = new() { Distro = "Ubuntu" };

    [Fact]
    public void AConnectedManager_GetsItsContext_TheFirstTimeSomethingNamesIt()
    {
        _manager.ConnectedManager = id => id == "sm-tile" ? Tile : null;
        Assert.Equal(0, _manager.Count);

        var context = Assert.IsType<BridgeSessionContext>(_manager.GetContextForSession("sm-tile"));

        Assert.Equal("sm-tile", context.SessionManagerId);
        Assert.Equal(Tile.ConnectionKey, context.ConnectionKey);
        Assert.Same(context, _manager.TryGetContext("sm-tile"));
        Assert.Same(context, _manager.GetContext("sm-tile"));
        Assert.Equal(1, _manager.Count);
        Assert.Throws<UnknownSessionException>(() => _manager.GetContextForSession("sm-other"));
        Assert.Equal(1, _manager.Count);
    }

    [Fact]
    public void AContextMadeOnDemand_IsNoSessionOpenedHere_UntilATabOpensIt()
    {
        _manager.ConnectedManager = _ => Tile;
        var context = _manager.GetContextForSession("sm-tile");
        Assert.Empty(_manager.GetSessionsByConnectionKey(Tile.ConnectionKey!));

        _manager.RegisterBridgeSession("sm-tile", Tile);

        Assert.Same(context, Assert.Single(_manager.GetSessionsByConnectionKey(Tile.ConnectionKey!)));
    }

    [Fact]
    public async Task ALocalTile_IsNeverTheLocalSessionOfARequestThatNamesNone()
    {
        using var sessionManager = new SessionManager();
        var (manager, _) = await CreateLocalBackedManager(sessionManager);
        using (manager)
        {
            manager.ConnectedManager = id => id == "sm-tile" ? new LocalTransportConfig() : null;
            var tile = manager.GetContextForSession("sm-tile");
            Assert.Throws<InvalidOperationException>(() => manager.GetLocalContext());

            manager.RegisterLocalBridgeSession("sess-1", "sm-1");

            Assert.Equal("sm-1", Assert.IsType<BridgeSessionContext>(manager.GetLocalContext()).SessionManagerId);
            Assert.NotSame(tile, manager.GetLocalContext());
        }
    }

    [Fact]
    public async Task ASessionCreatedAfterItsManagerWasNamed_KeepsThatContext_UnderBothIds()
    {
        using var sessionManager = new SessionManager();
        var (manager, _) = await CreateLocalBackedManager(sessionManager);
        using (manager)
        {
            manager.ConnectedManager = id => id == "sm-1" ? new LocalTransportConfig() : null;
            var context = Assert.IsType<BridgeSessionContext>(manager.GetContextForSession("sm-1"));

            manager.RegisterLocalBridgeSession("sess-1", "sm-1");

            Assert.Same(context, manager.GetContextForSession("sess-1"));
            Assert.Same(context, manager.GetLocalContext());
            Assert.Same(context, manager.GetContextForSession("sm-1"));
            Assert.Equal(1, manager.Count);
            Assert.False(context.IsDisposed);
            // Replies carry the context's id, and the page knows the session by the one createSession gave it.
            Assert.Equal("sess-1", context.Id);
            Assert.True(manager.TryGetAliasedSessionId("sm-1", out var aliased));
            Assert.Equal("sess-1", aliased);

            manager.UnregisterSession("sess-1");
            Assert.True(context.IsDisposed);
            Assert.Equal(0, manager.Count);
            Assert.Equal(0, manager.AliasCount);
        }
    }

    [Fact]
    public async Task ManyRequestsNamingOneManagerAtOnce_ShareOneContext()
    {
        _manager.ConnectedManager = _ => Tile;
        using var start = new Barrier(8);

        var contexts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait(TestTimeouts.Hang);
            return _manager.GetContextForSession("sm-tile");
        }, TaskCreationOptions.LongRunning))).WaitAsync(TestTimeouts.Hang);

        Assert.Single(contexts.Distinct());
        Assert.Equal(1, _manager.Count);
    }

    [Fact]
    public void ADisposedManager_MakesNoContext()
    {
        _manager.ConnectedManager = _ => Tile;
        _manager.Dispose();

        Assert.Null(_manager.TryGetContext("sm-tile"));
        Assert.Equal(0, _manager.Count);
    }

    private static async Task<(SessionContextManager Manager, FakeBridge Bridge)> CreateLocalBackedManager(
        SessionManager sessionManager)
    {
        var bridge = new FakeBridge();
        var localManager = new LocalSessionBridgeManager
        {
            BridgeFactory = _ => Task.FromResult<ISessionBridge?>(bridge),
        };
        Assert.True(await localManager.TryInitializeAsync());
        return (new SessionContextManager(new FakeBridgeManager(), new FakeBridgeManager(), localManager), bridge);
    }
}
