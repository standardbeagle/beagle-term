using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests that exercise the rich test filesystem at /home/testuser/testdata/
/// on the Docker SSH fixture through the workspace connection.
///
/// Tests cover edge cases: special characters in filenames, deep nesting, symlinks,
/// large file counts, and large file sizes.
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh' in ~/.ssh/config
///   - Test filesystem provisioned at /home/testuser/testdata/
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshFilesystemTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh";
    private const string TestDataRoot = "/home/testuser/testdata";

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshFilesystemTests(ITestOutputHelper output)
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
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await probe.ConnectAsync(cts.Token);

            if (probe.State != WorkspaceConnectionState.Connected)
            {
                _skipReason = "SSH fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh";
                return;
            }

            _available = true;
            _output.WriteLine("SSH Docker fixture reachable");
        }
        catch (Exception ex)
        {
            _skipReason = $"SSH fixture connect failed ({ex.GetType().Name}: {ex.Message}) — run tests/playwright/fixtures/ssh/setup.sh";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfUnavailable()
    {
        Skip.If(!_available, _skipReason ?? "SSH fixture not available");
    }

    /// <summary>
    /// Executes a PowerShell command on the remote host and waits for ps.complete.
    /// Returns the collected ps.output strings and the exit code.
    /// </summary>
    private async Task<(List<string> Outputs, int ExitCode)> ExecuteRemoteAsync(string command)
    {
        using var connection = new WorkspaceConnection(_config!);
        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            if (e.Method is "ps.output" && e.Params is { } p)
            {
                if (p.TryGetProperty("output", out var outEl))
                {
                    var text = outEl.ValueKind == JsonValueKind.String
                        ? outEl.GetString() ?? ""
                        : outEl.TryGetProperty("content", out var c) ? c.GetString() ?? "" : outEl.ToString();
                    lock (outputs) { outputs.Add(text); }
                }
            }
            else if (e.Method is "ps.object" && e.Params is { } op)
            {
                // Structured objects from Get-ChildItem etc. — extract displayName
                if (op.TryGetProperty("data", out var data) && data.TryGetProperty("displayName", out var dn))
                    lock (outputs) { outputs.Add(dn.GetString() ?? ""); }
            }
            else if (e.Method == "ps.complete" && e.Params is { } cp)
            {
                completeTcs.TrySetResult(cp.Clone());
            }
        };

        var response = await connection.SendRequestAsync("ps.execute",
            new { command });
        Assert.False(response.IsError,
            $"ps.execute failed: {response.Error?.Message}");

        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TestTimeouts.Hang));

        Assert.True(completed == completeTcs.Task,
            $"ps.complete did not arrive within the hang bound for command: {command}");

        var completeParams = await completeTcs.Task;
        var exitCode = completeParams.GetProperty("exitCode").GetInt32();

        lock (outputs)
        {
            var allOutput = string.Join("\n", outputs);
            _output.WriteLine($"Command: {command}");
            _output.WriteLine($"Exit code: {exitCode}");
            _output.WriteLine($"Output ({outputs.Count} chunks): {allOutput}");
        }

        return (outputs, exitCode);
    }

    // ── Special character filenames ─────────────────────────────────────────────

    [SkippableFact]
    public async Task ListSpecialCharFiles_ReturnsOutput()
    {
        SkipIfUnavailable();

        var (outputs, exitCode) = await ExecuteRemoteAsync(
            $"Get-ChildItem '{TestDataRoot}/special-chars' | Select-Object Name");

        Assert.Equal(0, exitCode);

        var allOutput = string.Join("\n", outputs);

        // Verify known special-character filenames appear in output
        Assert.Contains("café.txt", allOutput);
        _output.WriteLine("Verified: café.txt found in output");
    }

    // ── Deep directory nesting ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task ListDeeplyNestedDir_ReturnsOutput()
    {
        SkipIfUnavailable();

        var deepPath = $"{TestDataRoot}/deep/" +
            string.Join("/", Enumerable.Range(1, 20).Select(i => $"level{i}")) +
            "/deep-file.txt";

        var (outputs, exitCode) = await ExecuteRemoteAsync(
            $"Test-Path '{deepPath}'");

        Assert.Equal(0, exitCode);

        var allOutput = string.Join("\n", outputs);
        Assert.Contains("True", allOutput);
        _output.WriteLine("Verified: deeply nested file exists (20 levels)");
    }

    // ── Symlinks ────────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ListSymlinks_HandlesLinks()
    {
        SkipIfUnavailable();

        var (outputs, exitCode) = await ExecuteRemoteAsync(
            $"Get-ChildItem '{TestDataRoot}/links'");

        Assert.Equal(0, exitCode);
        Assert.NotEmpty(outputs);
        _output.WriteLine("Verified: Get-ChildItem on links directory completed successfully");
    }

    // ── Many files ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ListManyFiles_ReturnsAll()
    {
        SkipIfUnavailable();

        var (outputs, exitCode) = await ExecuteRemoteAsync(
            $"(Get-ChildItem '{TestDataRoot}/many-files').Count");

        Assert.Equal(0, exitCode);

        var allOutput = string.Join("\n", outputs);
        Assert.Contains("50", allOutput);
        _output.WriteLine("Verified: many-files directory contains 50 files");
    }

    // ── Large file handling ─────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ReadLargeFile_Succeeds()
    {
        SkipIfUnavailable();

        var (outputs, exitCode) = await ExecuteRemoteAsync(
            $"(Get-Item '{TestDataRoot}/sizes/1mb.bin').Length");

        Assert.Equal(0, exitCode);
        Assert.NotEmpty(outputs);
        _output.WriteLine("Verified: 1MB file metadata retrieved successfully");
    }
}
