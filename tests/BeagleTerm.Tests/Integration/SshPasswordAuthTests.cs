using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for SSH password-only authentication via the Docker fixture
/// on port 2223 (beagle-test-ssh-password). This container has PubkeyAuthentication=no,
/// so connections must supply a password via <see cref="WorkspaceConnection.PasswordProvider"/>.
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh-password' in ~/.ssh/config
///   - Session server deployed in the container
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshPasswordAuthTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh-password";
    private const string Password = "testpass";

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshPasswordAuthTests(ITestOutputHelper output)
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
            probe.PasswordProvider = _ => Task.FromResult(Password);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await probe.ConnectAsync(cts.Token);

            if (probe.State != WorkspaceConnectionState.Connected)
            {
                _skipReason = "SSH password fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh";
                return;
            }

            _available = true;
            _output.WriteLine("SSH password Docker fixture reachable");
        }
        catch (Exception ex)
        {
            _skipReason = $"SSH password fixture connect failed ({ex.GetType().Name}: {ex.Message}) — run tests/playwright/fixtures/ssh/setup.sh";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        Skip.If(!_available, _skipReason ?? "SSH password fixture not available");
    }

    // ── Password auth: connect and execute ──────────────────────────────────

    /// <summary>
    /// Connects to the password-only SSH fixture using PasswordProvider,
    /// executes Get-ChildItem, and verifies ps.complete with exitCode 0.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_PasswordAuth_ConnectsAndExecutes()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        connection.PasswordProvider = _ => Task.FromResult(Password);
        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        // Subscribe to notifications BEFORE executing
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

        // Wait for ps.complete
        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TestTimeouts.Hang));

        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within the hang bound — bridge read loop is likely dead.");

        var completeParams = await completeTcs.Task;
        var exitCode = completeParams.GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        lock (outputMethods)
        {
            Assert.Contains("ps.complete", outputMethods);
            _output.WriteLine($"Received {outputMethods.Count} notifications: {string.Join(", ", outputMethods)}");
        }
    }

    // ── Password auth: echo round-trip ──────────────────────────────────────

    /// <summary>
    /// Executes an echo command over a password-authenticated connection and
    /// verifies the output string round-trips correctly through the bridge.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_PasswordAuth_EchoReturnsOutput()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        connection.PasswordProvider = _ => Task.FromResult(Password);
        await connection.ConnectAsync();

        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            if (e.Method == "ps.output" && e.Params is { } p)
            {
                if (p.TryGetProperty("output", out var outEl))
                {
                    var text = outEl.ValueKind == JsonValueKind.String
                        ? outEl.GetString() ?? ""
                        : outEl.TryGetProperty("content", out var c) ? c.GetString() ?? "" : outEl.ToString();
                    lock (outputs) { outputs.Add(text); }
                }
            }
            else if (e.Method == "ps.complete" && e.Params is { } cp)
            {
                completeTcs.TrySetResult(cp.Clone());
            }
        };

        var marker = $"beagle-pwd-test-{Guid.NewGuid():N}";
        var response = await connection.SendRequestAsync("ps.execute",
            new { command = $"'{marker}'" });
        Assert.False(response.IsError);

        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TestTimeouts.Hang));
        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within the hang bound");

        var exitCode = (await completeTcs.Task).GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        lock (outputs)
        {
            var allOutput = string.Join("\n", outputs);
            _output.WriteLine($"Output: {allOutput}");
            Assert.Contains(marker, allOutput);
        }
    }
}
