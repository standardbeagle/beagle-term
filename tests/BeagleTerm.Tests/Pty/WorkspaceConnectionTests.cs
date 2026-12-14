using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Xunit;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.Tests.Pty;

public class WorkspaceConnectionTests
{
    [Theory]
    [InlineData("x86_64", "linux-x64")]
    [InlineData("aarch64", "linux-arm64")]
    public void MapArchToRid_SupportedArch_ReturnsCorrectRid(string arch, string expectedRid)
    {
        Assert.Equal(expectedRid, WorkspaceConnection.MapArchToRid(arch));
    }

    [Theory]
    [InlineData("armv7l")]
    [InlineData("i686")]
    [InlineData("ppc64le")]
    [InlineData("")]
    public void MapArchToRid_UnsupportedArch_ThrowsPlatformNotSupported(string arch)
    {
        var ex = Assert.Throws<PlatformNotSupportedException>(
            () => WorkspaceConnection.MapArchToRid(arch));
        Assert.Contains(arch, ex.Message);
    }

    [Fact]
    public void Constructor_SetsInitialState_Disconnected()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox" };
        using var connection = new WorkspaceConnection(config);

        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
    }

    // --- Live-bridge health watchdog decision (ShouldFailBridgeDead) ---
    // The watchdog raises Disconnected once `health` probes fail HealthWatchdogDeadThreshold (2)
    // times in a row, so a remote daemon death that never closes the --attach stdout (no EOF)
    // is still surfaced. A single failed probe must NOT disconnect (tolerates transient slowness).

    [Fact]
    public void ShouldFailBridgeDead_NoFailures_ReturnsFalse()
    {
        Assert.False(WorkspaceConnection.ShouldFailBridgeDead(0));
    }

    [Fact]
    public void ShouldFailBridgeDead_SingleFailure_ReturnsFalse()
    {
        Assert.False(WorkspaceConnection.ShouldFailBridgeDead(1));
    }

    [Fact]
    public void ShouldFailBridgeDead_ThresholdConsecutiveFailures_ReturnsTrue()
    {
        Assert.True(WorkspaceConnection.ShouldFailBridgeDead(2));
    }

    [Fact]
    public void ShouldFailBridgeDead_BeyondThreshold_ReturnsTrue()
    {
        Assert.True(WorkspaceConnection.ShouldFailBridgeDead(5));
    }

    [Fact]
    public void Constructor_ExposesConfig()
    {
        var config = new WorkspaceTransportConfig
        {
            Hostname = "devbox",
            Username = "alice",
            Port = 2222
        };
        using var connection = new WorkspaceConnection(config);

        Assert.Same(config, connection.Config);
    }

    [Fact]
    public void Host_WithUsername_FormatsAsUserAtHost()
    {
        var config = new WorkspaceTransportConfig
        {
            Hostname = "devbox.internal",
            Username = "deploy"
        };
        using var connection = new WorkspaceConnection(config);

        Assert.Equal("deploy@devbox.internal", connection.Host);
    }

    [Fact]
    public void Host_WithoutUsername_ReturnsHostnameOnly()
    {
        var config = new WorkspaceTransportConfig { Hostname = "server.local" };
        using var connection = new WorkspaceConnection(config);

        Assert.Equal("server.local", connection.Host);
    }

    [Fact]
    public void RemoteRid_BeforeConnect_IsNull()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox" };
        using var connection = new WorkspaceConnection(config);

        Assert.Null(connection.RemoteRid);
    }

    [Fact]
    public void Dispose_SetsStateToDisconnected()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox" };
        var connection = new WorkspaceConnection(config);
        connection.Dispose();

        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox" };
        var connection = new WorkspaceConnection(config);

        connection.Dispose();
        connection.Dispose();

        Assert.Equal(WorkspaceConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public void TryGetConnection_UnknownKey_ReturnsFalse()
    {
        var result = WorkspaceConnectionManager.Default.TryGetConnection(
            "nonexistent@host:9999", out var connection);

        Assert.False(result);
        Assert.Null(connection);
    }
}

