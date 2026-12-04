using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI side of daemon-owned desktops: each operation goes to the host that owns the desktop,
/// an unreachable host is reported rather than treated as empty, and nothing is invented on a
/// host that was only asked to list.
/// </summary>
public sealed class DaemonDesktopBackendTests
{
    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private sealed class FakeDaemon : ISessionBridge
    {
        public string Host => "fake";
        public List<(string Method, JsonElement Args)> Calls { get; } = [];
        public Func<string, JsonRpcResponse?> Reply { get; set; } = _ => null;
        public string DesktopsJson { get; set; } = "[]";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Calls.Add((method, JsonSerializer.SerializeToElement(@params, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            if (Reply(method) is { } custom) return Task.FromResult(custom);
            var result = method == "desktop.list" ? J($$"""{"daemonInstanceId":"d","desktops":{{DesktopsJson}}}""") : J("""{"ok":true}""");
            return Task.FromResult(new JsonRpcResponse(1, result, null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static string Desktop(string id, bool detached = false) =>
        $$"""{"id":"{{id}}","name":"{{id}}","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[{"id":"p-{{id}}","name":"n","type":"pty","state":"running","isForeground":false,"sortOrder":0}],"attachments":[]{{(detached ? ""","detachedAt":"2026-10-23T00:00:00Z" """ : "")}}}""";

    private static (DaemonDesktopBackend Backend, FakeDaemon Local, FakeDaemon Remote) Make(FakeDaemon? remote = null)
    {
        var local = new FakeDaemon();
        remote ??= new FakeDaemon();
        var r = remote;
        return (new DaemonDesktopBackend((host, _) => host is null ? Task.FromResult<ISessionBridge>(local)
            : host == "wsl://down" ? throw new IOException("no route")
            : Task.FromResult<ISessionBridge>(r)), local, remote);
    }

    [Fact]
    public async Task ThisComputersDaemon_IsMadeToHoldADesktop_OnlyWhenAskedForTheWindowsTab()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("closed", detached: true)}]";

        // A listing is a listing: a host whose own desktops are all closed while other hosts have
        // tabs is not a reason to make one (that is what brought "Desktop N" back after a close).
        await backend.GetLayoutAsync(null);
        Assert.DoesNotContain(local.Calls, c => c.Method == "desktop.create");

        await backend.GetLayoutAsync(null, makeATabIfNone: true);
        Assert.Contains(local.Calls, c => c.Method == "desktop.create");
    }

    /// <summary>
    /// Restore makes a tab only when the WINDOW has none — no host it asked has an attached desktop.
    /// Deciding it per host made a "Desktop N" on this computer on every reload after its own
    /// desktops were closed, while the window had tabs from other hosts.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Restore_MakesATab_OnlyWhenNoHostHasOne(bool hostHasATab, bool expectCreate)
    {
        var (backend, local, remote) = Make();
        local.DesktopsJson = $"[{Desktop("closed", detached: true)}]";
        remote.DesktopsJson = hostHasATab ? $"[{Desktop("far")}]" : "[]";
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend)
            .Register((type, h) => handlers[type] = h);

        await handlers["desktop:restore"](J("""{"hosts":["workspace://me@host:22"]}"""));

        Assert.Equal(expectCreate, local.Calls.Any(c => c.Method == "desktop.create"));
        Assert.DoesNotContain(remote.Calls, c => c.Method == "desktop.create");
        using var reply = JsonDocument.Parse(transport.Snapshot()[^1]);
        Assert.Equal("desktop:restored", reply.RootElement.GetProperty("type").GetString());
        var ids = reply.RootElement.GetProperty("payload").GetProperty("desktops").EnumerateArray()
            .Select(d => d.GetProperty("id").GetString()).ToList();
        Assert.Contains("closed", ids);
        Assert.Equal(hostHasATab, ids.Contains("far"));
    }

    /// <summary>
    /// The test reset (closeAllSessions) forgets the desktops on every host this backend listed, not
    /// only this computer's: restore makes a tab only when no host has one, so a remote desktop left
    /// by an earlier spec came back as the reset page's only tab and its "local" commands ran there.
    /// A host that refuses is skipped, never a failed reset.
    /// </summary>
    [Fact]
    public async Task Clear_ForgetsTheDesktopsOfEveryListedHost()
    {
        var (backend, local, remote) = Make();
        local.DesktopsJson = $"[{Desktop("near")}]";
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync(null);
        await backend.GetLayoutAsync("workspace://me@host:22");

        await backend.ClearAsync();

        var shutdown = remote.Calls.Single(c => c.Method == "desktop.shutdown").Args;
        Assert.Equal("far", shutdown.GetProperty("id").GetString());
        Assert.True(shutdown.GetProperty("force").GetBoolean());
        Assert.Contains(local.Calls, c => c.Method == "desktop.shutdown" && c.Args.GetProperty("id").GetString() == "near");
        Assert.Equal((0, 0, 0), backend.RoutingCounts);
    }

    [Fact]
    public async Task Clear_SkipsAHostThatRefuses()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync("workspace://me@host:22");
        remote.Reply = m => m == "desktop.list" ? new JsonRpcResponse(1, null, new JsonRpcError(-32000, "no")) : null;

        await backend.ClearAsync();

        Assert.Contains(local.Calls, c => c.Method == "desktop.list");
        Assert.Equal((0, 0, 0), backend.RoutingCounts);
    }

    [Fact]
    public async Task AnotherHost_IsOnlyAsked_NeverGivenADesktop()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = "[]";

        var layout = await backend.GetLayoutAsync("workspace://me@host:22");

        Assert.Empty(layout.Desktops);
        Assert.DoesNotContain(remote.Calls, c => c.Method == "desktop.create");
        Assert.Empty(local.Calls);
    }

