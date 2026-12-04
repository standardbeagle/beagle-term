using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// A <see cref="BridgeSessionContext"/> learns of a bridge two ways — the manager's reconnect
/// event and its own <c>GetBridgeAsync</c> — and after a daemon reconnect both arrive with the
/// SAME instance. Each used to attach every notification handler unconditionally, so every
/// copilot/ACP notification was delivered twice (doubled chat tokens). Adoption is one idempotent
/// step now; these pin it from each direction.
/// </summary>
public class BridgeSessionContextBridgeAdoptionTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly WslTransportConfig Config = new() { Distro = "Ubuntu" };
    private const string Key = "Ubuntu";

    private sealed class RaisableBridge(string host) : ISessionBridge
    {
        public string Host => host;

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement, null));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Notify(string method)
            => NotificationReceived?.Invoke(this,
                new WorkspaceNotificationEventArgs(method, JsonDocument.Parse("{}").RootElement));

        public void Drop()
            => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("eof"));

        public void Dispose() { }
    }

    private sealed class ScriptedManager : ISessionBridgeManager
    {
        /// <summary>The bridge the next acquire returns.</summary>
        public RaisableBridge Current { get; set; } = new("first");

        /// <summary>When set, an acquire announces its bridge as a reconnect before returning it.</summary>
        public bool AnnounceDuringAcquire { get; set; }

        public int GetOrCreateCalls { get; private set; }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
#pragma warning disable CS0067 // required by the interface
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;
#pragma warning restore CS0067

        /// <summary>
        /// When set, this manager answers <see cref="TryGetConnectedBridge"/> authoritatively from
        /// <see cref="Live"/>, as the real managers do from their registry. Off by default: the
        /// tests above pin the non-reporting fallback.
        /// </summary>
        public bool Reports { get; set; }

        /// <summary>The manager's registered, connected bridge — null when nothing is connected.</summary>
        public RaisableBridge? Live { get; set; }

        /// <summary>
        /// Runs after the acquire has picked the bridge it will return and before it returns it:
        /// the window in which the real manager's answer can go stale.
        /// </summary>
        public Action? AfterAnswerChosen { get; set; }

        public bool CanReportConnectedBridge => Reports;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => Reports ? Live : null;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
            IProgress<ConnectionProgress>? progress = null)
        {
            GetOrCreateCalls++;
            var answer = Current;
            if (AnnounceDuringAcquire) AnnounceReconnect(answer);
            AfterAnswerChosen?.Invoke();
            return Task.FromResult<ISessionBridge>(answer);
        }

        public void AnnounceReconnect(RaisableBridge bridge)
            => BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs(Key, bridge));

        public void RemoveBridge(TransportConfig config) { }
    }

    private static (BridgeSessionContext Context, Func<int> Delivered) NewContext(ScriptedManager manager)
    {
        var context = new BridgeSessionContext(manager, Config, "session");
        var delivered = 0;
        context.SubscribeNotifications((_, e) =>
        {
            if (e.Method == "copilot.delta") Interlocked.Increment(ref delivered);
        });
        return (context, () => Volatile.Read(ref delivered));
    }

    [Fact]
    public async Task ReconnectAnnouncedDuringAcquire_DeliversEachNotificationOnce()
    {
        // The reported order: the manager raises BridgeReconnected for the bridge it is about to
        // hand to the waiting GetBridgeAsync.
        var manager = new ScriptedManager { AnnounceDuringAcquire = true };
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        var bridge = await context.GetSessionBridgeAsync().WaitAsync(Bound);
        Assert.Same(manager.Current, bridge);

        manager.Current.Notify("copilot.delta");

        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task ReconnectAnnouncedForTheBridgeAlreadyBound_DeliversEachNotificationOnce()
    {
        // The other order: acquired first, announced afterwards.
        var manager = new ScriptedManager();
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        await context.GetSessionBridgeAsync().WaitAsync(Bound);
        manager.AnnounceReconnect(manager.Current);
        manager.AnnounceReconnect(manager.Current);

        manager.Current.Notify("copilot.delta");

        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task Reconnect_MovesHandlersToTheNewBridge_AndOffTheOldOne()
    {
        var manager = new ScriptedManager();
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        var first = manager.Current;
        await context.GetSessionBridgeAsync().WaitAsync(Bound);

        var second = new RaisableBridge("second");
        manager.Current = second;
        manager.AnnounceReconnect(second);

        first.Notify("copilot.delta");
        Assert.Equal(0, delivered());

        second.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task ReplacedBridgeAnnouncingItsDeath_DoesNotUnbindItsSuccessor()
    {
        // The old bridge's Disconnected can arrive after its replacement was adopted. It used to
        // null the cached bridge unconditionally, leaving the successor wired but forgotten — and
        // the next acquire wired that same instance a second time.
        var manager = new ScriptedManager();
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        var first = manager.Current;
        await context.GetSessionBridgeAsync().WaitAsync(Bound);

        var second = new RaisableBridge("second");
        manager.Current = second;
        manager.AnnounceReconnect(second);

        // The context has already detached from `first`; deliver its death the way a read loop
        // that captured the handler list before the detach would.
        var onDisconnected = typeof(BridgeSessionContext).GetMethod("OnBridgeDisconnected",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        onDisconnected.Invoke(context, [first, new TransportDisconnectedEventArgs("eof")]);

        Assert.Same(second, context.BoundBridge);

        var callsBefore = manager.GetOrCreateCalls;
        Assert.Same(second, await context.GetSessionBridgeAsync().WaitAsync(Bound));
        Assert.Equal(callsBefore, manager.GetOrCreateCalls);

        second.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task BoundBridgeDropping_UnbindsIt_AndTheNextAcquireWiresTheReplacementOnce()
    {
        var manager = new ScriptedManager();
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        var first = manager.Current;
        await context.GetSessionBridgeAsync().WaitAsync(Bound);

        first.Drop();
        Assert.Null(context.BoundBridge);

        var second = new RaisableBridge("second");
        manager.Current = second;
        Assert.Same(second, await context.GetSessionBridgeAsync().WaitAsync(Bound));

        first.Notify("copilot.delta");
        Assert.Equal(0, delivered());

        second.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task HandlerSubscribedAfterTheBridgeIsBound_IsAttachedOnce_AcrossALaterAnnouncement()
    {
        var manager = new ScriptedManager();
        var context = new BridgeSessionContext(manager, Config, "session");
        using var _ = context;

        await context.GetSessionBridgeAsync().WaitAsync(Bound);

        var delivered = 0;
        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) =>
        {
            if (e.Method == "copilot.delta") Interlocked.Increment(ref delivered);
        };
        context.SubscribeNotifications(handler);
        manager.AnnounceReconnect(manager.Current);

        manager.Current.Notify("copilot.delta");
        Assert.Equal(1, Volatile.Read(ref delivered));

        context.UnsubscribeNotifications(handler);
        manager.Current.Notify("copilot.delta");
        Assert.Equal(1, Volatile.Read(ref delivered));
    }

    // --- Monotonic adoption: the manager's registry decides which bridge is current -----------

    [Fact]
    public async Task AcquireAgainstAReportingManager_BindsItsLiveBridgeOnce()
    {
        // The ordinary path must be untouched by the re-read: answer == registry.
        var manager = new ScriptedManager { Reports = true };
        manager.Live = manager.Current;
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        Assert.Same(manager.Current, await context.GetSessionBridgeAsync().WaitAsync(Bound));
        Assert.Same(manager.Current, context.BoundBridge);

        manager.AnnounceReconnect(manager.Current);
        manager.Current.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task StaleAcquireResult_DoesNotReplaceTheNewerBridgeAReconnectAdopted()
    {
        // The manager answers the acquire with the bridge that is current AT THAT MOMENT. Before
        // the answer is consumed that bridge drops and its replacement is announced — and adopted.
        // The stale answer then used to be adopted over it: the context sat on a dead bridge whose
        // Disconnected had already fired, so nothing ever cleared it.
        var manager = new ScriptedManager { Reports = true };
        var older = manager.Current;
        manager.Live = older;
        var newer = new RaisableBridge("second");
        manager.AfterAnswerChosen = () =>
        {
            manager.Current = newer;
            manager.Live = newer;
            manager.AnnounceReconnect(newer);
        };
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        var handedOut = await context.GetSessionBridgeAsync().WaitAsync(Bound);

        Assert.Same(newer, handedOut); // the caller is not handed the corpse either
        Assert.Same(newer, context.BoundBridge);

        older.Notify("copilot.delta");
        Assert.Equal(0, delivered());
        newer.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task StaleAcquireResult_IsSwappedForTheLiveBridge_EvenBeforeItsReconnectIsAnnounced()
    {
        // Same race, one step earlier: the replacement is published but its BridgeReconnected has
        // not been raised yet. The registry is the source of truth, not the event.
        var manager = new ScriptedManager { Reports = true };
        var older = manager.Current;
        manager.Live = older;
        var newer = new RaisableBridge("second");
        manager.AfterAnswerChosen = () => manager.Live = newer;
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        Assert.Same(newer, await context.GetSessionBridgeAsync().WaitAsync(Bound));

        manager.AnnounceReconnect(newer); // the late announcement is a no-op, not a second wiring
        newer.Notify("copilot.delta");
        Assert.Equal(1, delivered());
        older.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task AcquireResultThatAlreadyDied_IsNotCached_SoTheNextAcquireAsksAgain()
    {
        // The answer dropped before it was consumed and nothing has replaced it yet. Binding it
        // cached a bridge whose Disconnected had already fired: every later call was served the
        // corpse and no call ever re-acquired.
        var manager = new ScriptedManager { Reports = true };
        var dead = manager.Current;
        manager.Live = null;
        var (context, delivered) = NewContext(manager);
        using var _ = context;

        Assert.Same(dead, await context.GetSessionBridgeAsync().WaitAsync(Bound));
        Assert.Null(context.BoundBridge);

        var replacement = new RaisableBridge("second");
        manager.Current = replacement;
        manager.Live = replacement;

        Assert.Same(replacement, await context.GetSessionBridgeAsync().WaitAsync(Bound));
        Assert.Equal(2, manager.GetOrCreateCalls);

        dead.Notify("copilot.delta");
        Assert.Equal(0, delivered());
        replacement.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }

    [Fact]
    public async Task LateAnnouncementOfAnOlderBridge_DoesNotUnbindTheCurrentOne()
    {
        // Two reconnect loops can overlap in their success handlers; an announcement for the
        // bridge the manager has already replaced must not win by arriving last.
        var manager = new ScriptedManager { Reports = true };
        var older = manager.Current;
        manager.Live = older;
        var (context, delivered) = NewContext(manager);
        using var _ = context;
        await context.GetSessionBridgeAsync().WaitAsync(Bound);

        var newer = new RaisableBridge("second");
        manager.Current = newer;
        manager.Live = newer;
        manager.AnnounceReconnect(newer);
        manager.AnnounceReconnect(older);

        Assert.Same(newer, context.BoundBridge);
        older.Notify("copilot.delta");
        Assert.Equal(0, delivered());
        newer.Notify("copilot.delta");
        Assert.Equal(1, delivered());
    }
}
