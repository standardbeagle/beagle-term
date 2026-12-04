using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for multi-auth SSH connections (key + password both enabled)
/// using the Docker SSH fixture on port 2224 (beagle-test-ssh-multiauth).
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh-multiauth' in ~/.ssh/config
///   - Workspace server deployed in the container
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshMultiAuthTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh-multiauth";

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshMultiAuthTests(ITestOutputHelper output)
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

        try
        {
            using var probe = new WorkspaceConnection(_config);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await probe.ConnectAsync(cts.Token);

            if (probe.State != WorkspaceConnectionState.Connected)
            {
                _skipReason = "Multi-auth SSH fixture not reachable -- run tests/playwright/fixtures/ssh/setup.sh";
                return;
            }

            _available = true;
            _output.WriteLine("Multi-auth SSH Docker fixture reachable");
        }
        catch (Exception ex)
        {
            _skipReason = $"Multi-auth SSH fixture connect failed ({ex.GetType().Name}: {ex.Message}) -- run tests/playwright/fixtures/ssh/setup.sh";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        Skip.If(!_available, _skipReason ?? "Multi-auth SSH fixture not available");
    }

    /// <summary>
    /// Connects to the multi-auth fixture using key auth (no PasswordProvider set).
    /// The container accepts both key and password, but we only provide the key.
    /// Verifies that key auth succeeds when password auth is also available.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_MultiAuth_ConnectsWithKey()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        // No PasswordProvider -- key auth only
        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputMethods = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            lock (outputMethods) { outputMethods.Add(e.Method); }
            if (e.Method == "ps.complete" && e.Params is { } cp)
                completeTcs.TrySetResult(cp.Clone());
        };

        var response = await connection.SendRequestAsync("ps.execute",
            new { command = "'multi-auth-key-test'" });
        Assert.False(response.IsError,
            $"ps.execute failed: {response.Error?.Message}");

        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TestTimeouts.Hang));

        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within the hang bound -- bridge read loop is likely dead.");

        var completeParams = await completeTcs.Task;
        var exitCode = completeParams.GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        lock (outputMethods)
        {
            Assert.Contains("ps.complete", outputMethods);
            _output.WriteLine($"Received {outputMethods.Count} notifications: {string.Join(", ", outputMethods)}");
        }
    }
}

/// <summary>
/// Integration tests for ECDSA key auth SSH connections using the Docker SSH
/// fixture on port 2227 (beagle-test-ssh-ecdsa).
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh-ecdsa' in ~/.ssh/config
///   - Workspace server deployed in the container
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshEcdsaAuthTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh-ecdsa";

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshEcdsaAuthTests(ITestOutputHelper output)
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

        try
        {
            using var probe = new WorkspaceConnection(_config);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await probe.ConnectAsync(cts.Token);

            if (probe.State != WorkspaceConnectionState.Connected)
            {
                _skipReason = "ECDSA SSH fixture not reachable -- run tests/playwright/fixtures/ssh/setup.sh";
                return;
            }

            _available = true;
            _output.WriteLine("ECDSA SSH Docker fixture reachable");
        }
        catch (Exception ex)
        {
            _skipReason = $"ECDSA SSH fixture connect failed ({ex.GetType().Name}: {ex.Message}) -- run tests/playwright/fixtures/ssh/setup.sh";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        Skip.If(!_available, _skipReason ?? "ECDSA SSH fixture not available");
    }

    /// <summary>
    /// Connects to the ECDSA fixture and executes a command that produces
    /// rich output. Verifies the full round-trip: connect with ECDSA key,
    /// execute Get-ChildItem, receive ps.complete with exitCode 0.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_EcdsaKey_ConnectsAndExecutes()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputMethods = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            lock (outputMethods) { outputMethods.Add(e.Method); }
            if (e.Method == "ps.complete" && e.Params is { } cp)
                completeTcs.TrySetResult(cp.Clone());
        };

        var response = await connection.SendRequestAsync("ps.execute",
            new { command = "Get-ChildItem /tmp | Select-Object -First 3" });
        Assert.False(response.IsError,
            $"ps.execute failed: {response.Error?.Message}");

        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TestTimeouts.Hang));

        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within the hang bound -- bridge read loop is likely dead.");

        var completeParams = await completeTcs.Task;
        var exitCode = completeParams.GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        lock (outputMethods)
        {
            Assert.Contains("ps.complete", outputMethods);
            _output.WriteLine($"Received {outputMethods.Count} notifications: {string.Join(", ", outputMethods)}");
        }
    }
}