public class WorkspaceConnectionStateTests
{
    [Fact]
    public void Enum_HasExpectedValues()
    {
        Assert.Equal(0, (int)WorkspaceConnectionState.Disconnected);
        Assert.Equal(1, (int)WorkspaceConnectionState.Bootstrapping);
        Assert.Equal(2, (int)WorkspaceConnectionState.Connected);
    }
}

public class WorkspaceNotificationEventArgsTests
{
    [Fact]
    public void Constructor_SetsProperties()
    {
        var args = new WorkspaceNotificationEventArgs("session.exited", null);

        Assert.Equal("session.exited", args.Method);
        Assert.Null(args.Params);
    }
}

public class WorkspaceConnectionManagerEventArgsTests
{
    [Fact]
    public void ReconnectedEventArgs_SetsProperties()
    {
        var config = new WorkspaceTransportConfig { Hostname = "host" };
        using var conn = new WorkspaceConnection(config);
        var args = new WorkspaceReconnectedEventArgs("user@host:22", conn);

        Assert.Equal("user@host:22", args.Key);
        Assert.Same(conn, args.NewConnection);
    }

    [Fact]
    public void ReconnectFailedEventArgs_SetsProperties()
    {
        var ex = new IOException("connection refused");
        var args = new WorkspaceReconnectFailedEventArgs("user@host:22", ex);

        Assert.Equal("user@host:22", args.Key);
        Assert.Same(ex, args.LastException);
    }
}

public class SshProbeParsingTests
{
    /// <summary>
    /// A probe that read no HOME reports "", and the payload path was <c>/&lt;file&gt;</c> — the
    /// filesystem root. It is refused with a message naming the real problem.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("~")]
    [InlineData("relative/dir")]
    public void RemoteUploadPath_RefusesAHomeThatIsNotAbsolute(string home)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => WorkspaceConnection.RemoteUploadPath(home, "up.tar.gz"));
        Assert.Contains("home directory", ex.Message);
    }

    [Theory]
    [InlineData("/home/me", "/home/me/up.tar.gz")]
    [InlineData("/home/me/", "/home/me/up.tar.gz")]
    public void RemoteUploadPath_PlacesTheFileUnderAnAbsoluteHome(string home, string expected)
        => Assert.Equal(expected, WorkspaceConnection.RemoteUploadPath(home, "up.tar.gz"));

    [Fact]
    public void ParseSshProbeResult_FullOutput_ParsesAllFields()
    {
        var output = """
            ARCH=x86_64
            DOTNET_VERSION=10.0.100
            HOME=/home/testuser
            VERSION_SC=abc123
            VERSION_FD=def456
            BINARY=EXISTS
            SOCKET=RUNNING
            """;

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("x86_64", result.Arch);
        Assert.Equal("10.0.100", result.DotnetVersion);
        Assert.Equal("/home/testuser", result.Home);
        Assert.Equal("abc123", result.VersionSc);
        Assert.Equal("def456", result.VersionFd);
        Assert.True(result.BinaryExists);
        Assert.True(result.SocketRunning);
    }

    [Fact]
    public void ParseSshProbeResult_MissingDotnet_ReturnsMISSING()
    {
        var output = """
            ARCH=aarch64
            DOTNET_VERSION=MISSING
            HOME=/home/deploy
            VERSION_SC=MISSING
            VERSION_FD=MISSING
            BINARY=MISSING
            SOCKET=STOPPED
            """;

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("aarch64", result.Arch);
        Assert.Equal("MISSING", result.DotnetVersion);
        Assert.Equal("/home/deploy", result.Home);
        Assert.Null(result.VersionSc);
        Assert.Null(result.VersionFd);
        Assert.False(result.BinaryExists);
        Assert.False(result.SocketRunning);
    }

    [Fact]
    public void ParseSshProbeResult_DotNet8_ReturnsVersion()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=8.0.303\nHOME=/root\nVERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=MISSING\nSOCKET=STOPPED\n";

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("8.0.303", result.DotnetVersion);
    }

    [Fact]
    public void ParseSshProbeResult_VersionWithBuildMetadata_PreservesFullString()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=10.0.100-preview.3+abcdef\nHOME=/home/u\nVERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=EXISTS\nSOCKET=STOPPED\n";

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("10.0.100-preview.3+abcdef", result.DotnetVersion);
    }

    [Fact]
    public void ParseSshProbeResult_EmptyOutput_ReturnsDefaults()
    {
        var result = WorkspaceConnection.ParseSshProbeResult("");

        Assert.Equal("x86_64", result.Arch);
        Assert.Equal("MISSING", result.DotnetVersion);
        Assert.Equal("", result.Home);
        Assert.Null(result.VersionSc);
        Assert.Null(result.VersionFd);
        Assert.False(result.BinaryExists);
        Assert.False(result.SocketRunning);
    }

    [Fact]
    public void ParseSshProbeResult_ExtraWhitespace_TrimsLines()
    {
        var output = "  ARCH=x86_64  \n  DOTNET_VERSION=10.0.0  \n  HOME=/home/u  \n  VERSION_SC=MISSING  \n  VERSION_FD=MISSING  \n  BINARY=EXISTS  \n  SOCKET=RUNNING  \n";

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("x86_64", result.Arch);
        Assert.Equal("10.0.0", result.DotnetVersion);
        Assert.True(result.BinaryExists);
        Assert.True(result.SocketRunning);
    }

    [Fact]
    public void ParseSshProbeResult_UnknownKeys_AreIgnored()
    {
        var output = "ARCH=x86_64\nFOO=bar\nDOTNET_VERSION=10.0.0\nHOME=/h\nVERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=MISSING\nSOCKET=STOPPED\n";

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("x86_64", result.Arch);
        Assert.Equal("10.0.0", result.DotnetVersion);
    }

    [Fact]
    public void ParseSshProbeResult_HomeWithEqualsSign_ParsesCorrectly()
    {
        // HOME value should be everything after the first '='
        var output = "ARCH=x86_64\nDOTNET_VERSION=10.0.0\nHOME=/home/user=special\nVERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=MISSING\nSOCKET=STOPPED\n";

        var result = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.Equal("/home/user=special", result.Home);
    }
}

