using System.Net.Sockets;
using BeagleTerm.App;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Wsl;

/// <summary>
/// Every connection failure says which component failed, how, and what to do — and every one of those sentences
/// is composed from fixed text plus validated values, so it passes the error allowlist (AGENTS.md security
/// requirement 3) without carrying anything a host printed.
/// </summary>
public sealed class ConnectionFailureMessageTests
{
    private static WslHealthReport Report(WslHealthState state, string? code = null, string? distro = null)
        => new(state, [], TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), DateTimeOffset.UtcNow,
            ErrorCode: code, Distro: distro, Detail: "C:\\Users\\secret\\path and raw stderr");

    [Theory]
    [InlineData(WslHealthState.NotResponding, null, null, ConnectionFailureReason.WslNotResponding,
        "WSL isn't responding — wsl.exe didn't answer in 10s. Windows' WSL service may be hung; restart it (Restart-Service LxssManager, or WslService on newer Windows, in an admin PowerShell), or reboot.")]
    [InlineData(WslHealthState.NotInstalled, null, null, ConnectionFailureReason.WslNotInstalled,
        "WSL is not installed — install it with 'wsl --install' in an admin PowerShell, then restart Windows.")]
    [InlineData(WslHealthState.ServiceError, "Wsl/Service/0x8007274c", null, ConnectionFailureReason.WslServiceError,
        "WSL service error Wsl/Service/0x8007274c — the WSL virtual machine did not answer in time. Run 'wsl --shutdown' (or restart the WSL service: Restart-Service LxssManager) and try again; if it keeps happening, reboot or run 'wsl --update'.")]
    [InlineData(WslHealthState.ServiceError, "Wsl/0x80070422", null, ConnectionFailureReason.WslServiceError,
        "WSL service error Wsl/0x80070422 — a Windows service WSL needs is disabled. Enable 'Virtual Machine Platform' / the LxssManager service, then retry.")]
    [InlineData(WslHealthState.ServiceError, null, null, ConnectionFailureReason.WslServiceError,
        "WSL reported an error — run 'wsl --status' in a terminal to see it; restarting the WSL service (Restart-Service LxssManager) or rebooting usually clears it.")]
    [InlineData(WslHealthState.DistroMissing, null, "Arch", ConnectionFailureReason.WslDistroMissing,
        "Distro 'Arch' not found — it is not in 'wsl --list'. Check the name, or install it with 'wsl --install -d <name>'.")]
    [InlineData(WslHealthState.NoDistros, null, null, ConnectionFailureReason.WslDistroMissing,
        "WSL has no Linux distribution installed — install one with 'wsl --install -d Ubuntu'.")]
    public void Wsl_EveryStateHasItsSentence(WslHealthState state, string? code, string? distro,
        ConnectionFailureReason reason, string message)
    {
        var failure = ConnectionFailedException.ForWsl(Report(state, code, distro), "wsl:check", "WSL:Arch");

        Assert.NotNull(failure);
        Assert.Equal(reason, failure!.Reason);
        Assert.Equal(message, failure.Message);
        Assert.Equal("wsl:check", failure.Stage);
        // The detail (paths, stderr) is for the log only.
        Assert.DoesNotContain("secret", failure.Message);
        Assert.Contains("secret", failure.Detail);
        Assert.True(ErrorSanitizer.IsUserFacing(failure));
        Assert.Equal(message, ErrorSanitizer.ForClient(failure));
    }

    [Fact]
    public void Wsl_AUsableReport_IsNoFailure()
        => Assert.Null(ConnectionFailedException.ForWsl(Report(WslHealthState.Available), "wsl:check"));

    [Theory]
    [InlineData(SocketError.ConnectionRefused, ConnectionFailureReason.ConnectionRefused)]
    [InlineData(SocketError.HostNotFound, ConnectionFailureReason.HostNotFound)]
    [InlineData(SocketError.TryAgain, ConnectionFailureReason.HostNotFound)]
    [InlineData(SocketError.NetworkUnreachable, ConnectionFailureReason.HostUnreachable)]
    [InlineData(SocketError.HostUnreachable, ConnectionFailureReason.HostUnreachable)]
    [InlineData(SocketError.TimedOut, ConnectionFailureReason.HostUnreachable)]
    public void Ssh_TheSocketsOwnErrorDecides(SocketError error, ConnectionFailureReason reason)
    {
        // As Tmds.Ssh surfaces it: the socket error wrapped in the client's own exception.
        var ex = new InvalidOperationException("An error occurred while connecting", new SocketException((int)error));

        Assert.Equal(reason, WorkspaceConnection.MapPhaseToReason("ssh:connect", ex));
    }

    [Theory]
    [InlineData("The host key for 'devbox' is not trusted.")]
    [InlineData("Remote host key has changed")]
    public void Ssh_AnUntrustedHostKey_IsSaid(string message)
        => Assert.Equal(ConnectionFailureReason.HostKeyNotTrusted,
            WorkspaceConnection.MapPhaseToReason("ssh:connect", new InvalidOperationException("connect failed", new Exception(message))));

    [Fact]
    public void Ssh_AnAuthFailure_IsStillAnAuthFailure()
        => Assert.Equal(ConnectionFailureReason.AuthFailed,
            WorkspaceConnection.MapPhaseToReason("ssh:connect", new InvalidOperationException("Permission denied (publickey)")));

    [Fact]
    public async Task Ssh_ARealRefusedConnect_IsConnectionRefused()
    {
        // A port that was free a moment ago: nothing listens, the kernel answers with a refusal.
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var client = new TcpClient();

        var ex = await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync("127.0.0.1", port).WaitAsync(TestTimeouts.Hang));

        Assert.Equal(ConnectionFailureReason.ConnectionRefused,
            WorkspaceConnection.MapPhaseToReason("ssh:connect", new InvalidOperationException("connect failed", ex)));
    }

    [Theory]
    [InlineData(ConnectionFailureReason.ConnectionRefused, "the host refused the connection (nothing is listening on that port — check the port, or that sshd is running)")]
    [InlineData(ConnectionFailureReason.HostNotFound, "the host name could not be resolved (check the name, DNS, or the VPN that reaches it)")]
    [InlineData(ConnectionFailureReason.HostKeyNotTrusted, "the host's key is not trusted — it changed or was never accepted; verify it, then update known_hosts")]
    [InlineData(ConnectionFailureReason.HostUnreachable, "the host could not be reached (no answer: it is down, or the network or VPN that reaches it is)")]
    [InlineData(ConnectionFailureReason.AuthFailed, "authentication failed")]
    public void Ssh_EveryReasonHasItsSentence_WithTheStage(ConnectionFailureReason reason, string phrase)
        => Assert.Equal($"Connection to devbox failed during ssh:connect: {phrase}. See the diagnostic log for details.",
            ConnectionFailedException.UserMessage(reason, "ssh:connect", "devbox"));

    [Fact]
    public void Ssh_ATimeout_NamesTheStageItTimedOutAt()
        => Assert.Equal("Connection to devbox failed during bootstrap:probe: the connection timed out. See the diagnostic log for details.",
            ConnectionFailedException.UserMessage(ConnectionFailureReason.Timeout, "bootstrap:probe", "devbox"));

    [Theory]
    [InlineData("Local daemon (pid 4242) is alive but did not respond in time.",
        "The local session server didn't start — a session server is already running (pid 4242) but is not answering. Quit BeagleTerm and end 'BeagleTerm.SessionServer' in Task Manager, then start BeagleTerm again.")]
    [InlineData("SessionServer did not report a socket path (got: 'C:\\secret') (exited with code 3)",
        "The local session server didn't start — it exited during startup (code 3). The diagnostic log has its output; reinstalling BeagleTerm fixes a damaged install.")]
    [InlineData("SessionServer did not report a socket path (got: 'C:\\secret')",
        "The local session server didn't start — it started but never opened its socket. Check that %TEMP% and your profile folder are writable, then restart BeagleTerm.")]
    [InlineData("SessionServer health check failed: {code: -1, secret}",
        "The local session server didn't start — it started but failed its health check. Restart BeagleTerm; the diagnostic log has details.")]
    [InlineData("something nobody planned for at C:\\secret",
        "The local session server didn't start — see the diagnostic log for the reason, then restart BeagleTerm.")]
    public void Local_EveryStartFailureHasItsSentence(string raw, string message)
    {
        var failure = LocalServerUnavailableException.From(new InvalidOperationException(raw));

        Assert.Equal(message, failure.Message);
        Assert.DoesNotContain("secret", failure.Message);
        Assert.True(ErrorSanitizer.IsUserFacing(failure));
    }

    [Fact]
    public void Local_AMissingServer_SaysReinstall()
        => Assert.Equal("The local session server didn't start — BeagleTerm.SessionServer is missing from the app's folder. Reinstall BeagleTerm.",
            LocalServerUnavailableException.BinaryMissing().Message);

    [Fact]
    public void Local_ATimeoutAndABlockedStart_AreSaid()
    {
        Assert.Contains("still starting. It is left running", LocalServerUnavailableException.From(new TimeoutException()).Message);
        Assert.Contains("Windows refused to start it",
            LocalServerUnavailableException.From(new System.ComponentModel.Win32Exception(5)).Message);
    }
}
