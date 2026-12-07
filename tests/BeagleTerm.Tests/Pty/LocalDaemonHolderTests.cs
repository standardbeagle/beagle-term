using BeagleTerm.App;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The incident: an install over ssh started the web host in session 0, elevated, and it started the local daemon
/// there. The window (session 1, not elevated) could not use it, logged "Lost the spawn race … could not be discovered
/// or reached" every ~13s and showed nothing. These pin the classification that now refuses that holder by name, the
/// one-time log, and the banner event.
/// </summary>
public sealed class LocalDaemonHolderTests
{
    private const string Socket = "/run/beagle-term/local-server.sock";
    private static readonly LocalProcessIdentity Window = new(SessionId: 1, Elevated: false);

    [Fact]
    public void AnElevatedHolder_IsRefused_ByANonElevatedWindow()
    {
        var holder = new LocalDaemonHolder(4242, 0, true, Socket);
        Assert.Equal(LocalDaemonHolderVerdict.Elevated, LocalDaemonHolderPolicy.Classify(holder, Window, windows: true));
        Assert.True(LocalDaemonHolderPolicy.Refuses(LocalDaemonHolderPolicy.Classify(holder, Window, windows: true)));
    }

    /// <summary>The incident exactly: the elevated daemon's token cannot even be opened from the window.</summary>
    [Fact]
    public void AHolderWhoseTokenCannotBeRead_IsRefusedAsUnverifiable()
    {
        var holder = new LocalDaemonHolder(4242, 0, null, Socket);
        var verdict = LocalDaemonHolderPolicy.Classify(holder, Window, windows: true);
        Assert.Equal(LocalDaemonHolderVerdict.Unverifiable, verdict);
        Assert.True(LocalDaemonHolderPolicy.Refuses(verdict));
    }

    [Fact]
    public void ASocketHeldWithNoProcessNamed_IsRefusedAsUnverifiable()
    {
        var holder = new LocalDaemonHolder(null, null, null, Socket);
        Assert.Equal(LocalDaemonHolderVerdict.Unverifiable, LocalDaemonHolderPolicy.Classify(holder, Window, windows: true));
    }

    [Fact]
    public void ANonElevatedHolderInAnotherSession_IsUsable_AndSaidSo()
    {
        var holder = new LocalDaemonHolder(4242, 0, false, Socket);
        var verdict = LocalDaemonHolderPolicy.Classify(holder, Window, windows: true);
        Assert.Equal(LocalDaemonHolderVerdict.OtherSession, verdict);
        Assert.False(LocalDaemonHolderPolicy.Refuses(verdict));
    }

    [Fact]
    public void TheWindowsOwnKindOfDaemon_IsUsable()
    {
        Assert.Equal(LocalDaemonHolderVerdict.Usable,
            LocalDaemonHolderPolicy.Classify(new LocalDaemonHolder(4242, 1, false, Socket), Window, windows: true));
    }

    [Fact]
    public void AnElevatedWindow_MayUseAnElevatedDaemon()
    {
        Assert.Equal(LocalDaemonHolderVerdict.Usable,
            LocalDaemonHolderPolicy.Classify(new LocalDaemonHolder(4242, 1, true, Socket), new LocalProcessIdentity(1, true), windows: true));
    }

    [Fact]
    public void OffWindows_EveryHolderIsUsable()
    {
        Assert.Equal(LocalDaemonHolderVerdict.Usable,
            LocalDaemonHolderPolicy.Classify(new LocalDaemonHolder(null, null, null, Socket), Window, windows: false));
    }

    /// <summary>The message reaches the client verbatim (allowlisted), so it may name a pid and a session — nothing else.</summary>
    [Fact]
    public void TheRefusalMessage_NamesThePidAndSession_AndNoPath()
    {
        var ex = new LocalDaemonHeldElsewhereException(new LocalDaemonHolder(4242, 0, null, Socket), LocalDaemonHolderVerdict.Unverifiable);
        Assert.Contains("pid 4242", ex.Message);
        Assert.Contains("session 0", ex.Message);
        Assert.DoesNotContain(Socket, ex.Message);
        Assert.Equal(ex.Message, ErrorSanitizer.ForClient(ex));
        Assert.Equal(new LocalDaemonNotRunningException().Message, ErrorSanitizer.ForClient(new LocalDaemonNotRunningException()));
    }