public class WrapWithPhaseContextTests
{
    [Fact]
    public void WrapWithPhaseContext_GenericException_WrapsWithPhase()
    {
        var inner = new IOException("The process has exited");
        var result = WorkspaceConnection.WrapWithPhaseContext(inner, "bridge:connect", out var wrapped);

        Assert.True(result);
        // DESIGN-2: wrapping now produces a typed ConnectionFailedException so
        // the reason flows through to the state event.
        var cfx = Assert.IsType<ConnectionFailedException>(wrapped);
        Assert.Contains("bridge:connect", wrapped.Message);
        // The inner text is log-only detail: it must not reach the message the client sees.
        Assert.DoesNotContain("The process has exited", wrapped.Message);
        Assert.Contains("The process has exited", cfx.Detail);
        Assert.Same(inner, wrapped.InnerException);
    }

    [Fact]
    public void WrapWithPhaseContext_OperationCanceled_DoesNotWrap()
    {
        var ex = new OperationCanceledException("cancelled");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "ssh:connect", out var wrapped);

        Assert.False(result);
        Assert.Same(ex, wrapped);
    }

    [Fact]
    public void WrapWithPhaseContext_FileNotFound_WrapsWithReason()
    {
        // DESIGN-2: FileNotFound now wraps with a typed reason so the UI can
        // render "server missing on remote" rather than a generic failure.
        var ex = new FileNotFoundException("Workspace server not found at ~/...");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "bootstrap", out var wrapped);

        Assert.True(result);
        var cfx = Assert.IsType<ConnectionFailedException>(wrapped);
        Assert.Equal(ConnectionFailureReason.BootstrapFailed, cfx.Reason);
        Assert.Same(ex, cfx.InnerException);
    }

    [Fact]
    public void WrapWithPhaseContext_DaemonFailedMessage_WrapsWithReason()
    {
        var ex = new InvalidOperationException("Session daemon failed to start on host: detail");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "bootstrap", out var wrapped);

        Assert.True(result);
        var cfx = Assert.IsType<ConnectionFailedException>(wrapped);
        Assert.Equal(ConnectionFailureReason.BootstrapFailed, cfx.Reason);
    }

    [Fact]
    public void WrapWithPhaseContext_ServerNotFoundMessage_WrapsWithReason()
    {
        var ex = new InvalidOperationException("Workspace server not found at ~/.beagle-term/workspace-server");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "bootstrap", out var wrapped);

        Assert.True(result);
        var cfx = Assert.IsType<ConnectionFailedException>(wrapped);
        Assert.Equal(ConnectionFailureReason.BootstrapFailed, cfx.Reason);
    }

    [Fact]
    public void WrapWithPhaseContext_TypedConnectionFailedException_DoesNotDoubleWrap()
    {
        var ex = new ConnectionFailedException(ConnectionFailureReason.AuthFailed, "bad creds");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "ssh:auth", out var wrapped);

        Assert.False(result);
        Assert.Same(ex, wrapped);
    }

    [Fact]
    public void WrapWithPhaseContext_SshAuthFailure_WrapsWithPhase()
    {
        var ex = new Exception("Permission denied (publickey)");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "ssh:connect", out var wrapped);

        Assert.True(result);
        Assert.Contains("ssh:connect", wrapped.Message);
        Assert.DoesNotContain("Permission denied", wrapped.Message);
        Assert.Contains("Permission denied", ((ConnectionFailedException)wrapped).Detail);
    }

    [Fact]
    public void WrapWithPhaseContext_ProcessExited_WrapsWithPhase()
    {
        var ex = new InvalidOperationException("The process has exited");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, "bootstrap:probe", out var wrapped);

        Assert.True(result);
        Assert.Contains("bootstrap:probe", wrapped.Message);
        Assert.DoesNotContain("The process has exited", wrapped.Message);
        Assert.Contains("The process has exited", ((ConnectionFailedException)wrapped).Detail);
    }

    [Theory]
    [InlineData("ssh:auth")]
    [InlineData("ssh:connect")]
    [InlineData("bootstrap")]
    [InlineData("bridge:connect")]
    [InlineData("bridge:verify")]
    [InlineData("bridge:restart")]
    public void WrapWithPhaseContext_AllPhases_IncludePhaseInMessage(string phase)
    {
        var ex = new Exception("some error");
        var result = WorkspaceConnection.WrapWithPhaseContext(ex, phase, out var wrapped);

        Assert.True(result);
        Assert.Contains(phase, wrapped.Message);
    }
}

