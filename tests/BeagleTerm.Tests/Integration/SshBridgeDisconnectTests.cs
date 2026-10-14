using System.Text.Json;
using BeagleTerm.Pty.Transport;
using Tmds.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for SSH workspace connections using the Docker SSH fixture.
/// These test the full bridge lifecycle: connect → create session → execute → output.
///
/// This is the primary gate against SSH transport regressions. If these tests
/// skip silently, broken SSH connections ship undetected (as happened with the
/// Tmds.Ssh 0.19 migration).
///
/// Prerequisites:
///   - Docker SSH fixture: tests/playwright/fixtures/ssh/setup.sh
///   - SSH alias 'beagle-test-ssh' → 127.0.0.1:2232
///   - Session server deployed in the container
///
/// Run with: dotnet test --filter "Category=SshIntegration"
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshBridgeDisconnectTests : IAsyncLifetime
{
    private const string SshAlias = "beagle-test-ssh";

    private readonly ITestOutputHelper _output;
    private WorkspaceTransportConfig? _config;
    private bool _available;
    private string? _skipReason;

    public SshBridgeDisconnectTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        _config = TransportConfig.Parse($"workspace://{SshAlias}") as WorkspaceTransportConfig;
        if (_config is null)
        {
            _skipReason = $"Could not parse workspace://{SshAlias} — run tests/playwright/fixtures/ssh/setup.sh";
            return;
        }

        // Fast skip when the fixture isn't running (replaces the old Windows-only gate, which
        // skipped on a WSL-native box even with the Docker fixtures up). The connect probe
        // below still confirms a full bridge handshake.
        if (!SshFixture.IsReachable(_config.Port))
        {
            _skipReason = $"SSH fixture not reachable on port {_config.Port} — run tests/playwright/fixtures/ssh/setup.sh";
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

    // ── Full lifecycle: connect → execute → output ─────────────────────────────

    /// <summary>
    /// The canonical SSH workspace test. Exercises the exact path a user takes:
    /// connect to a workspace host, run ls, verify rich objects come back.
    ///
    /// This test would have caught the Tmds.Ssh 0.19 regression where
    /// GetExitStatusAsync raced with ReadToEndAsync, causing the bridge to die
    /// immediately after connecting. The 1200+ unit tests all passed while
    /// this fundamental scenario was broken.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_ExecuteLs_ReturnsOutput()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        // Subscribe to notifications BEFORE executing — the remote server starts
        // pushing ps.output notifications immediately after ps.execute returns.
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputMethods = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            lock (outputMethods) { outputMethods.Add(e.Method); }
            if (e.Method == "ps.complete" && e.Params is { } cp)
                completeTcs.TrySetResult(cp.Clone());
        };

        // Execute Get-ChildItem on a path guaranteed to have entries
        var response = await connection.SendRequestAsync("ps.execute",
            new { command = "Get-ChildItem /tmp | Select-Object -First 3" });
        Assert.False(response.IsError,
            $"ps.execute failed: {response.Error?.Message}");

        // Wait for ps.complete
        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TimeSpan.FromSeconds(15)));

        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within 15s — bridge read loop is likely dead. " +
            "This is the exact symptom of the Tmds.Ssh 0.19 bidirectional I/O bug.");

        var completeParams = await completeTcs.Task;
        var exitCode = completeParams.GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        // Must have received ps.complete (proves the full round-trip works)
        lock (outputMethods)
        {
            Assert.Contains("ps.complete", outputMethods);
            _output.WriteLine($"Received {outputMethods.Count} notifications: {string.Join(", ", outputMethods)}");
        }
    }

    /// <summary>
    /// Verifies a string-producing command returns the expected output through
    /// the bridge. Tests the full round-trip: execute → ps.output → ps.complete.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_EchoCommand_ReturnsExpectedString()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        await connection.ConnectAsync();

        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = new List<string>();

        connection.NotificationReceived += (_, e) =>
        {
            if (e.Method == "ps.output" && e.Params is { } p)
            {
                if (p.TryGetProperty("output", out var outEl))
                {
                    // output is an object with content/stream/timestamp
                    var text = outEl.ValueKind == JsonValueKind.String
                        ? outEl.GetString() ?? ""
                        : outEl.TryGetProperty("content", out var c) ? c.GetString() ?? "" : outEl.ToString();
                    lock (outputs) { outputs.Add(text); }
                }
            }
            else if (e.Method == "ps.complete" && e.Params is { } cp)
            {
                completeTcs.TrySetResult(cp.Clone());
            }
        };

        var marker = $"beagle-test-{Guid.NewGuid():N}";
        var response = await connection.SendRequestAsync("ps.execute",
            new { command = $"'{marker}'" });
        Assert.False(response.IsError);

        var completed = await Task.WhenAny(
            completeTcs.Task,
            Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(completed == completeTcs.Task,
            "ps.complete did not arrive within 30s");

        var exitCode = (await completeTcs.Task).GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);

        // The echo'd marker string must appear in output
        lock (outputs)
        {
            var allOutput = string.Join("\n", outputs);
            _output.WriteLine($"Output: {allOutput}");
            Assert.Contains(marker, allOutput);
        }
    }

    // ── Connection stability ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task WorkspaceConnection_StaysConnected_DuringSustainedRpcTraffic()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Disconnected += (_, e) => disconnectedTcs.TrySetResult(e);

        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);

        for (int i = 0; i < 5; i++)
        {
            var response = await connection.SendRequestAsync("session.list");
            Assert.False(response.IsError,
                $"session.list failed on round {i}: {response.Error?.Message}");

            _output.WriteLine($"Round {i}: session.list succeeded");
            await Task.Delay(1000);
        }

        Assert.False(disconnectedTcs.Task.IsCompleted,
            $"Spurious disconnect fired during sustained session: " +
            $"{(disconnectedTcs.Task.IsCompleted ? (await disconnectedTcs.Task).Reason : "N/A")}");

        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);
    }

    // ── Disconnect detection ───────────────────────────────────────────────────

    /// <summary>
    /// Verifies disconnect detection fires when the bridge process exits.
    /// Detection relies on SessionBridge.ReadLoopAsync seeing EOF on the
    /// SSH channel when the --attach process terminates.
    /// NOTE: This test is timing-sensitive — EOF propagation from a killed daemon
    /// through the SSH channel to the SshProcessLineReader pipe can be unreliable.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "TimingSensitive")]
    public async Task WorkspaceConnection_DisconnectFires_WhenBridgeProcessExits()
    {
        SkipIfUnavailable();

        using var connection = new WorkspaceConnection(_config!);
        var disconnectedTcs = new TaskCompletionSource<TransportDisconnectedEventArgs>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Disconnected += (_, e) =>
        {
            _output.WriteLine($"Disconnect fired: {e.Reason}");
            disconnectedTcs.TrySetResult(e);
        };

        await connection.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, connection.State);
        _output.WriteLine("Connection established, killing daemon on remote host...");

        using var killer = new WorkspaceConnection(_config!);
        await killer.ConnectAsync();

        // Kill the daemon by PID, read from its own health reply. The old pkill-by-name matched
        // 'workspace-server.*--daemon', which an FD deployment never carries (its cmdline is
        // `dotnet .../BeagleTerm.SessionServer.dll --daemon`) — the kill silently matched
        // nothing, the daemon lived on, and the test failed after 30s having tested no
        // disconnect path at all.
        var healthResponse = await killer.SendRequestAsync("health");
        Assert.False(healthResponse.IsError, "health probe before daemon kill failed");
        var daemonPid = healthResponse.Result!.Value.GetProperty("pid").GetInt32();
        Assert.True(daemonPid > 0, "health reply carried no usable daemon pid");

        // Diagnostic only: what `kill` means inside the daemon's runspace. ps.execute runs
        // PowerShell (+ PsBash), not sh, so `kill -TERM <pid>` there resolved to whatever that
        // runspace maps `kill` to — and `isError=False` on the ps.execute reply only ever proved
        // the command was ACCEPTED, never that a signal was sent.
        var killResolution = await RunPsAsync(killer,
            "$c = Get-Command kill -ErrorAction SilentlyContinue; " +
            "if ($c) { \"$($c.CommandType) $($c.Name) -> $($c.Definition)\".Trim() } else { 'none' }");
        _output.WriteLine($"Daemon runspace resolves 'kill' as: {killResolution}");
        killer.Dispose();

        // Kill through a channel the daemon does NOT serve: a plain SSH exec on the fixture. The
        // daemon cannot be both the thing executing the kill and the thing being killed, and a
        // real `sh` gives a real exit status.
        using var ssh = await ConnectRawSshAsync(_config!);
        var target = await RunShAsync(ssh,
            $"tr '\\0' ' ' 2>/dev/null < /proc/{daemonPid}/cmdline || echo NO_SUCH_PID");
        _output.WriteLine($"Kill target: {target}");
        Assert.DoesNotContain("NO_SUCH_PID", target);
        Assert.Contains("--daemon", target);

        var killResult = await RunShAsync(ssh, $"kill -TERM {daemonPid}; echo KILL_RC=$?");
        _output.WriteLine($"kill -TERM {daemonPid}: {killResult}");
        Assert.Contains("KILL_RC=0", killResult);

        // Proof the kill LANDED, from the same independent channel: poll until the pid is gone
        // (or a zombie — a reparented daemon nobody has reaped yet is still dead). A no-op kill
        // now fails HERE, naming the pid, instead of 30s later as "no disconnect".
        var probe =
            $"if [ -d /proc/{daemonPid} ] && ! grep -q '^State:[[:space:]]*Z' /proc/{daemonPid}/status 2>/dev/null; " +
            "then echo ALIVE; else echo GONE; fi";
        var goneDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        string liveness;
        while (true)
        {
            liveness = (await RunShAsync(ssh, probe)).Trim();
            if (liveness == "GONE" || DateTime.UtcNow >= goneDeadline) break;
            await Task.Delay(250);
        }
        _output.WriteLine($"Daemon pid {daemonPid} after SIGTERM: {liveness}");
        Assert.True(liveness == "GONE",
            $"Daemon pid {daemonPid} was still alive 20s after SIGTERM — the kill did not land, " +
            "so this run tests no disconnect path.");

        // The live-bridge health watchdog needs a couple of failed `health` probes (interval +
        // timeout) to confirm the daemon is gone when no EOF arrives, so allow the full 30s the
        // assertion message promises (the old 10s wait under-cut its own contract).
        var completed = await Task.WhenAny(
            disconnectedTcs.Task,
            Task.Delay(TimeSpan.FromSeconds(30)));

        Assert.True(completed == disconnectedTcs.Task,
            "Disconnect event did not fire within 30s after the daemon was confirmed dead.");

        var args = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.NotNull(args.Reason);
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
        _output.WriteLine($"Disconnect detected: {args.Reason}");
    }

    private static async Task<SshClient> ConnectRawSshAsync(WorkspaceTransportConfig config)
    {
        var client = new SshClient(SshDestinationBuilder.Build(config), SshSettingsBuilder.Build(config, null));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(cts.Token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Runs <paramref name="command"/> under the fixture's login shell; bounded.</summary>
    private static async Task<string> RunShAsync(SshClient client, string command)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var process = await client.ExecuteAsync(command, cts.Token);
        var (stdout, stderr) = await process.ReadToEndAsStringAsync(
            readStdout: true, readStderr: true, cts.Token);
        return string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : $"{stdout.Trim()} [stderr: {stderr.Trim()}]";
    }

    /// <summary>Runs PowerShell in the daemon via ps.execute and returns its text output; bounded.</summary>
    private static async Task<string> RunPsAsync(WorkspaceConnection connection, string command)
    {
        var outputs = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.output" && e.Params is { } p && p.TryGetProperty("output", out var o))
            {
                var text = o.ValueKind == JsonValueKind.String
                    ? o.GetString() ?? ""
                    : o.TryGetProperty("content", out var c) ? c.GetString() ?? "" : o.ToString();
                lock (outputs) outputs.Add(text);
            }
            else if (e.Method == "ps.complete")
            {
                done.TrySetResult();
            }
        }

        connection.NotificationReceived += OnNotification;
        try
        {
            var response = await connection.SendRequestAsync("ps.execute", new { command });
            if (response.IsError) return $"<ps.execute error: {response.Error?.Message}>";
            await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            lock (outputs)
                return done.Task.IsCompleted
                    ? string.Join(" ", outputs).Trim()
                    : $"<no ps.complete in 15s; partial: {string.Join(" ", outputs).Trim()}>";
        }
        finally
        {
            connection.NotificationReceived -= OnNotification;
        }
    }

    // ── Bridge --attach immediate exit / retry logic ────────────────────────────
    //
    // When the daemon socket vanishes between probe and --attach, the bridge
    // process exits immediately. ConnectAsync must detect this via
    // VerifyBridgeAliveAsync and retry by calling ForceStartDaemonSshAsync.

    /// <summary>
    /// Kills the daemon socket between two connections to trigger the retry path
    /// in ConnectAsync. The first connection establishes the daemon; the kill
    /// removes the socket; the second connection's --attach exits immediately,
    /// VerifyBridgeAliveAsync detects it, ForceStartDaemonSshAsync restarts the
    /// daemon, and the connection succeeds.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_RecoversFromDeadSocket_ViaForceStartDaemon()
    {
        SkipIfUnavailable();

        // Step 1: Establish a connection to ensure the daemon is running
        using var setup = new WorkspaceConnection(_config!);
        await setup.ConnectAsync();
        Assert.Equal(WorkspaceConnectionState.Connected, setup.State);
        _output.WriteLine("Setup connection established, daemon is running.");

        // Step 2: Kill the daemon socket (but not the daemon PID file) to simulate
        // the socket vanishing between probe and --attach.
        // Use a separate connection to run the kill command.
        var killCompleteTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        setup.NotificationReceived += (_, e) =>
        {
            if (e.Method == "ps.complete" && e.Params is { } cp)
                killCompleteTcs.TrySetResult(cp.Clone());
        };

        // Remove just the socket file — the PID file stays so probe thinks daemon is running
        var killResponse = await setup.SendRequestAsync("ps.execute",
            new
            {
                command =
                    "$bd = if ($env:XDG_RUNTIME_DIR) { \"$env:XDG_RUNTIME_DIR/beagle-term\" } else { \"/tmp/beagle-term-$(id -un)\" }; " +
                    "$sock = \"$bd/session-server.sock\"; " +
                    "Remove-Item -Force $sock -ErrorAction SilentlyContinue; " +
                    "$pid = Get-Content \"$bd/session-server.pid\" -ErrorAction SilentlyContinue; " +
                    "if ($pid) { Start-Process -FilePath 'kill' -ArgumentList @($pid) -NoNewWindow -Wait }; " +
                    "'KILLED'"
            });
        Assert.False(killResponse.IsError, $"Kill command failed: {killResponse.Error?.Message}");

        // The kill command runs ON the daemon it terminates, so ps.complete can never arrive —
        // the runspace dies mid-command. The socket Remove-Item and the SIGTERM both execute
        // before the daemon exits, so the side effects are in place; we just can't await
        // completion. Give it a brief grace, then drive the recovery path below (the real assertion).
        await Task.WhenAny(killCompleteTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        _output.WriteLine("Daemon socket removed and daemon self-terminated (no completion expected).");

        // Give a moment for the daemon to fully exit
        await Task.Delay(1000);

        // Step 3: Dispose the setup connection (its bridge is now dead anyway)
        setup.Dispose();

        // Step 4: Connect again — this should trigger the retry path:
        // probe sees no socket → bootstrap starts daemon → --attach connects
        // OR probe finds stale PID file → VerifyBridgeAliveAsync fails → ForceStartDaemonSshAsync
        var progressStages = new List<string>();
        var progress = new Progress<ConnectionProgress>(p =>
        {
            progressStages.Add(p.Stage);
            _output.WriteLine($"Progress: [{p.Stage}] {p.Message}");
        });

        using var retryConnection = new WorkspaceConnection(_config!);
        using var retryCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await retryConnection.ConnectAsync(retryCts.Token, progress);

        Assert.Equal(WorkspaceConnectionState.Connected, retryConnection.State);
        _output.WriteLine("Retry connection succeeded.");

        // Verify the connection actually works by executing a command
        var echoTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        retryConnection.NotificationReceived += (_, e) =>
        {
            if (e.Method == "ps.complete" && e.Params is { } cp)
                echoTcs.TrySetResult(cp.Clone());
        };

        var echoResponse = await retryConnection.SendRequestAsync("ps.execute",
            new { command = "'recovery-test-ok'" });
        Assert.False(echoResponse.IsError);

        var echoCompleted = await Task.WhenAny(echoTcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(echoCompleted == echoTcs.Task, "Echo command did not complete after recovery");

        var exitCode = (await echoTcs.Task).GetProperty("exitCode").GetInt32();
        Assert.Equal(0, exitCode);
        _output.WriteLine("Post-recovery command executed successfully.");
    }

    /// <summary>
    /// Verifies that when ConnectAsync encounters a dead bridge on retry too
    /// (ForceStartDaemonSshAsync also fails), the error propagates clearly
    /// to the caller with the connection state set to Disconnected.
    /// This uses the beagle-test-ssh-noserver container which has no workspace
    /// server binary — any attempt to start the daemon will fail.
    /// </summary>
    [SkippableFact]
    public async Task WorkspaceConnection_PersistentFailure_PropagatesClearError()
    {
        // Use the noserver container — it has SSH but no workspace-server binary
        var noServerConfig = TransportConfig.Parse("workspace://beagle-test-ssh-noserver")
            as WorkspaceTransportConfig;
        Skip.If(noServerConfig is null, "beagle-test-ssh-noserver not configured");

        using var connection = new WorkspaceConnection(noServerConfig!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await connection.ConnectAsync(cts.Token);
        });

        _output.WriteLine($"Expected failure: {ex.GetType().Name}: {ex.Message}");
        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);

        // The error message should be informative, not a generic timeout
        Assert.False(string.IsNullOrEmpty(ex.Message),
            "Error message should not be empty on persistent failure");
    }

    // ── Source-level guards ────────────────────────────────────────────────────
    //
    // These tests read the actual source files and verify invariants that
    // prevent Tmds.Ssh 0.19 regressions. They run without fixtures.

    /// <summary>
    /// Verifies WorkspaceConnection uses the safe Tmds.Ssh 0.19 I/O pattern:
    /// - SshProcessLineReader for reads (ReadToEndAsync, no CheckReadMode conflict)
    /// - WriteAsync(bytes) for writes (bypasses StandardInputWriter)
    /// - No concurrent GetExitStatusAsync (races with reads)
    /// </summary>
    [Fact]
    public void WorkspaceConnection_Source_UsesSafeTmdsSshIoPattern()
    {
        var source = ReadSourceFileOrSkip("WorkspaceConnection.cs");

        Assert.True(source.Contains("SshSettingsBuilder.Build"),
            "Must use SshSettingsBuilder.Build for keepalive configuration.");

        Assert.True(source.Contains("SshProcessLineReader"),
            "Must use SshProcessLineReader for reading SSH stdout. " +
            "Direct ReadLineAsync/ReadAsStream hits Tmds.Ssh 0.19 CheckReadMode errors.");

        Assert.True(source.Contains("process.WriteAsync(bytes"),
            "Must use WriteAsync(ReadOnlyMemory<byte>) for bridge writes. " +
            "All string write methods go through StandardInputWriter which conflicts with reads.");

        Assert.False(source.Contains("_ = MonitorBridgeProcessAsync("),
            "Must NOT call MonitorBridgeProcessAsync during bridge operation. " +
            "GetExitStatusAsync sets _skippingStdout, racing with SshProcessLineReader.");
    }

    /// <summary>
    /// Verifies ConnectAsync has the retry pattern: VerifyBridgeAliveAsync catch →
    /// CleanupBridge → ForceStartDaemonSshAsync → StartBridgeAsync → VerifyBridgeAliveAsync.
    /// This is the critical recovery path when the daemon socket vanishes between
    /// probe and --attach.
    /// </summary>
    [Fact]
    public void WorkspaceConnection_Source_HasBridgeRetryPattern()
    {
        var source = ReadSourceFileOrSkip("WorkspaceConnection.cs");

        // The retry pattern must exist inside ConnectAsync. The verify now runs through the shared
        // restart-or-retry policy on RemoteConnectionBase (VerifyBridgeWithRetryAsync), which
        // wraps VerifyBridgeAliveCoreAsync — the same probe, one decision for both transports.
        Assert.True(source.Contains("await VerifyBridgeWithRetryAsync(ct)"),
            "ConnectAsync must verify the bridge (VerifyBridgeWithRetryAsync) to detect dead bridges.");

        Assert.True(source.Contains("CleanupBridge()"),
            "ConnectAsync must call CleanupBridge() before retry — old bridge must be torn down.");

        Assert.True(source.Contains("ForceStartDaemonSshAsync(c)"),
            "ConnectAsync must call ForceStartDaemonSshAsync to restart the daemon on bridge failure.");

        // Verify the sequence: CleanupBridge → ForceStartDaemon → StartBridge → VerifyAgain
        var cleanupIdx = source.IndexOf("CleanupBridge()");
        var forceStartIdx = source.IndexOf("ForceStartDaemonSshAsync(c)");
        var retryStartBridgeIdx = source.IndexOf("StartBridgeAsync(c)", cleanupIdx);

        Assert.True(cleanupIdx < forceStartIdx,
            "CleanupBridge must come before ForceStartDaemonSshAsync in the retry path.");
        Assert.True(forceStartIdx < retryStartBridgeIdx,
            "ForceStartDaemonSshAsync must come before the retry StartBridgeAsync.");
    }

    /// <summary>
    /// Verifies VerifyBridgeAliveAsync uses a short delay (not a long timeout)
    /// to detect immediate bridge exit. This ensures quick detection when the
    /// --attach process exits because the socket is gone.
    /// </summary>
    [Fact]
    public void WorkspaceConnection_Source_VerifyBridgeUsesShortDelay()
    {
        // The verify itself now lives in RemoteConnectionBase, shared with WSL — SSH keeps only
        // its BUDGET, deliberately tighter than WSL's 15s (see AGENTS.md § Transports). This test
        // used to grep WorkspaceConnection.cs for `Task.Delay(500` and a literal error string;
        // both moved into the base during that consolidation and the assertion was never updated,
        // so it failed against unmodified committed source. It is the standard failure mode of a
        // source-text assertion: it pins where code lives, not what it does.
        var source = ReadSourceFileOrSkip("WorkspaceConnection.cs");

        Assert.True(source.Contains("BridgeVerifyTimeoutMs => 5_000"),
            "SSH must keep its own short bridge-verify budget (5s) so a dead bridge is detected " +
            "quickly; the base defaults encode the leaner WSL behaviour.");

        var baseSource = ReadSourceFileOrSkip("RemoteConnectionBase.cs");

        Assert.True(baseSource.Contains("BridgeVerifyTimeoutMs"),
            "The shared verify must honour the per-transport budget rather than a fixed wait.");

        Assert.True(baseSource.Contains("Bridge health probe timed out after"),
            "The shared verify must throw a clear, budget-naming error when the bridge is dead.");
    }

    /// <summary>
    /// Verifies ForceStartDaemonSshAsync kills any existing daemon and waits
    /// for the new socket, providing clear error messages on failure.
    /// </summary>
    [Fact]
    public void WorkspaceConnection_Source_ForceStartDaemonHasProperErrorReporting()
    {
        var source = ReadSourceFileOrSkip("WorkspaceConnection.cs");

        // ForceStartDaemonSshAsync must check for RUNNING and throw on failure
        Assert.True(source.Contains("Session daemon failed to start"),
            "ForceStartDaemonSshAsync must throw a clear error when the daemon fails to start.");

        // Kill-by-pid-file and the stale-socket removal are one shared host script now,
        // RemoteConnectionBase.KillDaemonByPidFileScript (SSH and WSL had drifting copies). The
        // assertions follow the script to where it lives, and pin that the force start uses it.
        Assert.True(source.Contains("KillDaemonByPidFileScript"),
            "ForceStartDaemonSshAsync must run the shared kill-by-pid-file script.");
        var baseSource = ReadSourceFileOrSkip("RemoteConnectionBase.cs");

        // Must kill any existing daemon before starting fresh
        // Source contains escaped quotes: kill \"$_PID\"
        Assert.True(baseSource.Contains(@"kill \""$_PID\"""),
            "KillDaemonByPidFileScript must kill any existing daemon process.");

        // Must remove stale socket
        // Source contains: rm -f \"$SOCK\"
        Assert.True(baseSource.Contains(@"rm -f \""$SOCK\"""),
            "KillDaemonByPidFileScript must remove stale socket files.");
    }

    [Fact]
    public void SshPtyTransport_Source_ConfiguresKeepAliveAndSafeIo()
    {
        var source = ReadSourceFileOrSkip("SshPtyTransport.cs");

        Assert.True(source.Contains("ServerAliveInterval"),
            "Must configure ServerAliveInterval for stale connection detection.");

        Assert.True(source.Contains("ServerAliveCountMax"),
            "Must configure ServerAliveCountMax for keepalive.");

        Assert.False(source.Contains("_ = MonitorExitAsync("),
            "Must NOT call MonitorExitAsync — GetExitStatusAsync races with SshProcessStream.ReadAsync.");
    }

    [Fact]
    public void SshSettingsBuilder_Source_HandlesIdentityFile()
    {
        var source = ReadSourceFileOrSkip("SshPtyTransport.cs");

        Assert.True(source.Contains("SshConfigOption.IdentityFile"),
            "Must configure IdentityFile for key-based authentication.");

        Assert.True(source.Contains("SshConfigOptionValue(identityFiles)"),
            "Must pass list of identity files via SshConfigOptionValue constructor.");
    }

    [Fact]
    public void SshSettingsBuilder_Source_HandlesPasswordAuthentication()
    {
        var source = ReadSourceFileOrSkip("SshPtyTransport.cs");

        Assert.True(source.Contains("SshConfigOption.PasswordAuthentication"),
            "Must handle PasswordAuthentication option to allow disabling password auth for key-only hosts.");

        Assert.True(source.Contains("SshAuthMethod.KeyFile"),
            "Must route auth method to disable password when KeyFile auth is specified.");
    }

    [Fact]
    public void SshSettingsBuilder_Source_SupportsWorkspaceAndSshConfigs()
    {
        var source = ReadSourceFileOrSkip("SshPtyTransport.cs");

        Assert.True(source.Contains("Build(SshTransportConfig config"),
            "Must have SshSettingsBuilder.Build overload for SSH transport configs.");

        Assert.True(source.Contains("Build(WorkspaceTransportConfig config"),
            "Must have SshSettingsBuilder.Build overload for workspace transport configs.");
    }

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
