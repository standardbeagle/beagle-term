using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host's attach-only view of the user's remote hosts (W3-contract.md §3.3): which hosts it watches,
/// that it only ever attaches through an attach-only manager, that a host it cannot show is offline with a word
/// and no route, and that an attached host is addressed by its route id until its bridge goes. Fakes throughout:
/// no transport, no singleton manager.
/// </summary>
public sealed class RemoteHostWatchTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private static readonly TransportConfig Box = TransportConfig.Parse("workspace://me@box")!;

    // --- Which hosts ---------------------------------------------------------------------------------------------

    [Fact]
    public void SavedHosts_AreRecentConnectionsThenProfiles_OnePerHost_NeverThisComputer()
    {
        var hosts = RemoteHostWatch.SavedHosts([],
            ["workspace://me@box", "local://", "ssh://me@raw", null, "workspace://me@box", "not a uri ::", "wsl://Ubuntu"],
            [
                new ConnectionProfile { Id = "1", Name = "Box again", TransportKind = "ssh", Hostname = "box", Username = "me" },
                new ConnectionProfile { Id = "2", Name = "Other", TransportKind = "ssh", Hostname = "other", Username = "me" },
            ]);

        Assert.Equal(
            [Box.ConnectionKey, TransportConfig.Parse("wsl://Ubuntu")!.ConnectionKey, TransportConfig.Parse("workspace://me@other")!.ConnectionKey],
            hosts.Hosts.Select(h => h.ConnectionKey));
    }

    [Fact]
    public void SavedHosts_AreBounded()
    {
        var uris = Enumerable.Range(0, 40).Select(i => (string?)$"workspace://me@host{i}");
        Assert.Equal(RemoteHostWatch.MaxHosts, RemoteHostWatch.SavedHosts(uris, [], []).Hosts.Count);
    }

    // The tablet this was found on: the GUI's sessions.db had NO connection history and NO profiles, and every remote
    // host the window shows came from this computer's desktops (the local daemon's desktops.db), whose tabs run SSH
    // terminals. The web host read only the store, so it watched nothing and the phone saw this computer alone.
    private static DesktopSnapshot[] TabletShapedDesktops() =>
    [
        Desktop("d1", 0, detached: false,
            Process("p1", 0, null, null),                                          // a local PowerShell tab
            Process("p2", 1, "ssh", "workspace://me@100.64.0.2"),
            Process("p3", 2, "ssh", "workspace://me@100.64.0.2")),                 // same host twice: one row
        Desktop("d2", 1, detached: false,
            Process("p4", 0, "ssh", "workspace://me@100.64.0.3:2222"),
            Process("p5", 1, "ssh", "workspace://me@100.64.0.4")),
        Desktop("d3", 2, detached: true,
            Process("p6", 0, "ssh", "workspace://me@100.64.0.5")) with
        {
            Attachments = [new AttachmentSnapshot("a1", "claude", "p6", "claude", "ssh", "workspace://me@100.64.0.6:2222")],
        },
    ];

    /// <summary>The host rows the desktop window shows for those desktops: one per recorded host (processConnectionKey).</summary>
    private static readonly string[] WindowHostKeys =
        new[] { "workspace://me@100.64.0.2", "workspace://me@100.64.0.3:2222", "workspace://me@100.64.0.4", "workspace://me@100.64.0.5",
                "workspace://me@100.64.0.6:2222" }
        .Select(u => TransportConfig.Parse(u)!.ConnectionKey!).ToArray();

    [Fact]
    public void SavedHosts_ForATabletShapedStore_AreTheHostsTheWindowShows()
    {
        using var store = TempStore.Create();
        Assert.Empty(store.GetRecentHistory(50));
        Assert.Empty(store.GetAllConnectionProfiles());

        // The old derivation, the store alone: nothing remote.
        Assert.Empty(RemoteHostWatch.SavedHosts([], store.GetRecentHistory(50).Select(h => h.SourceUri), store.GetAllConnectionProfiles()).Hosts);

        var found = RemoteHostWatch.SavedHosts(
            RemoteHostWatch.RecordedHostUris(TabletShapedDesktops()),
            store.GetRecentHistory(50).Select(h => h.SourceUri),
            store.GetAllConnectionProfiles());

        Assert.Equal(WindowHostKeys, found.Hosts.Select(h => h.ConnectionKey));
        Assert.Equal((5, 0, 0), (found.FromDesktops, found.FromRecent, found.FromProfiles));
    }

    [Fact]
    public void RecordedHostUris_AreTabsFirst_ProcessesThenAttachments_NeverThisComputer()
    {
        var uris = RemoteHostWatch.RecordedHostUris(
        [
            Desktop("closed", 0, detached: true, Process("x", 0, "ssh", "workspace://me@closed")),
            Desktop("tab", 1, detached: false, Process("y", 1, "wsl", "wsl://Ubuntu"), Process("z", 0, "local", "local://")) with
            {
                Attachments = [new AttachmentSnapshot("a", "pty", "y", "htop", "ssh", "workspace://me@inline")],
            },
        ]).ToList();

        Assert.Equal(["wsl://Ubuntu", "workspace://me@inline", "workspace://me@closed"], uris);
    }

    [Fact]
    public void SavedHosts_PutTheDesktopsHostsFirst_ThenRecent_ThenProfiles()
    {
        var found = RemoteHostWatch.SavedHosts(["workspace://me@tab"], ["workspace://me@recent", "workspace://me@tab"],
            [new ConnectionProfile { Id = "1", Name = "P", TransportKind = "ssh", Hostname = "profile", Username = "me" }]);

        Assert.Equal(
            new[] { "workspace://me@tab", "workspace://me@recent", "workspace://me@profile" }.Select(u => TransportConfig.Parse(u)!.ConnectionKey),
            found.Hosts.Select(h => h.ConnectionKey));
        Assert.Equal((1, 1, 1), (found.FromDesktops, found.FromRecent, found.FromProfiles));
    }

    [Fact]
    public void SavedHosts_NameAHostWhoseDesktopsLiveOnIt_OnceItLeftRecent()
    {
        using var store = TempStore.Create();
        store.AddHistoryEntry(new ConnectionHistoryEntry { SourceKind = "workspace", SourceUri = "workspace://me@box", UsedAt = DateTime.UnixEpoch });
        for (var i = 1; i <= 50; i++)
            store.AddHistoryEntry(new ConnectionHistoryEntry { SourceKind = "workspace", SourceUri = "workspace://me@busy", UsedAt = DateTime.UnixEpoch.AddDays(i) });

        // Nothing else names it: this is what the web host saw before the window remembered such hosts.
        Assert.DoesNotContain(Box.ConnectionKey, Keys(store, remembered: false));

        new RememberedHosts(store).Listed(Box, hasDesktops: true);

        Assert.Contains(Box.ConnectionKey, Keys(store));
        Assert.Equal(1, Candidates(store).FromRemembered);
    }

    /// <summary>The web host's list, read from the store as MessageRouter reads it, with no desktop on this computer.</summary>
    private static HostCandidates Candidates(SessionStore store, bool remembered = true) =>
        RemoteHostWatch.SavedHosts([], store.GetRecentHistory(50).Select(h => h.SourceUri), store.GetAllConnectionProfiles(),
            remembered: remembered ? new RememberedHosts(store).Uris() : null);

    private static List<string?> Keys(SessionStore store, bool remembered = true) =>
        Candidates(store, remembered).Hosts.Select(h => h.ConnectionKey).ToList();

    private static Func<string, string, Task> ProfileMessages(SessionStore store)
    {
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new ProfileMessageHandler(new MessageSender(new CreateSessionDispatchTests.RecordingTransport(), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            new ConnectionProfileService(store), store, new RememberedHosts(store)).Register((type, h) => handlers[type] = h);
        return (type, payload) => handlers[type](JsonDocument.Parse(payload).RootElement.Clone());
    }

    [Fact]
    public async Task AHostClearedFromRecent_StaysAway_UntilTheUserConnectsAgain()
    {
        using var store = TempStore.Create();
        var send = ProfileMessages(store);
        var hosts = new RememberedHosts(store);
        store.AddHistoryEntry(new ConnectionHistoryEntry { SourceKind = "workspace", SourceUri = "workspace://me@unlisted", UsedAt = DateTime.UnixEpoch });
        hosts.Listed(Box, hasDesktops: true);

        await send("history:clear", "{}");
        Assert.Empty(Keys(store));

        // The window is still connected to both, and lists them again: now, and in its next run.
        hosts.Listed(Box, hasDesktops: true);
        new RememberedHosts(store).Listed(Box, hasDesktops: true);
        hosts.Listed(TransportConfig.Parse("workspace://me@unlisted")!, hasDesktops: true);
        Assert.Empty(Keys(store));

        await send("history:add", """{ "sourceUri": "workspace://me@box" }""");
        hosts.Listed(Box, hasDesktops: true);
        Assert.Equal(["workspace://me@box"], hosts.Uris());
    }

    [Fact]
    public async Task AHostWhoseLastProfileIsDeleted_StaysAway()
    {
        using var store = TempStore.Create();
        var send = ProfileMessages(store);
        var hosts = new RememberedHosts(store);
        foreach (var id in new[] { "one", "two" })
            store.UpsertConnectionProfile(new ConnectionProfile { Id = id, Name = id, TransportKind = "ssh", Hostname = "box", Username = "me" });
        hosts.Listed(Box, hasDesktops: true);

        await send("profile:delete", """{ "id": "one" }""");
        Assert.Single(hosts.Uris()); // the other profile still names it

        await send("profile:delete", """{ "id": "two" }""");
        hosts.Listed(Box, hasDesktops: true);
        Assert.Empty(Keys(store));
    }

    [Fact]
    public void AnEmptyListing_DropsAHost_WhichComesBackWithItsNextDesktop()
    {
        using var store = TempStore.Create();
        var hosts = new RememberedHosts(store);
        hosts.Listed(Box, hasDesktops: false);
        Assert.Null(store.GetUiPreference(RememberedHosts.PreferenceKey));

        hosts.Listed(Box, hasDesktops: true);
        hosts.Listed(Box, hasDesktops: false);
        Assert.Empty(Keys(store));

        hosts.Listed(Box, hasDesktops: true);
        Assert.Single(Keys(store));
    }

    [Fact]
    public async Task TheWindowTellsOfAHostThatAnswered_NeverOfOneThatFailed_NorOfThisComputer()
    {
        var told = new List<(string, bool)>();
        var answer = """{"desktops":[]}""";
        var backend = new DaemonDesktopBackend((host, _) => answer.Length == 0
            ? throw new IOException("no route") : Task.FromResult<ISessionBridge>(new ListingBridge(answer)))
        { HostListed = (host, any) => told.Add((host, any)) };

        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@box");
        answer = """{"desktops":[{"id":"d","name":"d","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[]}]}""";
        await backend.GetLayoutAsync("workspace://me@box");
        answer = "{}"; // an answer that names no list is not "it has none"
        await backend.GetLayoutAsync("workspace://me@box");
        answer = "";
        await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("workspace://me@box"));

        Assert.Equal([("workspace://me@box", false), ("workspace://me@box", true)], told);
    }

    private sealed class ListingBridge(string answer) : ISessionBridge
    {
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default) =>
            Task.FromResult(new JsonRpcResponse(1, JsonDocument.Parse(answer).RootElement.Clone(), null));
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void RememberedHosts_ComeLast_WithinTheSameBound()
    {
        using var store = TempStore.Create();
        var hosts = new RememberedHosts(store);
        for (var i = 0; i < RememberedHosts.MaxRemembered + 5; i++)
            hosts.Listed(TransportConfig.Parse($"workspace://me@kept{i}")!, hasDesktops: true);
        Assert.Equal(RememberedHosts.MaxRemembered, hosts.Uris().Count);

        var found = RemoteHostWatch.SavedHosts(["workspace://me@tab"], [], [], remembered: hosts.Uris());

        Assert.Equal(RemoteHostWatch.MaxHosts, found.Hosts.Count);
        Assert.Equal(TransportConfig.Parse("workspace://me@tab")!.ConnectionKey, found.Hosts[0].ConnectionKey);
        Assert.Equal(RemoteHostWatch.MaxHosts - 1, found.FromRemembered);
    }

    private static DesktopSnapshot Desktop(string id, int order, bool detached, params ProcessSnapshot[] processes) =>
        new(id, id, order, false, null, DateTime.UnixEpoch, processes, DetachedAt: detached ? DateTime.UnixEpoch : null);

    private static ProcessSnapshot Process(string id, int order, string? kind, string? uri) =>
        new(id, id, "powershell", null, null, kind, uri, null, "running", false, order);

    [Fact]
    public void Backoff_StartsAtFiveSeconds_DoublesAndIsCapped()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), RemoteHostWatch.BackoffFor(1));
        Assert.Equal(TimeSpan.FromSeconds(10), RemoteHostWatch.BackoffFor(2));
        Assert.Equal(TimeSpan.FromSeconds(20), RemoteHostWatch.BackoffFor(3));
        Assert.Equal(TimeSpan.FromMinutes(5), RemoteHostWatch.BackoffFor(20));
        Assert.Equal(TimeSpan.FromMinutes(5), RemoteHostWatch.BackoffFor(int.MaxValue));
    }

    [Fact]
    public void Why_NamesTheFailure_ThroughWrappingExceptions()
    {
        Assert.Equal(RemoteHostWatch.WhyNotRunning, RemoteHostWatch.WhyOf(
            new InvalidOperationException("wrapped", new ConnectionFailedException(ConnectionFailureReason.DaemonNotRunning))));
        Assert.Equal(RemoteHostWatch.WhySignIn, RemoteHostWatch.WhyOf(new ConnectionFailedException(ConnectionFailureReason.AuthFailed)));
        Assert.Equal(RemoteHostWatch.WhyUnreachable, RemoteHostWatch.WhyOf(new IOException("network")));
    }

    // --- Attach ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAttachedHost_IsRoutedByItsRouteId_WiredAndSubscribed_AndNamed()
    {
        using var rig = new Rig();
        rig.Watch.Start();

        await rig.WaitForState("online");

        var route = RemoteHostWatch.RouteIdFor(Box);
        Assert.Equal("host:" + Box.ConnectionKey, route);
        Assert.True(rig.Registry.TryGet(route, out var config));
        Assert.Equal(Box.ConnectionKey, config.ConnectionKey);
        Assert.Equal([route], rig.Wired);
        Assert.Equal(1, rig.Announced);
        // The daemon's word that it honours a remote window is asked BEFORE the window is declared.
        Assert.Equal("server.capabilities", rig.Bridge.Requests.First());

        var host = Assert.Single(rig.Watch.Snapshot());
        Assert.Equal("buildbox", host["computerName"]);
        Assert.Equal(route, host["sessionManagerId"]);
        Assert.Null(host["why"]);
        // Only what the phone shows: no address beyond the key, nothing about credentials.
        Assert.Equal(["computerName", "connectionKey", "hostLabel", "sessionManagerId", "setup", "state", "why"], host.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AHostWithNothingRunning_IsOffline_NotRouted_AndTriedAgainAfterABackoff()
    {
        using var rig = new Rig();
        rig.Manager.Fail = new ConnectionFailedException(ConnectionFailureReason.DaemonNotRunning);
        rig.Watch.Start();

        await rig.WaitForState("offline");
        Assert.Equal(RemoteHostWatch.WhyNotRunning, rig.Watch.Snapshot()[0]["why"]);
        Assert.False(rig.Registry.TryGet(RemoteHostWatch.RouteIdFor(Box), out _));
        Assert.Empty(rig.Wired);
        Assert.Equal(0, rig.Announced);
        // The state is there a moment before the message that says so.
        await EventWaiters.WaitForConditionAsync(() => rig.Pushes().Any(p => p.GetProperty("hosts")[0].GetProperty("state").GetString() == "offline"), Bound, "the phone to be told");

        // The daemon starts at the computer: the next attempt (after the backoff) attaches.
        rig.Manager.Fail = null;
        await rig.AdvanceUntil(() => rig.Watch.Snapshot()[0]["state"] as string == "online", "the retry to attach");
        Assert.True(rig.Manager.Calls >= 2);
    }

    /// <summary>A host that answers and cannot run the server is never "unreachable", and recovers by itself.</summary>
    [Fact]
    public async Task AHostThatNeedsSetup_SaysWhatItLacks_AndAttachesOnceItCan()
    {
        using var rig = new Rig();
        rig.Manager.Fail = ConnectionFailedException.HostSetupNeeded(
            HostSetup.Missing(["tar"], [], HostOs.Parse(["ID=ubuntu"]))!, "raw output");
        rig.Watch.Start();

        await rig.WaitForState("offline");
        var host = rig.Watch.Snapshot()[0];
        Assert.Equal(RemoteHostWatch.WhyNeedsSetup, host["why"]);
        Assert.Equal("tar is not installed. Run there: sudo apt-get update && sudo apt-get install -y tar", host["setup"]);

        rig.Manager.Fail = null;
        await rig.AdvanceUntil(() => rig.Watch.Snapshot()[0]["state"] as string == "online", "the retry to attach");
        Assert.Null(rig.Watch.Snapshot()[0]["setup"]);
    }

    [Fact]
    public async Task AHostThatNeedsASignIn_IsOffline_WithThatWord()
    {
        using var rig = new Rig();
        rig.Manager.Fail = new ConnectionFailedException(ConnectionFailureReason.AuthFailed);
        rig.Watch.Start();

        await rig.WaitForState("offline");
        Assert.Equal(RemoteHostWatch.WhySignIn, rig.Watch.Snapshot()[0]["why"]);
    }

    [Fact]
    public async Task ADaemonThatDoesNotKnowRemoteWindows_IsTooOld_AndIsNeverDeclaredAWindow()
    {
        using var rig = new Rig(features: ["msg.send.whenReady"]);
        rig.Watch.Start();

        await rig.WaitForState("offline");
        Assert.Equal(RemoteHostWatch.WhyTooOld, rig.Watch.Snapshot()[0]["why"]);
        Assert.Equal(0, rig.Announced);
        Assert.Empty(rig.Wired);
        Assert.Equal(["server.capabilities"], rig.Bridge.Requests);
        Assert.Equal(1, rig.Manager.Removed);
    }

    [Fact]
    public async Task AManagerThatIsNotAttachOnly_IsNeverAskedForABridge()
    {
        using var rig = new Rig(policy: RemoteConnectPolicy.Full);
        rig.Watch.Start();

        await rig.WaitForState("offline");
        Assert.Equal(0, rig.Manager.Calls);
        Assert.Equal(RemoteHostWatch.WhyUnreachable, rig.Watch.Snapshot()[0]["why"]);
    }

    [Fact]
    public async Task WhenTheBridgeGoes_TheRouteIsRetired_TheHostIsOffline_AndItIsTriedAgain()
    {
        using var rig = new Rig();
        rig.Watch.Start();
        await rig.WaitForState("online");
        var route = RemoteHostWatch.RouteIdFor(Box);

        rig.Manager.Fail = new ConnectionFailedException(ConnectionFailureReason.DaemonNotRunning);
        rig.Bridge.Drop();

        await rig.WaitForState("offline");
        Assert.False(rig.Registry.TryGet(route, out _));

        rig.Manager.Fail = null;
        await rig.AdvanceUntil(() => rig.Watch.Snapshot()[0]["state"] as string == "online", "the reattach");
        Assert.True(rig.Registry.TryGet(route, out _));
    }

    [Fact]
    public async Task HostsList_RepliesWithEveryWatchedHost()
    {
        using var rig = new Rig();
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        rig.Watch.Register((t, h) => routes[t] = h);
        rig.Watch.Start();
        await rig.WaitForState("online");

        await routes["hosts:list"](JsonDocument.Parse("""{"correlationId":"c1"}""").RootElement).WaitAsync(Bound);

        var reply = rig.Transport.Messages().Single(m => m.GetProperty("type").GetString() == "hosts:list:result").GetProperty("payload");
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal("online", reply.GetProperty("hosts")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task HostsList_WithNothingConfigured_SaysTheListWasReadAndWasEmpty()
    {
        using var rig = new Rig(hosts: _ => Task.FromResult(RemoteHostWatch.SavedHosts([], [], [])));
        Assert.Equal(RemoteHostWatch.ScanPending, rig.Watch.ScanSnapshot()["state"]);
        rig.Watch.Start();

        await EventWaiters.WaitForConditionAsync(() => rig.Watch.ScanSnapshot()["state"] as string == RemoteHostWatch.ScanDone, Bound, "the scan");
        var list = rig.Watch.ListPayload();
        Assert.Empty((IReadOnlyList<Dictionary<string, object?>>)list["hosts"]!);
        var scan = (Dictionary<string, object?>)list["scan"]!;
        Assert.Equal(0, scan["candidates"]);
        Assert.Empty((string[])scan["unread"]!);
        // And the phone is told, so "no hosts" is never only the absence of a push.
        await EventWaiters.WaitForConditionAsync(() => rig.Pushes().Any(p => p.GetProperty("scan").GetProperty("state").GetString() == "done"),
            Bound, "the hosts:changed push");
    }

    [Fact]
    public async Task HostsList_WhenTheHostListCannotBeRead_SaysFailed_NotEmpty()
    {
        using var rig = new Rig(hosts: _ => Task.FromException<HostCandidates>(new IOException("daemon down")));
        rig.Watch.Start();

        await EventWaiters.WaitForConditionAsync(() => rig.Watch.ScanSnapshot()["state"] as string == RemoteHostWatch.ScanFailed, Bound, "the failed scan");
        Assert.Empty(rig.Watch.Snapshot());
    }

    [Fact]
    public async Task HostsList_NamesASourceThatCouldNotBeRead()
    {
        using var rig = new Rig(hosts: _ => Task.FromResult(
            RemoteHostWatch.SavedHosts([], ["workspace://me@box"], [], [RemoteHostWatch.SourceDesktops])));
        rig.Watch.Start();

        await rig.WaitForState("online");
        var scan = rig.Watch.ScanSnapshot();
        Assert.Equal(RemoteHostWatch.ScanDone, scan["state"]);
        Assert.Equal(1, scan["candidates"]);
        Assert.Equal([RemoteHostWatch.SourceDesktops], (string[])scan["unread"]!);
    }

    [Fact]
    public async Task Dispose_RetiresEveryRoute()
    {
        var rig = new Rig();
        rig.Watch.Start();
        await rig.WaitForState("online");

        rig.Dispose();

        Assert.False(rig.Registry.TryGet(RemoteHostWatch.RouteIdFor(Box), out _));
    }

    // --- Rig ------------------------------------------------------------------------------------------------------

    private sealed class Rig : IDisposable
    {
        public readonly RecordingTransport Transport = new();
        public readonly SessionTransportRegistry Registry = new();
        public readonly FakeTimeProvider Time = new();
        public readonly FakeBridge Bridge;
        public readonly FakeManager Manager;
        public readonly ConcurrentQueue<string> WiredQueue = new();
        private int _announced;
        public readonly RemoteHostWatch Watch;

        public Rig(string[]? features = null, RemoteConnectPolicy policy = RemoteConnectPolicy.AttachOnly,
            Func<CancellationToken, Task<HostCandidates>>? hosts = null)
        {
            Bridge = new FakeBridge(features ?? [RemoteHostWatch.RemoteWindowFeature, "msg.send.whenReady"]);
            Manager = new FakeManager(Bridge, policy);
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Watch = new RemoteHostWatch(sender, hosts ?? (_ => Task.FromResult(new HostCandidates([Box], 0, 1, 0, []))), _ => Manager, Registry,
                (_, route) => WiredQueue.Enqueue(route),
                (_, _) => { Interlocked.Increment(ref _announced); return Task.CompletedTask; },
                Time);
        }

        public IReadOnlyList<string> Wired => WiredQueue.ToArray();
        public int Announced => Volatile.Read(ref _announced);

        public IEnumerable<JsonElement> Pushes() => Transport.Messages()
            .Where(m => m.GetProperty("type").GetString() == "hosts:changed")
            .Select(m => m.GetProperty("payload"));

        public Task WaitForState(string state) => EventWaiters.WaitForConditionAsync(
            () => Watch.Snapshot() is [{ } h] && h["state"] as string == state, Bound, $"the host to be {state}");

        /// <summary>Moves the fake clock until <paramref name="condition"/> holds: the loop's backoff waits on it.</summary>
        public Task AdvanceUntil(Func<bool> condition, string what) => EventWaiters.WaitForConditionAsync(
            () =>
            {
                if (condition()) return true;
                Time.Advance(TimeSpan.FromSeconds(1));
                return false;
            }, Bound, what);

        public void Dispose() => Watch.Dispose();
    }

    private sealed class FakeManager(ISessionBridge bridge, RemoteConnectPolicy policy) : ISessionBridgeManager
    {
        private int _calls;
        private int _removed;
        public volatile Exception? Fail;
        public int Calls => Volatile.Read(ref _calls);
        public int Removed => Volatile.Read(ref _removed);
        public RemoteConnectPolicy ConnectPolicy => policy;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
            IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref _calls);
            return Fail is { } fail ? Task.FromException<ISessionBridge>(fail) : Task.FromResult(bridge);
        }

        public void RemoveBridge(TransportConfig config) => Interlocked.Increment(ref _removed);
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class FakeBridge(string[] features) : ISessionBridge
    {
        private readonly ConcurrentQueue<string> _requests = new();
        public IReadOnlyList<string> Requests => _requests.ToArray();
        public string Host => "box";

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("test drop"));

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _requests.Enqueue(method);
            var result = method switch
            {
                "server.capabilities" => JsonSerializer.SerializeToElement(new { features }),
                "health" => JsonSerializer.SerializeToElement(new { status = "ok", hostName = "buildbox" }),
                _ => (JsonElement?)null,
            };
            return Task.FromResult(result is null
                ? new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found"))
                : new JsonRpcResponse(1L, result, null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public IReadOnlyList<JsonElement> Messages() =>
            _messages.Select(raw => JsonDocument.Parse(raw).RootElement.Clone()).ToList();
    }
}
