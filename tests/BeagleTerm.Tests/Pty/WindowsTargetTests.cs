using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// <c>workspace://</c> to a Windows computer: the connect says what it is and what works there, where it used to
/// report "'sh' is not recognized" (or deploy into the shell Git for Windows brings).
/// </summary>
public sealed class WindowsTargetTests
{
    [Theory]
    [InlineData("BEAGLE_HOST_OS=Windows_NT $env:OS $OS\r\n", true)]          // cmd (measured)
    [InlineData("BEAGLE_HOST_OS=%OS%\r\nWindows_NT\r\n", true)]              // PowerShell: an argument per line, $OS empty
    [InlineData("BEAGLE_HOST_OS=%OS% :OS Windows_NT\n", true)]               // Git for Windows' sh
    [InlineData("BEAGLE_HOST_OS=%OS% :OS \n", false)]                        // sh on Linux (measured); a WSL login shell
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyWindows_HasAValueToPrint(string? answer, bool windows) =>
        Assert.Equal(windows, HostPreflight.AnswersWindows(answer));

    [Fact]
    public void TheQuestion_IsOneLineEveryShellTakes_WithNothingQuoted() =>
        Assert.DoesNotContain(HostPreflight.WindowsQuestion, c => c is '"' or '\'' or ';' or '|' or '&' or '\n');

    [Fact]
    public void ItOffersPlainSsh_AndPowerShellRemoting_AndNothingToInstall()
    {
        var problem = HostSetup.Windows(new WorkspaceTransportConfig { Hostname = "winbox", Username = "CORP\\dev", Port = 2222 });
        Assert.Equal("windowshost", problem.Wire);
        Assert.Null(problem.Command);
        Assert.Equal(["ssh", "-t", "-p", "2222", "CORP\\dev@winbox"], problem.Terminal!);
        Assert.Equal("psremote://CORP%5Cdev@winbox", problem.PsRemoteUri);
        Assert.IsType<PsRemoteTransportConfig>(TransportConfig.Parse(problem.PsRemoteUri!));
        Assert.Contains("it is a Windows computer", problem.Sentence("winbox"));

        var alias = HostSetup.Windows(new WorkspaceTransportConfig { Hostname = "fe80::1", HostAlias = "box", PortIsDefaulted = true });
        Assert.Equal(["ssh", "-t", "box"], alias.Terminal!);
        Assert.Equal("psremote://[fe80::1]", alias.PsRemoteUri);
    }

    /// <summary>A host name that reads as an option is never handed to <c>ssh</c>.</summary>
    [Fact]
    public void ATerminal_IsNeverAnOption() =>
        Assert.Null(HostSetup.Windows(new WorkspaceTransportConfig { Hostname = "-oProxyCommand=x", PortIsDefaulted = true }).Terminal);

    /// <summary>Adding the login key is the one step that logs in and runs a script by itself: it says what to do instead.</summary>
    [Fact]
    public void AddingTheLoginKey_ToAWindowsHost_SaysNothingWasChanged_AndWhereTheKeyGoes()
    {
        var message = ConnectionDoctor.WindowsKeyMessage("winbox", "/home/dev/.ssh/id_ed25519");
        Assert.Contains("nothing was changed", message);
        Assert.Contains(@"C:\ProgramData\ssh\administrators_authorized_keys", message);
    }

    /// <summary>Diagnose, against the same real server: it stops at what the host is, before any script.</summary>
    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task Diagnose_OfAWindowsSshServer_StopsAtWhatItIs()
    {
        var uri = Environment.GetEnvironmentVariable("BEAGLE_TEST_WINDOWS_SSH");
        Skip.If(string.IsNullOrEmpty(uri), "BEAGLE_TEST_WINDOWS_SSH names no Windows SSH server");
        var results = await new ConnectionDoctor(_ => null)
            .DiagnoseAsync(TransportConfig.Parse(uri), new Progress<DiagnosticResult>()).WaitAsync(TestTimeouts.Hang);
        Assert.Equal("host", results[^1].Stage);
        Assert.Contains("it is a Windows computer", results[^1].Message);
        Assert.DoesNotContain(results, r => r.Stage == "arch");
    }

    /// <summary>
    /// The real thing, opt-in: <c>BEAGLE_TEST_WINDOWS_SSH=workspace://winbox</c> names a Windows SSH server this
    /// account can log in to without a prompt.
    /// </summary>
    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task AConnect_ToAWindowsSshServer_SaysWindows()
    {
        var uri = Environment.GetEnvironmentVariable("BEAGLE_TEST_WINDOWS_SSH");
        Skip.If(string.IsNullOrEmpty(uri), "BEAGLE_TEST_WINDOWS_SSH names no Windows SSH server");
        var config = (WorkspaceTransportConfig)TransportConfig.Parse(uri);
        using var manager = new WorkspaceConnectionManager();
        var failure = await Assert.ThrowsAsync<ConnectionFailedException>(() =>
            manager.GetOrCreateAsync(config, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        Assert.True(failure.Reason == ConnectionFailureReason.HostSetupNeeded, failure.ToString());
        Assert.Equal(HostSetupKind.WindowsHost, failure.Setup!.Kind);
        Assert.NotEmpty(failure.Setup.Terminal!);
        Assert.False(manager.IsWatchingSetup(config.ConnectionKey!));
    }
}
