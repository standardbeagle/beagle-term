using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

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

    // Subscribed for the whole test, BEFORE any process.spawn: the spawn reply is written before
    // the child is read, so a short-lived child's process.exited (and output) can arrive before a
    // test that subscribed after its spawn await ever gets to subscribe.
    private ProcessNotificationRecorder _events = null!;

    private static readonly TimeSpan ExitBudget = TestTimeouts.Hang;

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
        _events = new ProcessNotificationRecorder(_bridge);
    }

    public async Task DisposeAsync()
    {
        _events?.Dispose();
        await _server.DisposeAsync();
    }

    /// <summary>
    /// Opens a session manager the way the GUI does (sm.connect) and returns its id for use in
    /// process.spawn. ps.execute under an invented id used to build one as a side effect; a named
    /// manager must now exist before ps.* will address it.
    /// </summary>
    private async Task<string> CreateSessionManagerAsync()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = $"test-sm-{Guid.NewGuid():N}" });
        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        return response.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    /// <summary>A command line its desktop could not keep is refused at the start, not found missing after a reload.</summary>
    [Fact]
    public async Task Spawn_ACommandLineOverTheLimit_IsRefusedAtOnce()
    {
        var half = new string('A', LaunchLimits.MaxCommandLineChars / 2);

        var reply = await _bridge.SendRequestAsync("process.spawn",
            new { sessionManagerId = await CreateSessionManagerAsync(), command = "x", args = new[] { half, half } });

        Assert.True(reply.IsError);
        Assert.Equal("command-too-long", reply.Error!.Data!.Value.GetProperty("reason").GetString());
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

    [Theory]
    [InlineData("relative/dir")]
    [InlineData("/definitely/not/a/real/dir-6f1c")]
    [InlineData("C:\\definitely\\not\\real-6f1c")]
    public async Task ProcessSpawn_WithABadCwd_IsRefused_BeforeAnythingStarts(string cwd)
    {
        var smId = await CreateSessionManagerAsync();

        var response = await _bridge.SendRequestAsync("process.spawn",
            new { sessionManagerId = smId, command = "bash", cols = 80, rows = 24, cwd });

        Assert.True(response.IsError);
        Assert.Contains("cwd", response.Error!.Message);
    }

    [SkippableFact]
    public async Task ProcessSpawn_WithACwd_StartsThere_AndTheOperationRecordsIt()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        using var temp = TestTempDir.Create("spawn-cwd");
        var dir = temp.Path;
        // Wide enough for any temp root: the tail is the screen's text, and at 80 columns a CI runner's path wrapped.
        var spawned = await _bridge.SendRequestAsync("process.spawn", new
        {
            sessionManagerId = smId, command = "bash", args = new[] { "-c", "pwd" }, cols = 1000, rows = 24, cwd = dir
        });
        Assert.False(spawned.IsError, spawned.Error?.Message);
        var processId = spawned.Result!.Value.GetProperty("processId").GetString();
        // The reply says what was started and where: that is what the GUI records for a
        // restart, so nothing has to be guessed from the session's cwd after the fact.
        Assert.Equal("bash", spawned.Result!.Value.GetProperty("command").GetString());
        Assert.Equal(new[] { "-c", "pwd" },
            spawned.Result!.Value.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.Equal(dir, spawned.Result!.Value.GetProperty("cwd").GetString());

        var waited = await _bridge.SendRequestAsync("operation.wait",
            new { operationId = "op-" + processId, timeoutMs = 20_000 });

        var result = waited.Result!.Value;
        Assert.True(result.GetProperty("done").GetBoolean());
        Assert.Contains(Path.GetFileName(dir), result.GetProperty("tail").GetString());
    }

    [SkippableFact]
    public async Task ProcessSpawn_ReplyNamesTheRepository_TheProgramStartedIn()
    {
        // A tile launched straight into a directory is grouped by where IT runs; no shell may ever
        // have reported that repository, so the spawn reply is the only place the GUI can learn it.
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        using var temp = TestTempDir.Create("spawn-repo");
        var repo = temp.Path;
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/feature-x\n");
        File.WriteAllText(Path.Combine(repo, ".git", "config"),
            "[remote \"origin\"]\n\turl = git@github.com:acme/spawn-repo.git\n");
        var inside = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName;

        var spawned = await _bridge.SendRequestAsync("process.spawn", new
        {
            sessionManagerId = smId, command = "bash", args = new[] { "-c", "true" }, cols = 80, rows = 24, cwd = inside
        });
        Assert.False(spawned.IsError, spawned.Error?.Message);

        var identity = spawned.Result!.Value.GetProperty("repo");
        Assert.Equal("repo", identity.GetProperty("state").GetString());
        Assert.Equal("feature-x", identity.GetProperty("branch").GetString());
        Assert.Equal("github.com/acme/spawn-repo", identity.GetProperty("originUrl").GetString());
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
        // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
        // PowerShell moves along with the runspace is never a folder deleted under a later test.
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);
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
            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);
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
        var processId = spawnResult.GetProperty("processId").GetString()!;

        // _events was subscribed before the spawn, so a pwd that already exited is still seen.
        await _events.WaitForOutputAsync(processId, tempDir, ExitBudget);
        await _events.WaitForExitAsync(processId, ExitBudget);
    }

    [Fact]
    public async Task ProcessExited_CarriesTheDaemonsOutcome_AFailingExitIsAVerdictNotAnAlarm()
    {
        var smId = await CreateSessionManagerAsync();
        var (command, args) = OperatingSystem.IsWindows()
            ? ("pwsh", new[] { "-NoProfile", "-Command", "exit 3" })
            : ("sh", new[] { "-c", "exit 3" });
        var spawnResult = await SpawnProcessAsync(smId, command: command, args: args);
        var processId = spawnResult.GetProperty("processId").GetString()!;

        Assert.Equal(3, await _events.WaitForExitAsync(processId, ExitBudget));
        var outcome = Assert.NotNull(_events.Outcome(processId));
        // A program that ran and exited non-zero delivered its result: failing tests are a finding, not a failed terminal.
        Assert.Equal("failed-verdict", outcome.GetProperty("outcome").GetString());
        Assert.Equal("exit-3", outcome.GetProperty("cause").GetString());
        Assert.False(outcome.GetProperty("alerts").GetBoolean());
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

        // printenv exits in milliseconds; _events was subscribed before the spawn.
        await _events.WaitForOutputAsync(processId, "BEAGLE_SPAWN_TEST=from-session-manager", ExitBudget);
        await _events.WaitForExitAsync(processId, ExitBudget);
    }

    [SkippableFact]
    public async Task Spawn_FromATemplate_RunsItsArgv_WithTheTaskAsOneArgument_AndTheTemplateEnv()
    {
        SkipIfNoUnixShell();
        var dir = _server.Server.TemplatesDirectoryForTest;
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "echoer.kdl"),
            "description \"prints its task\"\ncommand \"sh\" \"-c\" \"printf '<%s|%s>' \\\"$1\\\" \\\"$TPL_MARK\\\"\" \"sh\" \"{task}\"\nenv \"TPL_MARK\" \"marked\"\n");
        var smId = await CreateSessionManagerAsync();

        var reply = await _bridge.SendRequestAsync("process.spawn", new Dictionary<string, object>
        {
            ["sessionManagerId"] = smId, ["template"] = "echoer", ["task"] = "a b \"c\" $(echo x) {role}",
            ["cols"] = 120, ["rows"] = 24,
        });
        Assert.False(reply.IsError, $"process.spawn failed: {reply.Error?.Message}");
        var result = reply.Result!.Value;
        Assert.Equal("echoer", result.GetProperty("template").GetString());
        Assert.Equal("sh", result.GetProperty("command").GetString());
        var processId = result.GetProperty("processId").GetString()!;
        await _events.WaitForOutputAsync(processId, "<a b \"c\" $(echo x) {role}|marked>", ExitBudget);
        await _events.WaitForExitAsync(processId, ExitBudget);

        var missing = await _bridge.SendRequestAsync("process.spawn", new Dictionary<string, object>
        {
            ["sessionManagerId"] = smId, ["template"] = "nope", ["cols"] = 80, ["rows"] = 24,
        });
        Assert.True(missing.IsError);
        Assert.Contains("No template named 'nope'", missing.Error!.Message);

        var both = await _bridge.SendRequestAsync("process.spawn", new Dictionary<string, object>
        {
            ["sessionManagerId"] = smId, ["template"] = "echoer", ["command"] = "bash", ["cols"] = 80, ["rows"] = 24,
        });
        Assert.True(both.IsError);
    }

    [SkippableFact]
    public async Task Spawn_Env_PassesBeagleVariablesAndRefusesOthers()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();

        var ok = await _bridge.SendRequestAsync("process.spawn", new Dictionary<string, object>
        {
            ["sessionManagerId"] = smId, ["command"] = "printenv", ["cols"] = 80, ["rows"] = 24,
            ["env"] = new Dictionary<string, string> { ["BEAGLE_REPORT_TO"] = "parent-xyz" }
        });
        Assert.False(ok.IsError, $"process.spawn failed: {ok.Error?.Message}");
        var processId = ok.Result!.Value.GetProperty("processId").GetString()!;
        await _events.WaitForOutputAsync(processId, "BEAGLE_REPORT_TO=parent-xyz", ExitBudget);
        await _events.WaitForExitAsync(processId, ExitBudget);

        foreach (var name in new[] { "LD_PRELOAD", "PATH", "BEAGLE_PROCESS_ID" })
        {
            var bad = await _bridge.SendRequestAsync("process.spawn", new Dictionary<string, object>
            {
                ["sessionManagerId"] = smId, ["command"] = "printenv", ["cols"] = 80, ["rows"] = 24,
                ["env"] = new Dictionary<string, string> { [name] = "x" }
            });
            Assert.True(bad.IsError, $"{name} must be refused");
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
            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TestTimeouts.Hang));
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

        try
        {
            // Send "echo hello-from-input\n" as base64. The PTY line discipline buffers it until
            // bash reads, so there is no need to wait for bash to start first.
            var inputBytes = System.Text.Encoding.UTF8.GetBytes("echo hello-from-input\n");
            var inputData = Convert.ToBase64String(inputBytes);
            var inputResponse = await _bridge.SendRequestAsync("process.input",
                new { processId, data = inputData });
            Assert.False(inputResponse.IsError, $"process.input failed: {inputResponse.Error?.Message}");

            // Poll for the echo rather than a fixed sleep (the old Task.Delay(1000) flake shape).
            await _events.WaitForOutputAsync(processId, "hello-from-input", ExitBudget);
        }
        finally
        {
            await _bridge.SendRequestAsync("process.kill", new { processId });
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

        // 'true' can exit before the spawn await resumes; _events was subscribed before the spawn.
        var exitCode = await _events.WaitForExitAsync(processId, ExitBudget);
        Assert.Equal(0, exitCode);
    }

    /// <summary>What a script waiting on the run reads: a program a signal ended never counts as passed.</summary>
    [SkippableTheory]
    [InlineData("KILL", 137)]
    [InlineData("TERM", 143)]
    [InlineData("HUP", 129)]
    public async Task AProgramEndedByASignal_IsNotRecordedAsPassed(string signal, int code)
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawned = await SpawnProcessAsync(smId, "sh", ["-c", $"kill -{signal} $$"]);
        var processId = spawned.GetProperty("processId").GetString()!;

        Assert.Equal(code, await _events.WaitForExitAsync(processId, ExitBudget));

        var op = (await _bridge.SendRequestAsync("operation.get", new { operationId = "op-" + processId })).Result!.Value;
        Assert.Equal("exited", op.GetProperty("state").GetString());
        Assert.Equal(code, op.GetProperty("exitCode").GetInt32());
        Assert.NotEqual("passed", op.GetProperty("outcome").GetProperty("outcome").GetString());
    }

    [SkippableFact]
    public async Task ACancelledOperation_HasNoExitCodeZero()
    {
        SkipIfNoUnixShell();
        var smId = await CreateSessionManagerAsync();
        var spawned = await SpawnProcessAsync(smId, "sleep", ["600"]);
        var processId = spawned.GetProperty("processId").GetString()!;

        await _bridge.SendRequestAsync("operation.cancel", new { operationId = "op-" + processId });
        await _events.WaitForExitAsync(processId, ExitBudget);

        var op = (await _bridge.SendRequestAsync("operation.get", new { operationId = "op-" + processId })).Result!.Value;
        Assert.Equal("cancelled", op.GetProperty("state").GetString());
        Assert.NotEqual(0, op.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task ProcessSpawn_MissingSessionManagerId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("process.spawn",
            new { command = "bash", cols = 80, rows = 24 });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    /// <summary>
    /// <c>/ssh box cmd</c> on a host with no ssh client: the spawn fails and nothing is started. Falling back to
    /// the host's own shell here would run the far host's command on this one.
    /// </summary>
    [Fact]
    public async Task ProcessSpawn_AProgramThatIsNotInstalled_Fails_AndStartsNothing()
    {
        var smId = await CreateSessionManagerAsync();
        using var temp = TestTempDir.Create("ssh-missing");
        var marker = temp.File("ran");

        var response = await _bridge.SendRequestAsync("process.spawn", new
        {
            sessionManagerId = smId,
            command = "ssh-client-that-is-not-installed",
            args = new[] { "-t", "--", "box", $"echo ran > '{marker}'" },
            cols = 80,
            rows = 24,
        });

        Assert.True(response.IsError, response.Result?.GetRawText());
        var list = await _bridge.SendRequestAsync("process.list", new { sessionManagerId = smId });
        Assert.DoesNotContain("ssh-client-that-is-not-installed", list.Result?.GetRawText() ?? "");
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ProcessSpawn_InvalidSessionManagerId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("process.spawn",
            new { sessionManagerId = "nonexistent", command = "bash", cols = 80, rows = 24 });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
        // As sm.exec: the manager it does not know, with its own instance id — what the GUI reads
        // as "the daemon restarted" (session-manager-gone) so an inline terminal rebinds and resends.
        var data = response.Error.Data!.Value;
        Assert.Equal("nonexistent", data.GetProperty("sessionManagerId").GetString());
        Assert.False(string.IsNullOrEmpty(data.GetProperty("daemonInstanceId").GetString()));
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

        // Spawn a short-lived process and wait for it to exit (recorded from before the spawn)
        var spawnResult = await SpawnProcessAsync(smId, command: "true");
        var processId = spawnResult.GetProperty("processId").GetString()!;
        await _events.WaitForExitAsync(processId, ExitBudget);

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
        await _events.WaitForExitAsync(processId, ExitBudget);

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

            var done = await Task.WhenAny(gotMarker.Task, Task.Delay(TestTimeouts.Hang));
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

            var done = await Task.WhenAny(gotMarker.Task, Task.Delay(TestTimeouts.Hang));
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
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("exit\n");
        var inputData = Convert.ToBase64String(inputBytes);
        var inputResponse = await _bridge.SendRequestAsync("process.input", new { processId, data = inputData });
        Assert.False(inputResponse.IsError, $"process.input failed: {inputResponse.Error?.Message}");

        // The exit plumbing (reap -> read-loop drain -> OnProcessExited -> notification) takes
        // several seconds under a loaded Linux-tier run, and the old 10s budget sat right on top of
        // it. Poll process.list for Exited (the state the test is about) with a generous bound,
        // accepting the notification as an equally good signal.
        var deadline = DateTime.UtcNow + ExitBudget;
        string? state = null;
        while (DateTime.UtcNow < deadline)
        {
            var listResponse = await _bridge.SendRequestAsync("process.list",
                new { sessionManagerId = smId });
            Assert.False(listResponse.IsError, $"process.list failed: {listResponse.Error?.Message}");
            var proc = listResponse.Result!.Value.GetProperty("processes").EnumerateArray()
                .First(p => p.GetProperty("processId").GetString() == processId);
            state = proc.GetProperty("state").GetString();
            if (state == "Exited") break;
            await Task.Delay(250);
        }
        Assert.True(state == "Exited",
            $"Process did not reach Exited while backgrounded within {ExitBudget.TotalSeconds:0}s " +
            $"(last state: {state}; process.exited seen: {_events.HasExited(processId)})");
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
            var exited = await Task.WhenAny(exitTcs.Task, Task.Delay(TestTimeouts.Hang));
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
        await _events.WaitForExitAsync(processId, ExitBudget);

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
        await _events.WaitForExitAsync(processId, ExitBudget);

        var response = await _bridge.SendRequestAsync("process.foreground", new { processId });
        Assert.True(response.IsError, "Should not be able to foreground an exited process");
    }
}