public class SshFailureClassificationTests
{
    [Theory]
    [InlineData("bootstrap:probe", ConnectionFailureReason.ProbeFailed)]
    [InlineData("bootstrap:upload", ConnectionFailureReason.UploadFailed)]
    [InlineData("bootstrap:deploy", ConnectionFailureReason.DeployFailed)]
    public void MapPhaseToReason_BootstrapSubstages_ReturnsSpecificReason(
        string phase, ConnectionFailureReason expected)
    {
        var reason = WorkspaceConnection.MapPhaseToReason(
            phase, new InvalidOperationException("failed"));

        Assert.Equal(expected, reason);
    }

    [Theory]
    [InlineData("Session daemon failed to start on host")]
    [InlineData("Socket did not appear within 10s")]
    public void MapPhaseToReason_BootstrapDeployDaemonFailure_ReturnsDaemonStartFailed(
        string message)
    {
        var reason = WorkspaceConnection.MapPhaseToReason(
            "bootstrap:deploy", new InvalidOperationException(message));

        Assert.Equal(ConnectionFailureReason.DaemonStartFailed, reason);
    }

    [Fact]
    public void MapPhaseToReason_SshConnectPermissionDenied_ReturnsAuthFailed()
    {
        var reason = WorkspaceConnection.MapPhaseToReason(
            "ssh:connect", new InvalidOperationException("Permission denied (publickey)"));

        Assert.Equal(ConnectionFailureReason.AuthFailed, reason);
    }
}

public class IsDotNetCompatibleTests
{
    [Theory]
    [InlineData("10.0.0", true)]
    [InlineData("10.0.100", true)]
    [InlineData("10.0.100-preview.3", true)]
    [InlineData("10.0.100+abcdef", true)]
    [InlineData("10.0.100-preview.3+build123", true)]
    // The probe reports installed 10.x runtimes, comma separated.
    [InlineData("10.0.2,10.0.5", true)]
    [InlineData("10.0.0-preview.7,10.0.2", true)]
    public void IsDotNetCompatible_CompatibleVersions_ReturnsTrue(string version, bool expected)
    {
        Assert.Equal(expected, ServerDeployment.IsDotNetCompatible(version));
    }

