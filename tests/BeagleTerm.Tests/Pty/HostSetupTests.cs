using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// What a host lacks, recognised from what its server printed, and the exact command for its distribution
/// (<see cref="HostSetup"/>); plus the fallback's environment (<see cref="GlobalizationFallback"/>).
/// </summary>
public class HostSetupTests
{
    private const string NoStdCpp =
        "./workspace-server: error while loading shared libraries: libstdc++.so.6: cannot open shared object file: No such file or directory";

    private static HostOs Os(string id, string? version = null, string? like = null) =>
        HostOs.Parse([$"ID={id}", $"VERSION_ID=\"{version}\"", $"ID_LIKE=\"{like}\""]);

    [Theory]
    [InlineData("ubuntu", "26.04", "debian", "sudo apt-get update && sudo apt-get install -y libstdc++6")]
    [InlineData("debian", "13", null, "sudo apt-get update && sudo apt-get install -y libstdc++6")]
    [InlineData("fedora", "43", null, "sudo dnf install -y libstdc++")]
    [InlineData("rocky", "9.5", "rhel centos fedora", "sudo dnf install -y libstdc++")]
    [InlineData("centos", "7", "rhel fedora", "sudo yum install -y libstdc++")]
    [InlineData("amzn", "2", "centos rhel fedora", "sudo yum install -y libstdc++")]
    [InlineData("opensuse-leap", "15.6", "suse opensuse", "sudo zypper install -y libstdc++6")]
    [InlineData("arch", null, null, "sudo pacman -S --needed --noconfirm gcc-libs")]
    [InlineData("someubuntu", "1", "ubuntu debian", "sudo apt-get update && sudo apt-get install -y libstdc++6")]
    public void AMissingLibrary_NamesItAndTheDistributionsOwnCommand(string id, string? version, string? like, string command)
    {
        var problem = HostSetup.Diagnose(NoStdCpp, Os(id, version, like));

        Assert.Equal(HostSetupKind.MissingLibrary, problem!.Kind);
        Assert.Equal("libstdc++ is not installed", problem.Reason);
        Assert.Equal(command, problem.Command);
        Assert.Contains(command, problem.Sentence("devbox"));
    }

    [Theory]
    [InlineData("ubuntu", "26.04", "libicu78")]
    [InlineData("ubuntu", "24.04", "libicu74")]
    [InlineData("debian", "12", "libicu72")]
    [InlineData("debian", "99", "libicu-dev")]
    [InlineData("fedora", "43", "libicu")]
    [InlineData("alpine", "3.22", "icu-libs icu-data-full")]
    public void Icu_IsThePackageThatDistributionHas(string id, string version, string package) =>
        Assert.Equal(package, HostSetup.PackageFor("libicu", Os(id, version)));

    [Fact]
    public void AnUnknownDistribution_GetsAdvice_NotAGuessedCommand()
    {
        var problem = HostSetup.Diagnose(NoStdCpp, HostOs.Unknown)!;
        Assert.Null(problem.Command);
        Assert.Contains("Install libstdc++ with the host's package manager", problem.Sentence("devbox"));
    }

    [Theory]
    [InlineData("/lib/x86_64-linux-gnu/libc.so.6: version `GLIBC_2.27' not found (required by ./workspace-server)", HostSetupKind.GlibcTooOld, "2.27")]
    [InlineData("sh: ./workspace-server: cannot execute binary file: Exec format error", HostSetupKind.WrongArchitecture, "processor")]
    [InlineData("env: './workspace-server': Permission denied", HostSetupKind.NoExec, "noexec")]
    [InlineData("Error loading shared library ld-linux-x86-64.so.2 (/lib/ld-musl-x86_64.so.1)", HostSetupKind.Musl, "musl")]
    public void WhatNoPackageFixes_SaysWhatToDoInstead(string output, HostSetupKind kind, string says)
    {
        var problem = HostSetup.Diagnose(output, Os("debian", "9"))!;
        Assert.Equal(kind, problem.Kind);
        Assert.Contains(says, problem.Reason);
        Assert.Null(problem.Command);
        Assert.False(string.IsNullOrEmpty(problem.Advice));
    }

