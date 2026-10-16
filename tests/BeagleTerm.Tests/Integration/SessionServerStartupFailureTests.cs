using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Tests that verify clear, actionable error messages when the workspace session
/// server fails to start on a remote host. Covers:
///   - Server binary missing on remote (no embedded binaries, no deployed binary)
///   - Daemon exits immediately after start
///   - Unsupported remote architecture
///
/// Unit tests run without Docker. Integration tests use the beagle-test-ssh-noserver
/// fixture (port 2225) which has SSH but NO workspace-server deployed.
///
/// Run with:
///   dotnet test --filter "FullyQualifiedName~SessionServerStartupFailure"
///   dotnet test --filter "Category=SshIntegration"
/// </summary>
public class SessionServerStartupFailureTests : IAsyncLifetime
{
    private const string NoServerAlias = "beagle-test-ssh-noserver";
    private const int NoServerPort = 2225;

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _noServerConfig;
    private bool _dockerAvailable;
    private string? _skipReason;

    public SessionServerStartupFailureTests(ITestOutputHelper output)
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

        _noServerConfig = TransportConfig.Parse($"workspace://{NoServerAlias}") as WorkspaceTransportConfig;
        if (_noServerConfig is null)
        {
            _skipReason = $"Could not parse workspace://{NoServerAlias} -- run tests/playwright/fixtures/ssh/setup.sh";
            return;
        }

        _output.WriteLine($"Resolved config: {_noServerConfig.Hostname}:{_noServerConfig.Port} user={_noServerConfig.Username}");

