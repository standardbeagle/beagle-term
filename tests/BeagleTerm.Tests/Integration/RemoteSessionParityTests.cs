using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// TDD tests verifying that remote sessions have feature parity with local sessions.
/// Each test targets a specific gap found in the local vs remote audit.
/// Tests are written RED-first — they fail until the corresponding RPC and wiring is implemented.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class RemoteSessionParityTests(SharedSessionServerFixture fixture)
{
    // -----------------------------------------------------------------------
    //  1. ps.getEnvironment RPC — real environment info from remote host
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Remote_GetEnvironmentInfo_ReturnsRealHome()
    {
        // Remote GetEnvironmentInfo() currently hardcodes Home="~".
        // After fix: should return a real absolute path from the remote host.
        var ctx = fixture.RemoteContext;

        // Ensure PS host is initialized
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var info = await ctx.GetEnvironmentInfoAsync();

        Assert.False(string.IsNullOrEmpty(info.Home), "Home should not be empty");
        Assert.NotEqual("~", info.Home);
        Assert.True(Path.IsPathRooted(info.Home), $"Home should be an absolute path, got: {info.Home}");
    }

    [Fact]
    public async Task Remote_GetEnvironmentInfo_ReturnsRealPlatform()
    {
        // Remote GetEnvironmentInfo() currently hardcodes Platform="Unix".
        // After fix: should return the actual OS platform from the remote.
        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var info = await ctx.GetEnvironmentInfoAsync();

        // The in-process server runs on the same machine, so platform should match
        var expectedPlatform = Environment.OSVersion.Platform.ToString();
        Assert.Equal(expectedPlatform, info.Platform);
    }

    [Fact]
    public async Task Remote_GetEnvironmentInfo_DetectsGitBranch()
    {
        // Remote GetEnvironmentInfo() currently returns GitBranch=null.
        // After fix: should detect git branch when CWD is inside a git repo.
        var ctx = fixture.RemoteContext;

        // Navigate to a known git repo (this project's root)
        var repoRoot = FindRepoRoot();
        await ctx.ExecuteAsync(
            $"Set-Location '{repoRoot}'",
            _ => { }, _ => { }, _ => { });

        var info = await ctx.GetEnvironmentInfoAsync();

        Assert.False(string.IsNullOrEmpty(info.GitBranch),
            $"GitBranch should be detected in {repoRoot}, got null/empty");
        Assert.False(string.IsNullOrEmpty(info.GitRepo),
            $"GitRepo should be detected in {repoRoot}, got null/empty");
    }

    [Fact]
    public async Task Remote_GetEnvironmentInfo_ReturnsRealUser()
    {
        // Remote GetEnvironmentInfo() uses local Environment.UserName for WSL config.
        // After fix with RPC: should return the actual user from the remote PS host.
        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var info = await ctx.GetEnvironmentInfoAsync();

        // In-process server runs on same machine, so user should match
        Assert.Equal(Environment.UserName, info.User);
    }

    [Fact]
    public async Task Remote_GetEnvironmentInfo_ReturnsRealPowerShellVersion()
    {
        // Remote GetEnvironmentInfo() hardcodes PowerShellVersion="7.4".
        // After fix: should return the actual PS version from the remote host.
        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var info = await ctx.GetEnvironmentInfoAsync();

        Assert.False(string.IsNullOrEmpty(info.PowerShellVersion));
        // Should be a real version number (not just "7.4" hardcoded)
        Assert.True(Version.TryParse(info.PowerShellVersion, out _),
            $"PowerShellVersion should be a valid version, got: {info.PowerShellVersion}");
    }

    // -----------------------------------------------------------------------
    //  2. ps.getEnvironment RPC — raw bridge-level test
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PsGetEnvironment_RPC_ReturnsAllFields()
    {
        // Verify the raw RPC returns all expected fields
        var response = await fixture.Bridge.SendRequestAsync("ps.getEnvironment", new { });

        Assert.False(response.IsError, $"ps.getEnvironment failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("user", out var userEl), "Missing 'user' field");
        Assert.True(result.TryGetProperty("hostname", out var hostEl), "Missing 'hostname' field");
        Assert.True(result.TryGetProperty("cwd", out var cwdEl), "Missing 'cwd' field");
        Assert.True(result.TryGetProperty("home", out var homeEl), "Missing 'home' field");
        Assert.True(result.TryGetProperty("platform", out var platEl), "Missing 'platform' field");
        Assert.True(result.TryGetProperty("psVersion", out var psEl), "Missing 'psVersion' field");
        Assert.True(result.TryGetProperty("repoSeq", out var seqEl) && seqEl.TryGetInt64(out _), "Missing 'repoSeq' field");

        Assert.False(string.IsNullOrEmpty(userEl.GetString()));
        Assert.False(string.IsNullOrEmpty(hostEl.GetString()));
        Assert.False(string.IsNullOrEmpty(cwdEl.GetString()));
        Assert.False(string.IsNullOrEmpty(homeEl.GetString()));
        Assert.False(string.IsNullOrEmpty(platEl.GetString()));
        Assert.False(string.IsNullOrEmpty(psEl.GetString()));
    }

    [Fact]
    public async Task PsGetEnvironment_RPC_DetectsGit()
    {
        // Navigate to a git repo first
        var repoRoot = FindRepoRoot();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotif(object? s, WorkspaceNotificationEventArgs e) { if (e.Method == "ps.complete") completeTcs.TrySetResult(); }
        fixture.Bridge.NotificationReceived += OnNotif;
        try
        {
            await fixture.Bridge.SendRequestAsync("ps.execute",
                new { command = $"Set-Location '{repoRoot}'" });
            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally { fixture.Bridge.NotificationReceived -= OnNotif; }

        var response = await fixture.Bridge.SendRequestAsync("ps.getEnvironment", new { });
        Assert.False(response.IsError);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("gitBranch", out var branchEl), "Missing 'gitBranch'");
        Assert.True(result.TryGetProperty("gitRepo", out var repoEl), "Missing 'gitRepo'");
        Assert.False(string.IsNullOrEmpty(branchEl.GetString()),
            "gitBranch should be non-empty when CWD is a git repo");
        Assert.False(string.IsNullOrEmpty(repoEl.GetString()),
            "gitRepo should be non-empty when CWD is a git repo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Remote_GetEnvironmentInfo_InALinkedWorktree_ReadsItsOwnBranch(bool relative)
    {
        using var temp = TestTempDir.Create("env-worktree");
        var top = temp.Path;
        var worktree = Directory.CreateDirectory(Path.Combine(top, "feature")).FullName;
        var gitDir = Directory.CreateDirectory(Path.Combine(top, "main", ".git", "worktrees", "feature")).FullName;
        File.WriteAllText(Path.Combine(top, "main", ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), "ref: refs/heads/topic/x\n");
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {(relative ? Path.GetRelativePath(worktree, gitDir) : gitDir)}\n");

        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync($"Set-Location '{worktree}'", _ => { }, _ => { }, _ => { });
        var info = await ctx.GetEnvironmentInfoAsync();
        await ctx.ExecuteAsync($"Set-Location '{TestTemp.Root}'", _ => { }, _ => { }, _ => { });

        Assert.Equal("topic/x", info.GitBranch);
        Assert.Equal("feature", info.GitRepo);
    }

    // -----------------------------------------------------------------------
    //  3. Environment variables — get/set/delete via remote
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PsGetEnvVars_RPC_ReturnsDictionary()
    {
        var response = await fixture.Bridge.SendRequestAsync("ps.getEnvVars", new { });

        Assert.False(response.IsError, $"ps.getEnvVars failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("variables", out var varsEl), "Missing 'variables'");
        Assert.Equal(JsonValueKind.Object, varsEl.ValueKind);

        // Should have at least PATH
        Assert.True(varsEl.TryGetProperty("PATH", out _) || varsEl.TryGetProperty("Path", out _),
            "Environment variables should include PATH");
    }

    [Fact]
    public async Task PsSetEnvVar_RPC_SetsAndReturnsSuccess()
    {
        var testName = $"BEAGLE_TEST_{Guid.NewGuid():N}".Substring(0, 30);
        var testValue = "test-value-123";

        var response = await fixture.Bridge.SendRequestAsync("ps.setEnvVar",
            new { name = testName, value = testValue });

        Assert.False(response.IsError, $"ps.setEnvVar failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("success", out var successEl));
        Assert.True(successEl.GetBoolean());

        // Verify it was actually set by reading back
        var getResponse = await fixture.Bridge.SendRequestAsync("ps.getEnvVars", new { });
        var vars = getResponse.Result!.Value.GetProperty("variables");
        Assert.True(vars.TryGetProperty(testName, out var valEl),
            $"Expected to find {testName} in environment variables after setting it");
        Assert.Equal(testValue, valEl.GetString());

        // Cleanup
        await fixture.Bridge.SendRequestAsync("ps.deleteEnvVar", new { name = testName });
    }

    [Fact]
    public async Task PsDeleteEnvVar_RPC_RemovesVariable()
    {
        var testName = $"BEAGLE_TEST_{Guid.NewGuid():N}".Substring(0, 30);

        // Set first
        await fixture.Bridge.SendRequestAsync("ps.setEnvVar",
            new { name = testName, value = "to-delete" });

        // Delete
        var response = await fixture.Bridge.SendRequestAsync("ps.deleteEnvVar",
            new { name = testName });

        Assert.False(response.IsError, $"ps.deleteEnvVar failed: {response.Error?.Message}");
        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("success", out var successEl));
        Assert.True(successEl.GetBoolean());

        // Verify removed
        var getResponse = await fixture.Bridge.SendRequestAsync("ps.getEnvVars", new { });
        var vars = getResponse.Result!.Value.GetProperty("variables");
        Assert.False(vars.TryGetProperty(testName, out _),
            $"Expected {testName} to be removed after deletion");
    }

    // -----------------------------------------------------------------------
    //  4. History via remote
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PsGetHistory_RPC_ReturnsHistory()
    {
        // Execute some commands first to populate history
        await RunRemoteCommand("Write-Output 'history-test-1'");
        await RunRemoteCommand("Write-Output 'history-test-2'");

        var response = await fixture.Bridge.SendRequestAsync("ps.getHistory", new { });

        Assert.False(response.IsError, $"ps.getHistory failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("entries", out var entriesEl), "Missing 'entries'");
        Assert.Equal(JsonValueKind.Array, entriesEl.ValueKind);
        // Should have at least the commands we just ran
        Assert.True(entriesEl.GetArrayLength() >= 2,
            $"Expected at least 2 history entries, got {entriesEl.GetArrayLength()}");
    }

    [Fact]
    public async Task Remote_GetHistory_ReturnsNonEmpty()
    {
        // BridgeSessionContext.GetHistory() currently returns [].
        // After fix: should return actual history from the remote PS host.
        var ctx = fixture.RemoteContext;

        // Run some commands to populate history
        await ctx.ExecuteAsync("Write-Output 'hist-a'", _ => { }, _ => { }, _ => { });
        await ctx.ExecuteAsync("Write-Output 'hist-b'", _ => { }, _ => { }, _ => { });

        var history = await ctx.GetHistoryAsync();

        Assert.NotEmpty(history);
    }

    // -----------------------------------------------------------------------
    //  5. CWD sync — the fix we already made, verify it works end-to-end
    // -----------------------------------------------------------------------

    [Fact]
    public async Task PsExecute_WithCwd_RunsInCorrectDirectory()
    {
        // Send ps.execute with a cwd param — the server should cd there first
        // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
        // PowerShell moves along with the runspace is never a folder deleted under a later test.
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var completeTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new List<string>();

        void OnNotif(object? s, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            switch (e.Method)
            {
                case "ps.output":
                    if (p.TryGetProperty("output", out var outEl) &&
                        outEl.TryGetProperty("content", out var contentEl))
                        outputs.Add(contentEl.GetString() ?? "");
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult(p.Clone());
                    break;
            }
        }

        fixture.Bridge.NotificationReceived += OnNotif;
        try
        {
            var response = await fixture.Bridge.SendRequestAsync("ps.execute",
                new { command = "(Get-Location).Path", cwd = tempDir });
            Assert.False(response.IsError);

            var complete = await completeTcs.Task.WaitAsync(TestTimeouts.Hang);

            // The output should be the temp directory
            Assert.Contains(outputs, o => o.Contains(tempDir, StringComparison.OrdinalIgnoreCase));

            // The cwd in ps.complete should also reflect it
            Assert.True(complete.TryGetProperty("cwd", out var cwdEl));
            Assert.Equal(tempDir, cwdEl.GetString());
        }
        finally
        {
            fixture.Bridge.NotificationReceived -= OnNotif;
        }
    }

    // -----------------------------------------------------------------------
    //  6. Environment variables via BridgeSessionContext (ISessionContext level)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Remote_GetEnvironmentVariables_ReturnsPopulatedDictionary()
    {
        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var envVars = await ctx.EnvironmentVariables.GetEnvironmentVariablesAsync();

        Assert.NotNull(envVars);
        Assert.NotEmpty(envVars);
        // Should include PATH at minimum
        Assert.True(
            envVars.ContainsKey("PATH") || envVars.ContainsKey("Path"),
            "Environment variables should include PATH");
    }

    [Fact]
    public async Task Remote_SetEnvironmentVariable_RoundTrips()
    {
        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var testName = $"BEAGLE_CTX_{Guid.NewGuid():N}".Substring(0, 30);
        var testValue = "round-trip-value";

        var setResult = await ctx.EnvironmentVariables.SetEnvironmentVariableAsync(testName, testValue);
        Assert.True(setResult, "SetEnvironmentVariable should return true");

        var envVars = await ctx.EnvironmentVariables.GetEnvironmentVariablesAsync();
        Assert.True(envVars.ContainsKey(testName),
            $"Expected {testName} in environment after setting it");
        Assert.Equal(testValue, envVars[testName]);

        // Cleanup
        await ctx.EnvironmentVariables.DeleteEnvironmentVariableAsync(testName);
    }

    [Fact]
    public async Task Remote_DeleteEnvironmentVariable_Removes()
    {
        var ctx = fixture.RemoteContext;
        await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

        var testName = $"BEAGLE_DEL_{Guid.NewGuid():N}".Substring(0, 30);
        await ctx.EnvironmentVariables.SetEnvironmentVariableAsync(testName, "to-delete");

        var deleteResult = await ctx.EnvironmentVariables.DeleteEnvironmentVariableAsync(testName);
        Assert.True(deleteResult, "DeleteEnvironmentVariable should return true");

        var envVars = await ctx.EnvironmentVariables.GetEnvironmentVariablesAsync();
        Assert.False(envVars.ContainsKey(testName),
            $"Expected {testName} to be removed after deletion");
    }

    // -----------------------------------------------------------------------
    //  Helpers
    // -----------------------------------------------------------------------

    private async Task RunRemoteCommand(string command)
    {
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotif(object? s, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.complete") completeTcs.TrySetResult();
        }
        fixture.Bridge.NotificationReceived += OnNotif;
        try
        {
            await fixture.Bridge.SendRequestAsync("ps.execute", new { command });
            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            fixture.Bridge.NotificationReceived -= OnNotif;
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (Path.Exists(Path.Combine(dir, ".git"))) // a file in a linked worktree
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        // Fallback — use the working directory
        return Directory.GetCurrentDirectory();
    }
}