    /// <summary>What busybox says of a glibc program on a stock Alpine 3.22, where the file itself is there.</summary>
    [Fact]
    public void Alpine_IsToldItUsesMusl() =>
        Assert.Equal(HostSetupKind.Musl, HostSetup.Diagnose(
            "timeout: can't execute '/root/.beagle-term.staging-x/workspace-server': No such file or directory", Os("alpine", "3.22.1"))!.Kind);

    [Fact]
    public void AnUnrecognisedCrash_IsNotGuessedAt() =>
        Assert.Null(HostSetup.Diagnose("Unhandled exception. System.Exception: boom", Os("ubuntu", "26.04")));

    /// <summary>A host's own text never reaches the message: not its library path, not a crafted distribution name.</summary>
    [Fact]
    public void NothingTheHostPrinted_ReachesTheMessage()
    {
        var problem = HostSetup.Diagnose(
            "/home/u/secret: error while loading shared libraries: libevil$(rm).so.1: cannot open shared object file", Os("$(reboot)", "1; x"));
        Assert.Null(problem);
        Assert.Null(HostOs.Parse(["ID=$(reboot)"]).Id);

        var failure = ConnectionFailedException.HostSetupNeeded(
            HostSetup.Diagnose(NoStdCpp, Os("ubuntu", "26.04"))!, "raw /home/u/secret output", "bootstrap:deploy", "devbox");
        Assert.DoesNotContain("secret", failure.Message);
        Assert.StartsWith("devbox needs setup: libstdc++ is not installed. Run this on devbox", failure.Message);
        Assert.Equal(ConnectionFailureReason.HostSetupNeeded, failure.Reason);
        Assert.Contains("secret", failure.ToString());
    }

    [Fact]
    public void TheWholeCrash_IsKeptForTheLog_AndDiagnosed()
    {
        var crash = string.Concat(Enumerable.Range(0, 60).Select(i => $"{StagedDeploy.OutputMarker}   at Frame{i}()\n"));
        var report = StagedDeploy.Parse(
            crash + StagedDeploy.OutputMarker + NoStdCpp + "\n" +
            StagedDeploy.OsMarker + "ID=ubuntu\n" + StagedDeploy.OsMarker + "VERSION_ID=\"26.04\"\n" +
            StagedDeploy.FailedMarker + "verify the staged server did not run (exit 127)\n");

        Assert.Contains("Frame59", report.FailedDetail);
        Assert.Equal(HostSetupKind.MissingLibrary, report.Setup!.Kind);
        Assert.Contains("libstdc++ is not installed", report.UserPhrase());
        Assert.DoesNotContain("Frame", report.UserPhrase());
    }

    [Fact]
    public void Doctor_SaysTheServerRunsInBasicMode_AndHowToGetFullSupport()
    {
        Assert.Equal(DiagnosticStatus.Ok, ConnectionDoctor.InterpretLanguageSupport("ICU=ok\n").Status);

        var basic = ConnectionDoctor.InterpretLanguageSupport(
            $"ICU=missing\n{StagedDeploy.OsMarker}ID=ubuntu\n{StagedDeploy.OsMarker}VERSION_ID=\"26.04\"\n");
        Assert.Equal(DiagnosticStatus.Warning, basic.Status);
        Assert.Contains("basic mode", basic.Message);
        Assert.Contains("sudo apt-get install -y libicu78", basic.Fix);
        Assert.Null(basic.FixAction);
    }

    [Fact]
    public void Fallback_IsGivenOnlyToTheServerStartedAgain()
    {
        var env = new Dictionary<string, string?>();
        GlobalizationFallback.ApplyTo(env, active: false);
        Assert.Empty(env);

        GlobalizationFallback.ApplyTo(env, active: true);
        Assert.Equal(GlobalizationFallback.LaunchWords.Split(' ').Order(), env.Select(e => $"{e.Key}={e.Value}").Order());
    }
}
