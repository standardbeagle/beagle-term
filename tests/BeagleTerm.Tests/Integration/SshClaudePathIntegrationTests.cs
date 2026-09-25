using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests verifying that the remote session server on basebox
/// has ~/.local/bin in PATH so that `claude` resolves correctly.
///
/// These tests require:
///   - SSH access to basebox (key-based auth via SSH agent or ~/.ssh/config)
///   - BeagleTerm.SessionServer deployed to basebox (~/.beagle-term/)
///   - claude installed at ~/.local/bin/claude on basebox
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshClaudePathIntegrationTests : IAsyncLifetime
{
    private const string SshAlias = "basebox";

    private readonly ITestOutputHelper _output;
    private WorkspaceConnectionManager? _manager;
    private ISessionBridge? _bridge;
    private bool _available;

    public SshClaudePathIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            _output.WriteLine("Skipping: not Windows");
            return;
        }

        try
        {
            var config = (WorkspaceTransportConfig)TransportConfig.Parse($"workspace://{SshAlias}")!;
            _output.WriteLine($"Resolved config: {config.Hostname}:{config.Port} user={config.Username}");

            _manager = WorkspaceConnectionManager.Default;
            _bridge = await _manager.GetOrCreateAsync(config, default, progress: null);
        }
        catch (Exception ex)
        {
            // Only an unreachable host skips. Everything after this point is a real failure.
            _output.WriteLine($"Skipping: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        // Smoke test: wait for ps.complete so readiness is event-driven rather than guessed.
        // Outside the catch on purpose: a connected daemon that errors or never completes a
        // command must fail every test with the probe's diagnostic, not report Skipped.
        await ExecuteAsync("'beagle-ssh-path-probe'", TimeSpan.FromSeconds(10));
        _available = true;
        _output.WriteLine("SSH connection to basebox established");
    }

    public Task DisposeAsync()
    {
        // Don't dispose the singleton manager — other tests may use it
        return Task.CompletedTask;
    }

    // ---

    /// <summary>
    /// Sends ps.execute and collects all notifications until ps.complete.
    /// Returns (lines of text output, errors, complete params).
    /// </summary>
    private async Task<(List<string> Output, List<string> Errors, JsonElement Complete)>
        ExecuteAsync(string command, TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(30);
        var output = new List<string>();
        var errors = new List<string>();
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allNotifications = new List<(string method, string raw)>();

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            var raw = e.Params?.GetRawText() ?? "null";
            allNotifications.Add((e.Method, raw));

            if (e.Params is not { } p) return;
            switch (e.Method)
            {
                case "ps.output":
                    if (p.TryGetProperty("output", out var outEl))
                    {
                        var text = outEl.ValueKind == JsonValueKind.String
                            ? outEl.GetString() ?? ""
                            : outEl.TryGetProperty("content", out var c) ? c.GetString() ?? "" : outEl.GetRawText();
                        output.Add(text);
                    }
                    break;
                case "ps.error":
                    if (p.TryGetProperty("error", out var errEl))
                        errors.Add(errEl.GetString() ?? errEl.GetRawText());
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult(p.Clone());
                    break;
            }
        }

        _bridge!.NotificationReceived += OnNotification;
        try
        {
            var response = await _bridge.SendRequestAsync("ps.execute", new { command });
            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            try
            {
                var complete = await completeTcs.Task.WaitAsync(timeout.Value);
                return (output, errors, complete);
            }
            catch (TimeoutException)
            {
                var diag = string.Join("\n", allNotifications.Select(
                    n => $"  {n.method}: {n.raw[..Math.Min(300, n.raw.Length)]}"));
                Assert.Fail($"Timed out waiting for ps.complete after {timeout.Value.TotalSeconds}s " +
                    $"while executing '{command}'. Got {allNotifications.Count} notifications:\n{diag}");
                throw;
            }
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    // ---

    [SkippableFact]
    public async Task RemotePath_ContainsLocalBin()
    {
        Skip.IfNot(_available, "SSH fixture or Claude CLI not available");

        var (output, errors, complete) = await ExecuteAsync("$env:PATH");

        _output.WriteLine($"PATH output: {string.Join("; ", output)}");
        _output.WriteLine($"Errors: {string.Join("; ", errors)}");

        var fullPath = string.Join(":", output);
        Assert.True(fullPath.Contains(".local/bin"),
            $"Expected ~/.local/bin in remote PATH. Full PATH: {fullPath}");
    }

    [SkippableFact]
    public async Task RemotePath_ClaudeResolves()
    {
        Skip.IfNot(_available, "SSH fixture or Claude CLI not available");

        // Get-Command resolves the executable path — if it fails, claude is not on PATH
        var (output, errors, complete) = await ExecuteAsync(
            "(Get-Command claude -ErrorAction Stop).Source");

        _output.WriteLine($"claude path: {string.Join(", ", output)}");
        _output.WriteLine($"Errors: {string.Join(", ", errors)}");

        Assert.Empty(errors);
        Assert.True(output.Any(o => o.Contains("claude")),
            $"Expected 'claude' in Get-Command output. Got: {string.Join(", ", output)}");
    }

    [SkippableFact]
    public async Task RemoteSession_ClaudeVersionRuns()
    {
        Skip.IfNot(_available, "SSH fixture or Claude CLI not available");

        // Run claude --version — if PATH is wrong, pwsh will throw CommandNotFoundException
        var (output, errors, complete) = await ExecuteAsync(
            "claude --version 2>&1", timeout: TimeSpan.FromSeconds(15));

        _output.WriteLine($"claude --version output: {string.Join("; ", output)}");
        _output.WriteLine($"Errors: {string.Join("; ", errors)}");
        _output.WriteLine($"Exit code: {complete.GetProperty("exitCode").GetInt32()}");

        // claude --version emits its version string — errors would mean "not found"
        var allOutput = string.Join(" ", output);
        Assert.False(allOutput.Contains("not recognized") || allOutput.Contains("not found") ||
                     errors.Any(e => e.Contains("CommandNotFoundException")),
            $"claude not found on PATH. Output: {allOutput}. Errors: {string.Join(", ", errors)}");

        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
    }
}
