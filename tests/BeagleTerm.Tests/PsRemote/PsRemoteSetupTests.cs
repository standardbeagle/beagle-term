using System.Diagnostics;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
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

    /// <summary>
    /// The command as a user pastes it, run by a real <c>sh</c> whose curl fails a number of times and knows only the options
    /// curl has always had: a broken download is tried again, and one that never works ends the command with nothing installed.
    /// </summary>
    [SkippableTheory]
    [InlineData(0, 1, true)]
    [InlineData(2, 3, true)]
    [InlineData(99, 3, false)]
    public async Task TheInstallCommand_TriesABrokenDownloadAgain_AndInstallsOnlyAWholeOne(int failures, int tries, bool installed)
    {
        Skip.If(OperatingSystem.IsWindows(), "runs sh");
        var command = PsRemoteSshProbe.Judge(Answer(pwsh: "", release: "ubuntu"), subsystemRefused: true)!.Command!;
        Assert.DoesNotContain('\n', command);
        using var dirTemp = TestTempDir.Create("install");
        var dir = dirTemp.Path;
        void Program(string name, string body)
        {
            File.WriteAllText(Path.Combine(dir, name), "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(Path.Combine(dir, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Program("sudo", "exec \"$@\"");
        Program("sleep", "");
        Program("apt-get", $"echo \"$*\" >> {dir}/apt");
        Program("curl", $"""
            for a in "$@"; do case "$a" in -fsSL|-o|/tmp/*|https://*) ;; *) echo "curl: option $a: is unknown" >&2; exit 2;; esac; done
            echo try >> {dir}/tries
            [ "$(wc -l < {dir}/tries)" -gt {failures} ] || exit 56
            """);
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("sh")) { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardError = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        psi.Environment["PATH"] = dir + ":" + Environment.GetEnvironmentVariable("PATH");
        using var sh = Process.Start(psi)!;
        await sh.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Equal(installed ? 0 : 56, sh.ExitCode);
        Assert.Equal(tries, File.ReadAllLines(Path.Combine(dir, "tries")).Length);
        Assert.Equal(installed, File.ReadAllText(Path.Combine(dir, "apt")).Contains("install -y /tmp/powershell.deb"));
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
        var problem = PsRemoteSshProbe.Judge(Answer(pwsh: "/work/$(reboot)/pwsh"), subsystemRefused: true)!;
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

    [Theory]
    [InlineData("srv01?transport=wsman&configuration=JEA.Ops", true)]
    [InlineData("srv01?transport=wsman&configuration=Team.Shell", false)]
    // The standard name over an endpoint somebody tightened.
    [InlineData("srv01?transport=wsman", true)]
    public void AnEndpointSomebodyMadeOrRestricted_GetsNoCommand_OnlyWhoDecides(string uri, bool restricted)
    {
        var config = Config(uri);
        var raise = PsRemoteWinRm.LongerSessions(config, restricted);
        Assert.Null(raise.Command);
        Assert.Null(raise.Opens);
        Assert.Equal($"The administrator of srv01 sets this limit on the endpoint {config.ConfigurationName ?? "Microsoft.PowerShell"}.", raise.Advice);
    }

    [Theory]
    [InlineData("srv01?transport=wsman&idletimeout=259200")]
    [InlineData("srv01?transport=wsman&idletimeout=259200&configuration=microsoft.powershell")]
    public void TheStandardEndpoint_GetsItsOneLimitRaised_AndEveryEffectSaid(string uri)
    {
        var raise = PsRemoteWinRm.LongerSessions(Config(uri), restricted: false);
        Assert.Equal(@"Set-Item WSMan:\localhost\Plugin\Microsoft.PowerShell\Quotas\MaxIdleTimeoutms -Value 259200000 -Force; Restart-Service WinRM", raise.Command);
        Assert.Contains("everyone who uses", raise.Opens);
        Assert.Contains("restarts WinRM, which ends every remote session", raise.Opens);
        Assert.Contains("srv01", raise.RunOn);
    }
}
