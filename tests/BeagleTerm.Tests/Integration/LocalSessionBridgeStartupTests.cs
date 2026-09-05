using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Exercises the production local-bridge startup path that <see cref="InProcessSessionServer"/>
/// bypasses: LocalSessionBridge.TryCreateAsync spawns the real BeagleTerm.SessionServer.dll
/// subprocess, connects over its owner-only socket, and verifies health.
///
/// This test catches subprocess-spawn failures, socket-read hangs, health-check errors,
/// and ExecutionPolicy/module-load issues that would be invisible to in-process tests.
///
/// <para>
/// <b>Every test here owns an instance and stops what it started.</b> The local bridge is
/// reconnect-or-spawn against a PERSISTENT daemon that survives its creator by design, so
/// "the test disposed its bridge" says nothing about whether a daemon is still running — and
/// with no instance override it would be running in the developer's default namespace, on their
/// real <c>sessions.db</c>. <see cref="LocalDaemonInstanceScope"/> gives each test its own
/// namespace and runs the graceful stop in teardown; see its docs for the whole argument.
/// </para>
///
/// Run with:
///   tman testf "FullyQualifiedName~LocalSessionBridgeStartup"
/// </summary>
[Trait("Category", "Integration")]
[Collection("LocalDaemon")]
public class LocalSessionBridgeStartupTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private LocalDaemonInstanceScope _instance = null!;

    public LocalSessionBridgeStartupTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // xunit builds a new class instance per test, so this is per-test isolation, not per-class:
    // no test can adopt the daemon another one spawned.
    public Task InitializeAsync()
    {
        _instance = LocalDaemonInstanceScope.Enter(_output);
        return Task.CompletedTask;
    }

    // Runs whether the test passed, failed, or threw — which is the whole requirement: a daemon
    // left behind by a FAILING test is the one that goes unnoticed.
    public Task DisposeAsync()
    {
        _instance.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// TryCreateAsync spawns the real subprocess, connects, and passes health check.
    /// This is the production path; failures here mean real sessions would be stuck on "Connecting...".
    /// </summary>
    [Fact]
    public async Task TryCreateAsync_SpawnsSubprocess_ConnectsAndPassesHealth()
    {
        var serverDll = FindServerBinaryOrSkip();
        _output.WriteLine($"Server DLL: {serverDll}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        LocalSessionBridge? bridge = null;
        try
        {
            bridge = await LocalSessionBridge.TryCreateAsync(cts.Token);

            Assert.NotNull(bridge);
            Assert.Equal("local", bridge!.Host);

            _output.WriteLine("Bridge created and health check passed");
        }
        finally
        {
            bridge?.Dispose();
        }
    }

    /// <summary>
    /// After TryCreateAsync, basic JSON-RPC round-trips work (ps.execute + ps.health).
    /// </summary>
    [Fact]
    public async Task TryCreateAsync_CanSendHealthRequest()
    {
        FindServerBinaryOrSkip();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        LocalSessionBridge? bridge = null;
        try
        {
            bridge = await LocalSessionBridge.TryCreateAsync(cts.Token);
            Assert.NotNull(bridge);

            using var rpcCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await bridge!.SendRequestAsync("health", null, rpcCts.Token);

            Assert.Null(response.Error);
            Assert.True(response.Result.HasValue, "health response should have a result");

            var status = response.Result!.Value.GetProperty("status").GetString();
            Assert.Equal("ok", status);

            _output.WriteLine("Health RPC round-trip succeeded");
        }
        finally
        {
            bridge?.Dispose();
        }
    }

    /// <summary>
    /// Dispose detaches without breaking the next client: a second TryCreateAsync succeeds
    /// (no zombie, no socket left in a state that blocks the next instance).
    /// </summary>
    /// <remarks>
    /// Restructured only in its teardown: the second bridge used to be disposed on the happy path
    /// alone, so a failing assertion above it leaked a live client handle in addition to the
    /// daemon. Both bridges now release in <c>finally</c>, and the daemon itself is stopped by the
    /// instance scope — this test does not, and must not, rely on Dispose killing the server, which
    /// it deliberately does not do.
    /// </remarks>
    [Fact]
    public async Task Dispose_DetachesCleanly_NextInstanceSucceeds()
    {
        FindServerBinaryOrSkip();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        LocalSessionBridge? first = null;
        LocalSessionBridge? second = null;
        try
        {
            first = await LocalSessionBridge.TryCreateAsync(cts.Token);
            Assert.NotNull(first);
            _output.WriteLine("First bridge created");

            first!.Dispose();
            first = null;
            _output.WriteLine("First bridge disposed");

            // Brief settle to let the OS reclaim the endpoint.
            await Task.Delay(200, cts.Token);

            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            second = await LocalSessionBridge.TryCreateAsync(cts2.Token);
            Assert.NotNull(second);
            _output.WriteLine("Second bridge created after dispose");
        }
        finally
        {
            first?.Dispose();
            second?.Dispose();
        }
    }

    private string FindServerBinaryOrSkip()
    {
        // Mirror LocalSessionBridge.FindServerBinary's dev-mode search
        var baseDir = AppContext.BaseDirectory;
        var devDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
            "BeagleTerm.SessionServer", "bin"));

        if (Directory.Exists(devDir))
        {
            foreach (var config in new[] { "Debug", "Release" })
            {
                var devDll = Path.Combine(devDir, config, "net10.0", "BeagleTerm.SessionServer.dll");
                if (File.Exists(devDll))
                    return devDll;
            }
        }

        var prodDll = Path.Combine(baseDir, "BeagleTerm.SessionServer.dll");
        if (File.Exists(prodDll))
            return prodDll;

        Skip.If(true,
            "BeagleTerm.SessionServer.dll not found in dev or production output. " +
            "Run: dotnet build src/BeagleTerm.SessionServer");
        return null!; // unreachable
    }
}
