using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>What a host's answers mean (<see cref="HostPreflight.Judge"/>), and when a host is asked again (<see cref="HostSetupWatch"/>).</summary>
public class HostPreflightTests
{
    /// <summary>A report from a stock Ubuntu 26.04 with the given differences.</summary>
    internal static string Report(string noTools = "", string noLibs = "", string basic = "", string arch = "x86_64",
        string libc = "glibc", string glibc = "2.43", string home = "ok", string socketDir = "ok", string? server = null) =>
        string.Join('\n',
            "BEAGLE_HOST_ARCH=" + arch, "BEAGLE_HOST_OS=ID=ubuntu", "BEAGLE_HOST_OS=ID_LIKE=debian", "BEAGLE_HOST_OS=VERSION_ID=\"26.04\"",
            "BEAGLE_HOST_NOTOOLS= " + noTools, "BEAGLE_HOST_LIBC=" + libc, "BEAGLE_HOST_GLIBC=" + glibc,
            "BEAGLE_HOST_NOLIBS= " + noLibs, "BEAGLE_HOST_BASIC= " + basic, "BEAGLE_HOST_HOME=" + home,
            "BEAGLE_HOST_SOCKDIR=" + socketDir, server is null ? "" : "BEAGLE_HOST_SERVER=" + server, "BEAGLE_HOST_DONE=1", "");

    [Fact]
    public void AStockHostWithoutIcu_CanRunTheServer_AndSaysWhatItGoesWithout()
    {
        var verdict = HostPreflight.Judge(Report(basic: "icu ca tz"));
        Assert.Null(verdict.Problem);
        Assert.Equal(["icu", "ca", "tz"], verdict.Limits.Select(l => l.Token));
    }

    [Fact]
    public void EverythingMissing_IsOneSentenceAndOneCommand()
    {
        var problem = HostPreflight.Judge(Report(noTools: "tar gzip", noLibs: "libstdc++ libssl")).Problem!;
        Assert.Equal("tar, gzip, libstdc++ and libssl are not installed", problem.Reason);
        Assert.Equal("sudo apt-get update && sudo apt-get install -y tar gzip libstdc++6 openssl", problem.Command);
    }

    [Theory]
    [InlineData("aarch64", "glibc", "2.43", "ok", "ok", HostSetupKind.WrongArchitecture)]
    [InlineData("x86_64", "musl", "", "ok", "ok", HostSetupKind.Musl)]
    [InlineData("x86_64", "glibc", "2.17", "ok", "ok", HostSetupKind.GlibcTooOld)]
    [InlineData("x86_64", "glibc", "2.43", "noexec", "ok", HostSetupKind.NoExec)]
    [InlineData("x86_64", "glibc", "2.43", "readonly", "ok", HostSetupKind.HomeNotWritable)]
    [InlineData("x86_64", "glibc", "2.43", "ok", "readonly", HostSetupKind.NoSocketDirectory)]
    public void WhatNoPackageFixes_ComesFirst_WithWhatToDo(
        string arch, string libc, string glibc, string home, string socketDir, HostSetupKind kind)
    {
        var problem = HostPreflight.Judge(Report(
            noLibs: "libssl", arch: arch, libc: libc, glibc: glibc, home: home, socketDir: socketDir)).Problem!;
        Assert.Equal(kind, problem.Kind);
        Assert.Null(problem.Command);
        Assert.False(string.IsNullOrEmpty(problem.Advice));
    }

    [Theory]
    [InlineData("2.28")]
    [InlineData("")]
    [InlineData("not a version")]
    public void AnOldEnoughOrUnreadableGlibc_IsNotAReasonToStop(string glibc) =>
        Assert.Null(HostPreflight.Judge(Report(glibc: glibc)).Problem);

    /// <summary>A report cut short, or a host that could not be asked, proves nothing: the deploy goes on and reports for itself.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("BEAGLE_HOST_ARCH=mips\nBEAGLE_HOST_NOTOOLS= tar\n")]
    public void AnIncompleteReport_NeverStopsADeploy(string? output) =>
        Assert.Same(HostPreflight.Verdict.Unknown, HostPreflight.Judge(output));

    /// <summary>A name the script does not print is not shown, whatever a host sends.</summary>
    [Fact]
    public void OnlyKnownNames_ReachTheMessage()
    {
        Assert.Null(HostPreflight.Judge(Report(noTools: "$(reboot)", noLibs: "/home/u/secret")).Problem);
        Assert.DoesNotContain("$(", HostPreflight.Judge(Report(arch: "$(reboot)")).Problem!.Reason);
    }

