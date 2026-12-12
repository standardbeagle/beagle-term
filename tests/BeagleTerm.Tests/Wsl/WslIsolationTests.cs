using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.App;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Wsl;

/// <summary>
/// A hung WSL must cost only WSL. Each test here pins one place where a broken WSL used to hold up work that has
/// nothing to do with it — the connection picker's SSH hosts, the window's restore — or the mechanism that turns a
/// silent WSL call into a concrete failure in seconds. Every assertion is an OUTCOME a waiting implementation
/// could not produce (a reply that arrives while the fake WSL is still hung, two hung listings in flight at once),
/// never a wall-clock upper bound.
/// </summary>
[Collection("WslHealth")]
public sealed class WslIsolationTests : IDisposable
{
    private readonly TaskCompletionSource<WslCli.Captured> _neverAnswers = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WslIsolationTests()
    {
        WslHealth.ResetForTests();
        // A WSL that never answers within the test's life: the probe's budget is far longer than any wait below.
        WslHealth.ProbeTimeout = TimeSpan.FromMinutes(5);
        WslHealth.Runner = (_, _, ct) => _neverAnswers.Task.WaitAsync(ct);
    }

    public void Dispose()
    {
        // _neverAnswers is left unanswered: completing it would publish a stale "available" after the reset.
        WslHealth.ResetForTests();
        WorkspaceMessageHandler.ListsWsl = OperatingSystem.IsWindows;
        WorkspaceMessageHandler.ConnectionsListWslWait = TimeSpan.FromSeconds(2);
        WslConnection.QuietBeforeRecheck = TimeSpan.FromSeconds(10);
    }

    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    /// <summary>
    /// The picker asks for local, WSL and SSH in one request. It used to list WSL first and wait for wsl.exe, so with
    /// the WSL service hung the picker showed no SSH host either — on the user's tablet, a broken WSL looked like
    /// broken SSH. Now the reply comes while WSL is still hung, says WSL is pending, and the picker asks again later.
    /// </summary>
    [Fact]
    public async Task ConnectionsList_AnswersWhileWslIsHung_AndSaysWslIsPending()
    {
        WorkspaceMessageHandler.ListsWsl = () => true;
        WorkspaceMessageHandler.ConnectionsListWslWait = TimeSpan.FromMilliseconds(100);
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new WorkspaceMessageHandler(sender, null!, null!,
            new TransportResolver(new RefusingBridgeManager(), new RefusingBridgeManager()));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);

        await routes["connections:list"](J("""{"correlationId":"c1"}""")).WaitAsync(TestTimeouts.Hang);

