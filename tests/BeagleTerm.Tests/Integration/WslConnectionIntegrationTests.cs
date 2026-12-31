using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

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
    // That is a regression, not an environment outage â€” the tests fail with it.
    private Exception? _bootstrapFailure;

    public WslConnectionIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // AGENTS.md § Transports: WSL's connect timeout is 180s on purpose (cold WSL2 + first dotnet).
    private static readonly TimeSpan WslConnectBudget = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan RpcBudget = TestTimeouts.Hang;

    private sealed record WslProbeResult(string? SkipReason, Exception? BootstrapFailure);

    // The environment probe runs ONCE per test process, not once per test instance: it spawns
    // wsl.exe twice and bootstraps the session server, and xUnit builds a fresh instance (and so
    // ran a fresh, unbounded probe) for every test. Every step inside is bounded, so the skip
    // decision can never itself hang the host.
    private static readonly Lazy<Task<WslProbeResult>> s_probe =
        new(ProbeWslAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// WSL installed AND a distro that answers. <c>wsl --status</c> exits 0 on a runner with the
    /// WSL feature but no distribution (GitHub's windows-latest), so <see cref="IsWindowsWithWsl"/>
    /// alone lets a test through that can only fail with "no installed distributions".
    /// </summary>
    public static bool IsWindowsWithWslDistro
    {
        get
        {
            if (!IsWindowsWithWsl) return false;
            try { return RunWslExeAsync(TimeSpan.FromSeconds(30), "-e", "sh", "-c", "exit 0").GetAwaiter().GetResult() == 0; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Cheap installed-check used by other classes (MultiSessionIsolationTests). Bounded, and the
    /// wsl.exe it starts is killed on timeout instead of being left behind.
    /// </summary>
    public static bool IsWindowsWithWsl
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try { return RunWslExeAsync(TimeSpan.FromSeconds(10), "--status").GetAwaiter().GetResult() == 0; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Runs wsl.exe with <paramref name="args"/> and returns its exit code, or null when it did
    /// not finish within <paramref name="timeout"/> (the process tree is killed in that case).
    /// </summary>
    private static async Task<int?> RunWslExeAsync(TimeSpan timeout, params string[] args)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p is null) return null;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            // Drain both pipes so neither can fill and stall the child.
            var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            await Task.WhenAll(stdout, stderr);
            return p.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return null;
        }
    }

    /// <summary>
    /// Probes the whole Windows -> WSL -> workspace-server path. The classification is
    /// deliberately two-stage: an unavailable WSL or an unresponsive distro records a skip
    /// reason, while a distro that answered and a session server that then could not be
    /// reached records a bootstrap failure so the tests fail rather than skip.
    /// <c>wsl.exe --status</c> returns 0 whenever WSL is installed, even while the distro is
    /// shutting down or a cold boot is mid-flight, so a real round-trip into the default distro
    /// (<c>sh -c 'exit 0'</c>) is what proves the distro itself answers.
    /// </summary>
    private static async Task<WslProbeResult> ProbeWslAsync()
    {
        if (!OperatingSystem.IsWindows())
            return new("WSL is not available on this host (not Windows)", null);

        try
        {
            var status = await RunWslExeAsync(TimeSpan.FromSeconds(10), "--status");
            if (status != 0)
                return new(status is null
                    ? "wsl.exe --status did not finish within 10s; treating WSL as unavailable"
                    : $"WSL is not available on this host (wsl.exe --status exited {status})", null);

            var distro = await RunWslExeAsync(TimeSpan.FromSeconds(30), "-e", "sh", "-c", "exit 0");
            if (distro != 0)
                return new(distro is null
                    ? "WSL is installed but the default distro did not respond within 30s"
                    : $"WSL is installed but the default distro did not respond (exit {distro})", null);
        }
        catch (Exception ex)
        {
            return new($"WSL probe could not run wsl.exe: {ex.GetType().Name}: {ex.Message}", null);
        }

        try
        {
            using var connectCts = new CancellationTokenSource(WslConnectBudget);
            var bridge = await WslConnectionManager.Default.GetOrCreateBridgeAsync(
                new WslTransportConfig(), connectCts.Token);

            // Smoke test: the session-server must respond to a trivial command.
            using var rpcCts = new CancellationTokenSource(RpcBudget);
            var response = await bridge.SendRequestAsync("ps.execute",
                new { command = "'wsl-connection-test-probe'" }, rpcCts.Token);
            if (response.IsError)
                return new(null, new InvalidOperationException(
                    $"WSL distro responded but the session-server probe failed: {response.Error?.Message}"));

            await Task.Delay(500); // let the command settle before a test sends its own
            return new(null, null);
        }
        catch (Exception ex)
        {
            // The distro answered above, so the environment is usable and this is a
            // session-server bootstrap failure (including a bounded wait running out):
            // run the tests so they fail on it.
            return new(null, ex);
        }
    }

    public async Task InitializeAsync()
    {
        var probe = await s_probe.Value;
        _skipReason = probe.SkipReason;
        _bootstrapFailure = probe.BootstrapFailure;

        if (_skipReason is not null)
        {
            _output.WriteLine($"Skipping: {_skipReason}");
            return;
        }

        _manager = WslConnectionManager.Default;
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

            using var connectCts = new CancellationTokenSource(WslConnectBudget);
            await connection.ConnectAsync(connectCts.Token);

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
        using var connectCts = new CancellationTokenSource(WslConnectBudget);
        var bridge = await _manager!.GetOrCreateBridgeAsync(config, connectCts.Token);
        using var rpcCts = new CancellationTokenSource(RpcBudget);

        var notifications = new List<(string method, string raw)>();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            lock (notifications) notifications.Add((e.Method, e.Params?.GetRawText() ?? "null"));

            if (e.Method == "ps.complete")
                completeTcs.TrySetResult();
        }

        bridge.NotificationReceived += OnNotification;

        try
        {
            var response = await bridge.SendRequestAsync("ps.execute",
                new { command = "'hello-from-wsl-integration'" }, rpcCts.Token);

            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TestTimeouts.Hang));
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
            await EventWaiters.WaitForConditionAsync(
                () => { lock (notifications) return notifications.Any(n => n.method is "ps.output" or "ps.object"); },
                TestTimeouts.Hang, "ps.output or ps.object to land after ps.complete");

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
        using var connectCts = new CancellationTokenSource(WslConnectBudget);
        var bridge = await _manager!.GetOrCreateBridgeAsync(config, connectCts.Token);
        using var rpcCts = new CancellationTokenSource(RpcBudget);

        var response = await bridge.SendRequestAsync("session.create", new
        {
            command = "echo",
            args = new[] { "pty-test" },
            cols = 80,
            rows = 24
        }, rpcCts.Token);

        Assert.False(response.IsError, $"session.create failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var sessionId = response.Result!.Value.GetProperty("sessionId").GetString();
        Assert.False(string.IsNullOrEmpty(sessionId), "Expected non-empty sessionId");

        _output.WriteLine($"Created PTY session: {sessionId}");

        // Clean up the session
        await bridge.SendRequestAsync("session.close", new { sessionId }, rpcCts.Token);
    }

    /// <summary>
    /// A terminal asked for without a directory starts in the Linux home, never in a Windows path the
    /// client happened to run in: htop and others fail when they cannot enter their directory.
    ///
    /// <para>
    /// Skipped on every CI machine: none has Windows with a WSL distro for the user the job runs as. It is proven by hand
    /// on a Windows E2E machine (last 2026-12-30, passed), as a user whose default distro answers:
    /// <c>dotnet build tests/BeagleTerm.Tests -p:SkipFrontend=true</c>, copy
    /// <c>src/BeagleTerm/bin/Debug/net10.0/session-server</c> beside the test's own binaries, set
    /// <c>BEAGLETERM_INSTANCE</c> to a name of its own (else it deploys over the default server in the distro), then
    /// <c>dotnet test tests/BeagleTerm.Tests --no-build --filter "FullyQualifiedName~WslSession_WithNoDirectory"</c>.
    /// It must say passed: skipped proves nothing.
    /// </para>
    /// </summary>
    [SkippableFact]
    public async Task WslSession_WithNoDirectory_StartsInTheLinuxHome()
    {
        GuardEnvironment();

        using var connectCts = new CancellationTokenSource(WslConnectBudget);
        var bridge = await _manager!.GetOrCreateBridgeAsync(new WslTransportConfig(), connectCts.Token);
        using var rpcCts = new CancellationTokenSource(RpcBudget);

        // Its output can arrive before the reply that names the session.
        var marker = $"home-{Guid.NewGuid():N}";
        var said = new StringBuilder();
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "output" || e.Params?.TryGetProperty("data", out var data) != true) return;
            lock (said) said.Append(Encoding.UTF8.GetString(Convert.FromBase64String(data.GetString()!)));
        }

        bridge.NotificationReceived += OnNotification;
        try
        {
            var response = await bridge.SendRequestAsync("session.create", new
            {
                command = "sh", args = new[] { "-c", $"echo \"{marker}:$(pwd)\"" }, cols = 200, rows = 24
            }, rpcCts.Token);
            Assert.False(response.IsError, $"session.create failed: {response.Error?.Message}");

            var line = new Regex(marker + @":(/[^\r\n]*)\r?\n");
            await EventWaiters.WaitForConditionAsync(
                () => { lock (said) return line.IsMatch(said.ToString()); }, TestTimeouts.Hang, "the terminal's directory");
            string directory;
            lock (said) directory = line.Match(said.ToString()).Groups[1].Value;
            Assert.True(directory.StartsWith("/home/") || directory.StartsWith("/root"),
                $"Expected the home directory (/home/... or /root), got '{directory}'");
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
        }
    }

    [SkippableFact]
    public async Task WslDisconnect_SetsStateToDisconnected()
    {
        GuardEnvironment();

        // Create a dedicated connection (not via manager) so disposal is safe
        var connection = new WslConnection(new WslTransportConfig());
        try
        {
            using var connectCts = new CancellationTokenSource(WslConnectBudget);
            await connection.ConnectAsync(connectCts.Token);

            Assert.Equal(WslConnectionState.Connected, connection.State);
        }
        finally
        {
            connection.Dispose();
        }

        Assert.Equal(WslConnectionState.Disconnected, connection.State);
        _output.WriteLine("Dispose set state to Disconnected");
    }
}
