using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Exercises the production local-bridge startup path that <see cref="InProcessSessionServer"/>
/// bypasses: LocalSessionBridge.TryCreateAsync spawns the real BeagleTerm.SessionServer.dll
/// subprocess, reads its port from stdout, connects via TCP, and verifies health.
///
/// This test catches subprocess-spawn failures, port-read hangs, health-check errors,
/// and ExecutionPolicy/module-load issues that would be invisible to in-process tests.
///
/// Run with:
///   dotnet test --filter "FullyQualifiedName~LocalSessionBridgeStartup"
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class LocalSessionBridgeStartupTests
{
    private readonly ITestOutputHelper _output;

    public LocalSessionBridgeStartupTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// TryCreateAsync spawns the real subprocess, connects via TCP, and passes health check.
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

            var response = await bridge!.SendRequestAsync("health", null,
                new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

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
    /// Dispose shuts down the subprocess cleanly — a second TryCreateAsync succeeds
    /// (no port already-in-use or zombie process blocking the next instance).
    /// </summary>
    [Fact]
    public async Task Dispose_KillsSubprocess_NextInstanceSucceeds()
    {
        FindServerBinaryOrSkip();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // First instance
        var first = await LocalSessionBridge.TryCreateAsync(cts.Token);
        Assert.NotNull(first);
        _output.WriteLine("First bridge created");

        first!.Dispose();
        _output.WriteLine("First bridge disposed");

        // Brief settle to let the OS reclaim the port
        await Task.Delay(200, cts.Token);

        // Second instance — should not fail due to zombie or port conflict
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var second = await LocalSessionBridge.TryCreateAsync(cts2.Token);
        Assert.NotNull(second);
        _output.WriteLine("Second bridge created after dispose");

        second!.Dispose();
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