    [Fact]
    public async Task AnOperation_GoesToTheHostThatListedTheDesktop_NotToTheLocalDaemon()
    {
        var (backend, local, remote) = Make();
        remote.DesktopsJson = $"[{Desktop("far")}]";
        await backend.GetLayoutAsync("workspace://me@host:22");

        await backend.RenameAsync("far", "Renamed");
        await backend.RemoveProcessAsync("p-far");
        await backend.RecordAttachmentAsync("far", "e1", "editor", null, null, null, null, null, """{"draft":"x"}""");

        Assert.Contains(remote.Calls, c => c.Method == "desktop.rename");
        Assert.Contains(remote.Calls, c => c.Method == "desktop.removeProcess");
        var record = remote.Calls.Single(c => c.Method == "desktop.recordAttachment").Args;
        Assert.Equal("x", record.GetProperty("payload").GetProperty("draft").GetString());
        Assert.DoesNotContain(local.Calls, c => c.Method is "desktop.rename" or "desktop.removeProcess" or "desktop.recordAttachment");
    }

    [Fact]
    public async Task ADesktopNobodyHasListed_BelongsToThisComputersDaemon()
    {
        var (backend, local, remote) = Make();

        await backend.RenameAsync("never-seen", "x");

        Assert.Contains(local.Calls, c => c.Method == "desktop.rename");
        Assert.Empty(remote.Calls);
    }

    [Fact]
    public async Task AnUnreachableHost_IsReported_WithFixedText()
    {
        var (backend, _, _) = Make();

        var ex = await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("wsl://down"));

        Assert.Equal("That host could not be reached", ex.Message);
        Assert.False(ex.Unsupported);
    }

    [Fact]
    public async Task AHostThatNeverAnswersTheConnect_IsUnreachableWithinTheListBudget()
    {
        // The acquire honours its token, as a real connect does: it only ends when cancelled.
        var backend = new DaemonDesktopBackend(
            async (host, ct) => { await Task.Delay(Timeout.Infinite, ct); return new FakeDaemon(); },
            listBudget: TimeSpan.FromMilliseconds(150));

        var ex = await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("wsl://slow")
            .WaitAsync(TestTimeouts.Hang));

        Assert.Equal("That host could not be reached", ex.Message);
    }

    [Fact]
    public async Task AnOlderDaemonWithNoDesktopRpcs_IsUnsupported_NotEmpty()
    {
        var old = new FakeDaemon { Reply = m => new JsonRpcResponse(1, null, new JsonRpcError(-32601, "Method 'desktop.list' not found")) };
        var (backend, _, _) = Make(old);

        var ex = await Assert.ThrowsAsync<DesktopHostException>(() => backend.GetLayoutAsync("workspace://old@host:22"));

        Assert.True(ex.Unsupported);
    }

    [Fact]
    public async Task TheActiveTab_StaysInThisWindow_AndIsNeverSentToADaemon()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("a")},{Desktop("b")}]";
        await backend.SetActiveAsync("b");

        var layout = await backend.GetLayoutAsync(null);

        Assert.Equal("b", layout.ActiveDesktopId);
        Assert.True(layout.Desktops.Single(d => d.Id == "b").IsActive);
        Assert.DoesNotContain(local.Calls, c => c.Method.Contains("setActive", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Reattach_ReportsDetachedToAttached_AndHandsBackTheDesktop()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("d", detached: true)}]";
        local.Reply = m => m == "desktop.reattach"
            ? new JsonRpcResponse(1, J($$"""{"reattached":true,"known":true,"desktop":{{Desktop("d")}}}"""), null)
            : null;
        await backend.GetLayoutAsync(null);

        var result = await backend.ReattachAsync("d");

        Assert.True(result.Reattached);
        Assert.Equal("p-d", result.Snapshot!.Desktops.Single().Processes.Single().Id);
    }

    [Fact]
    public async Task Clear_ForgetsEachDesktopThroughShutdown_NotAWipeRpc()
    {
        var (backend, local, _) = Make();
        local.DesktopsJson = $"[{Desktop("a")},{Desktop("b")}]";

        await backend.ClearAsync();

        Assert.Equal(2, local.Calls.Count(c => c.Method == "desktop.shutdown"));
        Assert.DoesNotContain(local.Calls, c => c.Method.Contains("clear", StringComparison.OrdinalIgnoreCase));
    }
}
