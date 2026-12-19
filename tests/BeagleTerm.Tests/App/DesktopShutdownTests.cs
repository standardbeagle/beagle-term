using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

public class DesktopShutdownTests
{
    private static ProcessSnapshot Process(string id, string kind = "local", string? uri = null) =>
        new(id, "PS", "powershell", null, null, kind, uri, null, "running", true, 0);

    private static DesktopSnapshot Desktop(params ProcessSnapshot[] processes) =>
        new("detached", "Detached", 0, false, null, DateTime.UtcNow, processes,
            DetachedAt: DateTime.UtcNow);

    private static void Reply(FakeBridgeManager manager, string json) =>
        manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L,
            JsonDocument.Parse(json).RootElement.Clone(), null));

    /// <summary>
    /// A stuck shutdown is bounded. The daemon heartbeats every request, so a stop it never
    /// finishes never trips a silence deadline anywhere: the shutdown waited forever, and the
    /// desktop's in-flight guard refused every retry for as long as the GUI ran.
    /// </summary>
    [Fact]
    public async Task StuckHost_ShutdownGivesUpWithinItsBudget_SoTheDesktopCanBeRetried()
    {
        var manager = new HangingBridgeManager();
        var shutdown = new DesktopShutdown(manager, new TransportResolver(manager, manager))
        {
            Budget = TimeSpan.FromMilliseconds(200)
        };

        var ex = await Assert.ThrowsAsync<DesktopStopException>(() =>
            shutdown.StopAsync(Desktop(Process("owner"))).WaitAsync(TestTimeouts.Hang));
        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(ex.Faults).Cause);
    }

    /// <summary>A host that accepts every request and answers none.</summary>
    private sealed class HangingBridgeManager : ISessionBridgeManager, ISessionBridge
    {
        public string Host => "stuck";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
            IProgress<ConnectionProgress>? progress = null) => Task.FromResult<ISessionBridge>(this);

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void RemoveBridge(TransportConfig config) { }
        public void Dispose() { }
    }

    /// <summary>
    /// Shutdown resolves each owner on its own recorded host and stops it by its stable session
    /// key. It does NOT create a session to do it (no <c>sm.connect</c>), but it DOES acquire a
    /// bridge through the transport's normal bootstrap policy — the old name
    /// "WithoutConnecting" overclaimed by conflating the two, and the fake manager reached here
    /// through <c>GetOrCreateBridgeAsync</c> exactly as production does.
    /// </summary>
    [Fact]
    public async Task DetachedShutdown_StopsStableKeysOnTheirOwnHostsWithoutCreatingASession()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(local, """{"stopped":true,"found":true}""");
        Reply(remote, """{"stopped":true,"found":false}""");
        var shutdown = new DesktopShutdown(local, new TransportResolver(remote, remote));
        await shutdown.StopAsync(Desktop(Process("owner-a"), Process("owner-b", "wsl", "wsl://Ubuntu")));
        foreach (var (manager, owner) in new[] { (local, "owner-a"), (remote, "owner-b") })
        {
            Assert.Equal(1, manager.GetOrCreateCalls);
            Assert.DoesNotContain(manager.Bridge.SentRequests, r => r.Method == "sm.connect");
            Assert.Equal("sm.stop", Assert.Single(manager.Bridge.SentRequests).Method);
            Assert.Equal(owner, JsonSerializer.SerializeToElement(manager.Bridge.SentRequests[0].Params)
                .GetProperty("sessionKey").GetString());
        }
    }

    [Fact]
    public async Task Stop_ClosesRecordedAgentsBeforeTheirOwnerAndIncludesManagedChildren()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"sessions":[{"sessionId":"agent"}]}""");
        Reply(manager, """{"closed":true}""");
        Reply(manager, """{"stopped":true,"found":true}""");
        Reply(manager, """{"stopped":true,"found":true}""");
        Reply(manager, """{"stopped":true,"found":true}""");
        var desktop = Desktop(Process("owner")) with { Attachments = [
            new("agent", "acp", "owner", null, null, null),
            new("pty", "pty", "owner", null, null, null),
            new("chat", "claude", "owner", null, null, null)
        ] };
        await new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(desktop);
        Assert.Equal(new[] { "acp.list", "acp.close", "sm.stop", "sm.stop", "sm.stop" },
            manager.Bridge.SentRequests.Select(r => r.Method));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"stopped\":false}")]
    public async Task Stop_RequiresPositiveStopAcknowledgement(string response)
    {
        var manager = new FakeBridgeManager();
        Reply(manager, response);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(Desktop(Process("owner"))));
    }

    [Fact]
    public async Task Stop_DoesNotRouteAnUnknownRemoteHostToLocal()
    {
        var manager = new FakeBridgeManager();
        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager))
                .StopAsync(Desktop(Process("owner", "wsl"))));
        Assert.Empty(manager.Bridge.SentRequests);
    }

    [Fact]
    public async Task MissingKey_DoesNotAuthorizeForgettingUnattributedLegacyUriWork()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":false,"keylessSessionsPresent":true}""");
        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(Desktop(Process("owner"))));
        Assert.Equal("sm.stop", Assert.Single(manager.Bridge.SentRequests).Method);
    }

    /// <summary>
    /// A cold raw PTY with no live binding (e.g. after a GUI restart) whose daemon IS reachable
    /// and answers sm.stop with found:false is proof the PTY is not there, not a failure to
    /// verify — the daemon answered normally. Before this, a bare found:false retained the
    /// desktop forever with no way to clear it, even though the daemon had already proven the
    /// PTY gone. See <see cref="Stop_RetainsAColdRawPtyWhenTheDaemonIsUnreachable"/> for the case
    /// that must still retain.
    /// </summary>
    [Fact]
    public async Task Stop_ReleasesAColdRawPtyWhenTheDaemonProvesItIsNotPresent()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":false}""");
        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(Process("raw-pty") with { Type = "pty" }));
        Assert.Equal("sm.stop", Assert.Single(manager.Bridge.SentRequests).Method);
    }

    /// <summary>
    /// The safety this reconciliation exists for: the daemon cannot be reached at all (bridge
    /// acquisition fails), so nothing has proven the PTY stopped. This must still retain the
    /// desktop, unlike a reachable daemon answering found:false above.
    /// </summary>
    [Fact]
    public async Task Stop_RetainsAColdRawPtyWhenTheDaemonIsUnreachable()
    {
        var manager = new FakeBridgeManager();
        manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32000, "unreachable")));
        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager))
                .StopAsync(Desktop(Process("raw-pty") with { Type = "pty" })));
        Assert.Equal("sm.stop", Assert.Single(manager.Bridge.SentRequests).Method);
    }

    [Fact]
    public async Task Stop_DoesNotGuessLocalForAnAgentWithNoRecordedHost()
    {
        var manager = new FakeBridgeManager();
        var desktop = Desktop() with { Attachments = [new("agent", "acp", null, null, null, null)] };
        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(desktop));
        Assert.Empty(manager.Bridge.SentRequests);
    }

    [Theory]
    [InlineData("acp")]
    [InlineData("claude")]
    public async Task Stop_HandlesShippedUnboundChatRecordsByTheirDaemonIdentity(string kind)
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(local, """{"instanceId":"local-daemon"}""");
        Reply(remote, """{"instanceId":"remote-daemon"}""");
        if (kind != "claude")
        {
            Reply(remote, """{"sessions":[{"sessionId":"agent"}]}""");
            Reply(remote, """{"closed":true}""");
        }
        else Reply(remote, """{"stopped":true,"found":true}""");
        Reply(local, """{"stopped":true,"found":true}""");
        Reply(remote, """{"stopped":true,"found":true}""");
        var desktop = Desktop(Process("a"), Process("b", "wsl", "wsl://Ubuntu")) with {
            Attachments = [new("agent", kind, null, null, null, null, "remote-daemon")]
        };
        await new DesktopShutdown(local, new TransportResolver(remote, remote)).StopAsync(desktop);
        Assert.Equal(new[] { "health", "sm.stop" }, local.Bridge.SentRequests.Select(r => r.Method));
        Assert.DoesNotContain(remote.Bridge.SentRequests, r => r.Method == "sm.connect");
        var stop = remote.Bridge.SentRequests[kind == "claude" ? 1 : 2];
        Assert.Equal(kind == "claude" ? "sm.stop" : "acp.close", stop.Method);
    }

    /// <summary>
    /// A recorded Copilot SDK chat (legacy) has nothing running: the SDK is gone. Shutdown ends its record without
    /// asking any host anything — it used to send <c>copilot.list</c> / <c>copilot.kill</c>, RPCs no daemon has now.
    /// </summary>
    [Fact]
    public async Task Stop_EndsALegacyCopilotChatRecordWithoutAnyRequest()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        var desktop = Desktop() with
        {
            Attachments = [new("copilot-chat", "copilot", null, null, null, null, "some-daemon")]
        };
        await new DesktopShutdown(local, new TransportResolver(remote, remote)).StopAsync(desktop);
        Assert.Empty(local.Bridge.SentRequests);
        Assert.Empty(remote.Bridge.SentRequests);
    }

    /// <summary>
    /// A legacy chat record carries only the daemon instance that stamped it. Once that daemon
    /// restarts, no candidate's health matches — but the recorded session is absent from every
    /// reachable host, which is the daemon proving the record's work is gone, not a failure to
    /// verify. Demanding an exact instance match retained the desktop forever with no way to
    /// clear it (the Force path is the user's escape, not the only one).
    /// </summary>
    [Fact]
    public async Task Stop_TreatsARestartedDaemonAsProofALegacyChatIsGone()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(local, """{"instanceId":"local-now"}""");
        Reply(local, """{"sessions":[]}""");
        Reply(remote, """{"instanceId":"remote-now"}""");
        Reply(remote, """{"sessions":[]}""");
        Reply(local, """{"stopped":true,"found":true}""");
        Reply(remote, """{"stopped":true,"found":true}""");
        var desktop = Desktop(Process("a"), Process("b", "wsl", "wsl://Ubuntu")) with {
            Attachments = [new("agent", "acp", null, null, null, null, "gone-daemon")]
        };
        await new DesktopShutdown(local, new TransportResolver(remote, remote)).StopAsync(desktop);
        Assert.DoesNotContain(local.Bridge.SentRequests, r => r.Method == "acp.close");
        Assert.DoesNotContain(remote.Bridge.SentRequests, r => r.Method == "acp.close");
        Assert.Contains(local.Bridge.SentRequests, r => r.Method == "sm.stop");
        Assert.Contains(remote.Bridge.SentRequests, r => r.Method == "sm.stop");
    }

    /// <summary>
    /// A row that cannot be verified (an unreachable host, or a legacy record whose daemon is
    /// gone) must not abort the whole shutdown: the rest of the desktop's work on reachable
    /// hosts is still stopped, then the failure is reported so the layout is retained. Otherwise
    /// the later forced forget would drop the desktop's rows while those sessions keep running
    /// with nothing pointing at them. The failing row is ordered first so the old
    /// abort-on-first-failure path is what this test distinguishes.
    /// </summary>
    [Fact]
    public async Task Stop_KeepsStoppingReachableWorkAfterOneRowFails()
    {
        var manager = new FakeBridgeManager();
        manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32000, "unreachable")));
        Reply(manager, """{"stopped":true,"found":true}""");

        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager))
                .StopAsync(Desktop(Process("broken"), Process("healthy"))));

        Assert.Equal(new[] { "sm.stop", "sm.stop" }, manager.Bridge.SentRequests.Select(r => r.Method));
        Assert.Equal("broken", Params(manager, 0).GetProperty("sessionKey").GetString());
        Assert.Equal("healthy", Params(manager, 1).GetProperty("sessionKey").GetString());
    }

    /// <summary>
    /// A host that cannot be reached is paid for once, not once per recorded row on it. Two rows
    /// on the same unreachable host must acquire the bridge once — GetOrCreateBridgeAsync is
    /// where the 120-180s connect deadline lives, so a shutdown that re-attempted it per row
    /// multiplied the wait by the number of rows. The later local row is still stopped, because
    /// one failed host must not abort the rest of the desktop.
    /// </summary>
    [Fact]
    public async Task Stop_RemembersAFailedBridgeAcquisitionForTheRestOfTheShutdown()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        remote.GetOrCreateFailures.Enqueue(new InvalidOperationException("host unreachable"));
        Reply(local, """{"stopped":true,"found":true}""");

        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(local, new TransportResolver(remote, remote))
                .StopAsync(Desktop(
                    Process("r1", "wsl", "wsl://Ubuntu"),
                    Process("r2", "wsl", "wsl://Ubuntu"),
                    Process("local"))));

        Assert.Equal(1, remote.GetOrCreateCalls);
        Assert.Equal("sm.stop", Assert.Single(local.Bridge.SentRequests).Method);
        Assert.Equal("local", Params(local, 0).GetProperty("sessionKey").GetString());
    }

    [Fact]
    public async Task Stop_WaitsForAnAttachedRawPtyExitInsteadOfDeclaringItUnsupported()
    {
        var manager = new FakeBridgeManager();
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdown = new DesktopShutdown(manager, new TransportResolver(manager, manager), stopRawPty: id =>
        {
            Assert.Equal("raw-session", id);
            return exited.Task;
        });
        var stop = shutdown.StopAsync(Desktop(Process("raw") with { Type = "pty" }),
            [new("raw", "raw-session", null)]);
        Assert.False(stop.IsCompleted);
        exited.SetResult(true);
        await stop;
        Assert.Empty(manager.Bridge.SentRequests);
    }

    [Fact]
    public async Task Stop_UsesTheLiveManagerIdentityForAnAttachedManagedPty()
    {
        var manager = new FakeBridgeManager();
        var registry = new SessionTransportRegistry();
        registry.Register("sm-live", new LocalTransportConfig());
        Reply(manager, """{"stopped":true,"found":false}""");
        Reply(manager, """{"stopped":true,"found":true}""");
        var outcome = await new DesktopShutdown(manager, new TransportResolver(manager, manager), registry).StopAsync(
            Desktop(Process("raw") with { Type = "pty" }), [new("raw", null, "sm-live")]);
        Assert.Equal(2, manager.Bridge.SentRequests.Count);
        Assert.Equal(new[] { "raw" }, outcome.Stopped);
        // Then, once the owner has ended its part, the retirement probe for the bound id; an
        // unrecognised answer keeps it registered.
        await outcome.RetireAsync();
        Assert.Equal(3, manager.Bridge.SentRequests.Count);
        Assert.Equal("sm.reconcile", manager.Bridge.SentRequests[2].Method);
        Assert.True(registry.TryGet("sm-live", out _));
        var request = manager.Bridge.SentRequests[1];
        Assert.Equal("sm.stop", request.Method);
        Assert.Equal("sm-live", JsonSerializer.SerializeToElement(request.Params).GetProperty("sessionManagerId").GetString());
    }

    private static ProcessSnapshot PtyTile(string id, string? daemonProcessId, string? sessionKey = null,
        string kind = "local", string? uri = null) =>
        new(id, "pwsh", "pty", "pwsh", null, kind, uri, null, "running", true, 0,
            DaemonProcessId: daemonProcessId, DaemonInstanceId: "daemon-A", SessionKey: sessionKey,
            Args: ["-NoLogo"]);

    private static JsonElement Params(FakeBridgeManager manager, int index) =>
        JsonSerializer.SerializeToElement(manager.Bridge.SentRequests[index].Params);

    /// <summary>
    /// A PTY tile records the daemon process it runs. Shutdown stops THAT process by id first,
    /// then the tile's dedicated session by its key, so neither the process nor the manager that
    /// held it is left running.
    /// </summary>
    [Fact]
    public async Task PtyTile_StopsItsExactDaemonProcess_ThenItsSession()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":true}""");
        Reply(manager, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("tile", "p-pwsh", sessionKey: "tile")));

        Assert.Equal(new[] { "sm.stop", "sm.stop" }, manager.Bridge.SentRequests.Select(r => r.Method));
        Assert.Equal("p-pwsh", Params(manager, 0).GetProperty("processId").GetString());
        Assert.False(Params(manager, 0).TryGetProperty("sessionKey", out _));
        Assert.Equal("tile", Params(manager, 1).GetProperty("sessionKey").GetString());
    }

    [Fact]
    public async Task PtyTile_StopsTheSessionItWasSpawnedUnder_WhenThatKeyIsRecorded()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":true}""");
        Reply(manager, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("tile", "p-pwsh", sessionKey: "spawn-key")));

        Assert.Equal("spawn-key", Params(manager, 1).GetProperty("sessionKey").GetString());
    }

    /// <summary>
    /// A tmux pane runs in its leader's session, which holds terminals other desktops show. The
    /// manager stop must NAME what this desktop shows and never claim the whole manager — the
    /// daemon keeps the rest (SessionManagerStopRule). Shutting down a desktop of panes used to
    /// stop the leader's session whole and kill every agent beside it.
    /// </summary>
    [Fact]
    public async Task PaneInALeadersSession_NamesOnlyWhatThisDesktopShows()
    {
        var manager = new FakeBridgeManager();
        // Per pane: its process by id, then the leader's session — which the daemon keeps for the agent.
        for (var i = 0; i < 2; i++)
        {
            Reply(manager, """{"stopped":true,"found":true}""");
            Reply(manager, """{"stopped":true,"found":true,"retained":true,"keptProcessIds":["agent"]}""");
        }

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("pane-1", "p-1", sessionKey: "leader"), PtyTile("pane-2", "p-2", sessionKey: "leader")));

        var managerStops = Enumerable.Range(0, manager.Bridge.SentRequests.Count).Select(i => Params(manager, i))
            .Where(p => p.TryGetProperty("sessionKey", out _)).ToList();
        Assert.NotEmpty(managerStops);
        foreach (var stop in managerStops)
        {
            Assert.Equal("leader", stop.GetProperty("sessionKey").GetString());
            Assert.Equal(new[] { "p-1", "p-2" }, stop.GetProperty("processIds").EnumerateArray().Select(e => e.GetString()));
            Assert.False(stop.TryGetProperty("allProcesses", out _));
        }
    }

    /// <summary>
    /// A legacy tile with no recorded daemon process names the shell keyed on its own id — never
    /// <c>allProcesses</c>: the shutdown does not see what else that session runs, the daemon does.
    /// </summary>
    [Fact]
    public async Task LegacyTileOnItsOwnKey_NamesItsShell_NeverAllProcesses()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("tile", null)));

        var stop = Params(manager, 0);
        Assert.False(stop.TryGetProperty("allProcesses", out _));
        Assert.Contains("tile", stop.GetProperty("processIds").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>
    /// The leader tile and its pane on one desktop: the leader names its own shell (its key is its
    /// id) and both terminals; the pane names only its terminal. No one sends <c>allProcesses</c>.
    /// </summary>
    [Fact]
    public async Task LeaderTile_NamesItsOwnShell_AndAPaneDoesNot()
    {
        var manager = new FakeBridgeManager();
        for (var i = 0; i < 4; i++) Reply(manager, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("leader", "p-leader", sessionKey: "leader"), PtyTile("pane", "p-pane", sessionKey: "leader")));

        var managerStops = Enumerable.Range(0, manager.Bridge.SentRequests.Count).Select(i => Params(manager, i))
            .Where(p => p.TryGetProperty("sessionKey", out _)).ToList();
        Assert.NotEmpty(managerStops);
        foreach (var stop in managerStops)
        {
            Assert.False(stop.TryGetProperty("allProcesses", out _));
            var named = stop.GetProperty("processIds").EnumerateArray().Select(e => e.GetString()).ToHashSet();
            Assert.Equal(new HashSet<string?> { "p-leader", "p-pane", "leader" }, named);
            Assert.DoesNotContain("pane", named);
        }
    }

    /// <summary>
    /// A legacy tile (no recorded daemon process) whose session the daemon kept for live processes
    /// it was not named: one of them may be the tile's own terminal, so the desktop is retained.
    /// Kept only for its shell (no kept processes), nothing of the tile's can still run: released.
    /// </summary>
    [Theory]
    [InlineData("""{"stopped":true,"found":true,"retained":true,"keptProcessIds":["unknown"],"shellKept":false}""", true)]
    [InlineData("""{"stopped":true,"found":true,"retained":true,"keptProcessIds":[],"shellKept":true}""", false)]
    public async Task LegacyTile_RetainedWithUnnamedLiveProcesses_RetainsTheDesktop(string reply, bool throws)
    {
        var manager = new FakeBridgeManager();
        Reply(manager, reply);

        var stop = new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("tile", null)));

        if (throws) await Assert.ThrowsAsync<DesktopStopException>(() => stop);
        else await stop;
    }

    /// <summary>
    /// A recorded process id that the reachable daemon no longer has (a restart since it was
    /// recorded) is proof it is gone. The session is still stopped and the desktop released.
    /// </summary>
    [Fact]
    public async Task PtyTile_AProcessTheDaemonNoLongerHas_StillStopsTheSession()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":false}""");
        Reply(manager, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("tile", "p-gone")));

        Assert.Equal(2, manager.Bridge.SentRequests.Count);
        Assert.Equal("tile", Params(manager, 1).GetProperty("sessionKey").GetString());
    }

    /// <summary>
    /// A failed stop of the tile's process is not proof it ended, so the desktop is retained —
    /// the shutdown throws before anything else is stopped or forgotten.
    /// </summary>
    [Fact]
    public async Task PtyTile_AFailedProcessStop_RetainsTheDesktop()
    {
        var manager = new FakeBridgeManager();
        manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32000, "unreachable")));

        await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager))
                .StopAsync(Desktop(PtyTile("tile", "p-pwsh"))));

        var only = Assert.Single(manager.Bridge.SentRequests);
        Assert.Equal("p-pwsh", JsonSerializer.SerializeToElement(only.Params).GetProperty("processId").GetString());
    }

    [Fact]
    public async Task PtyTile_OnARemoteHost_IsStoppedThere()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(remote, """{"stopped":true,"found":true}""");
        Reply(remote, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(local, new TransportResolver(remote, remote))
            .StopAsync(Desktop(PtyTile("tile", "p-htop", kind: "wsl", uri: "wsl://Ubuntu")));

        Assert.Empty(local.Bridge.SentRequests);
        Assert.Equal("p-htop", Params(remote, 0).GetProperty("processId").GetString());
        Assert.Equal("tile", Params(remote, 1).GetProperty("sessionKey").GetString());
    }

    [Fact]
    public async Task PtyTile_WithNoRecordedProcess_StopsOnlyItsSession()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":true}""");

        await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(Desktop(PtyTile("tile", daemonProcessId: null)));

        var only = Assert.Single(manager.Bridge.SentRequests);
        Assert.Equal("tile", JsonSerializer.SerializeToElement(only.Params).GetProperty("sessionKey").GetString());
    }

    [Fact]
    public async Task PowerShell_StopsReplacementByPersistedKeyInsteadOfStaleLiveId()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":true}""");
        await new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(
            Desktop(Process("durable-owner")), [new("durable-owner", null, "stale-manager")]);
        var request = Assert.Single(manager.Bridge.SentRequests);
        var payload = JsonSerializer.SerializeToElement(request.Params);
        Assert.Equal("durable-owner", payload.GetProperty("sessionKey").GetString());
        Assert.False(payload.TryGetProperty("sessionManagerId", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyLiveId_MustBeFoundAndVerifiedAsUriKeyed(bool found)
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":false,"keylessSessionsPresent":true}""");
        Reply(manager, found ? """{"stopped":true,"found":true}""" : """{"stopped":true,"found":false}""");
        var stop = new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(
            Desktop(Process("owner")), [new("owner", null, "legacy-live")]);
        if (found) await stop;
        else await Assert.ThrowsAsync<DesktopStopException>(() => stop);
        var payload = JsonSerializer.SerializeToElement(manager.Bridge.SentRequests[1].Params);
        Assert.Equal("legacy-live", payload.GetProperty("sessionManagerId").GetString());
        Assert.True(payload.GetProperty("legacyOnly").GetBoolean());
    }

    // ── The owner's daemon ends its own host's work ────────────────────────────────────────────
    // DesktopShutdown with an owner ends only what that daemon cannot reach, and says so: the ids it
    // ended go to the daemon as `stopped`, the ones on the owner's host as `onOwnerHost`.

    private static JsonRpcResponse ErrorReply(string message) =>
        new(1L, null, new JsonRpcError(-32602, message));

    [Fact]
    public async Task WithAnOwner_ItsOwnHostsRecordsAreLeftToIt_AndOtherHostsAreStoppedHere()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(remote, """{"stopped":true,"found":true}""");
        var desktop = Desktop(Process("tab-local"), Process("tab-wsl", "wsl", "wsl://Ubuntu")) with
        {
            Attachments =
            [
                new AttachmentSnapshot("inline-local", "pty", "tab-local", "htop", null, null, null),
                new AttachmentSnapshot("inline-wsl", "pty", "tab-wsl", "htop", null, null, null),
            ],
        };
        Reply(remote, """{"stopped":true,"found":true}""");

        var outcome = await new DesktopShutdown(local, new TransportResolver(remote, remote))
            .StopAsync(desktop, [], new DesktopWorkOwner(null));

        Assert.Empty(local.Bridge.SentRequests);
        Assert.Equal(0, local.GetOrCreateCalls);
        Assert.Equal(2, remote.Bridge.SentRequests.Count);
        Assert.Equal(new[] { "inline-wsl", "tab-wsl" }, outcome.Stopped);
        Assert.Equal(new[] { "inline-local", "tab-local" }, outcome.OnOwnerHost);
    }

    [Fact]
    public async Task WithARemoteOwner_TheLocalRecordsAreStoppedHere_AndTheOwnersAreLeft()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(local, """{"stopped":true,"found":true}""");

        var outcome = await new DesktopShutdown(local, new TransportResolver(remote, remote))
            .StopAsync(Desktop(Process("tab-local"), Process("tab-wsl", "wsl", "wsl://Ubuntu")), [],
                new DesktopWorkOwner("wsl://Ubuntu"));

        Assert.Empty(remote.Bridge.SentRequests);
        Assert.Equal("sm.stop", Assert.Single(local.Bridge.SentRequests).Method);
        Assert.Equal(new[] { "tab-local" }, outcome.Stopped);
        Assert.Equal(new[] { "tab-wsl" }, outcome.OnOwnerHost);
    }

    [Fact]
    public async Task WithAnOwner_ThisWindowsRawPty_IsStillStoppedHere()
    {
        var manager = new FakeBridgeManager();
        var outcome = await new DesktopShutdown(manager, new TransportResolver(manager, manager),
                stopRawPty: _ => Task.FromResult(true))
            .StopAsync(Desktop(Process("raw") with { Type = "pty" }), [new("raw", "raw-session", null)],
                new DesktopWorkOwner(null));

        Assert.Empty(manager.Bridge.SentRequests);
        Assert.Equal(new[] { "raw" }, outcome.Stopped);
        Assert.Empty(outcome.OnOwnerHost);
    }

    /// <summary>
    /// A live binding on the owner's host is asked about ONLY as a legacy URI-keyed manager
    /// (legacyOnly): the daemon cannot attribute one to the record's key and only this window knows
    /// the id. A normal manager answers with a refusal — nothing stopped here, left to the daemon.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithAnOwner_ALiveBindingOnItsHost_IsStoppedHereOnlyAsALegacySession(bool legacy)
    {
        var manager = new FakeBridgeManager();
        var registry = new SessionTransportRegistry();
        registry.Register("sm-live", new LocalTransportConfig());
        if (legacy) Reply(manager, """{"stopped":true,"found":true}""");
        else manager.Bridge.ResponseQueue.Enqueue(ErrorReply("The live binding is not a current legacy session"));

        var outcome = await new DesktopShutdown(manager, new TransportResolver(manager, manager), registry)
            .StopAsync(Desktop(Process("tab")), [new("tab", null, "sm-live")], new DesktopWorkOwner(null));

        var request = Assert.Single(manager.Bridge.SentRequests);
        Assert.Equal("sm.stop", request.Method);
        var p = JsonSerializer.SerializeToElement(request.Params);
        Assert.Equal("sm-live", p.GetProperty("sessionManagerId").GetString());
        Assert.True(p.GetProperty("legacyOnly").GetBoolean());
        Assert.Equal(new[] { "tab" }, outcome.OnOwnerHost);
        Assert.Equal(legacy ? new[] { "tab" } : Array.Empty<string>(), outcome.Stopped);
    }

    [Fact]
    public async Task WithAnOwner_AFailureOnAnotherHost_StillThrows_SoTheDesktopIsKept()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        remote.GetOrCreateFailures.Enqueue(new IOException("unreachable"));

        await Assert.ThrowsAnyAsync<Exception>(() => new DesktopShutdown(local, new TransportResolver(remote, remote))
            .StopAsync(Desktop(Process("tab-local"), Process("tab-wsl", "wsl", "wsl://Ubuntu")), [],
                new DesktopWorkOwner(null)));
        Assert.Empty(local.Bridge.SentRequests);
    }

    [Fact]
    public async Task AnUnreachableHost_IsNamedPerRecord_AndAnotherFailureIsNot()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        remote.GetOrCreateFailures.Enqueue(new IOException("10.0.0.9 no route"));
        Reply(local, """{"stopped":false}""");

        var ex = await Assert.ThrowsAsync<DesktopStopException>(() =>
            new DesktopShutdown(local, new TransportResolver(remote, remote))
                .StopAsync(Desktop(Process("far", "wsl", "wsl://Ubuntu"), Process("near"))));

        Assert.Equal(["far", "near"], ex.Faults.Select(f => f.Id));
        Assert.Equal("Ubuntu", ex.Faults[0].Unreachable?.ConnectionKey);
        Assert.Null(ex.Faults[1].Unreachable);
    }

    /// <summary>
    /// "Forget it anyway" covers the records it named: their host is not connected to again, and the rest
    /// of the desktop is still stopped. Force used to skip every stop.
    /// </summary>
    [Fact]
    public async Task Forget_SkipsOnlyTheNamedRecords_AndStillStopsTheRest()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(local, """{"stopped":true,"found":true}""");

        var outcome = await new DesktopShutdown(local, new TransportResolver(remote, remote))
            .StopAsync(Desktop(Process("far", "wsl", "wsl://Ubuntu"), Process("near")), forget: new HashSet<string> { "far" });

        Assert.Equal(0, remote.GetOrCreateCalls);
        Assert.Equal(["near"], outcome.Stopped);
    }

    /// <summary>
    /// A terminal whose tab left the desktop records no host this window can work out. The owner's daemon
    /// holds it or minted its instance id, so it decides; the window used to keep the desktop over it.
    /// </summary>
    [Fact]
    public async Task WithAnOwner_ARecordThisWindowCannotPlace_IsLeftToItsDaemon_UnclaimedEitherWay()
    {
        var manager = new FakeBridgeManager();
        var desktop = Desktop() with { Attachments = [new("orphan", "pty", "gone-tab", "htop", null, null, null)] };

        var outcome = await new DesktopShutdown(manager, new TransportResolver(manager, manager))
            .StopAsync(desktop, [], new DesktopWorkOwner("workspace://me@host:22"));

        Assert.Empty(outcome.Stopped);
        Assert.Empty(outcome.OnOwnerHost);
    }

    /// <summary>
    /// A task, a notice column or a browser panel is a binding, like a widget: it runs nothing and records
    /// no host. Each kept its desktop on every shutdown, because the list of bindings named only three kinds.
    /// </summary>
    [Theory]
    [InlineData("task")]
    [InlineData("notice")]
    [InlineData("browser")]
    [InlineData("widget")]
    public async Task ABinding_IsNothingToStop(string kind)
    {
        var manager = new FakeBridgeManager();
        var desktop = Desktop() with { Attachments = [new("b", kind, null, null, null, null, null)] };
        var outcome = await new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(desktop);
        Assert.Empty(outcome.Stopped);
        Assert.Empty(manager.Bridge.SentRequests);
    }

    /// <summary>
    /// A terminal whose recorded daemon is gone: every host the desktop uses answered, and none has it. One
    /// that could not be asked may be the one holding it, so then it is not proven gone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATerminalOfADaemonThatIsGone_IsGone_OnlyOnceEveryHostHasAnswered(bool oneIsDown)
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        if (oneIsDown) remote.GetOrCreateFailures.Enqueue(new IOException("down"));
        Reply(local, """{"instanceId":"new-local"}""");
        if (!oneIsDown) Reply(remote, """{"instanceId":"new-remote"}""");
        Reply(local, """{"stopped":true,"found":false}""");
        if (!oneIsDown) Reply(remote, """{"stopped":true,"found":false}""");
        Reply(remote, """{"stopped":true,"found":false}""");
        var desktop = Desktop(Process("a"), Process("b", "wsl", "wsl://Ubuntu")) with
        {
            Attachments = [new("lost", "pty", null, "htop", null, null, "a-daemon-that-is-gone")],
        };

        var stop = new DesktopShutdown(local, new TransportResolver(remote, remote))
            .StopAsync(desktop, [], new DesktopWorkOwner(null));

        if (oneIsDown) Assert.DoesNotContain("lost", (await Assert.ThrowsAsync<DesktopStopException>(() => stop)).Faults.Select(f => f.Id));
        else Assert.Contains("lost", (await stop).Stopped);
    }
}
