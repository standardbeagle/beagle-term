using Xunit;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.Tests.Pty;

public class WslConnectionTests
{
    [Fact]
    public void Constructor_SetsInitialState_Disconnected()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        using var connection = new WslConnection(config);

        Assert.Equal(WslConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public void Host_WithDistro_ShowsDistroName()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        using var connection = new WslConnection(config);

        Assert.Equal("WSL:Ubuntu", connection.Host);
    }

    [Fact]
    public void Host_DefaultDistro_ShowsWSL()
    {
        var config = new WslTransportConfig();
        using var connection = new WslConnection(config);

        Assert.Equal("WSL", connection.Host);
    }

    [Fact]
    public void Config_ExposesConfig()
    {
        var config = new WslTransportConfig { Distro = "Debian" };
        using var connection = new WslConnection(config);

        Assert.Same(config, connection.Config);
    }

    [Fact]
    public void Dispose_SetsStateToDisconnected()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var connection = new WslConnection(config);
        connection.Dispose();

        Assert.Equal(WslConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var connection = new WslConnection(config);

        connection.Dispose();
        connection.Dispose(); // Should not throw

        Assert.Equal(WslConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public async Task SendRequestAsync_BeforeConnect_Throws()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        using var connection = new WslConnection(config);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.SendRequestAsync("session.list"));
    }

    [Fact]
    public async Task SendNotificationAsync_BeforeConnect_Throws()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        using var connection = new WslConnection(config);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.SendNotificationAsync("session.input", new { data = "x" }));
    }

    [Fact]
    public async Task ConnectAsync_StateIsConsistentAfterAttempt()
    {
        var config = new WslTransportConfig { Distro = "NonexistentDistro-12345" };
        using var connection = new WslConnection(config);

        // ConnectAsync may succeed (wsl.exe available with default fallback) or fail
        // (distro doesn't exist). Either way, state must be consistent.
        try
        {
            await connection.ConnectAsync();
            // If connect succeeded, state must be Connected
            Assert.Equal(WslConnectionState.Connected, connection.State);
        }
        catch
        {
            // If connect failed, state must reset to Disconnected
            Assert.Equal(WslConnectionState.Disconnected, connection.State);
        }
    }
    /// <summary>
    /// Regression guard for the cold-boot timeout bug: the first wsl.exe call against a
    /// stopped distro pays the full WSL2 + systemd boot cost (~13.5s measured, worse under
    /// load), which used to blow the probe's 10s budget and surface as a generic 10s
    /// "connection timed out" — while local/workspace connections (no WSL boot) succeeded.
    /// A dedicated cold-boot warm-up stage now absorbs that latency. This test ensures the
    /// sum of every sequential per-stage timeout still fits within the outer ConnectTimeout,
    /// so a worst-case cold connect can never have its stage-specific error pre-empted by a
    /// generic outer-deadline timeout.
    /// </summary>
    [Fact]
    public void StageTimeouts_SumWithinOuterConnectDeadline()
    {
        // Worst case: cold boot AND a redeploy AND a daemon start all happen on one connect.
        var stageSumMs =
            WslConnection.ColdBootTimeoutMs +
            WslConnection.ProbeTimeoutMs +
            WslConnection.DeployTimeoutMs +
            WslConnection.DaemonStartTimeoutMs;

        var outer = WslConnectionManager.Default.ConnectTimeout;

        Assert.True(stageSumMs <= outer.TotalMilliseconds,
            $"Sequential WSL stage timeouts sum to {stageSumMs}ms which exceeds the outer " +
            $"ConnectTimeout of {outer.TotalMilliseconds}ms — a cold connect that hits the " +
            $"worst case would surface a generic timeout instead of the stage-specific error.");

        // And the cold-boot budget must comfortably exceed observed cold-boot latency.
        Assert.True(WslConnection.ColdBootTimeoutMs >= 30_000,
            "Cold-boot warm-up budget should comfortably exceed measured cold-boot latency " +
            "(~13.5s) with headroom for loaded machines.");
    }
}

