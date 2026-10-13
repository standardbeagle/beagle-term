using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The host deploy lock answers to an owner.
///
/// <para>
/// A GUI killed mid-deploy runs no <c>finally</c>, and the lock it held then blocked every connect
/// to that host for the five-minute stale timeout — "Another deploy is in progress" from a
/// deployer that no longer existed, or an attach to a daemon that never got the deploy it needed.
/// Release was also an unconditional <c>rm -rf</c>, so a connect cancelled after the host made the
/// lock could not release it without risking another process's. These pin both halves: a lock is
/// only ever removed by name, and only a holder PROVEN dead on this machine is released early.
/// </para>
/// </summary>
public sealed class DeployLockOwnershipTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private const string ThisMachine = "devbox.0123456789ab";

    private static DeployLockOwner Owner(string token = "aaaa", string machine = ThisMachine, int pid = 4242, long start = 1_000_000_000) =>
        new(token, machine, pid, start);

    private static string Busy(DeployLockOwner? holder) =>
        "DEPLOY_LOCK=BUSY\n" + DeployLockOwner.BusyOwnerPrefix
        + (holder is null ? "" : holder.ToOwnerLine() + " at=1760000000") + "\n";

    /// <summary>A host that answers scripts from a queue and records what it was asked to run.</summary>
    private sealed class Host
    {
        public readonly List<string> Ran = new();
        public readonly List<string> Cleanup = new();
        public readonly Queue<Func<string?>> Answers = new();
        public readonly List<string> Log = new();

        public Task<string?> Run(string script)
        {
            Ran.Add(script);
            return Task.FromResult(Answers.Dequeue()());
        }

        public Task RunCleanup(string script)
        {
            Cleanup.Add(script);
            return Task.CompletedTask;
        }
    }

    // --- the owner line ---------------------------------------------------------------------

    [Fact]
    public void OwnerLine_RoundTripsThroughAContendedAcquiresOutput()
    {
        var holder = Owner(token: "0f0f", pid: 77, start: 638_000_000_000_000_000);

        Assert.Equal(holder, DeployLockOwner.ParseBusyOutput("banner\r\n" + Busy(holder)));
    }

    [Theory]
    [InlineData("DEPLOY_LOCK=BUSY\nDEPLOY_LOCK_OWNER=pid=36 at=1760000000\n")] // an older build's owner
    [InlineData("DEPLOY_LOCK=BUSY\nDEPLOY_LOCK_OWNER=\n")]                      // owner file unreadable
    [InlineData("DEPLOY_LOCK=BUSY\n")]
    [InlineData("")]
    [InlineData(null)]
    public void AnOwnerThatCannotBeRead_IsNoOwner(string? output)
    {
        Assert.Null(DeployLockOwner.ParseBusyOutput(output));
    }

    [Fact]
    public void OwnerLine_CarriesNothingAShellWouldInterpret()
    {
        var line = new DeployLockOwner("tok'; rm -rf ~ #", "my box$(id)", 5, 6).ToOwnerLine();

        Assert.Matches("^[A-Za-z0-9=._ -]+$", line);
    }

    // --- proof of death ----------------------------------------------------------------------

    [Fact]
    public void AHolderWhosePidIsGone_IsDead()
    {
        Assert.True(DeployLockOwner.IsProvablyDead(Owner(), ThisMachine, _ => null));
    }

    [Fact]
    public void AHolderWhosePidWasReusedByALaterProcess_IsDead()
    {
        var holder = Owner(start: 1_000_000_000);

        Assert.True(DeployLockOwner.IsProvablyDead(holder, ThisMachine,
            _ => holder.StartTicks + TimeSpan.FromMinutes(3).Ticks));
    }

    [Fact]
    public void AHolderStillRunning_IsNotDead_EvenWhenItsStartTimeReadsSlightlyDifferently()
    {
        var holder = Owner(start: 1_000_000_000);

        Assert.False(DeployLockOwner.IsProvablyDead(holder, ThisMachine, _ => holder.StartTicks));
        Assert.False(DeployLockOwner.IsProvablyDead(holder, ThisMachine,
            _ => holder.StartTicks + TimeSpan.FromSeconds(1).Ticks));
    }

    [Fact]
    public void EveryUncertainAnswer_IsNotDead()
    {
        // Another machine's deployer: its pid means nothing here.
        Assert.False(DeployLockOwner.IsProvablyDead(Owner(machine: "otherbox.ffffffffffff"), ThisMachine, _ => null));
        // This machine has no stable identity to compare.
        Assert.False(DeployLockOwner.IsProvablyDead(Owner(machine: ""), "", _ => null));
        // The pid is alive and would not say when it started.
        Assert.False(DeployLockOwner.IsProvablyDead(Owner(), ThisMachine, _ => 0));
        // The holder never knew its own start time, so a reused pid cannot be told from it.
        Assert.False(DeployLockOwner.IsProvablyDead(Owner(start: 0), ThisMachine, _ => null));
        // Asking threw.
        Assert.False(DeployLockOwner.IsProvablyDead(Owner(), ThisMachine, _ => throw new InvalidOperationException()));
    }

    // --- the scripts -------------------------------------------------------------------------

    [Fact]
    public void AnOwnerTokenFromTheHost_IsNeverTrustedAsShell()
    {
        // The owner file is read back from the host and its token goes into the next script.
        Assert.Null(DeployLockOwner.ParseBusyOutput(
            "DEPLOY_LOCK=BUSY\nDEPLOY_LOCK_OWNER=token=x';touch${IFS}/tmp/p;' machine=m pid=1 start=2\n"));
        // Exactly the two quotes that delimit the pattern: nothing in the token closed them early.
        Assert.Equal(2, RemoteConnectionBase.RemoveDeployLockScript("a'; rm -rf ~; '").Count(c => c == '\''));
    }

    [Fact]
    public void RemovingALock_IsAlwaysByName()
    {
        var script = RemoteConnectionBase.RemoveDeployLockScript("abc123");

        // The trailing space closes the token: "abc12" must not release "abc123"'s lock.
        Assert.Contains("grep -qF 'token=abc123 ' \"$_LOCK/owner\"", script);
        Assert.StartsWith(RemoteConnectionBase.DeployLockPathScript + "; if ", script);
        Assert.Equal(1, script.Split("rm -rf").Length - 1);
    }

    [Fact]
    public void AnAcquire_WritesItsOwner_AndAContendedOneReportsTheHolder()
    {
        var owner = Owner(token: "feed");
        var script = RemoteConnectionBase.AcquireDeployLockScript(owner, waitSeconds: 0);

        Assert.Contains($"'{owner.ToOwnerLine()}'", script);
        Assert.Contains(DeployLockOwner.BusyOwnerPrefix, script);
        Assert.Contains("cat \"$_LOCK/owner\"", script);
        // A single attempt, not a wait.
        Assert.Contains("while [ $_i -lt 1 ]", script);
        Assert.Contains($"while [ $_i -lt {RemoteConnectionBase.DeployLockWaitSeconds * 2} ]",
            RemoteConnectionBase.AcquireDeployLockScript(owner, RemoteConnectionBase.DeployLockWaitSeconds));
    }

    // --- the scripts, run by a real shell -----------------------------------------------------

    private static string? FindSh()
    {
        if (!OperatingSystem.IsWindows()) return File.Exists("/bin/sh") ? "/bin/sh" : null;
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            var candidate = Path.Combine(root, "Git", "usr", "bin", "sh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string RunSh(string sh, string home, string script)
    {
        var start = new System.Diagnostics.ProcessStartInfo(sh)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        // The child's own environment, never this process's (.claude/rules/test-hygiene R1).
        start.Environment["HOME"] = home;
        // Git's sh started bare has no coreutils on PATH: mkdir/stat/grep live beside it.
        start.Environment["PATH"] = Path.GetDirectoryName(sh) + Path.PathSeparator
            + Environment.GetEnvironmentVariable("PATH");
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(30_000), "the lock script did not finish");
        return stdout.GetAwaiter().GetResult();
    }

    [SkippableFact]
    public void TheScripts_HoldReportAndReleaseByName_InARealShell()
    {
        var sh = FindSh();
        Skip.If(sh is null, "no POSIX sh on this machine");
        var home = Directory.CreateTempSubdirectory("beagle-deploy-lock-").FullName;
        try
        {
            // Git's sh on Windows wants a POSIX-looking HOME; the scripts only ever see "$HOME".
            var shellHome = OperatingSystem.IsWindows() ? home.Replace('\\', '/') : home;
            var lockDir = Path.Combine(home, ".beagle-term.deploy.lock");
            var first = Owner(token: "first-holder", pid: 11);
            var second = Owner(token: "second", pid: 22);

            var taken = RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(first, waitSeconds: 0));
            Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(taken), taken);
            Assert.True(Directory.Exists(lockDir));

            // A contender is told who holds it, without waiting.
            var contended = RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(second, waitSeconds: 0));
            Assert.False(RemoteConnectionBase.ParseDeployLockAcquired(contended), contended);
            Assert.Equal(first, DeployLockOwner.ParseBusyOutput(contended));

            // Its own token releases nothing: the lock is not its to remove.
            RunSh(sh!, shellHome, RemoteConnectionBase.RemoveDeployLockScript(second.Token));
            Assert.True(Directory.Exists(lockDir));
            // Nor does a prefix of the holder's.
            RunSh(sh!, shellHome, RemoteConnectionBase.RemoveDeployLockScript("first"));
            Assert.True(Directory.Exists(lockDir));

            RunSh(sh!, shellHome, RemoteConnectionBase.RemoveDeployLockScript(first.Token));
            Assert.False(Directory.Exists(lockDir));

            // Released: the contender takes it, and removing a lock that is not there is a no-op.
            Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(
                RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(second, waitSeconds: 0))));
            RunSh(sh!, shellHome, RemoteConnectionBase.RemoveDeployLockScript(second.Token));
            RunSh(sh!, shellHome, RemoteConnectionBase.RemoveDeployLockScript(second.Token));
            Assert.False(Directory.Exists(lockDir));
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { /* best effort */ }
        }
    }

    // --- taking the lock ---------------------------------------------------------------------

    [Fact]
    public async Task AnUncontendedLock_CostsOneRoundTrip()
    {
        var host = new Host();
        host.Answers.Enqueue(() => RemoteConnectionBase.DeployLockHeldMarker);
        var self = Owner(token: "mine");

        var held = await RemoteConnectionBase.TakeDeployLockAsync(host.Run, host.RunCleanup, host.Log.Add, self)
            .WaitAsync(Bound);

        Assert.Same(self, held);
        Assert.Single(host.Ran);
        Assert.Empty(host.Cleanup);
    }

    [Fact]
    public async Task ALockHeldByADeadProcessOfThisMachine_IsReleasedByName_ThenTaken()
    {
        var host = new Host();
        var dead = Owner(token: "killed-mid-deploy", pid: 31337);
        host.Answers.Enqueue(() => Busy(dead));
        host.Answers.Enqueue(() => "");
        host.Answers.Enqueue(() => RemoteConnectionBase.DeployLockHeldMarker);
        var self = Owner(token: "mine");

        var held = await RemoteConnectionBase.TakeDeployLockAsync(
            host.Run, host.RunCleanup, host.Log.Add, self, holder => holder == dead).WaitAsync(Bound);

        Assert.Same(self, held);
        Assert.Equal(3, host.Ran.Count);
        Assert.Equal(RemoteConnectionBase.RemoveDeployLockScript("killed-mid-deploy"), host.Ran[1]);
        Assert.DoesNotContain("token=mine ", host.Ran[1]);
    }

    [Fact]
    public async Task ALockHeldByALiveDeployer_IsWaitedFor_NeverRemoved()
    {
        var host = new Host();
        var live = Owner(token: "still-deploying");
        host.Answers.Enqueue(() => Busy(live));
        host.Answers.Enqueue(() => Busy(live));

        var held = await RemoteConnectionBase.TakeDeployLockAsync(
            host.Run, host.RunCleanup, host.Log.Add, Owner(token: "mine"), _ => false).WaitAsync(Bound);

        Assert.Null(held);
        Assert.Equal(2, host.Ran.Count);
        Assert.All(host.Ran, script => Assert.DoesNotContain("grep -qF", script));
        Assert.Empty(host.Cleanup);
    }

    [Fact]
    public async Task AnOwnerNothingCanBeProvenAbout_IsWaitedFor()
    {
        var host = new Host();
        host.Answers.Enqueue(() => "DEPLOY_LOCK=BUSY\nDEPLOY_LOCK_OWNER=pid=36 at=1760000000\n");
        host.Answers.Enqueue(() => RemoteConnectionBase.DeployLockBusyMarker);
        var asked = false;

        var held = await RemoteConnectionBase.TakeDeployLockAsync(
            host.Run, host.RunCleanup, host.Log.Add, Owner(token: "mine"), _ => asked = true).WaitAsync(Bound);

        Assert.Null(held);
        Assert.False(asked);
    }

    [Fact]
    public async Task AConnectCancelledWhileTakingTheLock_ReleasesWhatItMayHaveTaken_AndOnlyThat()
    {
        // The host can have made the lock before the cancellation reached this side. The caller's
        // try/finally was never entered, so without this the lock sat for the full stale timeout.
        var host = new Host();
        host.Answers.Enqueue(() => throw new OperationCanceledException());
        var self = Owner(token: "mine");

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RemoteConnectionBase.TakeDeployLockAsync(host.Run, host.RunCleanup, host.Log.Add, self).WaitAsync(Bound));

        Assert.Equal(RemoteConnectionBase.RemoveDeployLockScript("mine"), Assert.Single(host.Cleanup));
    }

    [Fact]
    public async Task AHostThatCannotBeAsked_IsNotHeld_AndIsStillCleanedUpAfter()
    {
        var host = new Host();
        host.Answers.Enqueue(() => throw new IOException("channel closed"));

        var held = await RemoteConnectionBase.TakeDeployLockAsync(
            host.Run, host.RunCleanup, host.Log.Add, Owner(token: "mine")).WaitAsync(Bound);

        Assert.Null(held);
        Assert.Single(host.Cleanup);
        Assert.Contains(host.Log, line => line.Contains("channel closed"));
    }

    [Fact]
    public async Task AReleaseThatFails_IsLogged_NotThrown()
    {
        var log = new List<string>();

        await RemoteConnectionBase.ReleaseDeployLockAsync(
            Owner(), _ => throw new IOException("gone"), log.Add).WaitAsync(Bound);

        Assert.Contains(log, line => line.Contains("gone"));
    }
}
