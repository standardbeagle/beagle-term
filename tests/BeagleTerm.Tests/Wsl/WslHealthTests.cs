using System.ComponentModel;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Wsl;

/// <summary>WslHealth's static state (runner, cache, clock) is process-wide: these run alone.</summary>
[CollectionDefinition("WslHealth", DisableParallelization = true)]
public sealed class WslHealthCollection { }

/// <summary>
/// WSL's one health owner, against fake launchers: one that hangs, ones that fail with WSL's real error text, one
/// that is not there. What a hung WSL must cost every caller is the probe's budget, once — never a pile of
/// wsl.exe processes and never a generic "timed out".
/// </summary>
[Collection("WslHealth")]
public sealed class WslHealthTests : IDisposable
{
    public WslHealthTests() => WslHealth.ResetForTests();
    public void Dispose() => WslHealth.ResetForTests();

    private static WslCli.Captured Run(int exit, string stdout = "", string stderr = "") => new(exit, stdout, stderr);

    /// <summary>A launcher that never answers: it waits until it is cancelled (the runner's timeout) — or forever.</summary>
    private static Task<WslCli.Captured> Hang(TimeSpan timeout, CancellationToken ct)
        => Task.Delay(timeout, ct).ContinueWith<WslCli.Captured>(_ => throw new OperationCanceledException(),
            TaskScheduler.Default);

    [Fact]
    public async Task HungWsl_IsNotResponding_AndSaysWhatToDo()
    {
        WslHealth.ProbeTimeout = TimeSpan.FromMilliseconds(200);
        WslHealth.Runner = (_, timeout, ct) => Hang(timeout, ct);

        var report = await WslHealth.GetAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Equal(WslHealthState.NotResponding, report.State);
        Assert.Equal("not-responding", report.Wire);
        Assert.False(report.IsUsable);
        Assert.StartsWith("WSL isn't responding — wsl.exe didn't answer in 0.2s.", report.UserMessage);
        Assert.Contains("Restart-Service LxssManager", report.UserMessage);
        Assert.Contains("reboot", report.UserMessage);
    }

