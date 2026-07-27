using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Unit tests for ProcessModel state machine enforcement within ProcessManager-owned processes.
/// These do not require a running server.
/// </summary>
public class ProcessModelStateMachineTests
{
    private static ProcessModel MakeProcess(ProcessModelState state = ProcessModelState.Running)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            SessionManagerId = "sm-1",
            Kind = ProcessKind.Pty,
            Command = "bash",
            Name = "bash",
            Cols = 80,
            Rows = 24,
            State = state,
            StartedAt = DateTime.UtcNow
        };

    [Fact]
    public void ColsRows_UpdatedOnResize()
    {
        var proc = MakeProcess();
        Assert.Equal(80, proc.Cols);
        Assert.Equal(24, proc.Rows);

        proc.Cols = 120;
        proc.Rows = 40;

        Assert.Equal(120, proc.Cols);
        Assert.Equal(40, proc.Rows);
    }

    [Fact]
    public void KilledProcess_CannotTransitionFromExited()
    {
        var proc = MakeProcess();
        Assert.True(ProcessModelStateTransitions.TryTransition(proc, ProcessModelState.Exited));

        // Exited is terminal -- no further transitions allowed
        Assert.False(ProcessModelStateTransitions.TryTransition(proc, ProcessModelState.Running));
        Assert.False(ProcessModelStateTransitions.TryTransition(proc, ProcessModelState.Backgrounded));
        Assert.False(ProcessModelStateTransitions.TryTransition(proc, ProcessModelState.Detached));
    }
}

