using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;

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

    [Fact]
    public async Task DetachedShutdown_StopsStableKeysOnTheirOwnHostsWithoutConnecting()
    {
        var local = new FakeBridgeManager();
        var remote = new FakeBridgeManager();
        Reply(local, """{"stopped":true,"found":true}""");
        Reply(remote, """{"stopped":true,"found":false}""");
        var shutdown = new DesktopShutdown(local, new TransportResolver(remote, remote));
        await shutdown.StopAsync(Desktop(Process("owner-a"), Process("owner-b", "wsl", "wsl://Ubuntu")));
        foreach (var (manager, owner) in new[] { (local, "owner-a"), (remote, "owner-b") })
        {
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
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager))
                .StopAsync(Desktop(Process("owner", "wsl"))));
        Assert.Empty(manager.Bridge.SentRequests);
    }

    [Fact]
    public async Task MissingKey_DoesNotAuthorizeForgettingUnattributedLegacyUriWork()
    {
        var manager = new FakeBridgeManager();
        Reply(manager, """{"stopped":true,"found":false,"keylessSessionsPresent":true}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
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
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager))
                .StopAsync(Desktop(Process("raw-pty") with { Type = "pty" })));
        Assert.Equal("sm.stop", Assert.Single(manager.Bridge.SentRequests).Method);
    }

    [Fact]
    public async Task Stop_DoesNotGuessLocalForAnAgentWithNoRecordedHost()
    {
        var manager = new FakeBridgeManager();
        var desktop = Desktop() with { Attachments = [new("agent", "acp", null, null, null, null)] };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DesktopShutdown(manager, new TransportResolver(manager, manager)).StopAsync(desktop));
        Assert.Empty(manager.Bridge.SentRequests);
    }

    [Theory]
    [InlineData("acp")]
    [InlineData("copilot")]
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
            Reply(remote, kind == "acp" ? """{"closed":true}""" : """{"ok":true}""");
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
        Assert.Equal(kind == "claude" ? "sm.stop" : kind == "acp" ? "acp.close" : "copilot.kill", stop.Method);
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
        await new DesktopShutdown(manager, new TransportResolver(manager, manager), registry).StopAsync(
            Desktop(Process("raw") with { Type = "pty" }), [new("raw", null, "sm-live")]);
        Assert.Equal(2, manager.Bridge.SentRequests.Count);
        var request = manager.Bridge.SentRequests[1];
        Assert.Equal("sm.stop", request.Method);
        Assert.Equal("sm-live", JsonSerializer.SerializeToElement(request.Params).GetProperty("sessionManagerId").GetString());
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
        else await Assert.ThrowsAsync<InvalidOperationException>(() => stop);
        var payload = JsonSerializer.SerializeToElement(manager.Bridge.SentRequests[1].Params);
        Assert.Equal("legacy-live", payload.GetProperty("sessionManagerId").GetString());
        Assert.True(payload.GetProperty("legacyOnly").GetBoolean());
    }
}