    [Fact]
    public async Task ConcurrentCallers_ShareOneProbe_AndTheCacheHoldsTheAnswer()
    {
        var release = new TaskCompletionSource<WslCli.Captured>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        WslHealth.Runner = (_, _, _) => { Interlocked.Increment(ref started); return release.Task; };
        var before = WslHealth.ProbeCount;

        var callers = Enumerable.Range(0, 12).Select(_ => WslHealth.GetAsync()).ToArray();
        release.SetResult(Run(0, "Ubuntu\r\n"));
        var reports = await Task.WhenAll(callers).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, started);
        Assert.All(reports, r => Assert.Equal(WslHealthState.Available, r.State));
        // A cached answer starts nothing.
        await WslHealth.GetAsync();
        Assert.Equal(1, started);
        Assert.Equal(before + 1, WslHealth.ProbeCount);
    }

    /// <summary>
    /// A working answer was believed for <see cref="WslHealth.GoodFor"/> (30s) by everyone, the connection picker and
    /// a connect's own check included: WSL hung a few seconds after a good probe was listed as available, and a connect
    /// went on into it, until the 10s-quiet watchdog noticed. What a user sees or acts on asks again once a working
    /// answer is older than <see cref="WslHealth.FreshFor"/>.
    /// </summary>
    [Fact]
    public async Task AWorkingAnswer_OlderThanFreshFor_IsAskedAgain_ForWhatAUserSees()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        WslHealth.Clock = clock;
        WslHealth.ProbeTimeout = TimeSpan.FromMilliseconds(200);
        var hung = false;
        WslHealth.Runner = (_, timeout, ct) => hung ? Hang(timeout, ct) : Task.FromResult(Run(0, "Ubuntu\r\n"));

        Assert.Equal(WslHealthState.Available, (await WslHealth.GetAsync().WaitAsync(TestTimeouts.Hang)).State);
        hung = true;
        clock.Advance(WslHealth.FreshFor + TimeSpan.FromSeconds(2));

        // Background callers still share the cached answer for GoodFor.
        Assert.Equal(WslHealthState.Available, (await WslHealth.GetAsync().WaitAsync(TestTimeouts.Hang)).State);
        // The picker and a connect do not.
        Assert.Equal(WslHealthState.NotResponding, (await WslHealth.GetFreshAsync().WaitAsync(TestTimeouts.Hang)).State);
    }

    [Fact]
    public async Task AConnectsCheck_AsksAgain_WhenTheWorkingAnswerIsNotFresh()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        WslHealth.Clock = clock;
        WslHealth.ProbeTimeout = TimeSpan.FromMilliseconds(200);
        var hung = false;
        WslHealth.Runner = (_, timeout, ct) => hung ? Hang(timeout, ct) : Task.FromResult(Run(0, "Ubuntu\r\n"));

        Assert.True((await WslHealth.CheckDistroAsync("Ubuntu", fresh: true).WaitAsync(TestTimeouts.Hang)).IsUsable);
        hung = true;
        clock.Advance(WslHealth.FreshFor + TimeSpan.FromSeconds(2));

        var report = await WslHealth.CheckDistroAsync("Ubuntu", fresh: true).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(WslHealthState.NotResponding, report.State);
        Assert.Equal("Ubuntu", report.Distro);
    }

    /// <summary>Fresh shortens only a WORKING answer: a broken one keeps BadFor, so a hung service is not asked per call.</summary>
    [Fact]
    public async Task ABrokenAnswer_KeepsItsCache_EvenForWhatAUserSees()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        WslHealth.Clock = clock;
        var exit = 1;
        WslHealth.Runner = (_, _, _) => Task.FromResult(exit == 0
            ? Run(0, "Ubuntu\r\n")
            : Run(exit, stderr: "Error code: Wsl/Service/0x8007274c"));

        Assert.Equal(WslHealthState.ServiceError, (await WslHealth.GetFreshAsync()).State);
        var probes = WslHealth.ProbeCount;
        exit = 0;
        clock.Advance(WslHealth.FreshFor + TimeSpan.FromSeconds(1));
        Assert.True(WslHealth.FreshFor + TimeSpan.FromSeconds(1) < WslHealth.BadFor);

        Assert.Equal(WslHealthState.ServiceError, (await WslHealth.GetFreshAsync()).State);
        Assert.Equal(probes, WslHealth.ProbeCount);
    }

    [Fact]
    public async Task BrokenWsl_IsAskedAgainSoonerThanAWorkingOne()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        WslHealth.Clock = clock;
        var exit = 1;
        WslHealth.Runner = (_, _, _) => Task.FromResult(exit == 0
            ? Run(0, "Ubuntu\r\n")
            : Run(exit, stderr: "Error code: Wsl/Service/0x8007274c"));

        Assert.Equal(WslHealthState.ServiceError, (await WslHealth.GetAsync()).State);
        exit = 0;
        clock.Advance(WslHealth.BadFor - TimeSpan.FromSeconds(1));
        Assert.Equal(WslHealthState.ServiceError, (await WslHealth.GetAsync()).State);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(WslHealthState.Available, (await WslHealth.GetAsync()).State);

        exit = 1;
        clock.Advance(WslHealth.BadFor + TimeSpan.FromSeconds(1)); // still inside GoodFor
        Assert.Equal(WslHealthState.Available, (await WslHealth.GetAsync()).State);
        // A forced probe (the user's Retry, a connect gone quiet) asks now.
        Assert.Equal(WslHealthState.ServiceError, (await WslHealth.GetAsync(force: true)).State);
    }

    [Fact]
    public async Task CallerCancel_EndsOnlyItsOwnWait()
    {
        var release = new TaskCompletionSource<WslCli.Captured>(TaskCreationOptions.RunContinuationsAsynchronously);
        WslHealth.Runner = (_, _, _) => release.Task;
        using var cts = new CancellationTokenSource();

        var cancelled = WslHealth.GetAsync(ct: cts.Token);
        var other = WslHealth.GetAsync();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        release.SetResult(Run(0, "Ubuntu"));
        Assert.True((await other.WaitAsync(TestTimeouts.Hang)).IsUsable);
    }

    [Fact]
    public async Task MissingWslExe_IsNotInstalled()
    {
        WslHealth.Runner = (_, _, _) => Task.FromException<WslCli.Captured>(new Win32Exception(2, "The system cannot find the file specified."));

        var report = await WslHealth.GetAsync();

        Assert.Equal(WslHealthState.NotInstalled, report.State);
        Assert.Equal("WSL is not installed — install it with 'wsl --install' in an admin PowerShell, then restart Windows.",
            report.UserMessage);
    }

    [Fact]
    public async Task RealLauncher_MissingExecutable_IsNotInstalled()
    {
        WslHealth.Runner = (args, timeout, ct) => WslCli.RunCapturedAsync(
            "/nonexistent/beagle-no-such-wsl.exe", args, timeout, ct);

        Assert.Equal(WslHealthState.NotInstalled, (await WslHealth.GetAsync()).State);
    }

    [SkippableFact]
    public async Task RealLauncher_ThatHangs_IsKilledAndReportedWithinItsBudget()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "uses sh as the fake wsl.exe");
        WslHealth.ProbeTimeout = TimeSpan.FromMilliseconds(300);
        // The fake leaves a grandchild holding stdout open — a read that waits for EOF waits for it, too. It is
        // reparented away from the tree the runner kills, so it writes its pid and the test ends it.
        var pidFile = DeliberateOrphan.NewPidFile();
        WslHealth.Runner = (args, timeout, ct) => WslCli.RunCapturedAsync(
            "sh", ["-c", $"(sleep 5 & echo $! >'{pidFile}') ; exec sleep 30"], timeout, ct);
        try
        {
            var report = await WslHealth.GetAsync().WaitAsync(TestTimeouts.Hang);

            Assert.Equal(WslHealthState.NotResponding, report.State);
        }
        finally { DeliberateOrphan.End(pidFile); }
    }

    [SkippableFact]
    public async Task RealLauncher_WithWslsOwnErrorText_IsClassified()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "uses sh as the fake wsl.exe");
        WslHealth.Runner = (args, timeout, ct) => WslCli.RunCapturedAsync("sh",
            ["-c", "printf 'Catastrophic failure\\nError code: Wsl/Service/0x8007274c\\n' >&2; exit 1"], timeout, ct);

        var report = await WslHealth.GetAsync();

        Assert.Equal(WslHealthState.ServiceError, report.State);
        Assert.Equal("Wsl/Service/0x8007274c", report.ErrorCode);
        Assert.StartsWith("WSL service error Wsl/Service/0x8007274c — the WSL virtual machine did not answer in time.", report.UserMessage);
    }

    [Theory]
    [InlineData("The Windows Subsystem for Linux has not been enabled.\r\nTo enable, run: wsl.exe --install",
        WslHealthState.NotInstalled, null)]
    [InlineData("Please enable the Virtual Machine Platform Windows feature and ensure virtualization is enabled in the BIOS.\r\nError code: Wsl/Service/CreateInstance/CreateVm/HCS/HCS_E_HYPERV_NOT_INSTALLED",
        WslHealthState.NotInstalled, "Wsl/Service/CreateInstance/CreateVm/HCS/HCS_E_HYPERV_NOT_INSTALLED")]
    [InlineData("There is no distribution with the supplied name.\r\nError code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND",
        WslHealthState.DistroMissing, "Wsl/Service/WSL_E_DISTRO_NOT_FOUND")]
    [InlineData("The operation timed out because a response was not received from the virtual machine or container.\r\nError code: Wsl/Service/0x8007274c",
        WslHealthState.ServiceError, "Wsl/Service/0x8007274c")]
    [InlineData("Error code: Wsl/0x80070422", WslHealthState.ServiceError, "Wsl/0x80070422")]
    [InlineData("Windows Subsystem for Linux has no installed distributions.", WslHealthState.NoDistros, null)]
    public void Classify_ReadsWslsOwnErrors(string text, WslHealthState state, string? code)
    {
        var classified = WslHealth.Classify(text);

        Assert.NotNull(classified);
        Assert.Equal(state, classified!.Value.State);
        Assert.Equal(code, classified.Value.Code);
    }

    [Theory]
    [InlineData("tar: Unexpected EOF in archive")]
    [InlineData("deploy failed at 0x8007274c offset")] // a hex number from INSIDE the distro is not WSL's error
    [InlineData("")]
    public void Classify_LeavesTheDistrosOwnFailuresAlone(string text)
        => Assert.Null(WslHealth.Classify(text));

    [Fact]
    public void Codes_AreShownOnlyInWslsShape()
    {
        Assert.Null(WslHealth.SafeCode("Wsl/<script>"));
        Assert.Null(WslHealth.SafeCode(new string('a', 81)));
        Assert.Equal("Wsl/Service/E_FAIL", WslHealth.SafeCode("Wsl/Service/E_FAIL"));
        // A code that fails the shape check is not printed: the message falls back to its fixed sentence.
        var report = WslHealth.FromRun(Run(1, stderr: "Error code: Wsl/Bad Code!"), TimeSpan.Zero, TimeSpan.FromSeconds(5), DateTimeOffset.UtcNow);
        Assert.Equal(WslHealthState.ServiceError, report.State);
        Assert.DoesNotContain("Bad Code", report.UserMessage);
    }

    [Fact]
    public async Task Distro_IsCheckedAgainstTheList()
    {
        WslHealth.Runner = (_, _, _) => Task.FromResult(Run(0, "Ubuntu-24.04\r\ndocker-desktop\r\n"));

        Assert.Equal(WslHealthState.Available, (await WslHealth.CheckDistroAsync("ubuntu-24.04")).State);
        Assert.Equal(WslHealthState.Available, (await WslHealth.CheckDistroAsync(null)).State);
        var missing = await WslHealth.CheckDistroAsync("Debian");
        Assert.Equal(WslHealthState.DistroMissing, missing.State);
        Assert.Equal("Distro 'Debian' not found — it is not in 'wsl --list'. Check the name, or install it with 'wsl --install -d <name>'.",
            missing.UserMessage);
    }

    [Fact]
    public async Task NoDistributions_IsAWorkingWslWithNothingToConnectTo()
    {
        WslHealth.Runner = (_, _, _) => Task.FromResult(Run(-1, stderr: "Windows Subsystem for Linux has no installed distributions."));

        Assert.True((await WslHealth.GetAsync()).IsUsable);
        var report = await WslHealth.CheckDistroAsync(null);
        Assert.Equal(WslHealthState.NoDistros, report.State);
        Assert.Contains("wsl --install -d Ubuntu", report.UserMessage);
    }

    [Fact]
    public void DistroNames_AreBoundedAndPrintable()
    {
        Assert.Equal("(default)", WslHealth.SafeDistro(null));
        Assert.Equal("evilname", WslHealth.SafeDistro("evil\r\nname"));
        Assert.Equal(64, WslHealth.SafeDistro(new string('x', 500)).Length);
    }

    [Fact]
    public async Task ListDistros_AnswersFromTheProbe_AndAHungWslListsNothing()
    {
        WslHealth.ProbeTimeout = TimeSpan.FromMilliseconds(50);
        WslHealth.Runner = (_, timeout, ct) => Hang(timeout, ct);

        Assert.Empty(await WslCli.ListDistrosAsync().WaitAsync(TestTimeouts.Hang));
        // A known-broken WSL is not asked again for the running list.
        var probes = WslHealth.ProbeCount;
        Assert.Empty(await WslCli.ListRunningDistrosAsync().WaitAsync(TestTimeouts.Hang));
        Assert.Equal(probes, WslHealth.ProbeCount);
    }
}
