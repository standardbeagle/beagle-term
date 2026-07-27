using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for WslConnection exercising the full
/// Windows -> WslConnection -> wsl.exe -> workspace-server path.
/// Skips cleanly on Linux and when WSL is unavailable.
/// </summary>
[Trait("Category", "WslIntegration")]
public class WslConnectionIntegrationTests : IAsyncLifetime
    {
        private readonly ITestOutputHelper _output;
        private WslConnectionManager? _manager;

    public static bool IsWindowsWithWsl => OperatingSystem.IsWindows() && WslAvailable();

    private static bool WslAvailable()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("wsl.exe", "--status")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(3000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }

    public WslConnectionIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        // No WSL on this host (non-Windows CI, or no distro installed):
        // each test visibly skips via Skip.IfNot(IsWindowsWithWsl).
        if (!IsWindowsWithWsl)
        {
            _output.WriteLine("WSL not available on this host — WSL integration tests will skip.");
            return;
        }

        // WSL IS available, so a connection/probe failure is a REAL regression and must
        // fail loudly — NOT be swallowed into a silent pass. The previous catch-all that
        // swallowed exceptions hid live WSL outages from CI (a fresh bridge
        // health timeout would have looked identical to "WSL not installed").
        _manager = WslConnectionManager.Default;

        var config = new WslTransportConfig();
        var bridge = await _manager.GetOrCreateBridgeAsync(config);

        // Smoke test: the session-server must respond to a trivial command.
        var response = await bridge.SendRequestAsync("ps.execute",
            new { command = "'wsl-connection-test-probe'" });
        Assert.False(response.IsError,
            $"WSL is available but the session-server probe failed: {response.Error?.Message}");

        await Task.Delay(500); // let the command settle
        _output.WriteLine("WSL connection available, tests will run");
    }

    public Task DisposeAsync()
    {
        // Don't dispose the singleton manager -- other tests may use it
        return Task.CompletedTask;
    }

    [SkippableFact]
    public async Task WslConnect_BootstrapsAndConnects()
    {
        Skip.IfNot(IsWindowsWithWsl, "WSL not available on this host");

        // Create a fresh WslConnection (not via manager) to test ConnectAsync directly
        var connection = new WslConnection(new WslTransportConfig());
        try
        {
            Assert.Equal(WslConnectionState.Disconnected, connection.State);

            await connection.ConnectAsync();

            Assert.Equal(WslConnectionState.Connected, connection.State);
            _output.WriteLine($"Connected: Host={connection.Host}");
        }
        finally
        {
            connection.Dispose();
        }
    }

    [SkippableFact]
    public async Task WslPsExecute_ReturnsOutput()
    {
        Skip.IfNot(IsWindowsWithWsl, "WSL not available on this host");

        var config = new WslTransportConfig();
        var bridge = await _manager!.GetOrCreateBridgeAsync(config);

        var notifications = new List<(string method, string raw)>();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            notifications.Add((e.Method, e.Params?.GetRawText() ?? "null"));

            if (e.Method == "ps.complete")
                completeTcs.TrySetResult();
        }

        bridge.NotificationReceived += OnNotification;

        try
        {
            var response = await bridge.SendRequestAsync("ps.execute",
                new { command = "'hello-from-wsl-integration'" });

            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            if (completed != completeTcs.Task)
            {
                var diag = string.Join("\n", notifications.Select(
                    n => $"  {n.method}: {n.raw[..Math.Min(200, n.raw.Length)]}"));
                Assert.Fail($"Timed out waiting for ps.complete. " +
                    $"Notifications received ({notifications.Count}):\n{diag}");
            }

            Assert.True(notifications.Any(n => n.method is "ps.output" or "ps.object"),
                "Expected ps.output or ps.object notification with command output");

            _output.WriteLine($"Received {notifications.Count} notifications");
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
        }
    }

    [SkippableFact]
    public async Task WslSessionCreate_SpawnsPty()
    {
        Skip.IfNot(IsWindowsWithWsl, "WSL not available on this host");

        var config = new WslTransportConfig();
        var bridge = await _manager!.GetOrCreateBridgeAsync(config);

        var response = await bridge.SendRequestAsync("session.create", new
        {
            command = "echo",
            args = new[] { "pty-test" },
            cols = 80,
            rows = 24
        });

        Assert.False(response.IsError, $"session.create failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var sessionId = response.Result!.Value.GetProperty("sessionId").GetString();
        Assert.False(string.IsNullOrEmpty(sessionId), "Expected non-empty sessionId");

        _output.WriteLine($"Created PTY session: {sessionId}");

        // Clean up the session
        await bridge.SendRequestAsync("session.close", new { sessionId });
    }

    [SkippableFact]
    public async Task WslDisconnect_SetsStateToDisconnected()
    {
        Skip.IfNot(IsWindowsWithWsl, "WSL not available on this host");

        // Create a dedicated connection (not via manager) so disposal is safe
        var connection = new WslConnection(new WslTransportConfig());
        await connection.ConnectAsync();

        Assert.Equal(WslConnectionState.Connected, connection.State);

        connection.Dispose();

        Assert.Equal(WslConnectionState.Disconnected, connection.State);
        _output.WriteLine("Dispose set state to Disconnected");
    }
}
