using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A PowerShell runspace runs one pipeline at a time, and everything the daemon reads from a
/// session — completions, Get-ChildItem for the file tree, Env:, Set-Location, Get-Command for
/// PTY routing — is a pipeline too. Only ExecuteAsync took the exec gate; the reads went straight
/// to the runspace and, whenever a command was running, threw "Pipelines cannot be executed
/// concurrently on the same runspace" into whichever surface asked. The dispatcher's per-session
/// ordering never covered it, because an exec is answered before its pipeline finishes.
///
/// <para>
/// Acceptance coverage, through the RPC layer: a read against a running command answers
/// "busy" (a message a user can act on), never the runspace's own error; a second command with a
/// cwd queued behind a running one applies its cwd in its own turn instead of failing; and PTY
/// routing for the next command waits for the running one rather than refusing.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class RunspaceBusyTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    public async Task InitializeAsync() => (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<TaskCompletionSource<JsonElement>> StartSlowCommandAsync(string sessionId, int seconds)
    {
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "sm.complete" && e.Params is { } p
                && p.TryGetProperty("executionId", out JsonElement _)) done.TrySetResult(p.Clone());
        };
        // sm.connect first so the manager exists under a known id.
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = sessionId });
        Assert.False(connect.IsError, connect.Error?.Message);
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
        var exec = await _bridge.SendRequestAsync("sm.exec", new
        {
            command = $"Start-Sleep -Seconds {seconds}; 'slow-done'",
            sessionId = smId,
            bashMode = false
        });
        Assert.False(exec.IsError, exec.Error?.Message);
        // Give the pipeline a moment to actually take the runspace.
        await Task.Delay(300);
        _slowSmId = smId;
        return done;
    }

    private string _slowSmId = string.Empty;

    [Fact]
    public async Task GetChildren_WhileACommandRuns_AnswersBusy_NotTheRunspaceError()
    {
        var done = await StartSlowCommandAsync("busy-children", seconds: 6);

        var response = await _bridge.SendRequestAsync("sm.getChildren", new
        {
            sessionManagerId = _slowSmId,
            path = TestTemp.Root
        });

        Assert.True(response.IsError, "a read against a busy runspace must not pretend to succeed");
        Assert.Contains("busy", response.Error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("concurrently", response.Error.Message, StringComparison.OrdinalIgnoreCase);

        await done.Task.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task SecondCommandWithCwd_QueuedBehindARunningOne_AppliesItsCwdInItsOwnTurn()
    {
        var first = await StartSlowCommandAsync("busy-cwd", seconds: 3);

        var errors = new List<string>();
        var second = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? secondId = null;
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Params is not { } p) return;
            var xid = p.TryGetProperty("executionId", out var x) ? x.GetString() : null;
            if (e.Method == "sm.error" && xid == secondId) errors.Add(p.GetProperty("error").GetString() ?? "");
            if (e.Method == "sm.complete" && xid == secondId) second.TrySetResult(p.Clone());
        };

        // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
        // PowerShell moves along with the runspace is never a folder deleted under a later test.
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);
        var exec = await _bridge.SendRequestAsync("sm.exec", new
        {
            command = "Get-Location | Select-Object -ExpandProperty Path",
            sessionId = _slowSmId,
            cwd = tempDir,
            bashMode = false
        });
        Assert.False(exec.IsError, exec.Error?.Message);
        secondId = exec.Result!.Value.GetProperty("executionId").GetString();

        await first.Task.WaitAsync(TestTimeouts.Hang);
        var complete = await second.Task.WaitAsync(TestTimeouts.Hang);

        Assert.Empty(errors);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
        // The cwd the second command asked for was applied for the second command — after the
        // first finished, not on top of it.
        Assert.Equal(tempDir, complete.GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task ResolveCommand_WhileACommandRuns_WaitsAndAnswers()
    {
        var done = await StartSlowCommandAsync("busy-resolve", seconds: 2);

        // A name the fast path cannot classify, so routing has to ask the runspace.
        var response = await _bridge.SendRequestAsync("ps.resolveCommand", new
        {
            command = "some-unknown-tool-xyz --flag",
            sessionId = _slowSmId
        });

        Assert.False(response.IsError, response.Error?.Message);
        Assert.True(response.Result!.Value.TryGetProperty("recommendPty", out _));
        await done.Task.WaitAsync(TestTimeouts.Hang);
    }
}