    [Theory]
    [InlineData("8.0.303", false)]
    [InlineData("9.0.100", false)]
    [InlineData("6.0.0", false)]
    [InlineData("1.0.0", false)]
    [InlineData("MISSING", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("notaversion", false)]
    // A later major is a different framework: net10.0 does not roll forward into it.
    [InlineData("11.0.0", false)]
    [InlineData("12.0.0", false)]
    [InlineData("11.0.100,12.0.0", false)]
    // A prerelease of 10.0.0 sorts below the 10.0.0 the runtimeconfig requests.
    [InlineData("10.0.0-preview.7", false)]
    [InlineData("10.0.0-rc.2.25502.107", false)]
    public void IsDotNetCompatible_IncompatibleOrMissing_ReturnsFalse(string version, bool expected)
    {
        Assert.Equal(expected, ServerDeployment.IsDotNetCompatible(version));
    }

    [Fact]
    public void IsDotNetCompatible_Null_ReturnsFalse()
    {
        Assert.False(ServerDeployment.IsDotNetCompatible(null!));
    }

    [Fact]
    public void IsDotNetCompatible_WhitespaceWrapped_TrimsAndParses()
    {
        Assert.True(ServerDeployment.IsDotNetCompatible("  10.0.100  "));
        Assert.False(ServerDeployment.IsDotNetCompatible("  8.0.0  "));
    }

    [Theory]
    [InlineData("10.0.0", true)]     // exact major match
    [InlineData("10.1.0", true)]     // newer minor
    [InlineData("10.0.1", true)]     // newer patch
    [InlineData("9.99.99", false)]   // just below threshold
    public void IsDotNetCompatible_EdgeCases_MajorVersionBoundary(string version, bool expected)
    {
        Assert.Equal(expected, ServerDeployment.IsDotNetCompatible(version));
    }
}

/// <summary>
/// Tests for the bootstrap version mismatch decision logic:
/// When remote dotnet version is compatible (>= 10), prefer framework-dependent.
/// When incompatible or missing, fall back to self-contained.
/// </summary>
public class BootstrapVersionDecisionTests
{
    [Theory]
    [InlineData("10.0.100", true)]
    [InlineData("10.0.0", true)]
    [InlineData("10.0.5,10.0.2", true)]
    [InlineData("10.0.100-preview.3+build", true)]
    public void CompatibleDotNet_PrefersFrameworkDependent(string dotnetVersion, bool expectedFd)
    {
        // IsDotNetCompatible determines if fd is preferred
        var compatible = ServerDeployment.IsDotNetCompatible(dotnetVersion);
        Assert.Equal(expectedFd, compatible);
    }

    [Theory]
    [InlineData("8.0.303")]
    [InlineData("9.0.100")]
    [InlineData("MISSING")]
    public void IncompatibleDotNet_FallsBackToSelfContained(string dotnetVersion)
    {
        var compatible = ServerDeployment.IsDotNetCompatible(dotnetVersion);
        Assert.False(compatible);
        // When not compatible, bootstrap uses self-contained (fd = false)
    }

    [Fact]
    public void ProbeWithDotNet8_ParseAndDecide_UsesSelfContained()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=8.0.303\nHOME=/home/user\nVERSION_SC=hash1\nVERSION_FD=MISSING\nBINARY=EXISTS\nSOCKET=STOPPED\n";

        var probe = WorkspaceConnection.ParseSshProbeResult(output);
        var useFd = ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        Assert.False(useFd);
        // Self-contained: use VERSION_SC for version comparison
        Assert.Equal("hash1", probe.VersionSc);
    }

    [Fact]
    public void ProbeWithDotNet10_ParseAndDecide_UsesFrameworkDependent()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=10.0.100\nHOME=/home/user\nVERSION_SC=hash1\nVERSION_FD=hash2\nBINARY=EXISTS\nSOCKET=STOPPED\n";

