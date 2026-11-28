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
/// Unit tests run without Docker. Integration tests use the beagle-test-ssh-noserver fixture
/// (port 2225), and each one first puts that host into the state it needs — see
/// <see cref="NoServerHost"/>. They used to assume the container still had no server, which the
/// product itself undoes: a connect DEPLOYS to a host without one, so after any E2E run the
/// container held a live daemon and every one of them connected and failed.
///
/// Serial with every other SSH fixture test: these reshape a shared container.
///
/// Run with:
///   tman testf "FullyQualifiedName~SessionServerStartupFailure"
/// </summary>
[Collection("SshFixture")]
public class SessionServerStartupFailureTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _noServerConfig;
    private string? _skipReason;
    private bool _reshapedHost;

    public SessionServerStartupFailureTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public Task InitializeAsync()
    {
        _skipReason = NoServerHost.Unavailable(out _noServerConfig);
        if (_noServerConfig is not null)
            _output.WriteLine($"Resolved config: {_noServerConfig.Hostname}:{_noServerConfig.Port} user={_noServerConfig.Username}");
        return Task.CompletedTask;
    }

    /// <summary>Leaves the container in its declared state — no server — whatever the test planted.</summary>
    public async Task DisposeAsync()
    {
        if (_reshapedHost && _noServerConfig is not null)
            await NoServerHost.MakePristineAsync(_noServerConfig, _output);
    }

    private void SkipIfDockerUnavailable()
    {
        Skip.If(_skipReason is not null, _skipReason ?? "SSH no-server fixture not available");
        NoServerHost.AssertNothingEmbeddedToDeploy();
    }

    /// <summary>A host with no daemon, no binary and no socket (and nothing to deploy from here).</summary>
    private async Task<WorkspaceTransportConfig> HostWithNoServerAsync()
    {
        SkipIfDockerUnavailable();
        _reshapedHost = true;
        await NoServerHost.MakePristineAsync(_noServerConfig!, _output);
        return _noServerConfig!;
    }

    /// <summary>A host whose server binary is present and exits at once, printing <paramref name="marker"/>.</summary>
    private async Task<WorkspaceTransportConfig> HostWhoseServerCannotStartAsync(string marker)
    {
        SkipIfDockerUnavailable();
        _reshapedHost = true;
        await NoServerHost.PlantFailingServerAsync(_noServerConfig!, marker, _output);
        return _noServerConfig!;
    }

    private static string NewMarker() => $"beagle-test-start-failure-{Guid.NewGuid():N}";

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
        Assert.Contains("FAILED: $_NOTE$(head -5", RemoteConnectionBase.DaemonStartScript("x", "x", 10));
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
    /// A host with no workspace-server binary and no daemon, and no embedded server binaries
    /// to deploy from here: ConnectAsync must fail with a clear error (not time out or hang),
    /// classified as a bootstrap failure, with the missing server named in the log detail and
    /// only the host and the phase in the message a client sees.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_NoServerBinary_ThrowsWithActionableError()
    {
        var config = await HostWithNoServerAsync();

        using var connection = new WorkspaceConnection(config);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var progressSteps = new List<string>();
        var progress = new Progress<ConnectionProgress>(p =>
        {
            lock (progressSteps) progressSteps.Add($"{p.Stage}: {p.Message}");
            _output.WriteLine($"Progress: {p.Stage} - {p.Message}");
        });

        _output.WriteLine("Attempting ConnectAsync to host with no workspace server...");

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => connection.ConnectAsync(cts.Token, progress));

        _output.WriteLine($"Exception: {ex}");

        Assert.False(cts.IsCancellationRequested,
            "ConnectAsync should fail with an exception before the timeout, not hang.");
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);

        // The ServerNotFound branch of the bootstrap, and nothing else: a failure in ssh:connect
        // or in the probe would have its own reason and stage.
        Assert.Equal(ConnectionFailureReason.BootstrapFailed, ex.Reason);
        Assert.Equal("bootstrap", ex.Stage);
        var missing = Assert.IsType<FileNotFoundException>(ex.InnerException);
        Assert.Contains("Workspace server not found", missing.Message);
        Assert.Contains("Workspace server not found", ex.Detail);

        // What the client sees names the host and what failed — nothing from the host's internals.
        Assert.Contains(connection.Host, ex.Message);
        Assert.DoesNotContain("Workspace server not found", ex.Message);

        // It got as far as probing the host before deciding. Progress<T> posts to the thread
        // pool, so the report may land just after the throw; give it a moment.
        for (var i = 0; i < 20; i++)
        {
            lock (progressSteps)
                if (progressSteps.Any(s => s.StartsWith("bootstrap:probe", StringComparison.Ordinal))) break;
            await Task.Delay(50);
        }
        lock (progressSteps)
            Assert.Contains(progressSteps, s => s.StartsWith("bootstrap:probe", StringComparison.Ordinal));
    }

    /// <summary>
    /// After a connect that failed deep in the bootstrap — past the deploy lock, at the daemon
    /// start — the connection must be reusable: a second ConnectAsync must fail for the SAME
    /// reason, not with InvalidOperationException("Connection already in state ...") (state not
    /// reset) and not with "Another deploy is in progress" (the first attempt's deploy lock not
    /// released).
    /// </summary>
    /// <remarks>
    /// The daemon-start failure is used rather than the missing-binary one because it is the
    /// deeper path: it takes and must release the host's deploy lock, which a retry then needs.
    /// </remarks>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_AfterFailure_StateResetsToDisconnected()
    {
        var config = await HostWhoseServerCannotStartAsync(NewMarker());

        using var connection = new WorkspaceConnection(config);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ex1 = await Assert.ThrowsAsync<ConnectionFailedException>(() => connection.ConnectAsync(cts.Token));
        _output.WriteLine($"First ConnectAsync failed as expected: {ex1.Reason} @ {ex1.Stage}: {ex1.Message}");
        Assert.Equal(ConnectionFailureReason.DaemonStartFailed, ex1.Reason);
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ex2 = await Assert.ThrowsAsync<ConnectionFailedException>(() => connection.ConnectAsync(cts2.Token));
        _output.WriteLine($"Second ConnectAsync failed as expected: {ex2.Reason} @ {ex2.Stage}: {ex2.Detail}");

        Assert.Equal(ConnectionFailureReason.DaemonStartFailed, ex2.Reason);
        Assert.Equal(ex1.Stage, ex2.Stage);
        Assert.DoesNotContain("already in state", ex2.ToString());
        Assert.DoesNotContain("Another deploy is in progress", ex2.ToString());
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
    }

    /// <summary>
    /// The error for a missing server binary is a typed failure the UI can render — a
    /// ConnectionFailedException wrapping the FileNotFoundException from the bootstrap — never a
    /// bare exception, and never a cancellation (which would mean the connect timed out).
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_NoServer_ErrorTypeIsAppropriate()
    {
        var config = await HostWithNoServerAsync();

        using var connection = new WorkspaceConnection(config);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var ex = await Record.ExceptionAsync(() => connection.ConnectAsync(cts.Token));

        _output.WriteLine($"Exception: {ex}");

        Assert.NotNull(ex);
        Assert.IsNotType<OperationCanceledException>(ex);
        Assert.IsNotType<TaskCanceledException>(ex);
        var failure = Assert.IsType<ConnectionFailedException>(ex);
        Assert.IsType<FileNotFoundException>(failure.InnerException);
        Assert.False(cts.IsCancellationRequested, "ConnectAsync must fail, not run into its deadline.");
    }

    /// <summary>
    /// When the daemon fails to start, the failure carries the daemon's own startup output (the
    /// head of its log, read back by <c>DaemonStartScript</c>) and the host, so it can be
    /// diagnosed — in the log detail. The message a client sees names the host and the phase
    /// and nothing the host printed.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "SshIntegration")]
    public async Task ConnectAsync_DaemonStartFails_IncludesDiagnosticDetail()
    {
        var marker = NewMarker();
        var config = await HostWhoseServerCannotStartAsync(marker);

        using var connection = new WorkspaceConnection(config);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => connection.ConnectAsync(cts.Token));

        _output.WriteLine($"Exception: {ex}");

        Assert.False(cts.IsCancellationRequested, "ConnectAsync must fail, not run into its deadline.");
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
        Assert.Equal(ConnectionFailureReason.DaemonStartFailed, ex.Reason);
        Assert.Equal("bootstrap:deploy", ex.Stage);

        // Diagnostic detail: what failed, where, and what the daemon itself printed.
        Assert.Contains("Session daemon failed to start on", ex.Detail);
        Assert.Contains(connection.Host, ex.Detail);
        Assert.Contains(marker, ex.Detail);

        // The client-facing message: actionable (host + phase), and free of the host's output.
        Assert.Contains(connection.Host, ex.Message);
        Assert.DoesNotContain(marker, ex.Message);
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
