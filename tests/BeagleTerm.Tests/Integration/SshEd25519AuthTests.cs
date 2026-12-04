using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for SSH workspace connections using ED25519 key authentication.
/// Validates that the Tmds.Ssh transport works correctly with ED25519 keys, which use
/// a different key exchange and signature algorithm path than RSA.
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh-ed25519' -> 127.0.0.1:2226
///   - ED25519 key at tests/playwright/fixtures/ssh/test_key_ed25519
///   - Session server deployed in the container
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshEd25519AuthTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh-ed25519";

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshEd25519AuthTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            _skipReason = "SSH fixture tests require Windows (Docker runs in WSL)";
            return;
        }

        _config = TransportConfig.Parse($"workspace://{SshAlias}") as WorkspaceTransportConfig;
        if (_config is null)
        {
            _skipReason = $"Could not parse workspace://{SshAlias} — run tests/playwright/fixtures/ssh/setup.sh";
            return;
        }

        _output.WriteLine($"Resolved config: {_config.Hostname}:{_config.Port} user={_config.Username}");

        try
        {
            using var probe = new WorkspaceConnection(_config);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await probe.ConnectAsync(cts.Token);

            if (probe.State != WorkspaceConnectionState.Connected)
            {
                _skipReason = "SSH ED25519 fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh";
                return;
            }

            _available = true;
            _output.WriteLine("SSH ED25519 Docker fixture reachable");
        }
        catch (Exception ex)
        {
            _skipReason = $"SSH ED25519 fixture connect failed ({ex.GetType().Name}: {ex.Message}) — run tests/playwright/fixtures/ssh/setup.sh";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        Skip.If(!_available, _skipReason ?? "SSH ED25519 fixture not available");
    }

    // -- ED25519 key auth: connect and execute --------------------------------

    /// <summary>
    /// Verifies that ED25519 key authentication works end-to-end through the
    /// workspace connection. Connects using the ed25519 key configured in
    /// ~/.ssh/config, executes a command, and verifies ps.complete with exit
    /// code 0. This exercises a different key exchange path than the RSA tests.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_Ed25519Key_ConnectsAndExecutes()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        // Subscribe to notifications BEFORE executing — the remote server starts
        // pushing ps.output notifications immediately after ps.execute returns.
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputMethods = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            lock (outputMethods) { outputMethods.Add(e.Method); }
            if (e.Method == "ps.complete" && e.Params is { } cp)
                completeTcs.TrySetResult(cp.Clone());
        };

        // Execute Get-ChildItem on a path guaranteed to have entries
        var response = await connection.SendRequestAsync("ps.execute",
            new { command = "Get-ChildItem /tmp | Select-Object -First 3" });
        Assert.False(response.IsError,
            $"ps.execute failed: {response.Error?.Message}");

        // Wait for ps.complete
        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TestTimeouts.Hang));

        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within the hang bound — bridge read loop is likely dead. " +
            "ED25519 key auth may have failed silently or the bridge process exited.");

        var completeParams = await completeTcs.Task;
        var exitCode = completeParams.GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        // Must have received ps.complete (proves the full round-trip works)
        lock (outputMethods)
        {
            Assert.Contains("ps.complete", outputMethods);
            _output.WriteLine($"Received {outputMethods.Count} notifications: {string.Join(", ", outputMethods)}");
        }
    }

    // -- ED25519 connection stability -----------------------------------------

    /// <summary>
    /// Verifies that an ED25519-authenticated connection remains stable under
    /// sustained RPC traffic. Sends 5 session.list requests with 500ms delays
    /// and asserts no spurious disconnect fires. This catches regressions where
    /// the key type affects keepalive or channel management.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_Ed25519Key_StaysConnectedDuringTraffic()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);

        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        for (int i = 0; i < 5; i++)
        {
            var response = await connection.SendRequestAsync("session.list");
            Assert.False(response.IsError,
                $"session.list failed on round {i}: {response.Error?.Message}");

            _output.WriteLine($"Round {i}: session.list succeeded");
            await Task.Delay(500);
        }

        Assert.False(disconnectedTcs.Task.IsCompleted,
            $"Spurious disconnect fired during sustained ED25519 session: " +
            $"{(disconnectedTcs.Task.IsCompleted ? (await disconnectedTcs.Task).Reason : "N/A")}");

        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);
    }
}
