using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for the beagle-test-ssh-noserver fixture (port 2225).
/// This container has SSH working but NO workspace server daemon deployed.
/// WorkspaceConnection.ConnectAsync should fail gracefully, not hang.
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh-noserver' -> 127.0.0.1:2225
///   - Container has SSH only, no workspace-server binary or daemon
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshNoServerTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh-noserver";
    private const int SshPort = 2225;

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshNoServerTests(ITestOutputHelper output)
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
            _skipReason = $"Could not parse workspace://{SshAlias} -- run tests/playwright/fixtures/ssh/setup.sh";
            return;
        }

        _output.WriteLine($"Resolved config: {_config.Hostname}:{_config.Port} user={_config.Username}");

        // Only check TCP reachability -- do NOT attempt WorkspaceConnection.ConnectAsync
        // because there is no workspace server on this container.
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync("127.0.0.1", SshPort);
            _available = true;
            _output.WriteLine($"SSH no-server fixture reachable on port {SshPort}");
        }
        catch (Exception ex)
        {
            _skipReason = $"SSH no-server fixture not reachable on port {SshPort} ({ex.GetType().Name}: {ex.Message})";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        Skip.If(!_available, _skipReason ?? "SSH no-server fixture not available");
    }

    // -- No-server failure tests -----------------------------------------------

    /// <summary>
    /// Verifies that WorkspaceConnection.ConnectAsync fails gracefully when
    /// no workspace server is deployed on the remote host. The connection
    /// should throw an exception (not hang indefinitely).
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_NoServer_FailsGracefully()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _output.WriteLine("Attempting ConnectAsync to host with no workspace server...");

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await connection.ConnectAsync(cts.Token);
        });

        _output.WriteLine($"ConnectAsync threw {ex.GetType().Name}: {ex.Message}");

        // The key assertion: it threw an exception rather than hanging.
        // The cancellation token should NOT have fired (connection should fail
        // faster than the 30s timeout).
        Assert.False(cts.IsCancellationRequested,
            "ConnectAsync should fail with an exception before the 30s timeout, not hang.");
    }

    /// <summary>
    /// After a failed ConnectAsync (no server), the connection state must be
    /// Disconnected, not stuck in Bootstrapping or Connected.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_NoServer_StateIsDisconnected()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _output.WriteLine("Attempting ConnectAsync to verify post-failure state...");

        try
        {
            await connection.ConnectAsync(cts.Token);
            // If somehow it connects, that is unexpected but not a test failure --
            // skip instead since the fixture may have changed.
            Skip.If(true, "ConnectAsync unexpectedly succeeded -- fixture may have workspace server deployed");
        }
        catch (Exception ex)
        {
            _output.WriteLine($"ConnectAsync failed as expected: {ex.GetType().Name}: {ex.Message}");
        }

        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
        _output.WriteLine("State correctly transitioned to Disconnected after failed connect");
    }
}
