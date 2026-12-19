using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using System.Management.Automation.Remoting;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>What a PowerShell remoting target (or this computer) needs, and the exact command for it.</summary>
public class PsRemoteSetupTests
{
    private static PsRemoteTransportConfig Config(string rest) => (PsRemoteTransportConfig)TransportConfig.Parse("psremote://" + rest)!;

    private static string Answer(string pwsh = "/usr/bin/pwsh", string run = "0", string subsystem = "", string config = "read",
        string unit = "ssh", string os = "Linux", string release = "ubuntu", string? output = null, bool programMissing = false) =>
        string.Join('\n',
            "BEAGLE_PSR_OS=" + os, "BEAGLE_PSR_ARCH=x86_64", "BEAGLE_PSR_REL=ID=" + release, "BEAGLE_PSR_REL=VERSION_ID=\"26.04\"",
            "BEAGLE_PSR_PWSH=" + pwsh, config == "read" ? "BEAGLE_PSR_CONFIG=read" : "", "BEAGLE_PSR_SUBSYSTEM=" + subsystem,
            programMissing ? "BEAGLE_PSR_SUBSYSTEM_PROGRAM=missing" : "", "BEAGLE_PSR_RUN=" + run,
            output is null ? "" : "BEAGLE_PSR_OUT=" + output, "BEAGLE_PSR_UNIT=" + unit, "BEAGLE_PSR_DONE=1");

    [Theory]
    [InlineData("Linux", "ubuntu", "sudo apt-get install -y /tmp/powershell.deb")]
    [InlineData("Linux", "fedora", "sudo dnf install -y https://")]
    [InlineData("Darwin", "", "brew install powershell")]
    [InlineData("Windows", "", "winget install --id Microsoft.PowerShell")]
    public void NoPowerShell_IsNotTheSameAsNoSubsystem(string os, string release, string command)
    {
        var problem = PsRemoteSshProbe.Judge(Answer(pwsh: "", os: os, release: release), subsystemRefused: true)!;
        Assert.Equal(HostSetupKind.PowerShellMissing, problem.Kind);
        Assert.Contains(command, problem.Command);
    }

    [Fact]
    public void ADistributionWithNoPackage_GetsTheLink_NotAGuess()
    {
        var problem = PsRemoteSshProbe.Judge(Answer(pwsh: "", release: "arch"), subsystemRefused: true)!;
        Assert.Null(problem.Command);
        Assert.Contains("https://aka.ms/powershell", problem.Advice);
    }

    [Fact]
    public void NoSubsystem_NamesTheHostsOwnPath_ChecksTheConfig_AndPutsItBackWhenRefused()
    {
        var problem = PsRemoteSshProbe.Judge(Answer(pwsh: "/snap/bin/pwsh"), subsystemRefused: true)!;
        Assert.Equal(HostSetupKind.SshSubsystem, problem.Kind);
        Assert.Contains("Subsystem powershell /snap/bin/pwsh -sshs -nologo", problem.Command);
        Assert.True(problem.Command!.IndexOf(" -t", StringComparison.Ordinal) < problem.Command.IndexOf("systemctl restart ssh", StringComparison.Ordinal),
            "sshd is restarted before its configuration was checked");
        Assert.Contains("cp -p $b $f", problem.Command);
        Assert.NotNull(problem.Opens);
    }

    [Fact]
    public void Windows_GetsItsOwnCommand_ToRunAsAdministrator()
    {
        var problem = PsRemoteSshProbe.Judge(Answer(pwsh: "C:/PROGRA~1/POWERS~1/7/pwsh.exe", os: "Windows"), subsystemRefused: true)!;
        Assert.Contains("Subsystem powershell C:/PROGRA~1/POWERS~1/7/pwsh.exe", problem.Command);
        Assert.Contains("Restart-Service sshd", problem.Command);
        Assert.Contains("administrator", problem.RunOn);
    }

    [Fact]
    public void ASubsystemThatCannotStart_NamesTheLibrary_AndItsCommand()
    {
        var problem = PsRemoteSshProbe.Judge(Answer(run: "134", subsystem: "Subsystem powershell /usr/bin/pwsh -sshs",
            output: "Couldn't find a valid ICU package installed on the system."), subsystemRefused: false)!;
        Assert.Equal("PowerShell there cannot start: libicu is not installed", problem.Reason);
        Assert.Contains("libicu78", problem.Command);
    }

