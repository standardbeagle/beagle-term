using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Integration tests for sm.connect and sm.reconcile RPCs.
/// Verifies session manager creation, reattach, CWD fallback, and process reconciliation.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SmConnectTests : IAsyncLifetime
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

    // --- sm.connect tests ---

    [Fact]
    public async Task SmConnect_Local_ReturnsSessionManagerInfo()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });

        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;

        Assert.True(result.TryGetProperty("sessionManagerId", out var idEl), "Missing sessionManagerId");
        Assert.False(string.IsNullOrEmpty(idEl.GetString()), "sessionManagerId should not be empty");

        Assert.True(result.TryGetProperty("cwd", out var cwdEl), "Missing cwd");
        Assert.False(string.IsNullOrEmpty(cwdEl.GetString()), "cwd should not be empty");

        Assert.True(result.TryGetProperty("env", out var envEl), "Missing env");
        Assert.True(envEl.TryGetProperty("user", out _), "env missing user");
        Assert.True(envEl.TryGetProperty("hostname", out _), "env missing hostname");
        Assert.True(envEl.TryGetProperty("home", out _), "env missing home");
        Assert.True(envEl.TryGetProperty("platform", out _), "env missing platform");

        Assert.True(result.TryGetProperty("shell", out var shellEl), "Missing shell");
        Assert.False(string.IsNullOrEmpty(shellEl.GetString()), "shell should not be empty");

        Assert.True(result.TryGetProperty("reattached", out var reattEl), "Missing reattached");
        Assert.False(reattEl.GetBoolean(), "First connect should not be a reattach");
    }

    [Fact]
    public async Task SmConnect_NonexistentCwd_ReturnsWarningAndFallback()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", requestedCwd = "/nonexistent-path-that-will-never-exist-12345" });

        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;

        // Should have a warning
        Assert.True(result.TryGetProperty("warning", out var warningEl), "Missing warning");
        Assert.NotNull(warningEl.GetString());
        Assert.Contains("/nonexistent", warningEl.GetString()!);

        // CWD should be a valid fallback (not the nonexistent path)
        var cwd = result.GetProperty("cwd").GetString()!;
        Assert.NotEqual("/nonexistent-path-that-will-never-exist-12345", cwd);
        Assert.True(Directory.Exists(cwd), $"Fallback CWD '{cwd}' should be a real directory");
    }

    [Fact]
    public async Task SmConnect_SameConnectionUri_Reattaches()
    {
        // First connect
        var response1 = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", connectionUri = "local://localhost" });
        Assert.False(response1.IsError, $"First sm.connect failed: {response1.Error?.Message}");

        var id1 = response1.Result!.Value.GetProperty("sessionManagerId").GetString();

        // Second connect with same connectionUri
        var response2 = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", connectionUri = "local://localhost" });
        Assert.False(response2.IsError, $"Second sm.connect failed: {response2.Error?.Message}");

        var result2 = response2.Result!.Value;
        var id2 = result2.GetProperty("sessionManagerId").GetString();

        Assert.Equal(id1, id2);
        Assert.True(result2.GetProperty("reattached").GetBoolean(),
            "Second connect to same URI should be a reattach");
    }

    [Fact]
    public async Task SmConnect_DifferentConnectionUri_CreatesSeparate()
    {
        var response1 = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", connectionUri = "local://localhost" });
        Assert.False(response1.IsError);

        // Without explicit connectionUri, local connections default to local://localhost,
        // so use a different explicit URI
        var response2 = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "wsl", connectionUri = "wsl://Ubuntu" });
        Assert.False(response2.IsError);

        var id1 = response1.Result!.Value.GetProperty("sessionManagerId").GetString();
        var id2 = response2.Result!.Value.GetProperty("sessionManagerId").GetString();

        Assert.NotEqual(id1, id2);
    }

    [Fact]
    public async Task SmConnect_MissingConnectionKind_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.connect", new { });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
        Assert.Contains("connectionKind", response.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmConnect_InvalidConnectionKind_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "invalid" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task SmConnect_SshWithoutUri_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "ssh" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
        Assert.Contains("connectionUri", response.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmConnect_InvalidUriFormat_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "ssh", connectionUri = "not-a-valid-uri" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
        Assert.Contains("connectionUri", response.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // --- sm.reconcile tests ---

    [Fact]
    public async Task SmReconcile_AfterConnect_ReturnsAliveConsoleProcess()
    {
        // Connect first
        var connectResponse = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });
        Assert.False(connectResponse.IsError);

        var smId = connectResponse.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        // Reconcile
        var response = await _bridge.SendRequestAsync("sm.reconcile",
            new { sessionManagerId = smId });

        Assert.False(response.IsError, $"sm.reconcile failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;

        var alive = result.GetProperty("alive");
        Assert.True(alive.GetArrayLength() >= 1, "Should have at least the console process");

        // Console process should be in the alive list
        var consoleProcess = alive.EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("kind").GetString() == "console");
        Assert.NotEqual(default, consoleProcess);
        Assert.Equal("console", consoleProcess.GetProperty("name").GetString());

        var exited = result.GetProperty("exited");
        Assert.Equal(0, exited.GetArrayLength());

        var lost = result.GetProperty("lost");
        Assert.Equal(0, lost.GetArrayLength());
    }

    [Fact]
    public async Task SmReconcile_UnknownSessionManager_ReturnsEmpty()
    {
        var response = await _bridge.SendRequestAsync("sm.reconcile",
            new { sessionManagerId = "nonexistent-id-12345" });

        Assert.False(response.IsError, $"sm.reconcile failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.Equal(0, result.GetProperty("alive").GetArrayLength());
        Assert.Equal(0, result.GetProperty("exited").GetArrayLength());
        Assert.Equal(0, result.GetProperty("lost").GetArrayLength());
    }

    [Fact]
    public async Task SmReconcile_MissingSessionManagerId_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("sm.reconcile", new { });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task SmConnect_ReattachPreservesSessionManagerId()
    {
        // Connect
        var response1 = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });
        Assert.False(response1.IsError);

        var id1 = response1.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        // Connect again (same default local URI)
        var response2 = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local" });
        Assert.False(response2.IsError);

        var id2 = response2.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        // Both should return the same session manager ID
        Assert.Equal(id1, id2);
    }

    [Fact]
    public async Task SmConnect_ValidCwd_UsesThatCwd()
    {
        // The run's own temp root, not a TestTempDir: it lives for the whole run, so the process directory
        // PowerShell moves along with the runspace is never a folder deleted under a later test.
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);
        var response = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", requestedCwd = tempDir });

        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var cwd = response.Result!.Value.GetProperty("cwd").GetString();
        Assert.Equal(tempDir, cwd);

        // No warning for valid CWD
        var result = response.Result!.Value;
        if (result.TryGetProperty("warning", out var warningEl))
        {
            Assert.True(warningEl.ValueKind == JsonValueKind.Null,
                $"Should have no warning for valid CWD, got: {warningEl.GetString()}");
        }
    }
}
