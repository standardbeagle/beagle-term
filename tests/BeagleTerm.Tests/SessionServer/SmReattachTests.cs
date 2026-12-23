using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Verifies the tmux reattach contract (hOZtvgE1jUdq): a client disconnect must NOT dispose
/// reattachable (sm.*) session managers — they survive detached so the same connection can
/// reattach and recover CWD/env, and the abandonment sweep reaps them only when never reused.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SmReattachTests
{
    /// <summary>Wires a fresh stream client to an existing in-process server and authenticates.</summary>
    private static async Task<(ISessionBridge bridge, CancellationTokenSource cts, Task handler)>
        ConnectAsync(BeagleTerm.SessionServer.SessionServer server)
    {
        var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
        var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.ClientSafePipeHandle);
        var c2s = new AnonymousPipeServerStream(PipeDirection.In);
        var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.ClientSafePipeHandle);

        var serverClient = new BeagleTerm.SessionServer.ServerClient(
            new StreamReader(c2s), new StreamWriter(s2c) { AutoFlush = true });
        var bridge = new SessionBridge(
            new StreamReader(s2cRead), new StreamWriter(c2sWrite) { AutoFlush = true }, "reattach-test");
        bridge.StartReading();

        var cts = new CancellationTokenSource();
        var handler = server.HandleStreamClientAsync(serverClient, cts.Token);

        var auth = string.IsNullOrEmpty(server.AuthKey)
            ? await bridge.SendRequestAsync("health", new { })
            : await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
        Assert.False(auth.IsError, $"auth failed: {auth.Error?.Message}");
        return (bridge, cts, handler);
    }

    [Fact]
    public async Task Disconnect_KeepsSmAlive_ReconnectReattachesWithPreservedCwd()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
            // PowerShell moves along with the runspace is never a folder deleted under a later test.
            var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);

            // Client 1 connects and creates a local session manager pinned to tempDir.
            var (bridge1, cts1, handler1) = await ConnectAsync(server);
            var first = await bridge1.SendRequestAsync("sm.connect",
                new { connectionKind = "local", requestedCwd = tempDir });
            Assert.False(first.IsError, $"first sm.connect failed: {first.Error?.Message}");
            var firstId = first.Result!.Value.GetProperty("sessionManagerId").GetString();
            Assert.False(first.Result!.Value.GetProperty("reattached").GetBoolean());

            // Client 1 drops — the handler's finally runs CleanupClient.
            bridge1.Dispose();
            await cts1.CancelAsync();
            try { await handler1.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

            // Client 2 connects to the SAME server and reconnects the same local URI.
            var (bridge2, cts2, handler2) = await ConnectAsync(server);
            var second = await bridge2.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(second.IsError, $"reattach sm.connect failed: {second.Error?.Message}");

            var result = second.Result!.Value;
            Assert.True(result.GetProperty("reattached").GetBoolean(),
                "second connect to the same connectionUri must reattach the surviving SM, not create a fresh one");
            Assert.Equal(firstId, result.GetProperty("sessionManagerId").GetString());
            Assert.Equal(tempDir, result.GetProperty("cwd").GetString());

            bridge2.Dispose();
            await cts2.CancelAsync();
            try { await handler2.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningCommand_NewBridgeReceivesLaterOutputAndComplete(bool disconnectOld)
    {
        await using var server = new BeagleTerm.SessionServer.SessionServer(port: 1);
        using var detachedGate = new ManualResetEventSlim();
        using var laterGate = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await ConnectAsync(server);
        try
        {
            var connected = await first.bridge.SendRequestAsync("sm.connect",
                new { connectionKind = "local", sessionKey = "running-reattach" });
            Assert.False(connected.IsError);
            var id = connected.Result!.Value.GetProperty("sessionManagerId").GetString()!;
            var managers = server.ManagerRegistryForTest.Managers;
            var sm = managers[id];
            var oldClient = GetField<ConcurrentDictionary<string, ServerClient>>(server, "_clients")[sm.ClientId];
            sm.Host.SetVariable("reattachStarted", started);
            sm.Host.SetVariable("reattachDetached", detached);
            sm.Host.SetVariable("reattachDetachedGate", detachedGate);
            sm.Host.SetVariable("reattachLaterGate", laterGate);
            var oldEvents = new ConcurrentQueue<string>();
            first.bridge.NotificationReceived += (_, e) =>
            {
                if (e.Method.StartsWith("sm.")) oldEvents.Enqueue(e.Params?.GetRawText() ?? "");
            };
            var exec = await first.bridge.SendRequestAsync("sm.exec", new
            {
                sessionId = id,
                bashMode = false,
                command = "$reattachStarted.SetResult(); " +
                    "if (!$reattachDetachedGate.Wait(15000)) { throw 'detach gate timeout' }; " +
                    "Write-Output 'detached-marker'; $reattachDetached.SetResult(); " +
                    "if (!$reattachLaterGate.Wait(15000)) { throw 'later gate timeout' }; " +
                    "Write-Output 'later-marker'"
            });
            Assert.False(exec.IsError);
            var executionId = exec.Result!.Value.GetProperty("executionId").GetString();
            await started.Task.WaitAsync(TestTimeouts.Hang);
            if (disconnectOld)
            {
                first.bridge.Dispose();
                await first.cts.CancelAsync();
                await first.handler.WaitAsync(TestTimeouts.Hang);
            }
            detachedGate.Set();
            await detached.Task.WaitAsync(TestTimeouts.Hang);

            var second = await ConnectAsync(server);
            try
            {
                var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var complete = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                second.bridge.NotificationReceived += (_, e) =>
                {
                    if (e.Params is not { } p || !p.TryGetProperty("executionId", out var xid)
                        || xid.GetString() != executionId) return;
                    if (e.Method == "sm.output" && p.GetRawText().Contains("later-marker")) later.TrySetResult();
                    if (e.Method == "sm.complete") complete.TrySetResult(p.GetProperty("exitCode").GetInt32());
                };
                // While the old client is still attached the takeover must be named (OwnershipGuard).
                var reattached = await second.bridge.SendRequestAsync("sm.connect",
                    new { connectionKind = "local", sessionKey = "running-reattach",
                          force = disconnectOld ? null : oldClient.Id });
                Assert.False(reattached.IsError);
                Assert.Equal(id, reattached.Result!.Value.GetProperty("sessionManagerId").GetString());
                Assert.True(reattached.Result.Value.GetProperty("reattached").GetBoolean());
                // A late bind/cleanup from the old bridge must not overwrite the new owner.
                sm.BindNotificationClient(oldClient);
                Assert.False(sm.MarkDisconnectedIf(oldClient.Id));
                laterGate.Set();
                await later.Task.WaitAsync(TestTimeouts.Hang);
                Assert.Equal(0, await complete.Task.WaitAsync(TestTimeouts.Hang));
                Assert.DoesNotContain(oldEvents, e => e.Contains("later-marker"));
                Assert.DoesNotContain(oldEvents, e => e.Contains("\"exitCode\"") && e.Contains(executionId!));
                if (disconnectOld) Assert.DoesNotContain(oldEvents, e => e.Contains("detached-marker"));

                var history = await second.bridge.SendRequestAsync("sm.getHistory", new { sessionId = id });
                Assert.False(history.IsError);
                var entries = history.Result!.Value.GetProperty("entries").EnumerateArray()
                    .Where(e => e.GetProperty("kind").GetString() == "output").ToArray();
                Assert.Contains(entries, e => e.GetRawText().Contains("detached-marker"));
                Assert.Contains(entries, e => e.GetRawText().Contains("later-marker"));
            }
            finally
            {
                second.bridge.Dispose();
                await second.cts.CancelAsync();
                await second.handler.WaitAsync(TestTimeouts.Hang);
                second.cts.Dispose();
            }
        }
        finally
        {
            detachedGate.Set();
            laterGate.Set();
            first.bridge.Dispose();
            await first.cts.CancelAsync();
            await first.handler.WaitAsync(TestTimeouts.Hang);
            first.cts.Dispose();
        }
    }

    [Fact]
    public async Task Sweep_RespectsTtl_KeepsFreshlyDetachedSm()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError);

            // Disconnect → SM detached (kept alive).
            bridge.Dispose();
            await cts.CancelAsync();
            try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

            // The sweep uses a 10-min TTL, so an immediate sweep keeps the detached SM...
            server.SweepAbandonedSessionManagers();
            var reconnect1 = await ConnectAsync(server);
            var stillThere = await reconnect1.bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.True(stillThere.Result!.Value.GetProperty("reattached").GetBoolean(),
                "an immediate sweep must NOT reap a freshly-detached SM (within TTL)");
            reconnect1.bridge.Dispose();
            await reconnect1.cts.CancelAsync();
            try { await reconnect1.handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// Regression for the connect-during-sweep orphaning race: when the sweep reaps an abandoned SM
    /// whose reattach-index key has already been REBOUND to a fresh live SM by a concurrent
    /// sm.connect, the sweep's index cleanup must be value-conditional — it must NOT drop the fresh
    /// binding. An unconditional TryRemove(key) would orphan the new SM from the index, and the next
    /// reconnect would lose cwd/env/history and spawn a third runspace.
    ///
    /// The real interleave (a connect observing the SM already gone from _sessionManagers but the
    /// index still present, then rebinding the key to a new SM before the sweep's index removal) is
    /// not deterministically reproducible through the public API, so this reconstructs the exact
    /// post-race state via reflection and asserts the sweep leaves the fresh binding intact.
    /// </summary>
    [Fact]
    public async Task Sweep_ValueConditionalIndexRemoval_DoesNotOrphanRebinding()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError, $"sm.connect failed: {resp.Error?.Message}");
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            var reattachIndex = server.ManagerRegistryForTest.ReattachIndexForTest;

            var sm = sessionManagers[smId];
            var indexKey = sm.IndexKey!;
            Assert.Equal(smId, reattachIndex[indexKey]);

            // Age the SM past the abandonment TTL so the sweep reaps it.
            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));
            await WaitForConnectToLeaveKeyAsync(server, sm);

            // Model the concurrent connect that already rebound this key to a NEW live SM.
            const string freshSmId = "fresh-sm-b-id";
            reattachIndex[indexKey] = freshSmId;

            server.SweepAbandonedSessionManagers();

            // The aged SM is reaped, but the fresh binding survives (value-conditional remove).
            Assert.False(sessionManagers.ContainsKey(smId), "aged SM should have been swept");
            Assert.True(reattachIndex.TryGetValue(indexKey, out var stillBound),
                "sweep must not remove an index entry rebound to a different, live SM");
            Assert.Equal(freshSmId, stillBound);

            bridge.Dispose();
            await cts.CancelAsync();
            try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>Positive control: when the index still points at the swept SM, the sweep DOES clear
    /// it — proving the value-conditional guard is not merely never removing.</summary>
    [Fact]
    public async Task Sweep_RemovesIndexEntry_WhenStillPointingAtSweptSm()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError);
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            var reattachIndex = server.ManagerRegistryForTest.ReattachIndexForTest;
            var sm = sessionManagers[smId];
            var indexKey = sm.IndexKey!;

            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));
            await WaitForConnectToLeaveKeyAsync(server, sm);
            server.SweepAbandonedSessionManagers();

            Assert.False(sessionManagers.ContainsKey(smId));
            Assert.False(reattachIndex.ContainsKey(indexKey),
                "an index entry still pointing at the swept SM must be cleared");

            bridge.Dispose();
            await cts.CancelAsync();
            try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// "A detached-but-running one is never swept." Disposing a session manager kills every
    /// process under it, so the abandonment sweep must leave an aged, detached SM alone for as
    /// long as it owns a live process (a <c>/claude</c> pipe, an htop in a closed tab) — and reap
    /// it once that process has exited. Before this the 10-minute TTL silently killed them.
    /// </summary>
    [Fact]
    public async Task Sweep_KeepsAnAgedSm_WhileItStillOwnsARunningProcess()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError, $"sm.connect failed: {resp.Error?.Message}");
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            var sm = sessionManagers[smId];
            Assert.False(sm.HasLiveProcesses);

            // Hang a still-running process off the SM (a real spawn needs a PTY, which the
            // Windows gate cannot provide; the sweep only looks at the model state).
            var processes = GetField<ConcurrentDictionary<string, ManagedProcess>>(sm, "_processes");
            var pty = new IdlePty();
            var model = new ProcessModel
            {
                Id = "p-live",
                SessionManagerId = smId,
                Kind = ProcessKind.Pty,
                Command = "x",
                Name = "x",
                StartedAt = DateTime.UtcNow
            };
            processes["p-live"] = new ManagedProcess(model, pty, onExited: null);
            Assert.True(sm.HasLiveProcesses);

            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));
            await WaitForConnectToLeaveKeyAsync(server, sm);
            server.SweepAbandonedSessionManagers();

            Assert.True(sessionManagers.ContainsKey(smId),
                "an aged SM that still owns a running process must not be swept");
            Assert.False(pty.Disposed, "the running process must not have been killed");

            // Once the process has exited there is nothing left to protect: the same sweep reaps.
            model.State = ProcessModelState.Exited;
            model.ExitedAt = DateTime.UtcNow;
            Assert.False(sm.HasLiveProcesses);
            server.SweepAbandonedSessionManagers();

            Assert.False(sessionManagers.ContainsKey(smId), "with nothing live the aged SM is swept");
            Assert.True(pty.Disposed);

            bridge.Dispose();
            await cts.CancelAsync();
            try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// The "kept abandoned" line is logged ONCE per manager, not on every two-minute tick. A
    /// detached manager with a live <c>/claude</c> pipe can stay kept for days, and the same
    /// line hundreds of times per manager buried everything else in the daemon log.
    /// </summary>
    [Fact]
    public async Task Sweep_LogsAKeptAbandonedSmOnce_NotOnEveryTick()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError, resp.Error?.Message);
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            var sm = sessionManagers[smId];
            var processes = GetField<ConcurrentDictionary<string, ManagedProcess>>(sm, "_processes");
            var pty = new IdlePty();
            var model = new ProcessModel
            {
                Id = "p-live-once",
                SessionManagerId = smId,
                Kind = ProcessKind.Pty,
                Command = "x",
                Name = "x",
                StartedAt = DateTime.UtcNow
            };
            processes["p-live-once"] = new ManagedProcess(model, pty, onExited: null);
            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));
            await WaitForConnectToLeaveKeyAsync(server, sm);

            var before = server.KeptAbandonedLogEmissions;
            server.SweepAbandonedSessionManagers();
            server.SweepAbandonedSessionManagers();
            server.SweepAbandonedSessionManagers();

            Assert.True(sessionManagers.ContainsKey(smId), "still kept: it owns a running process");
            Assert.True(server.WasKeptAbandonedLogged(smId));
            Assert.Equal(1, server.KeptAbandonedLogEmissions - before);

            // Once it is swept the id leaves the set, so the set is bounded by live managers.
            model.State = ProcessModelState.Exited;
            model.ExitedAt = DateTime.UtcNow;
            server.SweepAbandonedSessionManagers();
            Assert.False(sessionManagers.ContainsKey(smId));
            Assert.False(server.WasKeptAbandonedLogged(smId));

            bridge.Dispose();
            await cts.CancelAsync();
            try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// A LATE disconnect cleanup from the old client must not detach — or dispose — a session
    /// manager a NEWER client has already reattached.
    ///
    /// <para>
    /// The documented VPN case: bridge client A owns SM <c>S</c>. The VPN blips, the GUI's
    /// replacement bridge is client B and <c>sm.connect</c>s the same sessionKey, so
    /// <c>Reattach(B)</c> clears <c>DisconnectedAt</c>. Only THEN does the host's sshd fault A's
    /// socket and run A's cleanup — which was the one step in the whole disconnect sequence that
    /// was not id-checked. It stamped <c>DisconnectedAt</c> on a live, attached manager (swept
    /// ~10 minutes later by <c>SweepAbandonedSessionManagers</c>, disposing the runspace out from
    /// under a connected GUI) or, for a manager with no live work, disposed it outright. The
    /// user's next <c>sm.exec</c> then landed in a brand-new empty manager with the wrong cwd, no
    /// env and no history.
    /// </para>
    /// <para>
    /// Fails before the fix: <c>DisconnectedAt</c> is stamped and the aged sweep removes the
    /// manager B is using.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ALateCleanupFromTheOldClientDoesNotDetachTheManagerANewerClientReattached()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            const string sessionKey = "desktop-vpn-blip";

            var (bridgeA, ctsA, handlerA) = await ConnectAsync(server);
            var first = await bridgeA.SendRequestAsync("sm.connect",
                new { connectionKind = "local", sessionKey });
            Assert.False(first.IsError, first.Error?.Message);
            var smId = first.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            // B reattaches the SAME key while A's socket is still nominally open — the exact
            // window sshd leaves open after a VPN drop.
            var (bridgeB, ctsB, handlerB) = await ConnectAsync(server);
            // A is still attached, so B names the takeover (OwnershipGuard `force` = holder's id).
            var holderId = server.ManagerRegistryForTest.Managers[smId].ClientId;
            var second = await bridgeB.SendRequestAsync("sm.connect",
                new { connectionKind = "local", sessionKey, force = holderId });
            Assert.False(second.IsError, second.Error?.Message);
            Assert.True(second.Result!.Value.GetProperty("reattached").GetBoolean());
            Assert.Equal(smId, second.Result!.Value.GetProperty("sessionManagerId").GetString());

            // NOW A's cleanup finally runs.
            bridgeA.Dispose();
            await ctsA.CancelAsync();
            try { await handlerA.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            Assert.True(sessionManagers.ContainsKey(smId),
                "the old client's late cleanup disposed a manager the new client is using");
            var sm = sessionManagers[smId];
            Assert.Null(sm.DisconnectedAt);
            Assert.Equal(SessionManagerState.Connected, sm.State);

            // And the sweep, which is what turns the stamp into a disposal ten minutes later,
            // finds nothing to reap.
            server.SweepAbandonedSessionManagers();
            Assert.True(sessionManagers.ContainsKey(smId),
                "the abandonment sweep reaped a live, attached session manager");

            bridgeB.Dispose();
            await ctsB.CancelAsync();
            try { await handlerB.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// Two clients racing <c>sm.connect</c> on ONE sessionKey get ONE session manager.
    ///
    /// <para>
    /// The index lookup and the <c>_reattachIndex[indexKey] = sessionId</c> publish are separated
    /// by the slowest operation in the process — building the runspace, ~2s warm and ~6.5s cold.
    /// Both callers missed the index, both built a manager, and last-writer-wins left the loser in
    /// <c>_sessionManagers</c> holding a runspace behind a stale IndexKey that no sweep would ever
    /// match — while the two windows held DIFFERENT sessionManagerIds for one desktop, with
    /// divergent cwd, env and history. The same-CLIENT case was already safe (an id-less
    /// sm.connect keys to <c>sm:&lt;default&gt;</c>); the race needs two clients.
    /// </para>
    /// <para>
    /// Fails before the fix: the two ids differ and two managers exist.
    /// </para>
    /// </summary>
    [Fact]
    public async Task TwoClientsRacingOneSessionKeyShareOneSessionManager()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            const string sessionKey = "desktop-raced";

            var (bridgeA, ctsA, handlerA) = await ConnectAsync(server);
            var (bridgeB, ctsB, handlerB) = await ConnectAsync(server);

            var aTask = bridgeA.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            var bTask = bridgeB.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
            var results = await Task.WhenAll(aTask, bTask);
            var a = results[0];
            var b = results[1];

            // The loser of the race finds the winner attached; OwnershipGuard may refuse that
            // takeover. What must never happen is two managers for one key.
            var winners = new[] { a, b }.Where(r => !r.IsError).ToArray();
            Assert.NotEmpty(winners);
            foreach (var loser in new[] { a, b }.Where(r => r.IsError))
                Assert.Contains("another client holds", loser.Error?.Message ?? "");
            Assert.Single(winners.Select(r => r.Result!.Value.GetProperty("sessionManagerId").GetString()).Distinct());

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            Assert.Single(sessionManagers);

            bridgeA.Dispose(); bridgeB.Dispose();
            await ctsA.CancelAsync(); await ctsB.CancelAsync();
            try { await handlerA.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            try { await handlerB.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// The sweep judges a manager abandoned from unlocked reads, and <c>sm.connect</c> reattaches
    /// one at any moment — so the removal is re-judged under the key's connect gate, and a gate
    /// that is HELD (a connect for the key is in flight) defers the manager to the next sweep.
    /// Fails before the fix: the sweep disposes the manager while the gate is held, which is the
    /// reconnect receiving the id of a manager that no longer exists.
    /// </summary>
    [Fact]
    public async Task Sweep_LeavesAnAgedSm_WhileAConnectForItsKeyIsInFlight()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError, resp.Error?.Message);
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = server.ManagerRegistryForTest.Managers;
            var sm = sessionManagers[smId];
            var gates = server.ManagerRegistryForTest.KeyLocksForTest;
            var gate = gates[sm.IndexKey!];

            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));

            // sm.connect answers before its handler leaves the key's gate, so the gate can still be
            // held for a moment after the reply: wait for it (bounded only by the hang bound) rather
            // than demand it at once — this test is about what the sweep does WHILE we hold it.
            Assert.True(await gate.WaitAsync(TestTimeouts.Hang), "the connect never released the key's gate");
            try
            {
                server.SweepAbandonedSessionManagers();
                Assert.True(sessionManagers.ContainsKey(smId),
                    "the sweep reaped a manager whose key had a connect in flight");
            }
            finally
            {
                gate.Release();
            }

            // With the key quiet again the same aged manager is reaped as before.
            server.SweepAbandonedSessionManagers();
            Assert.False(sessionManagers.ContainsKey(smId));

            bridge.Dispose();
            await cts.CancelAsync();
            try { await handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    private sealed class IdlePty : IPtyConnection
    {
        public bool Disposed { get; private set; }
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067 // Never raised: this process is meant to stay running.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => Disposed;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => Disposed = true;
    }

    private static T GetField<T>(object target, string name)
    {
        var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"field {name} not found");
        return (T)f.GetValue(target)!;
    }

    /// <summary>
    /// sm.connect answers before its handler leaves the key's lock, and a sweep that finds the lock held
    /// leaves the manager for its next pass (correctly: a connect may be claiming it). A test that sweeps
    /// right after a connect's reply waits for that lock first, or it reads "not reaped" for a reason that
    /// has nothing to do with what it asserts (CI: Sweep_RemovesIndexEntry_WhenStillPointingAtSweptSm).
    /// </summary>
    private static async Task WaitForConnectToLeaveKeyAsync(BeagleTerm.SessionServer.SessionServer server, SessionManagerInstance sm)
    {
        if (!server.ManagerRegistryForTest.KeyLocksForTest.TryGetValue(SessionManagerRegistry.LockKeyOf(sm), out var gate))
            return; // retired: nothing holds it
        Assert.True(await gate.WaitAsync(TestTimeouts.Hang), "the connect never released the key's lock");
        gate.Release();
    }

    private static void SetDisconnectedAt(SessionManagerInstance sm, DateTime value)
    {
        // DisconnectedAt has a private setter; reach it via reflection to age the SM deterministically.
        typeof(SessionManagerInstance).GetProperty("DisconnectedAt")!.SetValue(sm, value);
    }
}
