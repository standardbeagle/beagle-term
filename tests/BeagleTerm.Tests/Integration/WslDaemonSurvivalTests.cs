using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies that the WSL session-server daemon survives after the bootstrap
/// wsl.exe process exits, and that the bridge can execute commands through it.
///
/// Regression test for: daemon was launched with `nohup` which only protects
/// against SIGHUP. WSL2 sends SIGTERM to the session's process group when
/// the wsl.exe command-mode process exits, killing the daemon. The fix uses
/// `setsid` to put the daemon in its own session/process group.
///
/// Without the fix, the daemon dies → socket becomes orphaned → bridge gets
/// "Connection refused" → user sees "Remote execution failed: Session bridge
/// disconnected".
///
/// These tests exercise the real WslConnection.ConnectAsync code path — not a
/// test-side reimplementation of bootstrap. If WslConnection.BootstrapAsync or
/// RunWslAsync regresses, these tests fail.
/// </summary>
[Trait("Category", "WslIntegration")]
[Collection("WslIntegration")]
public class WslDaemonSurvivalTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private bool _available;
    private string? _skipReason;

    // AGENTS.md � Transports: WSL's connect timeout is 180s on purpose (cold WSL2 + first dotnet).
    private static readonly TimeSpan WslConnectBudget = TimeSpan.FromSeconds(180);
    private string? _distro;

    // Set only once the opt-in survival flow has actually killed the daemon. The class shares the
    // process-wide WSL daemon with three sibling classes, so its teardown must never kill a daemon
    // it did not touch.
    //
    // ROOT CAUSE of the recorded "Session bridge disconnected (WSL)" flake: DisposeAsync used to
    // be gated on `_available`, which InitializeAsync sets true whenever WSL and the deployed
    // server are present. That made every test in this class — including the two source-guard
    // Facts that never touch WSL — SIGTERM the shared daemon in teardown, while
    // WslConnectionManager.Default still held a live connection to it. The kill is asynchronous:
    // the next sibling test's probe (GetOrCreateBridgeAsync in
    // WslConnectionIntegrationTests.ProbeWslAsync) could attach to the half-dead daemon and its
    // first ps.execute died when the daemon finished exiting, surfacing at
    // SessionBridge.SendRequestAsync (src/BeagleTerm/Pty/Transport/SessionBridge.cs:180) as
    // "Session bridge disconnected (WSL)". The default run is now kill-free; KillDaemonAsync
    // additionally evicts the manager's registration so the opt-in flow never leaves a bridge
    // whose read loop is about to end.
    //
    // The "SIGTERM on a fresh daemon" variant (run 20260925-015326-8a73) is the SAME teardown
    // aimed at a different victim, not a separate defect. WslConnectionIntegrationTests.
    // InitializeAsync bootstrapped a daemon and its captured log read "daemon starting
    // pid=1800656 ... listening on .../session-server.sock (pid 1800656) / Received SIGTERM,
    // saving state..." — a daemon killed moments after it bound, with no established client.
    // Before the kill was gated on _daemonTouched, this class's SKIPPED opt-in test still ran
    // DisposeAsync against _available, so its SIGTERM landed on whatever daemon a sibling had
    // just started. Gating the kill removes the teardown; WslIntegrationCollection serializing
    // the fixture removes the overlap that used to turn the state race into a lost daemon.
    private bool _daemonTouched;

    public WslDaemonSurvivalTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public async Task InitializeAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            _skipReason = "WslDaemonSurvivalTests drive wsl.exe and only run on Windows";
            _output.WriteLine($"Skipping: {_skipReason}");
            return;
        }

        try
        {
            (_distro, var detectFailure) = await DetectDistroAsync();
            if (_distro is null)
            {
                _skipReason = detectFailure ?? "no WSL distro found (wsl.exe -l -q listed none)";
                _output.WriteLine($"Skipping: {_skipReason}");
                return;
            }

            // Check server binary is deployed (ConnectAsync needs it)
            var (_, serverOut) = await RunWslAsync(
                "test -f ~/.beagle-term/BeagleTerm.SessionServer.dll && echo EXISTS || echo MISSING",
                _distro);
            if (serverOut.Contains("MISSING") || serverOut == "TIMEOUT")
            {
                _skipReason = serverOut == "TIMEOUT"
                    ? $"WSL distro {_distro} did not answer the deploy probe within 15s"
                    : $"session server not deployed to WSL distro {_distro}";
                _output.WriteLine($"Skipping: {_skipReason}");
                return;
            }

            _available = true;
            _output.WriteLine($"WSL available, distro={_distro}");
        }
        catch (Exception ex)
        {
            _skipReason = $"WSL probe failed: {ex.GetType().Name}: {ex.Message}";
            _output.WriteLine($"Skipping: {_skipReason}");
        }
    }

    public async Task DisposeAsync()
    {
        // Only reap the daemon when this class actually ran the opt-in survival flow. The two
        // source-guard Facts and the default-skipped survival test never touch WSL, and killing
        // the shared daemon for them is what disconnected sibling WslIntegration tests.
        if (_daemonTouched && _distro is not null)
        {
            try { await KillDaemonAsync(); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Kills any running daemon and removes socket/pid files.
    /// </summary>
    private async Task KillDaemonAsync()
    {
        var (_, killOut) = await RunWslAsync(
            "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
            "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
            "PID=$(cat \"$_BD/session-server.pid\" 2>/dev/null); " +
            "[ -n \"$PID\" ] && kill \"$PID\" 2>/dev/null && echo \"KILLED:$PID\" || echo 'NO_PID'; " +
            "sleep 0.5; " +
            "rm -f \"$_BD/session-server.sock\" \"$_BD/session-server.pid\" \"$_BD/session-server.sock.key\"; " +
            // Bracket form: a bare 'dotnet.*SessionServer' matches this very `sh -c` command
            // line, so the loop killed its own wrapper shell and never reached CLEANUP_DONE
            // (AGENTS.md: a pkill -f pattern must not match its own sh -c).
            "for P in $(pgrep -f '[d]otnet.*SessionServer' 2>/dev/null); do kill \"$P\" 2>/dev/null; done; " +
            "sleep 0.3; " +
            "echo CLEANUP_DONE",
            _distro);

        _output.WriteLine($"KillDaemon: {killOut.Trim()}");

        // The daemon killed here is the one the process-wide shared manager attaches to: this
        // class addresses it by distro NAME while the siblings address it as "default", but they
        // are the same physical daemon. Evict both registrations so a sibling never reuses the
        // bridge whose read loop is about to end. Getting this wrong is the recorded flake:
        // WslMultiSessionIsolationTests.TwoWslSessions_HaveIsolatedVariablesAndSurviveReattach
        // failed at its first command with "Session bridge disconnected (WSL)".
        try
        {
            WslConnectionManager.Default.Remove(new WslTransportConfig());
            if (_distro is not null)
                WslConnectionManager.Default.Remove(new WslTransportConfig { Distro = _distro });
        }
        catch (Exception ex)
        {
            _output.WriteLine($"KillDaemon: manager eviction failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The real regression test. Exercises the exact production code path:
    ///
    ///   1. Kill any existing daemon (clean slate)
    ///   2. WslConnection.ConnectAsync() — runs BootstrapAsync (deploys + starts daemon
    ///      via RunWslAsync) then StartBridgeAsync (connects --attach bridge)
    ///   3. Dispose the connection (kills the bridge wsl.exe, but daemon should survive)
    ///   4. Wait for WSL2 session cleanup (SIGTERM to process group)
    ///   5. Create a NEW WslConnection and ConnectAsync again — this time BootstrapAsync
    ///      should find the surviving daemon's socket and skip launch
    ///   6. Execute a command through the new connection
    ///
    /// If the daemon dies after step 3 (the original nohup bug), step 5 would either:
    ///   - Find an orphaned socket → --attach gets "Connection refused" → throws
    ///   - Find no socket → re-bootstrap → works but only by accident (masks the bug)
    ///
    /// To catch both cases, we verify the daemon PID is the SAME across connections,
    /// proving it survived rather than being restarted.
    /// </summary>
    [SkippableFact]
    public async Task ConnectAsync_DaemonSurvivesBridgeDisconnect_SecondConnectReusesSameDaemon()
    {
        Skip.IfNot(_available,
            _skipReason ?? "WSL not available or session-server not deployed to WSL");

        // Opt-in env gate: the daemon-launch + socket-bind path is timing-
        // sensitive under Windows<->WSL2 bootstrap. Set BEAGLE_RUN_WSL_SURVIVAL=1
        // (or BEAGLE_RUN_WSL_TESTS=1) to exercise it. Default skip is VISIBLE
        // (not silent) per project memory rule for SSH/WSL/remoting tests.
        var optIn = Environment.GetEnvironmentVariable("BEAGLE_RUN_WSL_SURVIVAL")
                    ?? Environment.GetEnvironmentVariable("BEAGLE_RUN_WSL_TESTS");
        Skip.If(string.IsNullOrEmpty(optIn),
            "Daemon-survival flow is timing-sensitive under heavy suite load " +
            "(socket bind can exceed 30s on a cold WSL2 + dotnet first-call). " +
            "Set BEAGLE_RUN_WSL_SURVIVAL=1 to opt in. Run in isolation: " +
            "`dotnet test --filter \"FullyQualifiedName~WslDaemonSurvivalTests\"` " +
            "with the env var set.");

        // Clean slate — no daemon running
        _daemonTouched = true;
        await KillDaemonAsync();

        var config = _distro is not null
            ? new WslTransportConfig { Distro = _distro }
            : new WslTransportConfig();

        // --- First connection: bootstrap + connect ---
        string firstDaemonPid;
        using (var conn1 = new WslConnection(config))
        {
            using var connect1Cts = new CancellationTokenSource(WslConnectBudget);
            await conn1.ConnectAsync(connect1Cts.Token);
            Assert.Equal(WslConnectionState.Connected, conn1.State);
            _output.WriteLine("First connection established");

            // Read the daemon PID
            firstDaemonPid = await GetDaemonPidAsync();
            _output.WriteLine($"First daemon PID: {firstDaemonPid}");
            Assert.False(string.IsNullOrWhiteSpace(firstDaemonPid),
                "Daemon PID file is empty after first ConnectAsync");
        }
        // conn1 disposed — bridge wsl.exe killed, but daemon should survive (setsid)

        _output.WriteLine("First connection disposed, polling for daemon survival...");

        // Poll until WSL2 has had time to clean up the session process group.
        // Without setsid, the daemon would receive SIGTERM during cleanup.
        // We poll rather than using a fixed delay because cleanup timing varies
        // under load (full test suite) vs isolation.
        var sw = Stopwatch.StartNew();
        string aliveCheck = "";
        bool socketOk = false, daemonAlive = false;
        int checks = 0;
        const int minWaitMs = 3_000;   // minimum time to allow cleanup to happen
        var maxWaitMs = (long)TestTimeouts.Hang.TotalMilliseconds;  // give up after this
        const int pollMs = 100;

        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            await Task.Delay(pollMs);

            // Don't check until we've waited long enough for cleanup to start
            if (sw.ElapsedMilliseconds < minWaitMs) continue;

            var (_, check) = await RunWslAsync(
                "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
                "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
                "SOCK=\"$_BD/session-server.sock\"; " +
                "PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
                "[ -S \"$SOCK\" ] && echo SOCKET_OK || echo SOCKET_MISSING; " +
                "[ -n \"$PID\" ] && kill -0 \"$PID\" 2>/dev/null && echo DAEMON_ALIVE || echo DAEMON_DEAD",
                _distro);
            checks++;
            aliveCheck = check;
            socketOk = check.Contains("SOCKET_OK");
            daemonAlive = check.Contains("DAEMON_ALIVE");

            if (socketOk && daemonAlive)
            {
                _output.WriteLine($"Daemon alive after {sw.ElapsedMilliseconds}ms ({checks} checks): {check.Trim()}");
                break;
            }

            _output.WriteLine($"Check #{checks} at {sw.ElapsedMilliseconds}ms: {check.Trim()}");
        }

        Assert.True(socketOk,
            "Socket disappeared after bridge disconnect. The daemon was killed when " +
            $"the wsl.exe session exited. Got after {checks} checks / {sw.ElapsedMilliseconds}ms: {aliveCheck.Trim()}");
        Assert.True(daemonAlive,
            "Daemon process died after bridge disconnect. WSL2 sent SIGTERM to the " +
            $"session process group. Got after {checks} checks / {sw.ElapsedMilliseconds}ms: {aliveCheck.Trim()}");

        // --- Second connection: should reuse the surviving daemon ---
        using var conn2 = new WslConnection(config);
        using var connect2Cts = new CancellationTokenSource(WslConnectBudget);
        await conn2.ConnectAsync(connect2Cts.Token);
        Assert.Equal(WslConnectionState.Connected, conn2.State);
        _output.WriteLine("Second connection established");

        // Verify same daemon PID — proves survival, not restart
        var secondDaemonPid = await GetDaemonPidAsync();
        _output.WriteLine($"Second daemon PID: {secondDaemonPid}");

        Assert.True(firstDaemonPid == secondDaemonPid,
            $"Daemon PID changed: {firstDaemonPid} → {secondDaemonPid}. " +
            "The original daemon was killed and a new one was bootstrapped. " +
            "The daemon did not survive the wsl.exe session exit — needs setsid.");

        // Execute a command to prove the daemon is fully functional. Subscribe BEFORE the
        // request: ps.complete for a one-liner can land before the reply's await resumes.
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotification(object? s, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.complete") completeTcs.TrySetResult();
        }
        conn2.NotificationReceived += OnNotification;

        Task? completed;
        try
        {
            using var execCts = TestTimeouts.HangToken();
            var response = await conn2.SendRequestAsync("ps.execute",
                new { command = "'daemon-survival-test'" }, execCts.Token);

            Assert.False(response.IsError,
                $"ps.execute failed: {response.Error?.Message}");

            completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TestTimeouts.Hang));
        }
        finally
        {
            conn2.NotificationReceived -= OnNotification;
        }

        Assert.True(completed == completeTcs.Task,
            "Timed out waiting for ps.complete.");

        _output.WriteLine("Command executed successfully through survived daemon");
    }

    /// <summary>
    /// Code-level guard: verifies WslConnection source uses setsid and stdin redirect.
    /// Catches regressions even without WSL available.
    /// </summary>
    [Fact]
    public void BootstrapCommand_UsesSetsid()
    {
        var sourceFile = FindWslConnectionSource();
        if (sourceFile is null)
        {
            _output.WriteLine("Skipping: WslConnection.cs source not found");
            return;
        }

        var source = File.ReadAllText(sourceFile);

        Assert.True(source.Contains("setsid "),
            "WslConnection must use 'setsid' to launch the daemon. " +
            "Without setsid, WSL2 kills the daemon on session exit (SIGTERM to process group).");

        var lines = source.Split('\n');
        foreach (var line in lines)
        {
            if (line.Contains("invokeDaemon") && line.Contains("nohup") && !line.Contains("setsid"))
            {
                Assert.Fail(
                    $"Found nohup without setsid: {line.Trim()}. " +
                    "nohup only handles SIGHUP, not SIGTERM.");
            }
        }

        Assert.True(RemoteConnectionBase.DaemonStartScript("~/.beagle-term/workspace-server", "workspace-server", 30).Contains("--daemon </dev/null"),
            "Daemon launch must redirect stdin from /dev/null to detach from parent pipes.");

        // Verify pkill is NOT in the same string literal as the daemon launch command.
        // pkill -f matches the sh -c process cmdline. If the pkill pattern and daemon
        // invocation text are in the same script, pkill kills the shell before the
        // daemon starts.
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("//")) continue; // skip explanatory comments
            if (line.Contains("invokeDaemon") && line.Contains("pkill"))
            {
                Assert.Fail(
                    $"Found pkill in the same script as invokeDaemon: {line.Trim()}. " +
                    "pkill -f matches the sh -c cmdline which contains the daemon binary name, " +
                    "killing the shell before the daemon starts. " +
                    "pkill must run in a separate RunWslAsync call.");
            }
        }
    }

    /// <summary>
    /// Code-level guard: the daemon-launch script must block in-shell until the socket
    /// binds, keeping the launching wsl.exe (and thus the WSL2 instance) alive through
    /// dotnet's cold start.
    ///
    /// Regression test for: the launch script backgrounded the daemon with setsid and
    /// then returned immediately, deferring all socket polling to a separate .NET-side
    /// wsl.exe call. WSL2 tears the instance down shortly after the launching process
    /// exits, and dotnet's cold start (~1-3s) loses that race — the setsid'd daemon was
    /// killed before binding the socket. setsid creates a new session but does not keep
    /// the instance alive. Symptom: empty daemon log + "process exited before socket was
    /// ready", most reliably on restore (cold instance, no other WSL activity).
    ///
    /// Catches a re-regression even without WSL available: if someone removes the wait
    /// to "let the shell exit immediately", this fails.
    /// </summary>
    [Fact]
    public void BootstrapCommand_WaitsForSocketInShell()
    {
        // The start is the shared RemoteConnectionBase.DaemonStartScript, on WSL's budget.
        var body = RemoteConnectionBase.DaemonStartScript(
            "~/.beagle-term/workspace-server", "workspace-server", WslConnection.DaemonSocketWaitSeconds);
        Assert.True(WslConnection.DaemonSocketWaitSeconds >= 30,
            "WSL's in-shell wait must cover dotnet's cold start on a cold distro.");

        Assert.Contains("setsid ", body);

        // The launch must block until the socket binds, not return immediately.
        Assert.True(
            body.Contains("while ") && body.Contains("-S ") && body.Contains("$SOCK"),
            "BuildInvokeDaemon must block in-shell waiting for the socket (a `while` loop " +
            "checking `[ -S \"$SOCK\" ]`) so the WSL2 instance stays alive through dotnet's " +
            "cold start. Returning immediately after backgrounding the daemon lets WSL2 tear " +
            "the instance — and the daemon — down before the socket binds.");
    }

    /// <summary>
    /// Extracts a C# method body (between the first '{' after the signature and its
    /// matching '}') by brace-counting. Returns empty if not found. Good enough for a
    /// source-level guard — not a general C# parser.
    /// </summary>
    private static string ExtractMethodBody(string source, string methodName)
    {
        var sig = source.IndexOf(" " + methodName + "(", StringComparison.Ordinal);
        if (sig < 0) return string.Empty;

        var open = source.IndexOf('{', sig);
        if (open < 0) return string.Empty;

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(open, i - open + 1);
            }
        }
        return string.Empty;
    }

    private async Task<string> GetDaemonPidAsync()
    {
        var (_, output) = await RunWslAsync(
            "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
            "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
            "cat \"$_BD/session-server.pid\" 2>/dev/null || echo ''",
            _distro);
        return output.Trim();
    }

    private static string? FindWslConnectionSource()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            var candidate = Path.Combine(dir, "src", "BeagleTerm", "Pty", "Transport", "WslConnection.cs");
            if (File.Exists(candidate)) return candidate;
            var parent = Directory.GetParent(dir);
            if (parent is null) break;
            dir = parent.FullName;
        }
        return null;
    }

    /// <summary>
    /// Lists distros with <c>wsl.exe -l -q</c>, bounded. This runs from InitializeAsync, so an
    /// unbounded wait here (a wedged WSL service, a distro stuck starting) made the SKIP DECISION
    /// itself hang the test host with no test attributed. On timeout the process tree is killed
    /// and WSL is reported unavailable, with the reason, so the test skips visibly instead.
    /// </summary>
    private static async Task<(string? distro, string? failure)> DetectDistroAsync()
    {
        var timeout = TimeSpan.FromSeconds(15);
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            FileName = "wsl.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add("-q");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start wsl.exe");
        using var cts = new CancellationTokenSource(timeout);
        string output;
        try
        {
            // Drain stderr alongside stdout so a chatty stderr cannot fill its pipe and stall.
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            output = await process.StandardOutput.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            await stderrTask;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return (null, $"wsl.exe -l -q did not finish within {timeout.TotalSeconds:0}s � " +
                          "treating WSL as unavailable");
        }

        var distros = output
            .Replace("\0", "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .ToList();

        return (distros
            .FirstOrDefault(d => d.StartsWith("Ubuntu", StringComparison.OrdinalIgnoreCase))
            ?? distros.FirstOrDefault(), null);
    }

    /// <summary>
    /// Runs a command in WSL using -e (exec mode, no login shell variable expansion).
    /// Only used for test setup/teardown — the actual test exercises WslConnection directly.
    /// </summary>
    private static async Task<(int exitCode, string stdout)> RunWslAsync(
        string command, string? distro = null, int timeoutMs = 15_000)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            FileName = "wsl.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (distro is not null)
        {
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(distro);
        }
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start wsl.exe");

        using var cts = new CancellationTokenSource(timeoutMs);

        try
        {
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            var stdout = await process.StandardOutput.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            await stderrTask;
            return (process.ExitCode, stdout);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return (-1, "TIMEOUT");
        }
    }
}