/// <summary>
/// Integration tests for process.spawn/list/kill/input/resize RPC methods
/// via the in-process session server.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class ProcessSpawnTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    // Tests that spawn 'bash', 'true', 'printenv' need a unix shell. On Windows
    // these binaries are absent (or behave differently — bash.exe is the WSL
    // launcher, not a real bash). Use [SkippableFact] + SkipIfNoUnixShell() to
    // visibly skip rather than silently no-op (project memory rule: SSH/WSL/
    // remoting tests must NEVER be silently skipped).
    private static readonly bool HasUnixShell =
        File.Exists("/bin/bash") || File.Exists("/usr/bin/bash");

    private static void SkipIfNoUnixShell() =>
        Skip.IfNot(HasUnixShell,
            "Requires a real unix shell (bash/true/printenv). " +
            "Windows bash.exe is the WSL launcher and is not equivalent. " +
            "Run on Linux or in WSL to exercise this test.");

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    /// <summary>
    /// Creates a session manager by executing a PS command (which auto-creates one),
    /// then returns the sessionManagerId for use in process.spawn.
    /// </summary>
    private async Task<string> CreateSessionManagerAsync()
    {
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.complete" && e.Params is { } p)
                completeTcs.TrySetResult(p.Clone());
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            var sessionId = $"test-sm-{Guid.NewGuid():N}"[..16];
            var response = await _bridge.SendRequestAsync("ps.execute",
                new { command = "'init'", sessionId });
            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(completed == completeTcs.Task, "Timed out waiting for ps.complete");

            return sessionId;
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    /// <summary>
    /// Spawns a process via process.spawn and returns the response result.
    /// </summary>
    private async Task<JsonElement> SpawnProcessAsync(
        string sessionManagerId, string command = "bash", string[]? args = null, int cols = 80, int rows = 24)
    {
        var request = new Dictionary<string, object>
        {
            ["sessionManagerId"] = sessionManagerId,
            ["command"] = command,
            ["cols"] = cols,
            ["rows"] = rows
        };
        if (args != null)
            request["args"] = args;

        var response = await _bridge.SendRequestAsync("process.spawn", request);
        Assert.False(response.IsError, $"process.spawn failed: {response.Error?.Message}");
        return response.Result!.Value;
    }

    [SkippableFact]
    public async Task ProcessSpawn_CreatesPtyAndReturnsProcessId()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var result = await SpawnProcessAsync(smId);

        Assert.True(result.TryGetProperty("processId", out var pidEl), "Missing processId");
        Assert.False(string.IsNullOrEmpty(pidEl.GetString()), "processId should not be empty");

        Assert.True(result.TryGetProperty("pid", out var osPidEl), "Missing pid");
        Assert.True(osPidEl.GetInt32() > 0, "pid should be positive");

        Assert.True(result.TryGetProperty("sessionManagerId", out var smIdEl), "Missing sessionManagerId");
        Assert.Equal(smId, smIdEl.GetString());
    }

    [SkippableFact]
    public async Task ProcessSpawn_InheritsCwd()
    {
        // Windows ConPTY does not reliably relay one-shot pwsh -Command output
        // through the in-process server's PTY layer (output is empty even though
        // exit fires). The test verifies CWD inheritance, which is a unix-PTY
        // semantic; cover it on linux/wsl. Visible skip per project memory rule.
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Change session manager CWD to a cross-platform temp directory
        var tempDir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.complete") completeTcs.TrySetResult();
        }
        _bridge.NotificationReceived += OnNotification;
        try
        {
            await _bridge.SendRequestAsync("ps.execute",
                new { command = $"Set-Location '{tempDir}'", sessionId = smId });
            await completeTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }

        // Spawn a process -- use a cross-platform command to print the working directory
        var (command, args) = OperatingSystem.IsWindows()
            ? ("pwsh", new[] { "-Command", "(Get-Location).Path" })
            : ("pwd", Array.Empty<string>());
        var spawnResult = await SpawnProcessAsync(smId, command: command, args: args);

        // Read output from the process
        var outputTcs = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var exitTcs = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var processId = spawnResult.GetProperty("processId").GetString()!;
        var outputData = "";

        void OnOutput(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.output" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("data", out var dataEl))
            {
                var bytes = Convert.FromBase64String(dataEl.GetString()!);
                outputData += System.Text.Encoding.UTF8.GetString(bytes);
            }
            if (e.Method == "process.exited" &&
                p.TryGetProperty("processId", out var exitPid) &&
                exitPid.GetString() == processId &&
                p.TryGetProperty("exitCode", out var codeEl))
            {
                exitTcs.TrySetResult(codeEl.GetInt32());
            }
        }

        _bridge.NotificationReceived += OnOutput;
        try
        {
            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(exited == exitTcs.Task, "cwd process did not exit in time");

            Assert.Contains(tempDir, outputData);
        }
        finally
        {
            _bridge.NotificationReceived -= OnOutput;
        }
    }

    [SkippableFact]
    public async Task ProcessSpawn_InheritsEnvSnapshot()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Set a custom env var on the session manager
        var setResponse = await _bridge.SendRequestAsync("ps.setEnvVar",
            new { name = "BEAGLE_SPAWN_TEST", value = "from-session-manager", sessionId = smId });
        Assert.False(setResponse.IsError, $"ps.setEnvVar failed: {setResponse.Error?.Message}");

        // Spawn a process that prints the env var
        var spawnResult = await SpawnProcessAsync(smId, command: "printenv", cols: 80, rows: 24);
        var processId = spawnResult.GetProperty("processId").GetString()!;

        var outputData = "";
        var exitTcs = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnOutput(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.output" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("data", out var dataEl))
            {
                var bytes = Convert.FromBase64String(dataEl.GetString()!);
                outputData += System.Text.Encoding.UTF8.GetString(bytes);
            }
            if (e.Method == "process.exited" &&
                p.TryGetProperty("processId", out var exitPid) &&
                exitPid.GetString() == processId)
            {
                exitTcs.TrySetResult(0);
            }
        }

        _bridge.NotificationReceived += OnOutput;
        try
        {
            await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("BEAGLE_SPAWN_TEST=from-session-manager", outputData);
        }
        finally
        {
            _bridge.NotificationReceived -= OnOutput;
        }
    }

    [SkippableFact]
    public async Task ProcessList_ReturnsAllProcessesWithState()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Spawn a long-running process (bash stays alive)
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        // Give the process a moment to start
        await Task.Delay(200);

        var listResponse = await _bridge.SendRequestAsync("process.list",
            new { sessionManagerId = smId });
        Assert.False(listResponse.IsError, $"process.list failed: {listResponse.Error?.Message}");

        var processes = listResponse.Result!.Value.GetProperty("processes");
        Assert.True(processes.GetArrayLength() >= 1,
            $"Expected at least 1 process, got {processes.GetArrayLength()}");

        var found = processes.EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("processId").GetString() == processId);
        Assert.NotEqual(default, found);
        Assert.Equal("Running", found.GetProperty("state").GetString());
        Assert.Equal("bash", found.GetProperty("command").GetString());
        Assert.Equal(80, found.GetProperty("cols").GetInt32());
        Assert.Equal(24, found.GetProperty("rows").GetInt32());

        // Cleanup: kill the bash process
        await _bridge.SendRequestAsync("process.kill", new { processId });
    }

    [SkippableFact]
    public async Task ProcessKill_KillsProcess_StateBecomesExited()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        var exitTcs = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.exited" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("exitCode", out var codeEl))
            {
                exitTcs.TrySetResult(codeEl.GetInt32());
            }
        }

        _bridge.NotificationReceived += OnExit;
        try
        {
            var killResponse = await _bridge.SendRequestAsync("process.kill", new { processId });
            Assert.False(killResponse.IsError, $"process.kill failed: {killResponse.Error?.Message}");

            // Wait for process.exited notification
            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(exited == exitTcs.Task, "process.exited notification not received in time");

            // Verify state is Exited in process.list
            var listResponse = await _bridge.SendRequestAsync("process.list",
                new { sessionManagerId = smId });
            var processes = listResponse.Result!.Value.GetProperty("processes");
            var proc = processes.EnumerateArray()
                .FirstOrDefault(p => p.GetProperty("processId").GetString() == processId);
            Assert.NotEqual(default, proc);
            Assert.Equal("Exited", proc.GetProperty("state").GetString());
        }
        finally
        {
            _bridge.NotificationReceived -= OnExit;
        }
    }

    [SkippableFact]
    public async Task ProcessInput_SendsBytesToPtyStdin()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Spawn bash
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        var outputData = "";
        void OnOutput(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.output" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("data", out var dataEl))
            {
                var bytes = Convert.FromBase64String(dataEl.GetString()!);
                outputData += System.Text.Encoding.UTF8.GetString(bytes);
            }
        }

        _bridge.NotificationReceived += OnOutput;
        try
        {
            // Give bash time to start
            await Task.Delay(500);

            // Send "echo hello-from-input\n" as base64
            var inputBytes = System.Text.Encoding.UTF8.GetBytes("echo hello-from-input\n");
            var inputData = Convert.ToBase64String(inputBytes);
            var inputResponse = await _bridge.SendRequestAsync("process.input",
                new { processId, data = inputData });
            Assert.False(inputResponse.IsError, $"process.input failed: {inputResponse.Error?.Message}");

            // Wait for output
            await Task.Delay(1000);
            Assert.Contains("hello-from-input", outputData);

            // Cleanup
            await _bridge.SendRequestAsync("process.kill", new { processId });
        }
        finally
        {
            _bridge.NotificationReceived -= OnOutput;
        }
    }

    [SkippableFact]
    public async Task ProcessResize_SendsSigwinch()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(300);

        var resizeResponse = await _bridge.SendRequestAsync("process.resize",
            new { processId, cols = 120, rows = 40 });
        Assert.False(resizeResponse.IsError, $"process.resize failed: {resizeResponse.Error?.Message}");

        var result = resizeResponse.Result!.Value;
        Assert.Equal(120, result.GetProperty("cols").GetInt32());
        Assert.Equal(40, result.GetProperty("rows").GetInt32());

        // Verify in process.list that dimensions are updated
        var listResponse = await _bridge.SendRequestAsync("process.list",
            new { sessionManagerId = smId });
        var proc = listResponse.Result!.Value.GetProperty("processes").EnumerateArray()
            .First(p => p.GetProperty("processId").GetString() == processId);
        Assert.Equal(120, proc.GetProperty("cols").GetInt32());
        Assert.Equal(40, proc.GetProperty("rows").GetInt32());

        // Cleanup
        await _bridge.SendRequestAsync("process.kill", new { processId });
    }

    [SkippableFact]
    public async Task ProcessExited_FiresNotificationWithExitCode()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Spawn a short-lived process
        var spawnResult = await SpawnProcessAsync(smId, command: "true");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        var exitTcs = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.exited" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("exitCode", out var codeEl))
            {
                exitTcs.TrySetResult(codeEl.GetInt32());
            }
        }

        _bridge.NotificationReceived += OnExit;
        try
        {
            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(exited == exitTcs.Task, "process.exited notification not received");
            Assert.Equal(0, await exitTcs.Task);
        }
        finally
        {
            _bridge.NotificationReceived -= OnExit;
        }
    }

    [Fact]
    public async Task ProcessSpawn_MissingSessionManagerId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("process.spawn",
            new { command = "bash", cols = 80, rows = 24 });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task ProcessSpawn_InvalidSessionManagerId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("process.spawn",
            new { sessionManagerId = "nonexistent", command = "bash", cols = 80, rows = 24 });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task ProcessKill_InvalidProcessId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("process.kill",
            new { processId = "nonexistent" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [SkippableFact]
    public async Task ProcessInput_ExitedProcess_ReturnsError()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Spawn a short-lived process
        var spawnResult = await SpawnProcessAsync(smId, command: "true");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        // Wait for it to exit
        var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "process.exited" && e.Params is { } p &&
                p.TryGetProperty("processId", out var pId) && pId.GetString() == processId)
                exitTcs.TrySetResult();
        }
        _bridge.NotificationReceived += OnExit;
        try
        {
            await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            _bridge.NotificationReceived -= OnExit;
        }

        // Try to send input to exited process
        var inputData = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hello\n"));
        var response = await _bridge.SendRequestAsync("process.input",
            new { processId, data = inputData });

        Assert.True(response.IsError);
    }

    [SkippableFact]
    public async Task ProcessResize_ExitedProcess_ReturnsError()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        var spawnResult = await SpawnProcessAsync(smId, command: "true");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        // Wait for exit
        var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "process.exited" && e.Params is { } p &&
                p.TryGetProperty("processId", out var pId) && pId.GetString() == processId)
                exitTcs.TrySetResult();
        }
        _bridge.NotificationReceived += OnExit;
        try
        {
            await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            _bridge.NotificationReceived -= OnExit;
        }

        var response = await _bridge.SendRequestAsync("process.resize",
            new { processId, cols = 120, rows = 40 });

        Assert.True(response.IsError);
    }

    [SkippableFact]
    public async Task ProcessBackground_TransitionsToBackgrounded()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(300);

        var response = await _bridge.SendRequestAsync("process.background", new { processId });
        Assert.False(response.IsError, $"process.background failed: {response.Error?.Message}");

        var result = response.Result!.Value;
        Assert.Equal("Backgrounded", result.GetProperty("state").GetString());

        // Verify via process.list
        var listResponse = await _bridge.SendRequestAsync("process.list",
            new { sessionManagerId = smId });
        var proc = listResponse.Result!.Value.GetProperty("processes").EnumerateArray()
            .First(p => p.GetProperty("processId").GetString() == processId);
        Assert.Equal("Backgrounded", proc.GetProperty("state").GetString());

        await _bridge.SendRequestAsync("process.kill", new { processId });
    }

    [SkippableFact]
    public async Task ProcessBackground_ThenForeground_ReplaysBufferedOutput()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(500);

        // Background the process
        var bgResponse = await _bridge.SendRequestAsync("process.background", new { processId });
        Assert.False(bgResponse.IsError, $"process.background failed: {bgResponse.Error?.Message}");

        // Send input while backgrounded -- output gets buffered on server
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("echo bg-test-marker\n");
        var inputData = Convert.ToBase64String(inputBytes);
        await _bridge.SendRequestAsync("process.input", new { processId, data = inputData });

        // Foreground: should replay buffered output. Poll for the marker instead of a fixed sleep
        // (the old bare Task.Delay(1000)+Task.Delay(500) was the known flake shape).
        var replayedOutput = "";
        var gotMarker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOutput(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.output" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("data", out var dataEl))
            {
                var bytes = Convert.FromBase64String(dataEl.GetString()!);
                replayedOutput += System.Text.Encoding.UTF8.GetString(bytes);
                if (replayedOutput.Contains("bg-test-marker")) gotMarker.TrySetResult();
            }
        }

        _bridge.NotificationReceived += OnOutput;
        try
        {
            var fgResponse = await _bridge.SendRequestAsync("process.foreground", new { processId });
            Assert.False(fgResponse.IsError, $"process.foreground failed: {fgResponse.Error?.Message}");
            Assert.Equal("Running", fgResponse.Result!.Value.GetProperty("state").GetString());

            var done = await Task.WhenAny(gotMarker.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(done == gotMarker.Task,
                $"buffered output 'bg-test-marker' did not replay after foreground; got: {replayedOutput}");
        }
        finally
        {
            _bridge.NotificationReceived -= OnOutput;
            await _bridge.SendRequestAsync("process.kill", new { processId });
        }
    }

    [SkippableFact]
    public async Task ProcessDetach_TransitionsToDetached()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(300);

        var response = await _bridge.SendRequestAsync("process.detach", new { processId });
        Assert.False(response.IsError, $"process.detach failed: {response.Error?.Message}");
        Assert.Equal("Detached", response.Result!.Value.GetProperty("state").GetString());

        // Verify via process.list
        var listResponse = await _bridge.SendRequestAsync("process.list",
            new { sessionManagerId = smId });
        var proc = listResponse.Result!.Value.GetProperty("processes").EnumerateArray()
            .First(p => p.GetProperty("processId").GetString() == processId);
        Assert.Equal("Detached", proc.GetProperty("state").GetString());

        await _bridge.SendRequestAsync("process.kill", new { processId });
    }

    [SkippableFact]
    public async Task ProcessAttach_ReattachesAfterDetach()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(500);

        // Detach
        var detachResponse = await _bridge.SendRequestAsync("process.detach", new { processId });
        Assert.False(detachResponse.IsError);

        // Send input while detached (output buffered on server)
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("echo detach-marker\n");
        var inputData = Convert.ToBase64String(inputBytes);
        await _bridge.SendRequestAsync("process.input", new { processId, data = inputData });

        // Attach with new size. Poll for the replayed marker rather than a fixed sleep (the old
        // bare Task.Delay(1000)+Task.Delay(500) was the known flake shape).
        var replayedOutput = "";
        var gotMarker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOutput(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.output" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("data", out var dataEl))
            {
                var bytes = Convert.FromBase64String(dataEl.GetString()!);
                replayedOutput += System.Text.Encoding.UTF8.GetString(bytes);
                if (replayedOutput.Contains("detach-marker")) gotMarker.TrySetResult();
            }
        }

        _bridge.NotificationReceived += OnOutput;
        try
        {
            var attachResponse = await _bridge.SendRequestAsync("process.attach",
                new { processId, cols = 100, rows = 30 });
            Assert.False(attachResponse.IsError, $"process.attach failed: {attachResponse.Error?.Message}");

            var result = attachResponse.Result!.Value;
            Assert.Equal("Running", result.GetProperty("state").GetString());
            Assert.Equal(100, result.GetProperty("cols").GetInt32());
            Assert.Equal(30, result.GetProperty("rows").GetInt32());

            var done = await Task.WhenAny(gotMarker.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(done == gotMarker.Task,
                $"buffered output 'detach-marker' did not replay after reattach; got: {replayedOutput}");
        }
        finally
        {
            _bridge.NotificationReceived -= OnOutput;
            await _bridge.SendRequestAsync("process.kill", new { processId });
        }
    }

    [SkippableFact]
    public async Task ProcessExitsWhileBackgrounded_StateBecomesExited()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        // Spawn a short-lived process
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(300);

        // Background it
        var bgResponse = await _bridge.SendRequestAsync("process.background", new { processId });
        Assert.False(bgResponse.IsError);

        // Send exit command while backgrounded
        var exitTcs = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.exited" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("exitCode", out var codeEl))
            {
                exitTcs.TrySetResult(codeEl.GetInt32());
            }
        }

        _bridge.NotificationReceived += OnExit;
        try
        {
            var inputBytes = System.Text.Encoding.UTF8.GetBytes("exit\n");
            var inputData = Convert.ToBase64String(inputBytes);
            await _bridge.SendRequestAsync("process.input", new { processId, data = inputData });

            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(exited == exitTcs.Task, "Process did not exit while backgrounded");

            // Verify state via process.list
            var listResponse = await _bridge.SendRequestAsync("process.list",
                new { sessionManagerId = smId });
            var proc = listResponse.Result!.Value.GetProperty("processes").EnumerateArray()
                .First(p => p.GetProperty("processId").GetString() == processId);
            Assert.Equal("Exited", proc.GetProperty("state").GetString());
        }
        finally
        {
            _bridge.NotificationReceived -= OnExit;
        }
    }

    [SkippableFact]
    public async Task ProcessExitsWhileDetached_DiscoverableViaList()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "bash");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        await Task.Delay(300);

        // Detach
        await _bridge.SendRequestAsync("process.detach", new { processId });

        // Kill while detached
        var exitTcs = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            if (e.Method == "process.exited" &&
                p.TryGetProperty("processId", out var pId) &&
                pId.GetString() == processId &&
                p.TryGetProperty("exitCode", out var codeEl))
            {
                exitTcs.TrySetResult(codeEl.GetInt32());
            }
        }

        _bridge.NotificationReceived += OnExit;
        try
        {
            await _bridge.SendRequestAsync("process.kill", new { processId });
            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(exited == exitTcs.Task, "Process did not exit while detached");

            // Should still be discoverable via process.list
            var listResponse = await _bridge.SendRequestAsync("process.list",
                new { sessionManagerId = smId });
            var proc = listResponse.Result!.Value.GetProperty("processes").EnumerateArray()
                .First(p => p.GetProperty("processId").GetString() == processId);
            Assert.Equal("Exited", proc.GetProperty("state").GetString());
        }
        finally
        {
            _bridge.NotificationReceived -= OnExit;
        }
    }

    [SkippableFact]
    public async Task ProcessBackground_ExitedProcess_ReturnsError()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "true");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        // Wait for exit
        var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "process.exited" && e.Params is { } p &&
                p.TryGetProperty("processId", out var pId) && pId.GetString() == processId)
                exitTcs.TrySetResult();
        }
        _bridge.NotificationReceived += OnExit;
        try { await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { _bridge.NotificationReceived -= OnExit; }

        // Attempt to background an exited process
        var response = await _bridge.SendRequestAsync("process.background", new { processId });
        Assert.True(response.IsError, "Should not be able to background an exited process");
    }

    [SkippableFact]
    public async Task ProcessForeground_ExitedProcess_ReturnsError()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawnResult = await SpawnProcessAsync(smId, command: "true");
        var processId = spawnResult.GetProperty("processId").GetString()!;

        // Wait for exit
        var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnExit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "process.exited" && e.Params is { } p &&
                p.TryGetProperty("processId", out var pId) && pId.GetString() == processId)
                exitTcs.TrySetResult();
        }
        _bridge.NotificationReceived += OnExit;
        try { await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { _bridge.NotificationReceived -= OnExit; }

        var response = await _bridge.SendRequestAsync("process.foreground", new { processId });
        Assert.True(response.IsError, "Should not be able to foreground an exited process");
    }
}