/// <summary>
/// Pinning tests for the shared bridge lifecycle extracted into
/// <see cref="RemoteConnectionBase"/>. The once-only disconnect latch is the
/// load-bearing invariant: the read-loop EOF path and the health watchdog can both
/// reach OnBridgeDisconnected, and a second raise would double-fire reconnect logic.
/// </summary>
public class RemoteConnectionBaseTests
{
    private static void RaiseBridgeDisconnected(object connection, string reason)
    {
        var method = connection.GetType().GetMethod(
            "OnBridgeDisconnected",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        method.Invoke(connection, new object?[]
        {
            connection,
            new TransportDisconnectedEventArgs(reason)
        });
    }

    [Theory]
    [InlineData(typeof(WslConnection))]
    [InlineData(typeof(WorkspaceConnection))]
    public void BothTransports_DeriveFromRemoteConnectionBase(Type transport)
    {
        Assert.True(typeof(RemoteConnectionBase).IsAssignableFrom(transport),
            $"{transport.Name} must share the extracted bridge/watchdog lifecycle.");
    }

    [Fact]
    public void WatchdogLoop_IsDefinedOnceOnTheBase()
    {
        const System.Reflection.BindingFlags All =
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.DeclaredOnly;

        Assert.NotNull(typeof(RemoteConnectionBase).GetMethod("HealthWatchdogLoopAsync", All));
        Assert.Null(typeof(WslConnection).GetMethod("HealthWatchdogLoopAsync", All));
        Assert.Null(typeof(WorkspaceConnection).GetMethod("HealthWatchdogLoopAsync", All));
    }

    /// <summary>Puts a WSL connection in a state only a completed ConnectAsync reaches.</summary>
    private static void SetWslState(WslConnection connection, WslConnectionState state)
        => typeof(WslConnection)
            .GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(connection, state);

    [Fact]
    public void Disconnect_FiresExactlyOnce_EvenWhenRaisedTwice()
    {
        using var connection = new WslConnection(new WslTransportConfig { Distro = "Ubuntu" });
        SetWslState(connection, WslConnectionState.Connected);

        var fired = 0;
        connection.Disconnected += (_, _) => Interlocked.Increment(ref fired);

        RaiseBridgeDisconnected(connection, "eof");
        RaiseBridgeDisconnected(connection, "watchdog");

        Assert.Equal(1, fired);
        Assert.Equal(WslConnectionState.Disconnected, connection.State);
    }

    [Theory]
    [InlineData(WslConnectionState.Disconnected)]
    [InlineData(WslConnectionState.Bootstrapping)]
    public void WslBridgeDrop_BeforeConnected_DoesNotRaiseDisconnected(WslConnectionState state)
    {
        // An --attach that drops during bootstrap (bridge:verify) belongs to ConnectAsync, which
        // retries or throws. WSL raised Disconnected for it anyway — the loss of a connection
        // that was never Connected — and the manager, finding the connection unpublished,
        // disposed it underneath its own connect. SSH has always swallowed this.
        using var connection = new WslConnection(new WslTransportConfig { Distro = "Ubuntu" });
        SetWslState(connection, state);

        var fired = 0;
        connection.Disconnected += (_, _) => Interlocked.Increment(ref fired);

        RaiseBridgeDisconnected(connection, "eof during bridge:verify");

        Assert.Equal(0, fired);
    }

    [Fact]
    public void SshBridgeDrop_BeforeConnected_DoesNotRaiseDisconnected()
    {
        // The contract WSL now matches, pinned on the transport that already had it.
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "host.invalid" });

        var fired = 0;
        connection.Disconnected += (_, _) => Interlocked.Increment(ref fired);

        RaiseBridgeDisconnected(connection, "eof during bridge:verify");

        Assert.Equal(0, fired);
    }
}

public class WslConnectionStateTests
{
    [Fact]
    public void Enum_HasExpectedValues()
    {
        Assert.Equal(0, (int)WslConnectionState.Disconnected);
        Assert.Equal(1, (int)WslConnectionState.Bootstrapping);
        Assert.Equal(2, (int)WslConnectionState.Connected);
    }
}