    [Fact]
    public void AWrongPath_AndAnUnrestartedSshd_AreToldApart()
    {
        const string line = "Subsystem powershell /usr/bin/pwsh -sshs -nologo";
        Assert.Contains("names a program that is not there",
            PsRemoteSshProbe.Judge(Answer(subsystem: line, programMissing: true), subsystemRefused: false)!.Reason);
        var stale = PsRemoteSshProbe.Judge(Answer(subsystem: line), subsystemRefused: true)!;
        Assert.Contains("has not been restarted", stale.Reason);
        Assert.Equal("sudo sh -c 'systemctl restart ssh'", stale.Command);
    }

    [Fact]
    public void WhatProvesNothing_IsNotAProblem()
    {
        Assert.Null(PsRemoteSshProbe.Judge(null, subsystemRefused: true));
        Assert.Null(PsRemoteSshProbe.Judge("BEAGLE_PSR_OS=Linux\n", subsystemRefused: true));
        // Fedora keeps sshd_config from ordinary users: not having read it is not "no subsystem".
        Assert.Null(PsRemoteSshProbe.Judge(Answer(config: "unreadable"), subsystemRefused: false));
    }

    /// <summary>A path that would need quoting never reaches a command that edits sshd_config as root.</summary>
    [Fact]
    public void AHostilePath_IsNotPutInTheCommand()
    {
        var problem = PsRemoteSshProbe.Judge(Answer(pwsh: "/tmp/$(reboot)/pwsh"), subsystemRefused: true)!;
        Assert.Null(problem.Command);
        Assert.DoesNotContain("reboot", problem.Advice);
    }

    [Fact]
    public void TheProbesSshCommand_NeverTakesTheHostForAnOption()
    {
        var args = PsRemoteSshProbe.SshArguments(Config("dev@box:2222?transport=ssh"), "true");
        Assert.Equal("box", args[args.ToList().IndexOf("--") + 1]);
        Assert.Contains("BatchMode=yes", args);
    }

    // ---- WinRM ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(unchecked((int)0x803380E4))]
    [InlineData(unchecked((int)0x8033809D))]
    public async Task NotInTrustedHosts_IsItsOwnAnswer_AndTheCommandRunsHere(int code)
    {
        var config = Config("srv01?transport=wsman");
        // The text is WinRM's, which mentions HTTPS and certificates: the code decides.
        var failure = PsRemoteConnector.Classify(
            new PSRemotingTransportException("Der WinRM-Client kann die Anforderung nicht verarbeiten. certificate") { ErrorCode = code }, config, null);
        Assert.Equal(PsRemoteFailure.NotTrusted, failure.Reason);

        var explained = await PsRemoteConnector.ExplainAsync(failure, config, null, CancellationToken.None);
        Assert.Contains("TrustedHosts -Value 'srv01' -Concatenate", explained.Setup!.Command);
        Assert.StartsWith("this computer", explained.Setup.RunOn);
        Assert.Contains("without checking", explained.Setup.Opens);
        Assert.Null(explained.Setup.Terminal); // an administrator's window is the user's to open
    }

    [Fact]
    public void StoppedAndBlocked_AreToldApart_AndSayWhatTheyOpen()
    {
        var http = Config("srv01?transport=wsman");
        Assert.Equal("Enable-PSRemoting -Force", PsRemoteWinRm.NotListening(http).Command);
        Assert.StartsWith("Enable-NetFirewallRule", PsRemoteWinRm.Blocked(http).Command);
        var https = Config("srv01?transport=wsman&ssl=1");
        Assert.Contains("https", PsRemoteWinRm.NotListening(https).Command);
        Assert.Contains("5986", PsRemoteWinRm.Blocked(https).Command);
        foreach (var p in new[] { PsRemoteWinRm.NotListening(http), PsRemoteWinRm.Blocked(http), PsRemoteWinRm.NotListening(https), PsRemoteWinRm.NoRights(http, "ann") })
        {
            Assert.False(string.IsNullOrEmpty(p.Opens));
            Assert.Contains("srv01", p.RunOn);
        }
    }
}
