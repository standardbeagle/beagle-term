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
///
/// <para>
/// The class is serialized with the rest of the WSL daemon fixture
/// (<see cref="BeagleTerm.Tests.WslIntegrationCollection"/>): the daemon is a shared
/// singleton and <see cref="WslDaemonSurvivalTests"/> deliberately kills it, so a
/// parallel bootstrap used to have its freshly started daemon SIGTERM'd before the
/// socket was confirmed.
/// </para>
/// </summary>
[Trait("Category", "WslIntegration")]
[Collection("WslIntegration")]
public class WslConnectionIntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private WslConnectionManager? _manager;
    private string? _skipReason;

    // Set only when the distro answered but the session server could not be reached.
    // That is a regression, not an environment outage — the tests fail with it.
    private Exception? _bootstrapFailure;

    public WslConnectionIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public static bool IsWindowsWithWsl => OperatingSystem.IsWindows() && WslAvailable();

    /// <summary>
    /// WSL installed AND a distro that answers. <c>wsl --status</c> exits 0 on a runner with the
    /// WSL feature but no distribution (GitHub's windows-latest), so <see cref="IsWindowsWithWsl"/>
    /// alone lets a test through that can only fail with "no installed distributions".
    /// </summary>
    public static bool IsWindowsWithWslDistro => IsWindowsWithWsl && DistroResponds();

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

    /// <summary>
    /// A real round-trip into the default distro. <c>wsl.exe --status</c> returns 0
    /// whenever WSL is installed, even while the distro is shutting down or a cold boot is
    /// mid-flight. This proves the distro itself answers; when it does not, the environment
    /// is unusable and the class skips. Once it answers, a later session-server failure is a
    /// real regression and fails the test.
    /// </summary>
    private static bool DistroResponds()
    {
        try
        {
            var psi = new ProcessStartInfo("wsl.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("exit 0");

            var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(30_000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Probes the whole Windows -> WSL -> workspace-server path before each test (the manager
    /// caches the bridge, so this is a cheap round-trip once warm). The classification is
    /// deliberately two-stage: an unavailable WSL or an unresponsive distro records a skip
    /// reason, while a distro that answered and a session server that then could not be
    /// reached records <see cref="_bootstrapFailure"/> so the test fails rather than skips.
    /// </summary>
    private async Task<bool> ProbeWslAsync()
    {
        if (!IsWindowsWithWsl)
        {
            _skipReason = "WSL is not available on this host";
            return false;
        }

        if (!DistroResponds())
        {
            _skipReason = "WSL is installed but the default distro did not respond";
            return false;
        }

        try
        {
            _manager = WslConnectionManager.Default;

            var config = new WslTransportConfig();
            var bridge = await _manager.GetOrCreateBridgeAsync(config);

            // Smoke test: the session-server must respond to a trivial command.
            var response = await bridge.SendRequestAsync("ps.execute",
                new { command = "'wsl-connection-test-probe'" });
            if (response.IsError)
            {
                _bootstrapFailure = new InvalidOperationException(
                    $"WSL distro responded but the session-server probe failed: {response.Error?.Message}");
                return true;
            }

            await Task.Delay(500); // let the command settle before a test sends its own
            return true;
        }
        catch (Exception ex)
        {
            // The distro answered above, so the environment is usable and this is a
            // session-server bootstrap failure: run the tests so they fail on it.
            _bootstrapFailure = ex;
            return true;
        }
    }

    public async Task InitializeAsync()
    {
        if (!await ProbeWslAsync())
        {
            _output.WriteLine($"Skipping: {_skipReason ?? "WSL not available on this host"}");
            return;
        }

        if (_bootstrapFailure is not null)
            _output.WriteLine($"WSL distro responded but bootstrap failed: {_bootstrapFailure.Message}");
        else
            _output.WriteLine("WSL connection available, tests will run");
    }

    public Task DisposeAsync()
    {
        // Don't dispose the singleton manager -- other tests may use it
        return Task.CompletedTask;
    }

    /// <summary>
    /// Skips the test when the environment is unavailable, or throws the recorded bootstrap
    /// failure when the distro answered and the session server did not. Never returns silently.
    /// </summary>
    private void GuardEnvironment()
    {
        Skip.If(_skipReason is not null, _skipReason ?? "WSL not available on this host");
        if (_bootstrapFailure is not null)
            throw new InvalidOperationException(
                "WSL distro responded but the session server failed to start; " +
                "this is a regression, not an environment skip.", _bootstrapFailure);
    }

    [SkippableFact]
    public async Task WslConnect_BootstrapsAndConnects()
    {
        GuardEnvironment();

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
        GuardEnvironment();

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

            // The completion notification is ordered before its output on the wire, but the
            // handler records notifications as they are dispatched: give a just-arrived output
            // a bounded moment to land before asserting on the set. Without this a fast
            // completion could be observed before the output notification it followed.
            if (!notifications.Any(n => n.method is "ps.output" or "ps.object"))
                await Task.Delay(250);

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
        GuardEnvironment();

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
        GuardEnvironment();

        // Create a dedicated connection (not via manager) so disposal is safe
        var connection = new WslConnection(new WslTransportConfig());
        await connection.ConnectAsync();

        Assert.Equal(WslConnectionState.Connected, connection.State);

        connection.Dispose();

        Assert.Equal(WslConnectionState.Disconnected, connection.State);
        _output.WriteLine("Dispose set state to Disconnected");
    }
}