/// <summary>
/// Tests for WslConnection probe result parsing (internal static method).
/// </summary>
public class WslProbeParsingTests
{
    [Fact]
    public void ParseProbeResult_FullOutput_ParsesAllFields()
    {
        var output = """
            DOTNET_VERSION=10.0.100
            DOTNET_PATH=/usr/bin/dotnet
            SETSID_PATH=/usr/bin/setsid
            SHELL=/bin/bash
            VERSION_SC=abc123
            VERSION_FD=def456
            BINARY=EXISTS
            SOCKET=RUNNING
            """;

        var result = WslConnection.ParseProbeResult(output);

        Assert.Equal("10.0.100", result.DotnetVersion);
        Assert.Equal("/usr/bin/dotnet", result.DotnetPath);
        Assert.Equal("/usr/bin/setsid", result.SetsidPath);
        Assert.Equal("/bin/bash", result.Shell);
        Assert.Equal("abc123", result.VersionSc);
        Assert.Equal("def456", result.VersionFd);
        Assert.True(result.BinaryExists);
        Assert.True(result.SocketRunning);
    }

    [Fact]
    public void ParseProbeResult_MissingValues_ReturnsNulls()
    {
        var output = """
            DOTNET_VERSION=MISSING
            DOTNET_PATH=MISSING
            SHELL=/bin/zsh
            VERSION_SC=MISSING
            VERSION_FD=MISSING
            BINARY=MISSING
            SOCKET=STOPPED
            """;

        var result = WslConnection.ParseProbeResult(output);

        Assert.Equal("MISSING", result.DotnetVersion);
        Assert.Null(result.DotnetPath);
        Assert.Equal("/bin/zsh", result.Shell);
        Assert.Null(result.VersionSc);
        Assert.Null(result.VersionFd);
        Assert.False(result.BinaryExists);
        Assert.False(result.SocketRunning);
    }

    [Fact]
    public void ParseProbeResult_EmptyOutput_ReturnsDefaults()
    {
        var result = WslConnection.ParseProbeResult("");

        Assert.Equal("MISSING", result.DotnetVersion);
        Assert.Equal("bash", result.Shell);
        Assert.Null(result.VersionSc);
        Assert.Null(result.VersionFd);
        Assert.False(result.BinaryExists);
        Assert.False(result.SocketRunning);
    }

    [Fact]
    public void ParseProbeResult_ExtraWhitespace_TrimsLines()
    {
        var output = "  DOTNET_VERSION=10.0.0  \n  SHELL=/bin/bash  \n  VERSION_SC=hash1  \n  VERSION_FD=hash2  \n  BINARY=EXISTS  \n  SOCKET=RUNNING  \n";

        var result = WslConnection.ParseProbeResult(output);

        Assert.Equal("10.0.0", result.DotnetVersion);
        Assert.Equal("/bin/bash", result.Shell);
        Assert.Equal("hash1", result.VersionSc);
        Assert.Equal("hash2", result.VersionFd);
        Assert.True(result.BinaryExists);
        Assert.True(result.SocketRunning);
    }
}

/// <summary>
/// Tests for the WSL bootstrap version-mismatch and redeploy decision logic.
/// These exercise the same conditional paths as BootstrapAsync to verify that
/// a running daemon with a stale binary triggers a redeploy.
/// </summary>
public class WslBootstrapDecisionTests
{
    [Fact]
    public void VersionMismatch_WithRunningSocket_TriggersRedeploy()
    {
        // Old binary deployed with hash "oldhash"; local DLL now has "newhash".
        // Even though the socket is running, the version mismatch must trigger deploy.
        var output = "DOTNET_VERSION=10.0.100\nDOTNET_PATH=/usr/bin/dotnet\nSHELL=/bin/bash\n" +
                     "VERSION_SC=oldhash\nVERSION_FD=oldhash-fd\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WslConnection.ParseProbeResult(output);
        var useFd = BeagleTerm.Utilities.ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        var localHash = "newhash-fd"; // current binary, different from deployed
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var needsDeploy = remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.True(needsDeploy, "Hash mismatch must trigger redeploy even if socket is running");
        Assert.True(needsDaemonStart, "Daemon must restart after redeploy");
    }