        var probe = WorkspaceConnection.ParseSshProbeResult(output);
        var useFd = ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        Assert.True(useFd);
        // Framework-dependent: use VERSION_FD for version comparison
        Assert.Equal("hash2", probe.VersionFd);
    }

    [Fact]
    public void ProbeWithNoDotNet_NoBinary_NoSocket_WouldNeedDeploy()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=MISSING\nHOME=/home/user\nVERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=MISSING\nSOCKET=STOPPED\n";

        var probe = WorkspaceConnection.ParseSshProbeResult(output);

        Assert.False(ServerDeployment.IsDotNetCompatible(probe.DotnetVersion));
        Assert.False(probe.BinaryExists);
        Assert.False(probe.SocketRunning);
        // This state requires self-contained deployment or fails if no embedded binaries
    }

    [Fact]
    public void ProbeWithRunningSocket_SkipsDeployAndDaemonStart()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=10.0.100\nHOME=/home/user\nVERSION_SC=hash1\nVERSION_FD=hash2\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WorkspaceConnection.ParseSshProbeResult(output);
        var useFd = ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        // Simulate bootstrap logic: if socket is running and version matches, no deploy needed
        var localHash = "hash2"; // pretend local hash matches
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var needsDeploy = remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.False(needsDeploy);
        Assert.False(needsDaemonStart);
    }

    [Fact]
    public void ProbeWithVersionMismatch_TriggersRedeploy()
    {
        var output = "ARCH=x86_64\nDOTNET_VERSION=10.0.100\nHOME=/home/user\nVERSION_SC=hash1\nVERSION_FD=oldhash\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WorkspaceConnection.ParseSshProbeResult(output);
        var useFd = ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        var localHash = "newhash"; // local hash differs from remote
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var needsDeploy = remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.True(needsDeploy);
        Assert.True(needsDaemonStart); // daemon must restart after deploy
    }

    [Fact]
    public void StaleBinaryWithRunningSocket_AndMissingVersionFile_TriggersRedeploy()
    {
        // Scenario: daemon is running with old binary (pre-sm.connect), version file was never
        // written (manual deploy). The stale binary must be detected and replaced.
        var output = "ARCH=x86_64\nDOTNET_VERSION=10.0.100\nHOME=/home/user\n" +
                     "VERSION_SC=MISSING\nVERSION_FD=MISSING\nBINARY=EXISTS\nSOCKET=RUNNING\n";

        var probe = WorkspaceConnection.ParseSshProbeResult(output);
        var useFd = ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);

        // embeddedDir is not null (server binaries available locally), localHash is known
        var embeddedDir = "/app/session-server/linux-x64-fd";
        var localHash = "current-hash";
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var needsDeploy = embeddedDir is not null && localHash is not null && remoteHash != localHash;
        var needsDaemonStart = !probe.SocketRunning || needsDeploy;

        Assert.True(needsDeploy, "Missing version file must trigger redeploy even with running socket");
        Assert.True(needsDaemonStart, "Stale daemon must be restarted with updated binary");
    }
}

public class BridgeVerifyTests
{
    /// <summary>
    /// Creates a WorkspaceConnection with a mock SessionBridge wired to the given
    /// read/write delegates, then calls VerifyBridgeAliveAsync.
    /// </summary>
    private static async Task RunVerifyAsync(
        Func<CancellationToken, Task<string?>> readLine,
        Func<string, CancellationToken, Task> writeLine,
        CancellationToken ct = default,
        int? verifyTimeoutMs = null)
    {
        var config = new WorkspaceTransportConfig { Hostname = "test-host" };
        using var connection = new WorkspaceConnection(config) { VerifyTimeoutOverrideMs = verifyTimeoutMs };

        var bridge = new SessionBridge(readLine, writeLine, "test-host");
        bridge.StartReading();

        // Set the private _bridge field so VerifyBridgeAliveAsync can use it
        var bridgeField = typeof(WorkspaceConnection)
            .GetField("_bridge", BindingFlags.NonPublic | BindingFlags.Instance)!;
        bridgeField.SetValue(connection, bridge);

        try
        {
            await connection.VerifyBridgeAliveAsync(ct);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task VerifyBridgeAlive_HealthProbeSucceeds_Passes()
    {
        var requestReceived = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new ConcurrentQueue<string>();

        Func<string, CancellationToken, Task> writeLine = (line, _) =>
        {
            // Parse the outgoing request to get the id for the response
            var request = JsonRpcProtocol.TryParseRequest(line);
            if (request?.Method == "health")
            {
                var responseJson = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = (long)request.Id!,
                    result = new { status = "ok" }
                });
                responseQueue.Enqueue(responseJson);
                requestReceived.TrySetResult(responseJson);
            }
            return Task.CompletedTask;
        };

        Func<CancellationToken, Task<string?>> readLine = async (ct) =>
        {
            // Wait for a response to be queued, then return it
            await requestReceived.Task.WaitAsync(ct);
            return responseQueue.TryDequeue(out var line) ? line : null;
        };

        await RunVerifyAsync(readLine, writeLine);
    }