    [Theory]
    [InlineData(true, 0, false, false)]  // ssh login / service: session 0
    [InlineData(true, 1, true, false)]   // elevated
    [InlineData(true, 1, false, true)]   // the user's desktop session, not elevated
    [InlineData(false, 0, true, true)]   // no sessions or UAC off Windows
    public void TheWebHostStartsADaemonOnlyInTheUsersOwnSession(bool windows, int session, bool elevated, bool mayStart)
    {
        Assert.Equal(mayStart, LocalDaemonPlacement.WhyNotHere(windows, session, elevated) is null);
    }

    private sealed class FakeBridge : ISessionBridge
    {
        public string Host => "local";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { _ = NotificationReceived; _ = Disconnected; }
    }

    /// <summary>
    /// Every retry used to log the failure again (every ~13s, for as long as the window ran). The refusal is logged once
    /// per holder with pid, session and elevation; the banner event fires once, and once more (null) when a connect works.
    /// </summary>
    [Fact]
    public async Task ARefusedHolder_IsLoggedOnce_AndTheBannerRaisedOnce_UntilAConnectSucceeds()
    {
        var holder = new LocalDaemonHolder(4242, 0, null, Socket);
        var refuse = true;
        var lines = new List<string>();
        var changes = new List<LocalDaemonHolder?>();
        using var manager = new LocalSessionBridgeManager
        {
            BackoffMs = [1, 1, 1],
            BridgeFactory = _ => refuse
                ? throw new LocalDaemonHeldElsewhereException(holder, LocalDaemonHolderVerdict.Unverifiable)
                : Task.FromResult<ISessionBridge?>(new FakeBridge()),
        };
        manager.Log = l => { lock (lines) lines.Add(l); };
        manager.RefusedHolderChanged += (_, h) => changes.Add(h);

        for (var i = 0; i < 3; i++) Assert.False(await manager.TryInitializeAsync());

        var held = lines.Where(l => l.Contains("held by a daemon this process will not use", StringComparison.Ordinal)).ToList();
        Assert.Single(held);
        Assert.Contains("pid 4242", held[0]);
        Assert.Contains("session 0", held[0]);
        Assert.Contains("elevated: unknown", held[0]);
        Assert.Single(changes);
        Assert.Same(holder, manager.RefusedHolder);

        // A request meanwhile says why, in words the client may see.
        var thrown = await Assert.ThrowsAsync<LocalDaemonHeldElsewhereException>(
            () => manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
        Assert.Contains("pid 4242", thrown.Message);

        refuse = false;
        Assert.True(await manager.TryInitializeAsync());
        Assert.Equal(2, changes.Count);
        Assert.Null(changes[1]);
        Assert.Null(manager.RefusedHolder);
    }

    /// <summary>A different holder is a different fact: logged and raised again.</summary>
    [Fact]
    public async Task ADifferentHolder_IsLoggedAgain()
    {
        var pid = 100;
        var lines = new List<string>();
        using var manager = new LocalSessionBridgeManager
        {
            BridgeFactory = _ => throw new LocalDaemonHeldElsewhereException(
                new LocalDaemonHolder(pid, 0, true, Socket), LocalDaemonHolderVerdict.Elevated),
        };
        manager.Log = l => { lock (lines) lines.Add(l); };

        await manager.TryInitializeAsync();
        await manager.TryInitializeAsync();
        pid = 200;
        await manager.TryInitializeAsync();

        Assert.Equal(2, lines.Count(l => l.Contains("will not use", StringComparison.Ordinal)));
    }

    /// <summary>Attach-only with nothing running says "BeagleTerm is not running yet", never the generic failure.</summary>
    [Fact]
    public async Task AttachOnly_WithNoDaemon_SaysBeagleTermIsNotRunningYet()
    {
        using var manager = new LocalSessionBridgeManager
        {
            AttachOnly = true,
            BridgeFactory = _ => throw new LocalDaemonNotRunningException(),
        };
        Assert.False(await manager.TryInitializeAsync());
        await Assert.ThrowsAsync<LocalDaemonNotRunningException>(() => manager.GetOrCreateBridgeAsync(new LocalTransportConfig()));
    }
}