    [Fact]
    public void VersionMatch_WithRunningSocket_SkipsDeployAndStart()
    {
        // Binary was already deployed with the current hash; daemon is running.
        var output = "DOTNET_VERSION=10.0.100\nDOTNET_PATH=/usr/bin/dotnet\nSHELL=/bin/bash\n" +
                     "VERSION_SC=hash-sc\nVERSION_FD=current-hash\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WslConnection.ParseProbeResult(output);
        var useFd = BeagleTerm.Utilities.ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        var localHash = "current-hash";
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var needsDeploy = remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.False(needsDeploy, "No redeploy needed when hash matches");
        Assert.False(needsDaemonStart, "No daemon restart needed when running with current binary");
    }

    [Fact]
    public void NullLocalHash_DoesNotTriggerDeploy()
    {
        // No embedded server binaries in app dir (dev mode without full build artifacts).
        // Without a local hash, needsDeploy must remain false to avoid an impossible deploy.
        var output = "DOTNET_VERSION=10.0.100\nDOTNET_PATH=/usr/bin/dotnet\nSHELL=/bin/bash\n" +
                     "VERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WslConnection.ParseProbeResult(output);

        // Simulate: embeddedDir is null → localHash is null
        string? localHash = null;
        string? embeddedDir = null;
        var remoteHash = probe.VersionFd; // irrelevant when localHash is null
        var needsDeploy = embeddedDir is not null && localHash is not null && remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.False(needsDeploy, "Cannot deploy without embedded server dir");
        Assert.False(needsDaemonStart, "Socket is running and no deploy triggered");
    }

    [Fact]
    public void MissingVersionFile_TriggersRedeploy()
    {
        // Binary on disk, socket running, but .version-fd file was never written.
        // This is the "manual deploy without bootstrap" scenario where sm.connect can fail.
        var output = "DOTNET_VERSION=10.0.100\nDOTNET_PATH=/usr/bin/dotnet\nSHELL=/bin/bash\n" +
                     "VERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WslConnection.ParseProbeResult(output);
        var useFd = BeagleTerm.Utilities.ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        var localHash = "current-hash"; // local DLL is present
        var embeddedDir = "/app/session-server/linux-x64-fd"; // non-null = present
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var needsDeploy = embeddedDir is not null && localHash is not null && remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.True(needsDeploy, "Missing version file (null remoteHash) must trigger redeploy");
        Assert.True(needsDaemonStart, "Daemon must restart to run updated binary");
    }
}