        Assert.False(_neverAnswers.Task.IsCompleted, "the fake WSL answered: the test proves nothing");
        using var reply = JsonDocument.Parse(transport.Snapshot().Single());
        var payload = reply.RootElement.GetProperty("payload");
        Assert.True(payload.GetProperty("wslPending").GetBoolean());
        Assert.Equal("local", payload.GetProperty("connections")[0].GetProperty("kind").GetString());
        Assert.DoesNotContain(payload.GetProperty("connections").EnumerateArray(), c => c.GetProperty("kind").GetString() == "wsl");
    }

    /// <summary>
    /// Restore lists every host the window asks about. The listings ran one after another, so a host that could not
    /// answer (a WSL host with the service hung) held every host after it — and the window — for its whole budget.
    /// Both hung hosts are seen in flight together, and the reachable host's desktops come back beside them.
    /// </summary>
    [Fact]
    public async Task Restore_ListsHostsAtOnce_SoAHungHostHoldsUpNoOther()
    {
        var bothInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var local = new ListingDaemon("[]");
        var ssh = new ListingDaemon(Desktop("on-ssh"));
        var backend = new DaemonDesktopBackend(async (host, ct) =>
        {
            if (host is null) return local;
            if (host.StartsWith("workspace://", StringComparison.Ordinal)) return ssh;
            if (Interlocked.Increment(ref inFlight) == 2) bothInFlight.TrySetResult();
            // A hung WSL host: answers nothing until the listing gives up on it — or both are seen waiting.
            await bothInFlight.Task.WaitAsync(ct);
            throw new IOException("WSL isn't responding");
        }, listBudget: TimeSpan.FromMinutes(5));
        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        new LayoutHandler(new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)), backend)
            .Register((type, h) => handlers[type] = h);

        // Listed one at a time, the first hung host would wait the full 5-minute budget before the second was asked,
        // so bothInFlight could never complete and this would time out.
        await handlers["desktop:restore"](J("""{"hosts":["wsl://hung-a","wsl://hung-b","workspace://me@ssh-host:22"]}"""))
            .WaitAsync(TestTimeouts.Hang);

        using var reply = JsonDocument.Parse(transport.Snapshot()[^1]);
        var payload = reply.RootElement.GetProperty("payload");
        Assert.Contains(payload.GetProperty("desktops").EnumerateArray(), d => d.GetProperty("id").GetString() == "on-ssh");
        Assert.Equal(["wsl://hung-a", "wsl://hung-b"],
            payload.GetProperty("unreachableHosts").EnumerateArray().Select(u => u.GetProperty("host").GetString()!).Order().ToArray());
    }

    /// <summary>
    /// The coordinator's question, asked directly: does a WSL connect stuck on a hung WSL hold anything an SSH connect
    /// needs? The WSL connect is parked on the health probe (WSL never answers); the SSH connect runs to its TCP stage
    /// against a port that resets it, and comes back with that failure while the WSL connect is still waiting. Any
    /// shared lock, gate or chain between the two managers would leave the SSH connect waiting behind it instead.
    /// </summary>
    [SkippableFact]
    public async Task AnSshConnect_GoesThrough_WhileAWslConnectIsHungOnWsl()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a WSL connect refuses at once anywhere but Windows");
        using var wsl = new WslConnectionManager();
        using var ssh = new WorkspaceConnectionManager();
        using var stopWsl = new CancellationTokenSource();
        using var refusing = new RejectingLoopbackPort();

        var probesBefore = WslHealth.ProbeCount;
        var wslConnect = wsl.GetOrCreateAsync(new WslTransportConfig { Distro = "beagle-hung-test" }, stopWsl.Token);
        await WaitUntil(() => WslHealth.ProbeCount > probesBefore || wslConnect.IsCompleted);

        var sshFailure = await Assert.ThrowsAnyAsync<Exception>(() => ssh.GetOrCreateAsync(new WorkspaceTransportConfig
        {
            Hostname = "127.0.0.1",
            Port = refusing.Port,
            Username = "nobody",
        }).WaitAsync(TestTimeouts.Hang));

        Assert.False(wslConnect.IsCompleted, "the WSL connect finished: it was not hung, so this proves nothing");
        Assert.DoesNotContain("WSL", sshFailure.Message);
        stopWsl.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => wslConnect.WaitAsync(TestTimeouts.Hang));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var deadline = TestTimeouts.HangToken();
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    /// <summary>
    /// A WSL call that goes quiet has WSL itself asked whether it is alive, and a hung answer ends the call with that
    /// answer — instead of the stage's full budget (60s for the first call of a connect) and a generic timeout.
    /// </summary>
    [Fact]
    public async Task AQuietWslCall_IsEndedByAHungHealthAnswer()
    {
        WslConnection.QuietBeforeRecheck = TimeSpan.FromMilliseconds(10);
        WslHealth.ProbeTimeout = TimeSpan.FromMilliseconds(50);
        WslHealth.Runner = (_, timeout, ct) => Task.Delay(timeout, ct)
            .ContinueWith<WslCli.Captured>(_ => throw new OperationCanceledException(), TaskScheduler.Default);
        using var call = new CancellationTokenSource();
        WslHealthReport? hung = null;

        await WslConnection.WatchForHungWslAsync(call, r => hung = r).WaitAsync(TestTimeouts.Hang);

        Assert.True(call.IsCancellationRequested);
        Assert.Equal(WslHealthState.NotResponding, hung?.State);
        var failure = ConnectionFailedException.ForWsl(hung!, "wsl:start", "WSL:Ubuntu")!;
        Assert.Equal(ConnectionFailureReason.WslNotResponding, failure.Reason);
        Assert.StartsWith("WSL isn't responding — wsl.exe didn't answer in", failure.Message);
    }

    [Fact]
    public async Task AQuietWslCall_OnAWorkingWsl_IsLeftToFinish()
    {
        WslConnection.QuietBeforeRecheck = TimeSpan.FromMilliseconds(10);
        WslHealth.Runner = (_, _, _) => Task.FromResult(new WslCli.Captured(0, "Ubuntu", ""));
        using var call = new CancellationTokenSource();
        var called = false;

        await WslConnection.WatchForHungWslAsync(call, _ => called = true).WaitAsync(TestTimeouts.Hang);

        Assert.False(call.IsCancellationRequested);
        Assert.False(called);
    }

    /// <summary>
    /// The SSH and local transports never ask WSL anything: no WSL call, no WSL health check, nothing a hung WSL could
    /// hold. Structural, because "an SSH connect is not delayed by WSL" has to stay true of every future edit.
    /// </summary>
    [Fact]
    public void SshAndLocalTransports_NeverReachForWsl()
    {
        var root = FindRepoRoot();
        var files = new[]
        {
            "src/BeagleTerm/Pty/Transport/WorkspaceConnection.cs",
            "src/BeagleTerm/Pty/Transport/WorkspaceConnectionManager.cs",
            "src/BeagleTerm/Pty/Transport/SshPtyTransport.cs",
            "src/BeagleTerm/Pty/Transport/SshConfigPreprocessor.cs",
            "src/BeagleTerm/Pty/Transport/SshTcpConnectWatch.cs",
            "src/BeagleTerm/Pty/Transport/LocalSessionBridge.cs",
            "src/BeagleTerm/Pty/Transport/LocalSessionBridgeManager.cs",
            "src/BeagleTerm/Pty/Transport/RemoteConnectionBase.cs",
            "src/BeagleTerm/Pty/Transport/RemoteConnectionManagerBase.cs",
        };
        foreach (var rel in files)
        {
            var code = string.Join('\n', File.ReadAllLines(Path.Combine(root, rel))
                .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            Assert.DoesNotContain("WslCli.", code);
            Assert.DoesNotContain("WslHealth.", code);
            Assert.DoesNotContain("\"wsl.exe\"", code);
            Assert.DoesNotContain("wsl.localhost", code, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\\\\wsl$", code, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        throw new InvalidOperationException("repo root not found");
    }

    private static string Desktop(string id) =>
        $$"""[{"id":"{{id}}","name":"{{id}}","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[],"attachments":[]}]""";

    private sealed class ListingDaemon(string desktopsJson) : ISessionBridge
    {
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1, method == "desktop.list"
                ? J($$"""{"daemonInstanceId":"d","desktops":{{desktopsJson}}}""")
                : J("""{"ok":true}"""), null));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RefusingBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new NotSupportedException();
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }
}
