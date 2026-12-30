using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.UiActions;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.StatusItems;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

[CollectionDefinition("LiveUpgrade")]
public sealed class LiveUpgradeCollection { }

/// <summary>
/// Live upgrade (docs/design/live-upgrade.md): a daemon hands a running terminal to a second daemon
/// on the same socket path, and nothing about the terminal changes — the child's pid, its output
/// stream, its screen, its process token. Two isolated daemons in this process over one state root
/// (<see cref="Daemon.CreateSuccessorForTests"/>), speaking the real handover protocol over a
/// real SEQPACKET socket with real descriptor passing; the successor runs exactly the steps
/// <c>Program</c> runs for <c>--adopt</c> (<see cref="LiveUpgradeLaunch"/>).
///
/// Serial with itself only: the failure-injection test sets <see cref="LiveUpgradeFaults.Override"/>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeTests
{
    internal const string Marker = "LIVE-UPGRADE-BEFORE-7c1e";

    private static void SkipUnlessLinux() =>
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");

    /// <summary>
    /// Giving the endpoint to the successor stops the LISTENER, never the clients already connected: the client
    /// that asked for the upgrade is one of them, and it is waiting for the reply. Releasing it used to cancel the
    /// server lifetime, which ended every client's loop and every handler; on a real Windows install the requester
    /// saw "the daemon closed the connection without answering" and the donor never ran its exit.
    /// </summary>
    [Fact]
    public async Task ReleasingTheEndpoint_KeepsServingTheClientsAlreadyConnected()
    {
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        try
        {
            await using var client = await DaemonWireClient.ConnectSocketAsync(donor.SocketPath);
            var auth = await client.RequestAsync("auth", new { key = donor.AuthKey });
            Assert.False(auth.TryGetProperty("error", out var authErr), $"auth: {authErr}");

            await donor.ReleaseEndpointAsync();

            Assert.False(File.Exists(donor.SocketPath), "the socket path is the successor's now");
            var health = await client.RequestAsync("health", new { });
            Assert.False(health.TryGetProperty("error", out var err), $"health after the release: {err}");
            Assert.True(health.TryGetProperty("result", out _), "the connected client is still answered");
        }
        finally
        {
            await donor.DisposeAsync();
        }
    }

    /// <summary>
    /// What the adopter holds while it rebuilds the handed managers: every <c>sm.*</c>, and any request that names a
    /// handed manager (<c>process.spawn</c>, <c>process.list</c>, a pane spawn). Those look the manager up, and a
    /// "Session manager not found" for an id that is only being rebuilt reads as a restart. <c>bctl op start</c>
    /// sends <c>process.spawn</c> with no <c>sm.*</c> before it. A request keyed by process id is not held: the handed
    /// terminals are registered at adoption, and a window reattaches them at once.
    /// </summary>
    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"sm.reconcile","params":{"sessionManagerId":"x"}}""", true)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"process.spawn","params":{"sessionManagerId":"handed"}}""", true)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"process.list","params":{"sessionManagerId":"handed"}}""", true)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"process.spawn","params":{"sessionManagerId":"other"}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"process.attach","params":{"processId":"p1"}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"health"}""", false)]
    public void TheRebuildHolds_SmAndRequestsNamingAHandedManager(string line, bool held)
    {
        var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(line)!;
        Assert.Equal(held, Daemon.HeldForHandoverRebuild(request, new HashSet<string>(["handed"], StringComparer.Ordinal)));
    }

    /// <summary>
    /// Through the dispatcher: a <c>process.list</c> naming a handed manager is answered only once the rebuild ends,
    /// and a request that names none is answered meanwhile. Before the hold covered it, this read answered "Session
    /// manager not found" whenever it beat the rebuild (CI, Windows: LiveUpgradeHostTests, 3s into the test).
    /// </summary>
    [Fact]
    public async Task DuringTheRebuild_ARequestNamingAHandedManager_WaitsForIt()
    {
        var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync();
        try
        {
            var rebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.HoldForHandoverRebuildForTests(rebuild.Task, "handed-sm");
            await using var client = await DaemonWireClient.ConnectAsync(server);

            var held = client.Send("process.list", new { sessionManagerId = "handed-sm" });
            Result(await client.RequestAsync("health", new { }), "health during the rebuild");
            // Unheld, the lookup answers in milliseconds; give it far longer than that before calling it held.
            await Task.Delay(500);
            Assert.Null(client.TryFindReply(held));

            rebuild.SetResult();
            var reply = await client.AwaitReplyAsync(held);
            Assert.True(reply.TryGetProperty("result", out _) || reply.TryGetProperty("error", out _), $"answered after the rebuild: {reply}");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task Upgrade_KeepsTheChildItsOutputItsScreenAndItsToken()
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, pid, smId) = await StartTickingTerminalAsync(donor);
            var token = ProcessTokens.TokenOf(processId);
            Assert.False(string.IsNullOrEmpty(token), "a spawned terminal has a process token");

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            Assert.Equal(1, outcome.Moved);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            Assert.True(donor.HandedOver);

            // The donor exits, as a real one does after replying. That must end nothing.
            await donor.DisposeAsync();

            Assert.True(IsAlive(pid), $"child {pid} survived the donor's exit");
            Assert.Equal(processId, ProcessTokens.ProcessOf(token));

            await using var client = await DaemonWireClient.ConnectAsync(successor);
            // The session manager that owned it is rebuilt under the same id, and lists it.
            var list = Result(await client.RequestAsync("process.list", new { sessionManagerId = smId }), "process.list on the successor");
            Assert.Contains(processId, list.GetRawText());
            Assert.Contains($"\"pid\":{pid}", list.GetRawText().Replace(" ", ""));

            // The successor's own screen holds what the donor's did, before anyone attaches.
            var preview = Result(await client.RequestAsync("process.preview", new { processIds = new[] { processId } }), "process.preview").GetRawText();
            Assert.True(preview.Contains(Marker), $"the successor's screen was seeded with the donor's: {preview}");

            var attach = await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach on the successor: {err}");

            // The screen came across: the marker the shell echoed BEFORE the upgrade is painted.
            await WaitForOutputAsync(client, processId, s => s.Contains(Marker), "the donor's screen, painted by the successor");
            // And the program never stopped: new ticks arrive, numbered past anything the donor read.
            var before = await WaitForOutputAsync(client, processId, s => MaxTick(s) >= 0, "a tick");
            var first = MaxTick(before);
            await WaitForOutputAsync(client, processId, s => MaxTick(s) > first + 3, "ticks continuing after the upgrade");

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// What a reconnecting window sees after an upgrade must be what it sees after a reload: its <c>sm.connect</c>
    /// under the same session key gets the SAME manager id (not a second manager beside the one being rebuilt,
    /// whose new id made the window retire the old one and tombstone its terminals), <c>sm.reconcile</c> knows
    /// that manager and lists the terminal alive, and the daemon names its donor in <c>predecessorInstanceIds</c>
    /// on <c>health</c> and <c>sm.connect</c> — which is how the window tells this from a restart.
    /// </summary>
    [SkippableFact]
    public async Task Upgrade_AReconnectingWindowFindsTheSameManager_AndTheDonorInTheLineage()
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            const string sessionKey = "live-upgrade-window-tab";
            var (processId, _, smId) = await StartTickingTerminalAsync(donor, sessionKey);

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            // The donor's id as the manifest carried it (in-process both daemons share the static InstanceId;
            // across real processes it is the old daemon's).
            var donorInstance = Daemon.InstanceId;
            await donor.DisposeAsync();

            // At once, as the GUI's reconnect does: no waiting for the rebuild from the test's side.
            await using var client = await DaemonWireClient.ConnectAsync(successor);
            var connect = Result(await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey }), "sm.connect on the successor");
            Assert.Equal(smId, connect.GetProperty("sessionManagerId").GetString());
            Assert.Contains(donorInstance, Lineage(connect));

            var reconcile = Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = smId }), "sm.reconcile");
            Assert.True(reconcile.GetProperty("known").GetBoolean(), $"the successor holds the handed manager: {reconcile}");
            Assert.Contains(processId, reconcile.GetProperty("alive").GetRawText());
            Assert.Contains(donorInstance, Lineage(reconcile));

            var health = Result(await client.RequestAsync("health", new { }), "health");
            Assert.Equal(donorInstance, health.GetProperty("predecessorInstanceId").GetString());
            Assert.Contains(donorInstance, Lineage(health));

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }

        static List<string> Lineage(JsonElement reply) =>
            reply.GetProperty("predecessorInstanceIds").EnumerateArray().Select(e => e.GetString()!).ToList();
    }

    /// <summary>
    /// Two upgrades in a row, the second before the first successor has rebuilt the manager (it waits for its donor
    /// to exit first, up to 30s): the second successor must still rebuild it under the same id and key. On a real
    /// host two hops 12s apart handed on a manifest with no managers, the rebuild was dropped, and the window refused
    /// every keystroke to terminals running under a manager id no daemon knew.
    /// </summary>
    [SkippableFact]
    public async Task TwoUpgradesBeforeTheFirstRebuild_TheLastSuccessorRebuildsTheManager()
    {
        SkipUnlessLinux();
        var first = Daemon.CreateIsolatedForTests();
        await first.StartAsync();
        Daemon? second = null;
        Daemon? third = null;
        var neverRebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            const string sessionKey = "live-upgrade-two-hops";
            var (processId, pid, smId) = await StartTickingTerminalAsync(first, sessionKey);
            Assert.True(first.ProcessHandlerForTests.TryGetLiveProcess(processId, out var handedOn));

            second = Daemon.CreateSuccessorForTests(first);
            second.RebuildGateForTests = neverRebuilt.Task; // its donor has not exited yet
            Task? adoption = null;
            var outcome = await first.UpgradeAsync(path => { adoption = AdoptAsync(second, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"first upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            // A donor's own rebuild that finishes after the handover owns the terminal it handed on, and ends with the donor.
            handedOn.Dispose();
            await first.DisposeAsync();
            Assert.True(IsAlive(pid), $"child {pid} outlives what its donor still held of it");

            third = Daemon.CreateSuccessorForTests(second);
            outcome = await second.UpgradeAsync(path => { adoption = AdoptAsync(third, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"second upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            // The first successor's rebuild may now run: having handed its terminals on, it must build nothing.
            neverRebuilt.SetResult();
            await second.DisposeAsync();

            Assert.True(IsAlive(pid), $"child {pid} survived two upgrades");
            await using var client = await DaemonWireClient.ConnectAsync(third);
            var connect = Result(await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey }), "sm.connect on the last successor");
            Assert.Equal(smId, connect.GetProperty("sessionManagerId").GetString());
            var reconcile = Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = smId }), "sm.reconcile");
            Assert.True(reconcile.GetProperty("known").GetBoolean(), $"the last successor holds the manager: {reconcile}");
            Assert.Contains(processId, reconcile.GetProperty("alive").GetRawText());

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            neverRebuilt.TrySetResult();
            await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
            if (third is not null) await third.DisposeAsync();
        }
    }

    /// <summary>
    /// A donor whose manifest carries no manager for a handed terminal (a build from before managers were handed,
    /// or one that no longer held the manager): the adopter rebuilds a manager under the id the terminal names, so
    /// <c>sm.reconcile</c> knows it and lists the terminal instead of answering <c>known: false</c>, which a window
    /// reads as "the manager is gone".
    /// </summary>
    [SkippableFact]
    public async Task ADonorThatHandsNoManager_TheAdopterRebuildsTheOneItsTerminalsName()
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, _, smId) = await StartTickingTerminalAsync(donor, "live-upgrade-unhanded");

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = "donor-without-managers";
            try { outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            await using var client = await DaemonWireClient.ConnectAsync(successor);
            var reconcile = Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = smId }), "sm.reconcile");
            Assert.True(reconcile.GetProperty("known").GetBoolean(), $"the adopter rebuilt the manager its terminal names: {reconcile}");
            Assert.Contains(processId, reconcile.GetProperty("alive").GetRawText());
            var list = Result(await client.RequestAsync("process.list", new { sessionManagerId = smId }), "process.list");
            Assert.Contains(processId, list.GetRawText());

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The status-bar items and UI actions a program set are there on the successor before the program says them again, with
    /// the age the item had. They used to be gone until then: about five minutes for the AI usage display. What an owner
    /// that is no terminal of the donor left behind does not come over, and the rest still ends with its terminal.
    /// </summary>
    [SkippableFact]
    public async Task Upgrade_KeepsTheStatusItemsAndActionsOfTheTerminalsThatMove()
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        const string gone = "ended-terminal";
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(donor);
            var token = ProcessTokens.TokenOf(processId);
            JsonElement set;
            await using (var program = await DaemonWireClient.ConnectAsync(donor))
            {
                Result(await program.RequestAsync("status.set", new
                {
                    callerToken = token, key = "usage", text = "42%", title = "this week", tone = "warn", click = "ai-usage",
                    segments = new[] { new { text = "a 42%", tone = "ok", click = "ai-usage a" } },
                    tooltip = new[] { new { heading = "Accounts", rows = new[] { new { label = "a", value = "42%" } } } },
                }), "status.set");
                Result(await program.RequestAsync("action.register", new
                {
                    callerToken = token, id = "upgrade-count", title = "Count", targets = new[] { "folder" }, command = new[] { "wc", "-l" },
                }), "action.register");
                set = ItemOf(Result(await program.RequestAsync("status.list", new { }), "status.list on the donor"), processId)!.Value;
            }
            Assert.Null(donor.HandlerForTests<StatusRpcHandler>().Store.SetPushed(gone, "left", "behind", null, null, null, out _));
            Assert.Null(donor.HandlerForTests<UiActionRpcHandler>().Store.Register(
                new UiActionSpec("upgrade-left", "Left", null, ["folder"], UiActionRules.WhenAny, ["true"]), gone, null, false, out _));

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            await using var client = await DaemonWireClient.ConnectAsync(successor);
            var items = Result(await client.RequestAsync("status.list", new { }), "status.list on the successor");
            var moved = ItemOf(items, processId);
            Assert.True(moved is not null, $"the item came over: {items}");
            // Everything a window is told about it, updatedAt included.
            Assert.Equal(set.GetRawText(), moved.Value.GetRawText());
            Assert.Null(ItemOf(items, gone));
            var actions = Result(await client.RequestAsync("action.list", new { }), "action.list on the successor").GetProperty("actions")
                .EnumerateArray().Where(a => a.GetProperty("source").GetString() == UiActionRules.SourceTerminal).ToList();
            var action = Assert.Single(actions);
            Assert.Equal(("upgrade-count", processId), (action.GetProperty("id").GetString(), action.GetProperty("ownerProcessId").GetString()));

            // The item and the action end with their terminal on the successor too.
            Result(await client.RequestAsync("process.kill", new { processId }), "process.kill");
            using var hang = TestTimeouts.HangToken();
            while (successor.HandlerForTests<StatusRpcHandler>().Store.List().Any(i => i.OwnerProcessId == processId)
                   || successor.HandlerForTests<UiActionRpcHandler>().Store.Get("upgrade-count") is not null)
            {
                await Task.Delay(50, hang.Token);
            }
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }

        static JsonElement? ItemOf(JsonElement list, string owner) => list.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("ownerProcessId").GetString() == owner).Select(i => (JsonElement?)i.Clone()).SingleOrDefault();
    }

    /// <summary>What judges processes by the terminals that run (<see cref="BeagleTerm.SessionServer.Leftovers.LeftoverWatch"/>) must do so in neither server meanwhile.</summary>
    [SkippableFact]
    public async Task DuringAnUpgrade_NeitherServerKnowsWhichTerminalsRun()
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        int? shell = null;
        try
        {
            var (processId, pid, _) = await StartTickingTerminalAsync(donor);
            shell = pid;
            Assert.True(donor.KnowsItsTerminals());
            Assert.Equal(BeagleTerm.SessionServer.Leftovers.TerminalFate.Unknown, donor.FateOfTerminal("never-one-of-ours"));
            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            (bool Donor, bool Successor)? meanwhile = null;
            var outcome = await donor.UpgradeAsync(path =>
            {
                meanwhile = (donor.KnowsItsTerminals(), successor.KnowsItsTerminals());
                adoption = AdoptAsync(successor, path);
                return 0;
            }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            Assert.Equal((false, false), meanwhile);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            Assert.False(donor.KnowsItsTerminals()); // it has not exited yet, and its last sweep is what went wrong once
            Assert.True(successor.KnowsItsTerminals());
            Assert.True(successor.HandlerForTests<ProcessRpcHandler>().TryGetLiveProcess(processId, out _));
        }
        finally
        {
            if (shell is { } started) EndTree(started);
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>A donor from before these lists says nothing of them, and nothing is written when there is nothing to hand over.</summary>
    [Fact]
    public void AManifestWithoutStatusItemsOrActions_ReadsAsNone()
    {
        var json = JsonSerializer.Serialize(new HandoverManifest(), HandoverManifest.Json);
        Assert.DoesNotContain("statusItems", json);
        Assert.DoesNotContain("uiActions", json);
        var read = JsonSerializer.Deserialize<HandoverManifest>(json, HandoverManifest.Json)!;
        Assert.Equal(HandoverManifest.Format, read.FormatVersion);
        Assert.Null(read.StatusItems);
        Assert.Null(read.UiActions);
    }

    [Fact]
    public void HandedStatusItems_KeepTheirPlaceAndAge_AndStayWithinTheLimits()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero));
        var donor = new StatusItemStore(time);
        donor.SetPushed("b", "k", "first", null, null, null, out _);
        donor.SetPushed("a", "k", "second", null, null, null, out _);
        donor.SetPushed("ended", "k", "x", null, null, null, out _);
        var setAt = time.GetUtcNow();
        time.Advance(TimeSpan.FromMinutes(5));
        var moving = new HashSet<string>(["a", "b"], StringComparer.Ordinal);
        var handed = donor.ExportPushed(moving);
        Assert.Equal(["first", "second"], handed.Select(h => h.Text));

        var successor = new StatusItemStore(time);
        successor.ImportPushed(handed.Append(handed[0] with { OwnerProcessId = "ended" }), moving);
        successor.SetPushed("a", "new", "third", null, null, null, out _);
        Assert.Equal(["first", "second", "third"], successor.List().Select(i => i.Text));
        Assert.Equal(setAt, successor.List()[0].UpdatedAt);

        // A program that has set it here already said something newer.
        successor.ImportPushed([handed[0] with { Text = "stale" }], moving);
        Assert.Equal("first", successor.List()[0].Text);

        successor.ImportPushed(Enumerable.Range(0, 20).Select(i => handed[0] with { Key = $"k{i}", Order = 100 + i }), moving);
        Assert.Equal(StatusItemStore.MaxPerProcess, successor.List().Count(i => i.OwnerProcessId == "b"));
        var many = Enumerable.Range(0, 100).Select(i => handed[0] with { OwnerProcessId = $"o{i}", Order = 200 + i }).ToList();
        successor.ImportPushed(many, many.Select(h => h.OwnerProcessId).ToHashSet(StringComparer.Ordinal));
        Assert.Equal(StatusItemStore.MaxPushed, successor.List().Count);
    }

    [Fact]
    public void HandedActions_GiveWayToWhatTheSuccessorShips_AndStayWithinTheLimits()
    {
        static UiActionSpec Spec(string id) => new(id, id, "says " + id, ["folder"], UiActionRules.WhenAny, ["run", id]);
        var donor = new UiActionStore(null);
        Assert.Null(donor.Register(Spec("mine"), "a", "Agent", false, out _));
        Assert.Null(donor.Register(Spec("shipped"), "a", "Agent", false, out _));
        Assert.Null(donor.Register(Spec("theirs"), "ended", null, false, out _));
        var moving = new HashSet<string>(["a"], StringComparer.Ordinal);
        var handed = donor.ExportTerminal(moving);
        Assert.Equal(["mine", "shipped"], handed.Select(h => h.Spec.Id).Order());

        var shipped = new UiAction("shipped", "Shipped", null, ["folder"], UiActionRules.WhenAny, ["bctl"], UiActionRules.SourceBundled);
        var successor = new UiActionStore(null, [shipped]);
        successor.ImportTerminal(handed.Append(new HandedUiAction("ended", null, Spec("theirs"))), moving);
        Assert.Equal(UiActionRules.SourceBundled, successor.Get("shipped")!.Source);
        Assert.Null(successor.Get("theirs"));
        var mine = successor.Get("mine")!;
        Assert.Equal((UiActionRules.SourceTerminal, "a", "Agent", "says mine"), (mine.Source, mine.OwnerProcessId, mine.OwnerName, mine.Description));
        Assert.Equal(["run", "mine"], mine.Command);

        successor.ImportTerminal(Enumerable.Range(0, 50).Select(i => new HandedUiAction("a", null, Spec($"n{i}"))), moving);
        Assert.Equal(UiActionRules.MaxPerTerminal, successor.List().Count(a => a.OwnerProcessId == "a"));
    }

    /// <summary>Unread mail moves with the terminal it was sent to: in order, once, and still there if the hand-over fails.</summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    public async Task Upgrade_KeepsUnreadMail_WhicheverDaemonEndsUpWithTheTerminal(string? fault)
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(donor);
            var token = ProcessTokens.TokenOf(processId);
            successor = Daemon.CreateSuccessorForTests(donor); // opens the file before the mail is sent
            await using (var sender = await DaemonWireClient.ConnectAsync(donor))
                foreach (var text in new[] { "one", "two" })
                    Assert.Contains("\"delivered\":true", Result(await sender.RequestAsync("msg.send",
                        new { to = processId, text, callerToken = token }), "msg.send").GetRawText().Replace(" ", ""));

            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = fault;
            try { outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.Equal(fault is null, outcome.Upgraded);
            if (fault is null) await adoption!.WaitAsync(TestTimeouts.Hang);
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));

            var owner = fault is null ? successor : donor;
            if (fault is null) await donor.DisposeAsync(); // ends nothing, the mail included
            await using var client = await DaemonWireClient.ConnectAsync(owner);
            async Task<string[]> ReadAsync() => Result(await client.RequestAsync("msg.recv", new { callerToken = token }), "msg.recv")
                .GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!).ToArray();
            Assert.Equal(["one", "two"], await ReadAsync());
            Assert.Empty(await ReadAsync());
            Result(await client.RequestAsync("msg.send", new { to = processId, text = "three", callerToken = token }), "msg.send");
            Assert.Equal(["three"], await ReadAsync());

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// An agent is closed, and resumed on the other side of the upgrade: what waited for it crosses with nobody holding it,
    /// and reaches the process that resumed its conversation. Nothing but the daemon's own start of the command says so.
    /// A question of its that is answered only then, with nobody there to hear it, goes on as one item of the backlog instead.
    /// </summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    public async Task Upgrade_KeepsWhatWaitsForAnEndedAgent_ForTheOneThatResumesIt(string? fault)
    {
        SkipUnlessLinux();
        using var claude = new FakeClaude();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (senderId, senderPid, smId) = await StartTickingTerminalAsync(donor);
            var sender = ProcessTokens.TokenOf(senderId);
            string late;
            await using (var client = await DaemonWireClient.ConnectAsync(donor))
            {
                var old = await claude.StartAsync(client, smId, "--session-id");
                Result(await client.RequestAsync("msg.send", new { to = old, text = "one", callerToken = sender }), "msg.send");
                async Task<string> AskAsync(string title) => Result(await client.RequestAsync("notice.post", new
                {
                    callerToken = ProcessTokens.TokenOf(old), kind = "action", title, scope = "host",
                    question = new { options = new[] { new { id = "yes", label = "Yes" }, new { id = "no", label = "No" } } },
                }), "notice.post").GetProperty("post").GetProperty("id").GetString()!;
                // The item that the late answer makes stays queued: nothing here may start a real agent.
                Result(await client.RequestAsync("backlog.pause", new { }), "backlog.pause");
                var question = await AskAsync("Ship it?");
                late = await AskAsync("Drop the old table?");
                await AnswerAsync(donor, question, "yes");
                await client.RequestAsync("process.kill", new { processId = old });
                await GoneAsync(old);
            }

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = fault;
            try { outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.Equal(fault is null, outcome.Upgraded);
            if (fault is null) await adoption!.WaitAsync(TestTimeouts.Hang);
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));
            if (fault is null) await donor.DisposeAsync();

            var owner = fault is null ? successor : donor;
            await using var after = await DaemonWireClient.ConnectAsync(owner);
            await AnswerAsync(owner, late, "no");
            await owner.ConversationsSettledForTestsAsync();
            var item = Assert.Single(owner.BacklogForTests.List());
            var handed = Result(await after.RequestAsync("post.get", new { id = late }), "post.get").GetProperty("post").GetProperty("handed");
            Assert.Equal(item.Id, handed.GetProperty("itemId").GetString());
            var resumed = await claude.StartAsync(after, smId, "--resume");
            await owner.ConversationsSettledForTestsAsync();
            var token = ProcessTokens.TokenOf(resumed);
            async Task<string[]> MailAsync() => [.. Result(await after.RequestAsync("msg.recv", new { callerToken = token }), "msg.recv")
                .GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!)];
            var mail = await MailAsync();
            Assert.Single(mail, t => t == "one");
            // The answer it ended without reading is mail of its own, kept for the agent that resumes (AnswerMail). The late one is the item's alone.
            Assert.Single(mail, t => t.Contains("\"Ship it?\"", StringComparison.Ordinal) && t.Contains("\"Yes\" (yes)", StringComparison.Ordinal));
            Assert.Equal(2, mail.Length);
            Assert.Empty(await MailAsync());
            // Reading it was hearing it: no wait is handed it again.
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (Result(await after.RequestAsync("surface.waitEvent", new { callerToken = token, waitMs = 0, ack = Array.Empty<string>() }),
                       "surface.waitEvent").GetProperty("events").GetArrayLength() != 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "the answer that was read was never heard");
                await Task.Delay(20);
            }

            Assert.Equal(item.Id, Assert.Single(owner.BacklogForTests.List()).Id);
            await after.RequestAsync("process.kill", new { processId = resumed });
            EndTree(senderPid);
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>The user answers in a window that comes and goes.</summary>
    private static async Task AnswerAsync(Daemon daemon, string question, string choice)
    {
        await using var window = await DaemonWireClient.ConnectAsync(daemon);
        Result(await window.RequestAsync("surface.list", new { window = true }), "surface.list");
        Result(await window.RequestAsync("post.answer", new { id = question, choices = new[] { choice } }), "post.answer");
    }

    /// <summary>The terminal has ended and the daemon has begun telling everyone: its secret is the first thing to go.</summary>
    private static async Task GoneAsync(string processId)
    {
        var sw = Stopwatch.StartNew();
        while (ProcessTokens.TokenOf(processId) is not null)
        {
            if (sw.Elapsed > TestTimeouts.Hang) Assert.Fail($"{processId} never ended");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Ends a ticking terminal for certain. <c>process.kill</c> hangs up its job-control parent, and an interactive bash that
    /// is running a loop's child at that moment is not in the foreground group the hangup reaches: it loops on.
    /// </summary>
    internal static void EndTree(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch (ArgumentException) { /* already gone */ }
    }

    /// <summary>A program called <c>claude</c> that only runs: the daemon judges by the command it starts, not by what it prints.</summary>
    internal sealed class FakeClaude : IDisposable
    {
        internal const string Conversation = "3de68b43-1c2d-4e5f-8a9b-0c1d2e3f4a5b";
        private readonly TestTempDir _temp = TestTempDir.Create("claude");
        private string _dir => _temp.Path;

        internal FakeClaude()
        {
            var path = Path.Combine(_dir, "claude");
            File.WriteAllText(path, "#!/bin/bash\nwhile :; do sleep 0.2; done\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        internal async Task<string> StartAsync(DaemonWireClient client, string sessionManagerId, string option) =>
            Result(await client.RequestAsync("process.spawn", new
            {
                sessionManagerId, command = Path.Combine(_dir, "claude"), args = new[] { option, Conversation }, cols = 80, rows = 24,
            }), "process.spawn").GetProperty("processId").GetString()!;

        public void Dispose() => _temp.Dispose();
    }

    /// <summary>
    /// A plain restart takes the terminal down with the daemon. Its mail is not dropped as "exited": the next daemon
    /// holds it, unread, for a process whose fate it cannot know.
    /// </summary>
    [SkippableFact]
    public async Task Restart_KeepsTheMailOfATerminalTheDaemonTookDown()
    {
        SkipUnlessLinux();
        var first = Daemon.CreateIsolatedForTests();
        first.KeepStateRootOnDisposeForTests = true;
        await first.StartAsync();
        Daemon? next = null;
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(first);
            await using (var client = await DaemonWireClient.ConnectAsync(first))
                Result(await client.RequestAsync("msg.send", new { to = processId, text = "unread", callerToken = ProcessTokens.TokenOf(processId) }), "msg.send");
            await first.DisposeAsync();

            next = Daemon.CreateSuccessorForTests(first);
            Assert.Equal(1, next.MailboxesForTests.HeldCount);
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
            else if (first.IsolatedStateRootForTests is { } root && Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ManagersToRebuild_AreTheHandedOnes_PlusOneForEachIdATerminalNames()
    {
        var handed = new List<HandedManager> { new("a", "key-a", "Local", "local://", "/a") };
        var cwds = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal)
        {
            ["a"] = ["/elsewhere"],
            ["b"] = [null, "", "/b", "/c"],
        };
        var managers = Daemon.ManagersToRebuild(handed, cwds);
        Assert.Equal(2, managers.Count);
        Assert.Equal(handed[0], managers[0]);
        Assert.Equal(new HandedManager("b", null, "Local", null, "/b"), managers[1]);
        Assert.Empty(Daemon.ManagersToRebuild([], new Dictionary<string, IReadOnlyList<string?>>()));
        // Its terminals run on another computer: a local session under its id would run that computer's commands here.
        Assert.Equal(handed, Daemon.ManagersToRebuild(handed, cwds, new HashSet<string> { "b" }));
    }

    /// <summary>
    /// <c>server.upgrade</c> over the wire, as <c>--upgrade-daemon</c> sends it: the requester is answered with the
    /// outcome, and the donor then stops — and it stops even when the requester has gone before the answer (a deploy
    /// whose SSH session dropped). A donor that handed its terminals on and stayed is a second daemon still parent
    /// of every shell, holding every master and its fleet holds; a host had four of five such donors alive hours
    /// after their handovers, and one requester was told "the daemon closed the connection without answering".
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerUpgradeOverTheWire_AnswersTheRequester_ThenTheDonorStops(bool requesterWaits)
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var successor = Daemon.CreateSuccessorForTests(donor);
        var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        donor.EnableRemoteShutdown(reason => stopped.TrySetResult(reason));
        Task? adoption = null;
        donor.StartAdopterForTests = (_, path) => { adoption = AdoptAsync(successor, path); return 0; };
        try
        {
            var (processId, pid, _) = await StartTickingTerminalAsync(donor);

            var requester = await DaemonWireClient.ConnectAsync(donor);
            var sent = requester.Send("server.upgrade", new { });
            if (requesterWaits)
            {
                var reply = Result(await requester.AwaitReplyAsync(sent, TestTimeouts.Hang), "server.upgrade");
                Assert.True(reply.GetProperty("upgraded").GetBoolean(), $"server.upgrade answered: {reply}");
                Assert.Equal(1, reply.GetProperty("moved").GetInt32());
                await requester.DisposeAsync();
            }
            else
            {
                var sw = Stopwatch.StartNew();
                while (adoption is null && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(10);
                Assert.NotNull(adoption);
                await requester.DisposeAsync(); // gone mid-handover: nobody reads the answer
            }

            Assert.Equal("live upgrade", await stopped.Task.WaitAsync(TestTimeouts.Hang));
            Assert.True(donor.HandedOver);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();
            Assert.True(IsAlive(pid), $"child {pid} survived the donor's stop");

            await using var client = await DaemonWireClient.ConnectAsync(successor);
            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// Where a terminal IS survives the upgrade: a shell's own report (OSC 7 — the only fact that follows a PowerShell's
    /// <c>Set-Location</c>) and the directory of the program in its foreground (the Claude a shell started somewhere
    /// else). The adopter used to have neither — the report was not handed over and an adopted master had no foreground
    /// to ask — so both terminals fell back to their shells' own directories: the wrong project on the terminal list,
    /// the wrong start for a split beside them, and the wrong place for a restart to resume a conversation in.
    /// </summary>
    [SkippableFact]
    public async Task Upgrade_KeepsWhereEachTerminalIs_ReportedAndForeground()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("upgrade-cwd");
        var root = temp.Path;
        var shellDir = Directory.CreateDirectory(Path.Combine(root, "shell")).FullName;
        var reportedDir = Directory.CreateDirectory(Path.Combine(root, "reported")).FullName;
        var frontDir = Directory.CreateDirectory(Path.Combine(root, "front")).FullName;
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            string reporter, fronted;
            await using (var client = await DaemonWireClient.ConnectAsync(donor))
            {
                var smId = Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;
                async Task<string> SpawnAsync(string line)
                {
                    var spawn = Result(await client.RequestAsync("process.spawn", new
                    {
                        sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" },
                        cols = 80, rows = 24, cwd = shellDir,
                    }), "process.spawn");
                    var id = spawn.GetProperty("processId").GetString()!;
                    Result(await client.RequestAsync("process.input", new { processId = id, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(line)) }), "process.input");
                    return id;
                }
                // Says it is somewhere its process is not (as a PowerShell's prompt does after Set-Location), then waits.
                reporter = await SpawnAsync($"printf '\\033]7;file://localhost%s\\007' '{reportedDir}'; exec sleep 600\n");
                // Runs a program in front of it in another directory; the shell itself stays where it started.
                fronted = await SpawnAsync($"(cd '{frontDir}' && exec sleep 600)\n");

                var donorProcesses = donor.ProcessHandlerForTests;
                await WaitForAsync(() => donorProcesses.TryGetLiveProcess(reporter, out var m) && donorProcesses.CurrentCwdOf(m) == reportedDir,
                    "the donor to read the reported directory");
                await WaitForAsync(() => donorProcesses.TryGetLiveProcess(fronted, out var m) && m.LiveCwd() == frontDir,
                    "the donor to read the foreground program's directory");
                Result(await client.RequestAsync("process.detach", new { processId = reporter }), "process.detach");
                Result(await client.RequestAsync("process.detach", new { processId = fronted }), "process.detach");
            }

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            var processes = successor.ProcessHandlerForTests;
            Assert.True(processes.TryGetLiveProcess(reporter, out var adoptedReporter), "the reporting terminal was adopted");
            Assert.True(processes.TryGetLiveProcess(fronted, out var adoptedFronted), "the fronted terminal was adopted");
            Assert.Equal(reportedDir, processes.CurrentCwdOf(adoptedReporter));
            Assert.Equal(frontDir, adoptedFronted.LiveCwd());
            // A split opened beside either after the upgrade starts where it is.
            Assert.Equal(reportedDir, processes.BesideCwd(reporter));
            Assert.Equal(frontDir, processes.BesideCwd(fronted));

            await using var after = await DaemonWireClient.ConnectAsync(successor);
            await after.RequestAsync("process.kill", new { processId = reporter });
            await after.RequestAsync("process.kill", new { processId = fronted });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }

        static async Task WaitForAsync(Func<bool> done, string what)
        {
            var sw = Stopwatch.StartNew();
            while (!done())
            {
                if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"timed out waiting for {what}");
                await Task.Delay(100);
            }
        }
    }

    [Fact]
    public void Lineage_IsTheDonorThenItsOwnLineage_DistinctAndBounded()
    {
        Assert.Equal(["b", "a"], Daemon.LineageOf("b", ["a"]));
        Assert.Equal(["b", "a"], Daemon.LineageOf("b", ["b", "a", "a", ""]));
        Assert.Equal(["a"], Daemon.LineageOf("a", null));
        var long_ = Enumerable.Range(0, 40).Select(i => $"d{i}").ToList();
        var lineage = Daemon.LineageOf("new", long_);
        Assert.Equal(Daemon.MaxLineage, lineage.Count);
        Assert.Equal("new", lineage[0]);
        Assert.Equal("d0", lineage[1]);
    }

    /// <summary>
    /// A handover killed at any step leaves the donor exactly as it was: the same child, the same
    /// screen, output still flowing, and the socket served by the donor.
    /// </summary>
    [SkippableTheory]
    [InlineData("adopter-after-fds")]
    [InlineData("donor-after-ready")]
    [InlineData("adopter-after-released")]
    public async Task HandoverKilledMidway_LosesNothing(string failAt)
    {
        SkipUnlessLinux();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var successor = Daemon.CreateSuccessorForTests(donor);
        try
        {
            var (processId, pid, _) = await StartTickingTerminalAsync(donor);

            Task? adoption = null;
            LiveUpgradeFaults.Override = failAt;
            Daemon.UpgradeOutcome outcome;
            try
            {
                outcome = await donor.UpgradeAsync(path => { adoption = AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.False(outcome.Upgraded, "an upgrade with a failure injected must not report success");
            if (adoption is not null)
            {
                try { await adoption.WaitAsync(TestTimeouts.Hang); } catch (Exception) { /* the injected failure */ }
            }
            Assert.False(donor.HandedOver);
            Assert.True(IsAlive(pid), $"child {pid} survived the failed handover");
            Assert.True(File.Exists(donor.SocketPath), "the donor serves its socket again");

            // A NEW connection over the socket reaches the donor, which still has the terminal.
            await using var client = await DaemonWireClient.ConnectSocketAsync(donor.SocketPath);
            var auth = await client.RequestAsync("auth", new { key = donor.AuthKey });
            Assert.False(auth.TryGetProperty("error", out var authErr), $"auth: {authErr}");
            var attach = await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24, takeover = (string?)null });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach on the donor: {err}");
            await WaitForOutputAsync(client, processId, s => s.Contains(Marker), "the donor's own screen");
            var before = await WaitForOutputAsync(client, processId, s => MaxTick(s) >= 0, "a tick");
            var first = MaxTick(before);
            await WaitForOutputAsync(client, processId, s => MaxTick(s) > first + 3, "ticks continuing on the donor");

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The path is free while the successor starts, and a window that connects then starts a session server of its own there. The
    /// successor finds the path taken and gives up. The donor took the held path for its successor's, let go of every terminal,
    /// and their programs ended with it.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherServerOnThePath_IsNotTheSuccessor_TheDonorKeepsItsTerminals(bool successorSaysSo)
    {
        SkipUnlessLinux();
        Daemon.ForgetLineageForTests();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var successor = Daemon.CreateSuccessorForTests(donor);
        var other = Daemon.CreateSuccessorForTests(donor);
        other.KeepStateRootOnDisposeForTests = true;
        donor.AdopterLives = _ => successorSaysSo; // a successor that ends without a word has ended
        try
        {
            var (processId, pid, _) = await StartTickingTerminalAsync(donor);
            await using var client = await DaemonWireClient.ConnectAsync(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path =>
            {
                adoption = Task.Run(async () =>
                {
                    using var launch = await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path]);
                    await other.StartAsync();
                    await Assert.ThrowsAsync<SocketInUseException>(() => successor.StartAsync());
                    await successor.AbandonEndpointAsync();
                    if (successorSaysSo) await launch!.AbortAsync("SocketInUseException");
                });
                return 0;
            }, CancellationToken.None);
            await adoption!.WaitAsync(TestTimeouts.Hang);

            Assert.False(outcome.Upgraded, "nobody took the terminals over");
            Assert.False(donor.HandedOver);
            Assert.True(donor.Displaced, "the path is the other server's: this one no longer claims it, nor deletes its files");
            Assert.True(donor.HandlerForTests<BeagleTerm.SessionServer.Fleet.FleetRpcHandler>().IsDisplaced, "nor does it write the leases both have read");
            Assert.True(IsAlive(pid), $"child {pid} is still there");
            Assert.True(File.Exists(other.SocketPath), "the other server still serves the path");
            Result(await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24, takeover = (string?)null }), "process.attach on the donor");
            var first = MaxTick(await WaitForOutputAsync(client, processId, s => MaxTick(s) >= 0, "a tick"));
            await WaitForOutputAsync(client, processId, s => MaxTick(s) > first + 3, "ticks continuing on the donor");
            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            await other.DisposeAsync();
            await successor.DisposeAsync();
        }
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────

    /// <summary>The successor's side, exactly as Program runs it for <c>--adopt</c>. <paramref name="bound"/> runs once it has the path and no terminal yet.</summary>
    internal static Task AdoptAsync(Daemon successor, string socketPath, Func<Task>? bound = null) => Task.Run(async () =>
    {
        var launch = await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", socketPath]);
        launch!.Expect(successor);
        try
        {
            await successor.StartAsync();
            if (bound is not null) await bound();
            await launch.CompleteAsync(successor);
        }
        catch (Exception ex)
        {
            await successor.AbandonEndpointAsync();
            await launch.AbortAsync(ex.GetType().Name);
            launch.Dispose();
            throw;
        }
    });

    /// <summary>An interactive bash that echoes the marker, then prints a numbered tick every 100ms; detached.</summary>
    internal static async Task<(string ProcessId, int Pid, string SessionManagerId)> StartTickingTerminalAsync(Daemon server,
        string? sessionKey = null)
    {
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var sm = Result(await client.RequestAsync("sm.connect", sessionKey is null
            ? new { connectionKind = "local" }
            : (object)new { connectionKind = "local", sessionKey }), "sm.connect");
        var smId = sm.GetProperty("sessionManagerId").GetString()!;
        var (command, args) = OperatingSystem.IsWindows()
            ? ("powershell.exe", new[] { "-NoLogo", "-NoProfile" })
            : ("bash", new[] { "--norc", "--noprofile" });
        var spawn = Result(await client.RequestAsync("process.spawn",
            new { sessionManagerId = smId, command, args, cols = 80, rows = 24 }), "process.spawn");
        var processId = spawn.GetProperty("processId").GetString()!;
        var pid = spawn.GetProperty("pid").GetInt32();
        // The marker is printed once on row 1 and the ticks rewrite row 2 in place, so the marker stays on
        // the screen however long the test runs (a scrolling loop pushes it off in ~2s). It is printed
        // in halves so the typed command line, echoed before the clear, never contains it.
        var half = Marker.Length / 2;
        var script = OperatingSystem.IsWindows()
            ? $"$e=[char]27; Clear-Host; Write-Host ('{Marker[..half]}' + '{Marker[half..]}'); $i=0; " +
              "while ($true) { [Console]::Out.Write(\"$e[2;1Htick-$i$e[K\"); $i++; Start-Sleep -Milliseconds 100 }\r"
            : $"clear; printf '%s%s\\n' '{Marker[..half]}' '{Marker[half..]}'; i=0; " +
              "while :; do printf '\\033[2;1Htick-%d\\033[K' $i; i=$((i+1)); sleep 0.1; done\n";
        Result(await client.RequestAsync("process.input", new { processId, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(script)) }), "process.input");
        await WaitForOutputAsync(client, processId, s => MaxTick(s) >= 3, "the loop to start");
        Result(await client.RequestAsync("process.detach", new { processId }), "process.detach");
        return (processId, pid, smId);
    }

    internal static JsonElement Result(JsonElement reply, string what)
    {
        Assert.False(reply.TryGetProperty("error", out var error), $"{what} failed: {error}");
        return reply.GetProperty("result");
    }

    /// <summary>Everything this client has been sent for <paramref name="processId"/>, polled until <paramref name="done"/>.</summary>
    internal static async Task<string> WaitForOutputAsync(DaemonWireClient client, string processId, Func<string, bool> done, string what)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var text = OutputOf(client, processId);
            if (done(text)) return text;
            if (sw.Elapsed > TestTimeouts.Hang)
                throw new TimeoutException($"timed out waiting for {what}; got {text.Length} chars, from: {Head(text)} ... to: {Tail(text)}");
            await Task.Delay(50);
        }
    }

    internal static string OutputOf(DaemonWireClient client, string processId)
    {
        var sb = new StringBuilder();
        foreach (var n in client.Notifications())
        {
            if (DaemonWireClient.MethodOf(n) != "process.output") continue;
            if (!n.TryGetProperty("params", out var p)) continue;
            if (!p.TryGetProperty("processId", out var id) || id.GetString() != processId) continue;
            if (p.TryGetProperty("data", out var d) && d.GetString() is { } b64)
                sb.Append(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
        }
        return sb.ToString();
    }

    internal static int MaxTick(string text)
    {
        var max = -1;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"tick-(\d+)"))
            if (int.TryParse(m.Groups[1].Value, out var n) && n > max) max = n;
        return max;
    }

    private static string Tail(string s) => s.Length > 400 ? s[^400..] : s;
    private static string Head(string s) => s.Length > 600 ? s[..600] : s;

    internal static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
    }
}