public class WslSocketPollingTests
{
    [Fact]
    public void ShouldFailDaemonDead_BeforeGracePeriod_ReturnsFalse()
    {
        Assert.False(WslConnection.ShouldFailDaemonDead(10, TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void ShouldFailDaemonDead_AfterGracePeriodWithTooFewSamples_ReturnsFalse()
    {
        Assert.False(WslConnection.ShouldFailDaemonDead(2, TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void ShouldFailDaemonDead_AfterGracePeriodWithEnoughSamples_ReturnsTrue()
    {
        Assert.True(WslConnection.ShouldFailDaemonDead(3, TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void BuildSocketPollScript_FrameworkDependent_MatchesCurrentUserDaemonOnly()
    {
        var script = WslConnection.BuildSocketPollScript(useFdInvocation: true);

        Assert.Contains("$(cd ~ && pwd)/.beagle-term/BeagleTerm.SessionServer.dll", script);
        Assert.Contains(" --daemon", script);
        Assert.DoesNotContain("pgrep", script);
    }

    [Fact]
    public void BuildSocketPollScript_SelfContained_MatchesCurrentUserDaemonOnly()
    {
        var script = WslConnection.BuildSocketPollScript(useFdInvocation: false);

        Assert.Contains("$(cd ~ && pwd)/.beagle-term/workspace-server", script);
        Assert.Contains(" --daemon", script);
        Assert.DoesNotContain("pgrep", script);
    }

    // --- the start's report, which a WSL start now trusts instead of polling behind it ----------

    [Theory]
    [InlineData("RUNNING", true)]
    [InlineData("RUNNING\n", true)]
    [InlineData("RUNNING\r\n", true)]
    [InlineData("banner\nRUNNING\n", true)]
    // Anything less than an unambiguous report is "not proven", and the poll runs as before.
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("FAILED: ", false)]
    [InlineData("FAILED: Unhandled exception", false)]
    [InlineData("FAILED: line one\nRUNNING", false)] // a log head that happens to end in the marker
    [InlineData("NOT RUNNING", false)]
    [InlineData("RUNNING\nsomething after", false)]
    public void DaemonStartReportedRunning_TrustsOnlyAnUnambiguousReport(string? output, bool expected)
        => Assert.Equal(expected, RemoteConnectionBase.DaemonStartReportedRunning(output));

    [Fact]
    public void DaemonStart_PollsFastForTheFirstSecond_WithinTheSameBudget()
    {
        using var _ = RemoteHostLayout.UseForTest(null);
        var script = RemoteConnectionBase.DaemonStartScript("~/.beagle-term/workspace-server", "workspace-server", 30);

        // Twenty 50ms ticks, ending early on the socket, then the 250ms loop from its fifth tick:
        // the first second is the four ticks it replaces, so 30s is still 120 ticks in all.
        var fast = script.IndexOf("_f=0; while [ $_f -lt 20 ] && [ ! -S \"$SOCK\" ]; do sleep 0.05;", StringComparison.Ordinal);
        var slow = script.IndexOf("_i=4; _ng=0; while [ $_i -lt 120 ]", StringComparison.Ordinal);
        Assert.True(fast > 0 && slow > fast, script);
        // The launch comes before both waits.
        Assert.True(script.IndexOf("--daemon </dev/null", StringComparison.Ordinal) < fast, script);
    }

    [Fact]
    public void WslStart_ReadsTheStartReport_AndKeepsThePollAsTheFallback()
    {
        // Every start (the bootstrap's, the previous install's after a failed upgrade, and the
        // force-restart) hands the script's output to the reader; the poll is still reached when
        // the report does not say RUNNING.
        var source = File.ReadAllText(FindSource("WslConnection.cs"));
        Assert.Equal(3, CountOf(source, "await AwaitSocketAfterStartAsync(report,"));
        Assert.Contains("if (DaemonStartReportedRunning(report))", source);
        Assert.Contains("await PollForSocketAsync(ct, userCt);", source);
    }

    [Fact]
    public void WslBootstrap_ProbesOnce_OnTheColdBootBudget()
    {
        // The warm-up call ran `dotnet --version` and the probe ran it again: one wsl.exe call and
        // one dotnet start too many on every connect. The probe IS the first call now.
        var source = File.ReadAllText(FindSource("WslConnection.cs"));
        Assert.Contains("await ProbeWslAsync(ct, ColdBootTimeoutMs, \"start\")", source);
        Assert.DoesNotContain("dotnet --version >/dev/null 2>&1; true", source);
    }

    private static int CountOf(string text, string needle) => text.Split(needle).Length - 1;

    private static string FindSource(string fileName)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "BeagleTerm", "Pty", "Transport", fileName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(fileName);
    }
}

public class SessionBridgeEventArgsTests
{
    [Fact]
    public void ReconnectedEventArgs_SetsProperties()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        using var conn = new WslConnection(config);
        var args = new SessionBridgeReconnectedEventArgs("default", conn);

        Assert.Equal("default", args.Key);
        Assert.Same(conn, args.NewBridge);
    }

    [Fact]
    public void ReconnectFailedEventArgs_SetsProperties()
    {
        var ex = new IOException("wsl process died");
        var args = new SessionBridgeReconnectFailedEventArgs("Ubuntu", ex);

        Assert.Equal("Ubuntu", args.Key);
        Assert.Same(ex, args.LastException);
    }
}