    [Fact]
    public async Task VerifyBridgeAlive_HealthProbeError_Throws()
    {
        var requestReceived = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new ConcurrentQueue<string>();

        Func<string, CancellationToken, Task> writeLine = (line, _) =>
        {
            var request = JsonRpcProtocol.TryParseRequest(line);
            if (request?.Method == "health")
            {
                var responseJson = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = (long)request.Id!,
                    error = new { code = -32603, message = "internal error" }
                });
                responseQueue.Enqueue(responseJson);
                requestReceived.TrySetResult(responseJson);
            }
            return Task.CompletedTask;
        };

        Func<CancellationToken, Task<string?>> readLine = async (ct) =>
        {
            await requestReceived.Task.WaitAsync(ct);
            return responseQueue.TryDequeue(out var line) ? line : null;
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RunVerifyAsync(readLine, writeLine));
        Assert.Contains("health probe failed", ex.Message);
    }

    [Fact]
    public async Task VerifyBridgeAlive_Timeout_ThrowsWithTimeoutMessage()
    {
        // readLine never returns a response, simulating a hung bridge
        Func<CancellationToken, Task<string?>> readLine = async (ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };

        Func<string, CancellationToken, Task> writeLine = (_, _) => Task.CompletedTask;

        // The timeout path, not the SSH budget itself (pinned in SshBridgeDisconnectTests): a
        // short override instead of waiting out the production 5s.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RunVerifyAsync(readLine, writeLine, verifyTimeoutMs: 300));
        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task VerifyBridgeAlive_NullBridge_ThrowsImmediately()
    {
        var config = new WorkspaceTransportConfig { Hostname = "test-host" };
        using var connection = new WorkspaceConnection(config);

        // _bridge is null by default (no StartBridgeAsync called)
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeAliveAsync(CancellationToken.None));
        Assert.Contains("exited immediately", ex.Message);
    }

    [Fact]
    public async Task VerifyBridgeAlive_StatusNotOk_ThrowsWithReason()
    {
        var requestReceived = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new ConcurrentQueue<string>();

        Func<string, CancellationToken, Task> writeLine = (line, _) =>
        {
            var request = JsonRpcProtocol.TryParseRequest(line);
            if (request?.Method == "health")
            {
                var responseJson = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = (long)request.Id!,
                    result = new { status = "degraded", reason = "low memory" }
                });
                responseQueue.Enqueue(responseJson);
                requestReceived.TrySetResult(responseJson);
            }
            return Task.CompletedTask;
        };

        Func<CancellationToken, Task<string?>> readLine = async (ct) =>
        {
            await requestReceived.Task.WaitAsync(ct);
            return responseQueue.TryDequeue(out var line) ? line : null;
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RunVerifyAsync(readLine, writeLine));
        Assert.Contains("not ready", ex.Message);
        Assert.Contains("degraded", ex.Message);
    }
}

public class DaemonStartSnippetTests
{
    // A full daemon-survival E2E test (verifying the process outlives the SSH channel)
    // requires live SSH infrastructure with a real setsid binary and is out of scope for
    // this loop iteration. These unit tests verify the shell command text is correct so
    // that runtime behaviour can be reasoned about without live infrastructure.

    // The start is ONE script for both transports now (RemoteConnectionBase.DaemonStartScript);
    // these pin what each of them relied on.

    private static string Start(string command = "~/.beagle-term/workspace-server", string file = "workspace-server",
        int waitSeconds = 10, string setsid = "setsid")
    {
        // The default instance's layout, whatever instance this test host runs as.
        using var _ = RemoteHostLayout.UseForTest(null);
        return RemoteConnectionBase.DaemonStartScript(command, file, waitSeconds, setsid);
    }