    [Fact]
    public void Doctor_ShowsWhatTheHostGoesWithout_AndTheCommandForFullSupport()
    {
        var rows = ConnectionDoctor.InterpretHost(Report(basic: "icu", server: "basic"),
            new WorkspaceTransportConfig { Hostname = "devbox", Username = "dev", Port = 2222 });

        Assert.Equal(DiagnosticStatus.Ok, rows.Single(r => r.Stage == "host").Status);
        var icu = rows.Single(r => r.Stage == "icu");
        Assert.Equal(DiagnosticStatus.Warning, icu.Status);
        Assert.Equal("sudo apt-get update && sudo apt-get install -y libicu78", icu.Command);
        Assert.Equal(["ssh", "-t", "-p", "2222", "dev@devbox"], icu.Terminal!.Take(5));
        Assert.StartsWith(icu.Command, icu.Terminal![5]);

        // Installed since, while the server that started without it still runs.
        var after = ConnectionDoctor.InterpretHost(Report(server: "basic"), null);
        Assert.Contains("when it next starts", after.Single(r => r.Stage == "icu").Message);
    }

    [Fact]
    public void TheTerminal_NamesTheAliasOrTheDistro_AndNeverAnOption()
    {
        Assert.Equal(["ssh", "-t", "box"], HostTerminal.For(
            new WorkspaceTransportConfig { Hostname = "10.0.0.9", HostAlias = "box", PortIsDefaulted = true }, "true")!.Take(3));
        // bob@box:2222 is not what the alias alone would reach: the same user, port and key as the connection's.
        Assert.Equal(["ssh", "-t", "-p", "2222", "-i", "~/.ssh/bob", "-l", "bob", "box"], HostTerminal.Plain(new WorkspaceTransportConfig
            { Hostname = "10.0.0.9", HostAlias = "box", Port = 2222, Username = "bob", IdentityFiles = ["~/.ssh/bob"] }));
        Assert.Null(HostTerminal.Plain(new WorkspaceTransportConfig { Hostname = "-oProxyCommand=x", Username = "-x" }));
        Assert.Equal(["wsl.exe", "-d", "Ubuntu-26.04", "-e", "sh", "-c"],
            HostTerminal.For(new WslTransportConfig { Distro = "Ubuntu-26.04" }, "true")!.Take(6));
        Assert.Null(HostTerminal.For(new WorkspaceTransportConfig { Hostname = "-oProxyCommand=x", PortIsDefaulted = true }, "true"));
        Assert.Null(HostTerminal.For(new WslTransportConfig(), null));
    }

    /// <summary>
    /// The script itself, in a real <c>sh</c>: it finishes, says this machine can run the server, and with
    /// <c>readOnly</c> leaves the home directory as it was.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheScript_RunsToItsEnd_AndLeavesNothingBehind(bool readOnly)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/sh"), "a deploy's host is Linux");
        using var homeTmp = TestTempDir.Create("preflight");
        var home = homeTmp.Path;
        var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(HostPreflight.Script(RemoteHostLayout.For("preflight-test"), readOnly));
        psi.Environment["HOME"] = home;
        using var sh = Process.Start(psi)!;
        var output = sh.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
        Assert.True(sh.WaitForExit(TestTimeouts.Hang));

        Assert.Contains(HostPreflight.DoneLine, output);
        Assert.Contains("BEAGLE_HOST_HOME=ok", output);
        Assert.True(HostPreflight.Judge(output, arm64: true).Problem is null, output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(home));
    }

    // ---- asking again ------------------------------------------------------------------------------

    private static ConnectionFailedException Failure(ConnectionFailureReason reason, string stage) => new(reason, stage: stage);

    [Fact]
    public async Task AHostThatGainsWhatItLacked_IsReportedOnce_WithoutADeploy()
    {
        var time = new FakeTimeProvider();
        var answers = new System.Collections.Concurrent.ConcurrentQueue<Exception?>(
        [
            Failure(ConnectionFailureReason.HostSetupNeeded, RemoteConnectionBase.AttachProbeStage),
            Failure(ConnectionFailureReason.HostUnreachable, "ssh:connect"),
            Failure(ConnectionFailureReason.DaemonNotRunning, "attach:host"), // a stopped distro was not asked
            Failure(ConnectionFailureReason.DaemonNotRunning, RemoteConnectionBase.AttachProbeStage),
        ]);
        var resolved = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = new HostSetupWatch(
            (_, _) => { Assert.True(answers.TryDequeue(out var answer)); return Task.FromResult(answer); },
            key => { resolved.Add(key); done.TrySetResult(); }, () => time, _ => { });

        watch.Start("dev@box:22");
        watch.Start("dev@box:22"); // one watch per host
        // The loop arms its next delay after each answer, on another thread: advance until it is done.
        using var hang = TestTimeouts.HangToken();
        while (!done.Task.IsCompleted)
        {
            hang.Token.ThrowIfCancellationRequested();
            Assert.True(resolved.Count == 0 || answers.IsEmpty, "reported before the host said it can");
            time.Advance(HostSetupWatch.Soon);
            await Task.Yield();
        }

        await done.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["dev@box:22"], resolved);
        Assert.Empty(answers);
        Assert.False(watch.IsWatching("dev@box:22"));
    }

    [Fact]
    public void AConnectByTheUser_EndsTheWatch()
    {
        using var watch = new HostSetupWatch((_, _) => Task.FromResult<Exception?>(null), _ => { }, () => new FakeTimeProvider(), _ => { });
        watch.Start("k");
        Assert.True(watch.IsWatching("k"));
        watch.Stop("k");
        Assert.False(watch.IsWatching("k"));
    }
}
