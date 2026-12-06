using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.ServerShutdown;

/// <summary>
/// The graceful stop, from the daemon's side.
///
/// <para>
/// Before this RPC existed the only way to stop a daemon from outside was
/// <c>Process.Kill(entireProcessTree)</c>: <c>SaveState</c> never ran (it hangs off SIGTERM/SIGINT
/// and dispose, neither of which a kill reaches — and Windows, where the local daemon mostly runs,
/// has no SIGTERM at all), and a GUI still attached found out only when its socket died. These
/// lock down the three things a caller depends on: an acknowledgement it can distinguish from
/// "I cannot stop", a notification to everyone else naming the instance that is going, and state
/// saved before the run loop ends.
/// </para>
/// <para>
/// <b>Nothing here may outlive its own test method.</b> The reply is written BEFORE the teardown
/// (deliberately — see the handler), so the shutdown hook, the broadcast and <c>SaveState</c> are
/// all still running when the reply lands. A test that asserted on the reply and returned left
/// that tail executing during the NEXT test in this serialized collection, beside sibling servers
/// binding the shared socket path — and read the hook's variable before it was set, which is how
/// the reason came back null. Every test therefore waits on the hook itself, and the harness
/// drains each client's read loop before disposing the server.
/// </para>
/// <para>
/// <b>Replies are matched by id, notifications by method</b> (<see cref="DaemonWireClient"/>). These
/// tests used to take the next line as the answer, and the daemon's <c>$/progress</c> heartbeat —
/// sent for every request still in flight after ~1s — is a line too: under load the ack read a
/// heartbeat (<c>KeyNotFoundException: result</c>), and an observer's <c>auth</c> swallowed one so
/// that its wait for <c>server.shuttingDown</c> got the auth reply instead.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class ServerShutdownRpcTests
{
    /// <summary>
    /// A real <see cref="BeagleTerm.SessionServer.SessionServer"/> with pipe-backed clients — no
    /// listener, no bound socket. It is the seeded (test) daemon: the parameterless constructor is
    /// the production remote daemon, whose <c>SaveState</c> — which this RPC runs — wrote the
    /// developer's real <c>sessions.kdl</c> and opened their real transcript store. Disposal drains
    /// the client read loops before the server goes, so no background task survives the test.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<DaemonWireClient> _clients = [];

        public BeagleTerm.SessionServer.SessionServer Server { get; } = IsolatedDaemon.Create();

        /// <summary>Completes with the reason the shutdown hook was invoked with.</summary>
        public TaskCompletionSource<string> HookFired { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EnableShutdownHook() =>
            Server.EnableRemoteShutdown(reason => HookFired.TrySetResult(reason));

        /// <summary>Attaches one client (authenticated, where the server asks for it).</summary>
        public async Task<DaemonWireClient> ConnectAsync()
        {
            var client = await DaemonWireClient.ConnectAsync(Server);
            _clients.Add(client);
            return client;
        }

        /// <summary>The hook, with a diagnostic budget rather than a hang.</summary>
        public Task<string> WaitForHookAsync() =>
            HookFired.Task.WaitAsync(TestTimeouts.Hang);

        public async ValueTask DisposeAsync()
        {
            // Clients first: each drains its own read loop and the server's loop for it.
            foreach (var client in _clients) await client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    /// <summary>
    /// The announcement is a daemon state, not a window feature: status says "none" on a fresh daemon,
    /// an announce with nothing running proceeds at once (nobody to warn), and the clients hear it.
    /// </summary>
    [Fact]
    public async Task AnnounceShutdown_WithNothingRunning_ProceedsAtOnce_AndEveryClientIsTold()
    {
        await using var harness = new Harness();
        var caller = await harness.ConnectAsync();
        var observer = await harness.ConnectAsync();

        var none = (await caller.RequestAsync("server.shutdownStatus")).GetProperty("result");
        Assert.False(none.GetProperty("pending").GetBoolean());
        Assert.False(none.TryGetProperty("plan", out var plan) && plan.ValueKind == System.Text.Json.JsonValueKind.Object);

        var announced = (await caller.RequestAsync("server.announceShutdown", new { action = "replace", reason = "newer build" })).GetProperty("result");
        Assert.True(announced.GetProperty("proceeding").GetBoolean());

        var told = await observer.WaitForNotificationAsync("server.shutdownProceeding", TestTimeouts.Hang);
        Assert.Equal("newer build", told.GetProperty("params").GetProperty("reason").GetString());
    }

    /// <summary>The dry run is on the wire: what a replace would stop, with the counts, and nothing announced.</summary>
    [Fact]
    public async Task ShutdownPreview_AnswersTheCounts_AndStartsNoPlan()
    {
        await using var harness = new Harness();
        var caller = await harness.ConnectAsync();

        var preview = (await caller.RequestAsync("server.shutdownPreview")).GetProperty("result");
        Assert.Equal(0, preview.GetProperty("total").GetInt32());
        Assert.Equal(0, preview.GetProperty("working").GetInt32());
        Assert.Equal(0, preview.GetProperty("needsInput").GetInt32());
        Assert.True(preview.GetProperty("quiet").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Array, preview.GetProperty("terminals").ValueKind);

        var status = (await caller.RequestAsync("server.shutdownStatus")).GetProperty("result");
        Assert.False(status.GetProperty("pending").GetBoolean());
    }

    /// <summary>Every stop path asks the daemon first: <c>server.shutdown</c> with nothing running stops as it always did, and <c>health</c> carries the flag.</summary>
    [Fact]
    public async Task Health_CarriesTheShutdownFlag_AndAPlainShutdownStillStops()
    {
        await using var harness = new Harness();
        harness.EnableShutdownHook();
        var client = await harness.ConnectAsync();

        var health = (await client.RequestAsync("health")).GetProperty("result");
        Assert.False(health.TryGetProperty("shutdown", out var flag) && flag.ValueKind == System.Text.Json.JsonValueKind.Object);

        await client.RequestAsync("server.shutdown", new { reason = "stop", graceSeconds = 5 });
        Assert.Equal("stop", await harness.WaitForHookAsync());
    }

    [Fact]
    public async Task ServerShutdown_AcksAndEndsTheRunLoop()
    {
        await using var harness = new Harness();
        harness.EnableShutdownHook();

        var client = await harness.ConnectAsync();

        var result = (await client.RequestAsync("server.shutdown", new { reason = "--stop-local" }))
            .GetProperty("result");

        Assert.True(result.GetProperty("stopping").GetBoolean());
        // The instance id is what lets the caller (and any other client) say WHICH daemon went.
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
            result.GetProperty("instanceId").GetString());

        // The reason has to survive the trip — the daemon log names who stopped it. Awaited, not
        // read: the ack is written before the hook runs.
        Assert.Equal("--stop-local", await harness.WaitForHookAsync());
    }

    /// <summary>
    /// The reply has to come before the teardown, and the caller has to be able to tell a daemon
    /// that WILL stop from one that cannot: a false ack would leave a live daemon behind while
    /// <c>--stop-local</c> reported it stopped, and the kill fallback would never run.
    /// </summary>
    [Fact]
    public async Task ServerShutdown_ReportsNotStoppingWhenTheHostHasNoRunLoop()
    {
        await using var harness = new Harness();   // no hook registered

        var client = await harness.ConnectAsync();

        var response = await client.RequestAsync("server.shutdown", new { reason = "test" });

        Assert.False(response.GetProperty("result").GetProperty("stopping").GetBoolean());
        Assert.False(harness.HookFired.Task.IsCompleted);
    }

    /// <summary>
    /// The attached GUI must hear about the stop from the daemon, not from a socket that goes
    /// quiet. A dropped connection is indistinguishable from a crash, and that ambiguity is what
    /// made a stop look like an interruption.
    /// </summary>
    [Fact]
    public async Task ServerShutdown_NotifiesEveryAttachedClient()
    {
        await using var harness = new Harness();
        harness.EnableShutdownHook();

        var stopper = await harness.ConnectAsync();
        var observer = await harness.ConnectAsync();

        await stopper.RequestAsync("server.shutdown", new { reason = "install" });

        var notification = await observer.WaitForNotificationAsync(
            "server.shuttingDown", TestTimeouts.Hang);

        var payload = notification.GetProperty("params");
        Assert.Equal("install", payload.GetProperty("reason").GetString());
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
            payload.GetProperty("instanceId").GetString());

        // Let the tail (SaveState + hook) finish inside this test rather than during the next one.
        await harness.WaitForHookAsync();
    }
}