    [Fact]
    public void DaemonStart_UsesSetsid_AndNohupOnlyWhereThereIsNoSetsid()
    {
        // setsid: immune to the SIGHUP some sshd send on channel close and the SIGTERM WSL2 sends
        // on session exit. nohup alone blocks only SIGHUP — it is the fallback for a host with no
        // setsid (SSH failed outright there), never the first choice.
        var script = Start();

        var setsid = script.IndexOf("then setsid env BEAGLETERM_INSTANCE=default MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 $_GENV ~/.beagle-term/workspace-server --daemon", StringComparison.Ordinal);
        var nohup = script.IndexOf("nohup", StringComparison.Ordinal);
        Assert.True(setsid > 0, script);
        Assert.True(nohup > setsid, script);
        Assert.Contains("if command -v setsid >/dev/null 2>&1; then", script);
        Assert.Contains("trap '' TERM HUP; nohup", script);
    }

    [Fact]
    public void DaemonStart_HandsTheDaemonNoStdin()
    {
        // An SSH launch gave the daemon the exec channel's stdin.
        Assert.Equal(2, Start().Split("--daemon </dev/null").Length - 1);
    }

    [Fact]
    public void DaemonStart_FrameworkDependent_RunsTheDotnetCommand_AndMatchesTheDll()
    {
        var script = Start("'/usr/bin/dotnet' ~/.beagle-term/BeagleTerm.SessionServer.dll", "BeagleTerm.SessionServer.dll");

        Assert.Contains("'/usr/bin/dotnet' ~/.beagle-term/BeagleTerm.SessionServer.dll --daemon", script);
        Assert.Contains("_EXP=\"$(cd ~ && pwd)/.beagle-term/BeagleTerm.SessionServer.dll\"", script);
    }

    [Fact]
    public void DaemonStart_WaitsForTheSocketOnTheGivenBudget_AndReportsTheOutcome()
    {
        Assert.Contains("while [ $_i -lt 40 ]", Start(waitSeconds: 10));
        Assert.Contains("while [ $_i -lt 120 ]", Start(waitSeconds: 30));
        var script = Start();
        Assert.Contains("[ -S \"$SOCK\" ] && break", script);
        Assert.EndsWith(
            $"echo \"{RemoteConnectionBase.DaemonStartFailedMarker}$_NOTE$(head -5 \"{RemoteConnectionBase.DaemonLogPath}\" 2>/dev/null)\"; fi",
            script);
        // A daemon that announced a live socket elsewhere is reported running, never stopped.
        Assert.Contains(
            $"if [ -S \"$SOCK\" ]; then echo {RemoteConnectionBase.DaemonStartedMarker}; " +
            $"elif [ -n \"$_BAT\" ]; then echo \"{RemoteConnectionBase.DaemonBoundAtMarker}$_BAT\"; " +
            $"echo {RemoteConnectionBase.DaemonStartedMarker}; " +
            "else " + RemoteConnectionBase.StopUnboundDaemonScript, script);
    }

    [Theory]
    [InlineData("RUNNING", null)]
    [InlineData("banner\nRUNNING\n", null)]
    [InlineData("FAILED: Unhandled exception. boom", "Unhandled exception. boom")]
    [InlineData("FAILED: ", "Socket did not appear within 10s")]
    [InlineData("", "Socket did not appear within 10s")]
    public void DaemonStartFailure_ReadsTheReport(string output, string? expected)
        => Assert.Equal(expected, RemoteConnectionBase.DaemonStartFailure(output, 10));

    [Fact]
    public void ComputeHashFallback_UnknownRid_ReturnsNull()
    {
        // Shared deploy helper lives on ServerDeployment (Core), not per-transport.
        Assert.Null(ServerDeployment.ComputeHashFallback("no-such-rid", fd: false));
        Assert.Null(ServerDeployment.ComputeHashFallback("no-such-rid", fd: true));
    }

    [Theory]
    [InlineData(typeof(WorkspaceConnection))]
    [InlineData(typeof(WslConnection))]
    public void DeployHelpers_NotDuplicatedOnTransports(Type transport)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        Assert.Null(transport.GetMethod("CreateTarGzAsync", All));
        Assert.Null(transport.GetMethod("ComputeHashFallback", All));
    }
}