        // Check TCP reachability only -- don't attempt ConnectAsync (no server to connect to)
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync("127.0.0.1", NoServerPort);
            _dockerAvailable = true;
            _output.WriteLine($"SSH no-server fixture reachable on port {NoServerPort}");
        }
        catch (Exception ex)
        {
            _skipReason = $"SSH no-server fixture not reachable on port {NoServerPort} ({ex.GetType().Name}: {ex.Message})";
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private void SkipIfDockerUnavailable()
    {
        Skip.If(!_dockerAvailable, _skipReason ?? "SSH no-server fixture not available");
    }

    // ── Unit tests (no Docker required) ──────────────────────────────────────

    /// <summary>
    /// MapArchToRid throws PlatformNotSupportedException with a clear message
    /// listing supported architectures when an unsupported arch is detected.
    /// </summary>
    [Fact]
    public void MapArchToRid_UnsupportedArch_ThrowsWithSupportedList()
    {
        var ex = Assert.Throws<PlatformNotSupportedException>(
            () => WorkspaceConnection.MapArchToRid("mips64"));

        _output.WriteLine($"Error message: {ex.Message}");

        Assert.Contains("mips64", ex.Message);
        Assert.Contains("not supported", ex.Message);
        Assert.Contains("x86_64", ex.Message);
        Assert.Contains("aarch64", ex.Message);
    }

    /// <summary>
    /// MapArchToRid correctly maps known architectures.
    /// </summary>
    [Theory]
    [InlineData("x86_64", "linux-x64")]
    [InlineData("aarch64", "linux-arm64")]
    public void MapArchToRid_KnownArch_ReturnsCorrectRid(string arch, string expectedRid)
    {
        var rid = WorkspaceConnection.MapArchToRid(arch);
        Assert.Equal(expectedRid, rid);
    }

    /// <summary>
    /// Verifies the DeployAndStartDaemonSshAsync source code checks for RUNNING/FAILED
    /// and produces actionable error messages including the host name and daemon log output.
    /// This is a source-level guard against regressions in error reporting.
    /// </summary>
    [Fact]
    public void WorkspaceConnection_Source_HasActionableErrorMessages()
    {
        var source = ReadSourceFileOrSkip("WorkspaceConnection.cs");

        // DeployAndStartDaemonSshAsync must check the start's RUNNING vs FAILED report — the
        // shared RemoteConnectionBase.DaemonStartScript, read by DaemonStartFailure.
        Assert.Contains("ThrowUnlessDaemonStarted(result)", source);
        Assert.Null(RemoteConnectionBase.DaemonStartFailure("RUNNING", 10));

        // Error must include hostname for context
        Assert.Contains("Session daemon failed to start on {Host}", source);

        // Error must include daemon log output for diagnostics
        Assert.Contains("FAILED: $(head -5", RemoteConnectionBase.DaemonStartScript("x", "x", 10));
        Assert.Equal("Unhandled exception", RemoteConnectionBase.DaemonStartFailure("FAILED: Unhandled exception", 10));

        // Bootstrap must throw FileNotFoundException when server is missing
        Assert.Contains("Workspace server not found at", source);

        // FileNotFoundException must tell user what to do
        Assert.Contains("Run scripts/build.sh && scripts/deploy.sh first", source);

        // Phase-aware error wrapping must be present
        Assert.Contains("Workspace connection failed during", source);

        // Diagnostic logging must be present for each phase
        Assert.Contains("[WorkspaceConnection]", source);
    }

    /// <summary>
    /// Verifies the bootstrap probe script detects whether the server binary exists
    /// on the remote host and whether the daemon socket is running.
    /// </summary>
    [Fact]
    public void WorkspaceConnection_Source_ProbesForBinaryAndSocket()
    {
        var source = ReadSourceFileOrSkip("WorkspaceConnection.cs");

        // Probe must check binary existence
        Assert.Contains("BINARY=EXISTS", source);
        Assert.Contains("BINARY=MISSING", source);

        // Probe must check socket status. The socket half of the probe moved to
        // RemoteConnectionBase.RemoteSocketStateScript — one spelling for SSH and WSL, and the
        // place the "kill a daemon the probe just proved alive" line was removed from — so the
        // assertion follows it rather than being deleted.
        var socketProbe = ReadSourceFileOrSkip("RemoteConnectionBase.cs");
        Assert.Contains("SOCKET=RUNNING", socketProbe);
        Assert.Contains("SOCKET=STOPPED", socketProbe);
        Assert.Contains("RemoteSocketStateScript", source);

        // Probe must detect dotnet availability. Like the socket half, the dotnet probe is one
        // shared spelling now (RemoteConnectionBase.RemoteDotnetProbeScript): the SSH and WSL
        // probes and the doctor each had their own, and they disagreed on where dotnet may live.
        Assert.Contains("DOTNET_VERSION=", socketProbe);
        Assert.Contains("RemoteDotnetProbeScript", source);
    }

    // ── Integration tests (Docker fixture required) ──────────────────────────

    /// <summary>
    /// When connecting to a host with no workspace-server binary and no embedded
    /// server binaries available locally, ConnectAsync must throw a clear error
    /// (not timeout or hang). The error message must identify the host and explain
    /// what's missing.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_NoServerBinary_ThrowsWithActionableError()
    {
        SkipIfDockerUnavailable();

        using var connection = new WorkspaceConnection(_noServerConfig!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var progressSteps = new List<string>();
        var progress = new Progress<ConnectionProgress>(p =>
        {
            progressSteps.Add($"{p.Stage}: {p.Message}");
            _output.WriteLine($"Progress: {p.Stage} - {p.Message}");
        });

        _output.WriteLine("Attempting ConnectAsync to host with no workspace server...");

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await connection.ConnectAsync(cts.Token, progress);
        });

        _output.WriteLine($"Exception type: {ex.GetType().Name}");
        _output.WriteLine($"Exception message: {ex.Message}");

        // Must not hang -- should fail well before the 60s timeout
        Assert.False(cts.IsCancellationRequested,
            "ConnectAsync should fail with an exception before the 60s timeout, not hang.");

        // State must be Disconnected after failure
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);

        // Error must be actionable -- at minimum it should mention the host or
        // contain enough context to diagnose the problem
        var message = ex.Message;
        var isActionable =
            message.Contains("Workspace server not found") ||
            message.Contains("Session daemon failed to start") ||
            message.Contains("SSH command failed") ||
            message.Contains("Workspace connection failed during") ||
            message.Contains(NoServerAlias) ||
            message.Contains("127.0.0.1");

        Assert.True(isActionable,
            $"Error message should be actionable but was: {message}");

        // Progress should have reported at least SSH connection steps
        Assert.True(progressSteps.Count >= 2,
            $"Expected at least 2 progress steps, got {progressSteps.Count}: " +
            string.Join("; ", progressSteps));
    }

    /// <summary>
    /// After a failed ConnectAsync due to missing server, the connection must
    /// be reusable -- calling ConnectAsync again should not throw
    /// InvalidOperationException("Connection already in state ...").
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_AfterFailure_StateResetsToDisconnected()
    {
        SkipIfDockerUnavailable();

        using var connection = new WorkspaceConnection(_noServerConfig!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // First attempt: expect failure
        try
        {
            await connection.ConnectAsync(cts.Token);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"First ConnectAsync failed as expected: {ex.GetType().Name}: {ex.Message}");
        }

        // State must be Disconnected
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);

        // Second attempt: should also fail (same error), not throw
        // "Connection already in state Bootstrapping"
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var ex2 = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await connection.ConnectAsync(cts2.Token);
        });

        _output.WriteLine($"Second ConnectAsync failed as expected: {ex2.GetType().Name}: {ex2.Message}");

        // The exception should NOT be about connection state
        Assert.DoesNotContain("already in state", ex2.Message);
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
    }

    /// <summary>
    /// Verifies the specific error type when server binary is missing.
    /// The bootstrap should detect the missing binary during the probe phase
    /// and throw FileNotFoundException (if no embedded server available) or
    /// InvalidOperationException (if daemon start fails).
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_NoServer_ErrorTypeIsAppropriate()
    {
        SkipIfDockerUnavailable();

        using var connection = new WorkspaceConnection(_noServerConfig!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await connection.ConnectAsync(cts.Token);
        });

        _output.WriteLine($"Exception type: {ex.GetType().Name}");
        _output.WriteLine($"Exception message: {ex.Message}");

        // The error should be one of these specific types -- not a generic
        // OperationCanceledException (which would indicate a timeout/hang)
        var isExpectedType = ex is FileNotFoundException
            || ex is InvalidOperationException
            || ex is IOException
            || ex is ConnectionFailedException;

        Assert.True(isExpectedType,
            $"Expected FileNotFoundException, InvalidOperationException, IOException, or ConnectionFailedException " +
            $"but got {ex.GetType().FullName}: {ex.Message}");

        // It must NOT be a cancellation (which would mean timeout)
        Assert.IsNotType<OperationCanceledException>(ex);
        Assert.IsNotType<TaskCanceledException>(ex);
    }

    /// <summary>
    /// When the daemon fails to start, the error message must include the
    /// daemon's log output (first 5 lines) to help diagnose the problem.
    /// On the no-server container, this typically includes "command not found"
    /// or permission errors.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_DaemonStartFails_IncludesDiagnosticDetail()
    {
        SkipIfDockerUnavailable();

        using var connection = new WorkspaceConnection(_noServerConfig!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await connection.ConnectAsync(cts.Token);
        });

        _output.WriteLine($"Exception: {ex.GetType().Name}: {ex.Message}");

        // Error should not be vague/generic
        Assert.NotEqual("An error occurred", ex.Message);
        Assert.True(ex.Message.Length > 20,
            $"Error message is too short to be actionable: '{ex.Message}'");

        // If it's a daemon start failure, it should include diagnostic detail
        if (ex.Message.Contains("Session daemon failed to start"))
        {
            // Must include the host identifier
            var hasHost = ex.Message.Contains(NoServerAlias)
                || ex.Message.Contains("127.0.0.1")
                || ex.Message.Contains("testuser@");
            Assert.True(hasHost,
                $"Daemon failure message should identify the host: {ex.Message}");
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string ReadSourceFileOrSkip(string fileName)
    {
        var path = FindSourceFile(fileName);
        Skip.If(path is null, $"{fileName} not found relative to test output directory");
        return File.ReadAllText(path!);
    }

    private static string? FindSourceFile(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            var candidate = Path.Combine(dir, "src", "BeagleTerm", "Pty", "Transport", fileName);
            if (File.Exists(candidate)) return candidate;
            var parent = Directory.GetParent(dir);
            if (parent is null) break;
            dir = parent.FullName;
        }
        return null;
    }
}
