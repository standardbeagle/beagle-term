using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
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

        var auth = await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
        Assert.False(auth.IsError, $"auth failed: {auth.Error?.Message}");
        return (bridge, cts, handler);
    }

    [Fact]
    public async Task Disconnect_KeepsSmAlive_ReconnectReattachesWithPreservedCwd()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
        try
        {
            var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);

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

    [Fact]
    public async Task Sweep_RespectsTtl_KeepsFreshlyDetachedSm()
    {
        var server = new BeagleTerm.SessionServer.SessionServer();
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
        var server = new BeagleTerm.SessionServer.SessionServer();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError, $"sm.connect failed: {resp.Error?.Message}");
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = GetField<ConcurrentDictionary<string, SessionManagerInstance>>(server, "_sessionManagers");
            var reattachIndex = GetField<ConcurrentDictionary<string, string>>(server, "_reattachIndex");

            var sm = sessionManagers[smId];
            var indexKey = sm.IndexKey!;
            Assert.Equal(smId, reattachIndex[indexKey]);

            // Age the SM past the abandonment TTL so the sweep reaps it.
            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));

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
        var server = new BeagleTerm.SessionServer.SessionServer();
        try
        {
            var (bridge, cts, handler) = await ConnectAsync(server);
            var resp = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
            Assert.False(resp.IsError);
            var smId = resp.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            var sessionManagers = GetField<ConcurrentDictionary<string, SessionManagerInstance>>(server, "_sessionManagers");
            var reattachIndex = GetField<ConcurrentDictionary<string, string>>(server, "_reattachIndex");
            var sm = sessionManagers[smId];
            var indexKey = sm.IndexKey!;

            SetDisconnectedAt(sm, DateTime.UtcNow - TimeSpan.FromMinutes(30));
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

    private static T GetField<T>(object target, string name)
    {
        var f = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"field {name} not found");
        return (T)f.GetValue(target)!;
    }

    private static void SetDisconnectedAt(SessionManagerInstance sm, DateTime value)
    {
        // DisconnectedAt has a private setter; reach it via reflection to age the SM deterministically.
        typeof(SessionManagerInstance).GetProperty("DisconnectedAt")!.SetValue(sm, value);
    }
}
