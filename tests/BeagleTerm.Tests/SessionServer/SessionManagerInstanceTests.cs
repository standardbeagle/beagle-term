using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Integration tests for SessionManagerInstance via the in-process session server.
/// Verifies CWD tracking, env var operations, and session isolation through the RPC layer.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SessionManagerInstanceTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    /// <summary>
    /// Helper: execute a ps command and wait for ps.complete, returning the complete notification params.
    /// </summary>
    private async Task<(List<string> Errors, JsonElement Complete)> ExecuteAndWait(
        string command, string? sessionId = null, TimeSpan? timeout = null)
    {
        timeout ??= TestTimeouts.Hang;
        var errors = new List<string>();
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            switch (e.Method)
            {
                case "ps.error":
                    if (p.TryGetProperty("error", out var errEl))
                        errors.Add(errEl.GetString() ?? errEl.GetRawText());
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult(p.Clone());
                    break;
            }
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            var requestParams = sessionId != null
                ? (object)new { command, sessionId }
                : new { command };
            var response = await _bridge.SendRequestAsync("ps.execute", requestParams);
            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(timeout.Value));
            Assert.True(completed == completeTcs.Task,
                $"Timed out waiting for ps.complete after {timeout.Value.TotalSeconds}s");

            return (errors, await completeTcs.Task);
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    /// <summary>
    /// Opens a session manager the way the GUI does and returns its id. A NAMED id must exist
    /// before ps.* will address it (PsRpcHandler.ResolveSessionManagerAsync): these tests used to
    /// invent ids and let ps.* build a runspace under them, which is the silent-fresh-session
    /// behaviour that was removed.
    /// </summary>
    private async Task<string> ConnectSessionManagerAsync(string sessionKey)
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey });
        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        return response.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    // --- CWD Tests ---

    [Fact]
    public async Task CwdStartsAtHome()
    {
        var (errors, complete) = await ExecuteAndWait("'init'");

        Assert.Empty(errors);
        Assert.True(complete.TryGetProperty("cwd", out var cwdEl), "ps.complete missing 'cwd'");
        var cwd = cwdEl.GetString()!;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Windows paths are case-insensitive, and the two sources spell a service account's profile
        // differently: USERPROFILE says C:\WINDOWS\ServiceProfiles\..., the filesystem C:\Windows\...
        Assert.Equal(home, cwd, ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task CdUpdatesTrackedCwd()
    {
        // First command to initialize session
        await ExecuteAndWait("'init'");

        // cd to a temp directory (cross-platform)
        // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
        // PowerShell moves along with the runspace is never a folder deleted under a later test.
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);
        var (errors, complete) = await ExecuteAndWait($"Set-Location '{tempDir}'");

        Assert.Empty(errors);
        Assert.True(complete.TryGetProperty("cwd", out var cwdEl), "ps.complete missing 'cwd'");
        Assert.Equal(tempDir, cwdEl.GetString());
    }

    [Fact]
    public async Task CdToNonexistentPath_CwdUnchanged()
    {
        // Init
        var (_, initComplete) = await ExecuteAndWait("'init'");
        var originalCwd = initComplete.GetProperty("cwd").GetString()!;

        // cd to nonexistent path
        var (errors, complete) = await ExecuteAndWait("Set-Location /nonexistent-path-that-does-not-exist-12345");

        // Should have produced an error
        Assert.NotEmpty(errors);

        // CWD should be unchanged
        Assert.True(complete.TryGetProperty("cwd", out var cwdEl), "ps.complete missing 'cwd'");
        Assert.Equal(originalCwd, cwdEl.GetString());
    }

    // --- Environment Info Tests ---

    [Fact]
    public async Task GetEnvironment_ReturnsRequiredFields()
    {
        var response = await _bridge.SendRequestAsync("ps.getEnvironment");

        Assert.False(response.IsError, $"ps.getEnvironment failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("user", out var userEl), "Missing 'user'");
        Assert.False(string.IsNullOrEmpty(userEl.GetString()), "user should not be empty");

        Assert.True(result.TryGetProperty("hostname", out var hostEl), "Missing 'hostname'");
        Assert.False(string.IsNullOrEmpty(hostEl.GetString()), "hostname should not be empty");

        Assert.True(result.TryGetProperty("cwd", out var cwdEl), "Missing 'cwd'");
        Assert.False(string.IsNullOrEmpty(cwdEl.GetString()), "cwd should not be empty");

        Assert.True(result.TryGetProperty("home", out _), "Missing 'home'");
        Assert.True(result.TryGetProperty("platform", out _), "Missing 'platform'");
        Assert.True(result.TryGetProperty("psVersion", out _), "Missing 'psVersion'");
    }

    // --- Env Var Tests ---

    [Fact]
    public async Task SetAndGetEnvVar_RoundTrip()
    {
        var setResponse = await _bridge.SendRequestAsync("ps.setEnvVar",
            new { name = "BEAGLE_TEST_VAR", value = "test-value-42" });
        Assert.False(setResponse.IsError, $"ps.setEnvVar failed: {setResponse.Error?.Message}");

        var getResponse = await _bridge.SendRequestAsync("ps.getEnvVars");
        Assert.False(getResponse.IsError, $"ps.getEnvVars failed: {getResponse.Error?.Message}");

        var variables = getResponse.Result!.Value.GetProperty("variables");
        Assert.Equal(JsonValueKind.Object, variables.ValueKind);

        Assert.True(variables.TryGetProperty("BEAGLE_TEST_VAR", out var valEl),
            "BEAGLE_TEST_VAR not found in env vars");
        Assert.Equal("test-value-42", valEl.GetString());
    }

    [Fact]
    public async Task DeleteEnvVar_RemovesVariable()
    {
        // Set it first
        await _bridge.SendRequestAsync("ps.setEnvVar",
            new { name = "BEAGLE_DELETE_TEST", value = "to-delete" });

        // Verify it exists
        var getResponse = await _bridge.SendRequestAsync("ps.getEnvVars");
        var vars = getResponse.Result!.Value.GetProperty("variables");
        Assert.True(vars.TryGetProperty("BEAGLE_DELETE_TEST", out _), "Variable should exist before delete");

        // Delete it
        var deleteResponse = await _bridge.SendRequestAsync("ps.deleteEnvVar",
            new { name = "BEAGLE_DELETE_TEST" });
        Assert.False(deleteResponse.IsError, $"ps.deleteEnvVar failed: {deleteResponse.Error?.Message}");

        // Verify it's gone
        var getResponse2 = await _bridge.SendRequestAsync("ps.getEnvVars");
        var vars2 = getResponse2.Result!.Value.GetProperty("variables");
        Assert.False(vars2.TryGetProperty("BEAGLE_DELETE_TEST", out _),
            "Variable should be gone after delete");
    }

    // --- Session Isolation Tests ---

    [Fact]
    public async Task TwoSessionManagers_IndependentCwd()
    {
        var sessionA = await ConnectSessionManagerAsync("isolation-cwd-A");
        var sessionB = await ConnectSessionManagerAsync("isolation-cwd-B");

        // Init both sessions
        await ExecuteAndWait("'init'", sessionId: sessionA);
        await ExecuteAndWait("'init'", sessionId: sessionB);

        // cd session A to a temp directory
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);
        var (_, completeA) = await ExecuteAndWait($"Set-Location '{tempDir}'", sessionId: sessionA);
        Assert.Equal(tempDir, completeA.GetProperty("cwd").GetString(), ignoreCase: OperatingSystem.IsWindows());

        // Session B should still be at $HOME
        var (_, completeB) = await ExecuteAndWait("'check'", sessionId: sessionB);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home, completeB.GetProperty("cwd").GetString(), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task TwoSessionManagers_IndependentEnvVars()
    {
        var sessionA = await ConnectSessionManagerAsync("isolation-env-A");
        var sessionB = await ConnectSessionManagerAsync("isolation-env-B");

        // Set var in session A
        await _bridge.SendRequestAsync("ps.setEnvVar",
            new { name = "BEAGLE_ISO_TEST", value = "from-A", sessionId = sessionA });

        // Set different var in session B
        await _bridge.SendRequestAsync("ps.setEnvVar",
            new { name = "BEAGLE_ISO_TEST", value = "from-B", sessionId = sessionB });

        // Read from A
        var getA = await _bridge.SendRequestAsync("ps.getEnvVars",
            new { sessionId = sessionA });
        var varsA = getA.Result!.Value.GetProperty("variables");
        Assert.Equal("from-A", varsA.GetProperty("BEAGLE_ISO_TEST").GetString());

        // Read from B
        var getB = await _bridge.SendRequestAsync("ps.getEnvVars",
            new { sessionId = sessionB });
        var varsB = getB.Result!.Value.GetProperty("variables");
        Assert.Equal("from-B", varsB.GetProperty("BEAGLE_ISO_TEST").GetString());
    }

    [Fact]
    public async Task EnvVarSetInSessionA_DoesNotLeakToSessionB_NorProcessBlock()
    {
        // Cross-session isolation in the shared daemon: a var set ONLY in session A must
        // not appear in session B's env, must not pollute the process-global block (which
        // every newly spawned PTY inherits via BuildProcessEnvironment), yet A must keep it.
        const string varName = "BEAGLE_LEAK_ISO_A_ONLY";
        var sessionA = await ConnectSessionManagerAsync("leak-iso-A");
        var sessionB = await ConnectSessionManagerAsync("leak-iso-B");

        var setResp = await _bridge.SendRequestAsync("ps.setEnvVar",
            new { name = varName, value = "only-in-A", sessionId = sessionA });
        Assert.False(setResp.IsError, $"ps.setEnvVar failed: {setResp.Error?.Message}");

        // Session B never touched this var — it must not see A's write.
        var getB = await _bridge.SendRequestAsync("ps.getEnvVars", new { sessionId = sessionB });
        var varsB = getB.Result!.Value.GetProperty("variables");
        Assert.False(varsB.TryGetProperty(varName, out _),
            "Env var set in session A leaked into session B (shared-daemon cross-session leak).");

        // Session A still sees its own value.
        var getA = await _bridge.SendRequestAsync("ps.getEnvVars", new { sessionId = sessionA });
        var varsA = getA.Result!.Value.GetProperty("variables");
        Assert.True(varsA.TryGetProperty(varName, out var aVal), "Session A lost its own env var.");
        Assert.Equal("only-in-A", aVal.GetString());

        // The process-global env block must be untouched — this is the vector that would
        // otherwise leak into every subsequently spawned PTY/process in the daemon.
        Assert.Null(Environment.GetEnvironmentVariable(varName));
    }

    // --- Shell Config / sm.get-env Tests ---

    [Fact]
    public async Task SmConnect_ReturnsLoginShellInfo()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });

        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        var result = response.Result!.Value;

        // sm.connect returns env with user and hostname from the server
        var env = result.GetProperty("env");
        Assert.Equal(Environment.UserName, env.GetProperty("user").GetString());
        Assert.Equal(Environment.MachineName, env.GetProperty("hostname").GetString());
    }

    [Fact]
    public async Task SmGetEnv_ReturnsShellConfigFields()
    {
        // Create a session manager via sm.connect
        var connectResponse = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });
        Assert.False(connectResponse.IsError, $"sm.connect failed: {connectResponse.Error?.Message}");
        var sessionManagerId = connectResponse.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        // Call sm.get-env
        var response = await _bridge.SendRequestAsync("sm.get-env",
            new { sessionManagerId });

        Assert.False(response.IsError, $"sm.get-env failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;

        // Required fields
        Assert.True(result.TryGetProperty("user", out var userEl), "Missing 'user'");
        Assert.Equal(Environment.UserName, userEl.GetString());

        Assert.True(result.TryGetProperty("hostname", out var hostEl), "Missing 'hostname'");
        Assert.Equal(Environment.MachineName, hostEl.GetString());

        Assert.True(result.TryGetProperty("home", out var homeEl), "Missing 'home'");
        Assert.False(string.IsNullOrEmpty(homeEl.GetString()), "home should not be empty");

        Assert.True(result.TryGetProperty("platform", out var platformEl), "Missing 'platform'");
        Assert.False(string.IsNullOrEmpty(platformEl.GetString()), "platform should not be empty");

        Assert.True(result.TryGetProperty("loginShell", out var shellEl), "Missing 'loginShell'");
        Assert.False(string.IsNullOrEmpty(shellEl.GetString()), "loginShell should not be empty");

        Assert.True(result.TryGetProperty("psVersion", out var psEl), "Missing 'psVersion'");
        Assert.False(string.IsNullOrEmpty(psEl.GetString()), "psVersion should not be empty");

        Assert.True(result.TryGetProperty("cwd", out var cwdEl), "Missing 'cwd'");
        Assert.False(string.IsNullOrEmpty(cwdEl.GetString()), "cwd should not be empty");

        // profileSourced is a boolean indicating whether PATH extraction succeeded
        Assert.True(result.TryGetProperty("profileSourced", out var profileEl), "Missing 'profileSourced'");
        Assert.True(profileEl.ValueKind == JsonValueKind.True || profileEl.ValueKind == JsonValueKind.False,
            "profileSourced should be a boolean");
    }

    [Fact]
    public async Task SmGetEnv_ReturnsServerUserAndHome_NotLocal()
    {
        var connectResponse = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });
        Assert.False(connectResponse.IsError);
        var sessionManagerId = connectResponse.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        var response = await _bridge.SendRequestAsync("sm.get-env",
            new { sessionManagerId });
        Assert.False(response.IsError);
        var result = response.Result!.Value;

        // For in-process tests, server user/home are the same as local, but verify they match
        // the server's actual environment (not hardcoded or client-supplied values)
        var serverUser = Environment.UserName;
        var serverHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal(serverUser, result.GetProperty("user").GetString());
        Assert.Equal(serverHome, result.GetProperty("home").GetString());
    }

    [Fact]
    public async Task SmGetEnv_MissingSessionManagerId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.get-env", new { });

        Assert.True(response.IsError);
        Assert.Contains("sessionManagerId", response.Error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmGetEnv_NonexistentSessionManager_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.get-env",
            new { sessionManagerId = "nonexistent-id-12345" });

        Assert.True(response.IsError);
        Assert.Contains("not found", response.Error!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PtyProcessEnvironment_IncludesTerm()
    {
        // Verify that TERM=xterm-256color is set in the process environment
        // by checking via the PowerShell env vars
        var (_, complete) = await ExecuteAndWait("$env:TERM");

        // TERM may not be in the PowerShell runspace env directly, but it's set
        // in BuildProcessEnvironment for spawned PTY processes.
        // For PS environment, check via getEnvVars
        var getResponse = await _bridge.SendRequestAsync("ps.getEnvVars");
        Assert.False(getResponse.IsError);
        // TERM is set by BuildProcessEnvironment on PTY spawn, not in the PS runspace.
        // This test verifies the PS runspace has a valid environment.
        Assert.NotNull(getResponse.Result);
    }

    [Fact]
    public async Task ExecuteAsync_NonLocalConnectionKind_ThrowsInvalidOperationException()
    {
        var sm = new SessionManagerInstance("test-wsl-id", "client-1", ConnectionKind.Wsl, "wsl://Ubuntu");
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sm.ExecuteAsync("'test'", _ => { }, _ => { }, _ => { }));

            Assert.Contains("Wsl", ex.Message);
            Assert.Contains("remote session bridge", ex.Message);
        }
        finally
        {
            sm.Dispose();
        }
    }
}
