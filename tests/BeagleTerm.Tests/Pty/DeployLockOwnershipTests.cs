using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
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

    private static string RunSh(string sh, string home, string script, string? firstOnPath = null)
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
        start.Environment["PATH"] = (firstOnPath is null ? "" : firstOnPath + Path.PathSeparator)
            + Path.GetDirectoryName(sh) + Path.PathSeparator
            + Environment.GetEnvironmentVariable("PATH");
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(Bound), "the lock script did not finish");
        return stdout.GetAwaiter().GetResult();
    }

    [SkippableFact]
    public void ReleasingTheLock_EndsADeployThatWasCancelledMidway_AndOnlyThatOne()
    {
        // A cancelled SSH exec is not ended by its channel closing (no SIGHUP without a PTY), so
        // the extract went on writing after the lock was released. The deploy records its group;
        // the release ends it. Process groups and `ps -o pgid=` are POSIX: Linux only.
        Skip.IfNot(OperatingSystem.IsLinux(), "process groups: Linux");
        var home = Directory.CreateTempSubdirectory("beagle-deploy-group-").FullName;
        System.Diagnostics.Process? deployer = null;
        try
        {
            var owner = Owner(token: "deployer-token", pid: 33);
            Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(
                RunSh("/bin/sh", home, RemoteConnectionBase.AcquireDeployLockScript(owner, waitSeconds: 0))));

            // The deploy exec: its own group (as sshd gives each exec), records it, then "extracts".
            var start = new System.Diagnostics.ProcessStartInfo("setsid")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "/bin/sh", "-c", RemoteConnectionBase.RecordDeployerScript + "; sleep 300" })
                start.ArgumentList.Add(a);
            start.Environment["HOME"] = home;
            deployer = System.Diagnostics.Process.Start(start)!;
            var groupFile = Path.Combine(home, ".beagle-term.deploy.lock", RemoteConnectionBase.DeployerGroupFile);
            var until = DateTime.UtcNow + Bound;
            while (!(File.Exists(groupFile) && File.ReadAllText(groupFile).Trim().Length > 0) && DateTime.UtcNow < until)
                Thread.Sleep(50);
            Assert.True(File.Exists(groupFile), "the deploy did not record its group");

            RunSh("/bin/sh", home, RemoteConnectionBase.RemoveDeployLockScript(owner.Token));

            Assert.True(deployer.WaitForExit(Bound), "releasing the lock left the cancelled deploy running");
            Assert.False(Directory.Exists(Path.Combine(home, ".beagle-term.deploy.lock")));
        }
        finally
        {
            if (deployer is { HasExited: false }) deployer.Kill(entireProcessTree: true);
            deployer?.Dispose();
            Directory.Delete(home, recursive: true);
        }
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

    [SkippableFact]
    public void AContendedAcquire_SleepsOnlyBetweenAttempts_NeverAfterTheLast()
    {
        // The first acquire of every deploy is a single no-wait attempt (TakeDeployLockAsync), and
        // the loop used to sleep 0.5s after its last failed attempt too: a contended connect paid
        // half a second before it could even say who holds the lock. Counted, not timed: `sleep`
        // is shadowed on PATH by one that records each call.
        var sh = FindSh();
        Skip.If(sh is null, "no POSIX sh on this machine");
        var home = Directory.CreateTempSubdirectory("beagle-deploy-lock-sleep-").FullName;
        try
        {
            var shellHome = OperatingSystem.IsWindows() ? home.Replace('\\', '/') : home;
            var bin = Directory.CreateDirectory(Path.Combine(home, "bin")).FullName;
            var fakeSleep = Path.Combine(bin, "sleep");
            File.WriteAllText(fakeSleep, "#!/bin/sh\necho slept >> \"$HOME/sleeps\"\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeSleep, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var sleeps = Path.Combine(home, "sleeps");
            int Sleeps() => File.Exists(sleeps) ? File.ReadAllLines(sleeps).Length : 0;

            var holder = Owner(token: "holder", pid: 11);
            Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(
                RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(holder, waitSeconds: 0), bin)));
            Assert.Equal(0, Sleeps());

            // One attempt: BUSY with the holder, and no sleep at all.
            var single = RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(Owner(token: "c1"), waitSeconds: 0), bin);
            Assert.Equal(holder, DeployLockOwner.ParseBusyOutput(single));
            Assert.Equal(0, Sleeps());

            // A one-second wait is two attempts, so exactly one sleep between them.
            var waited = RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(Owner(token: "c2"), waitSeconds: 1), bin);
            Assert.False(RemoteConnectionBase.ParseDeployLockAcquired(waited), waited);
            Assert.Equal(1, Sleeps());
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

    // --- cancellation, orphans of this process, renewal, and the steal --------------------------

    [Fact]
    public async Task AConnectCancelledDuringTheWait_ReleasesByName_AndForgetsTheToken()
    {
        // The wait is up to DeployLockWaitSeconds on the host; a user who cancels the connect in it
        // must be let go at once, and whatever the host made in this name must not be left behind.
        var host = new Host();
        var live = Owner(token: "still-deploying");
        host.Answers.Enqueue(() => Busy(live));
        host.Answers.Enqueue(() => throw new OperationCanceledException());
        var self = Owner(token: "mine-cancelled");

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            RemoteConnectionBase.TakeDeployLockAsync(host.Run, host.RunCleanup, host.Log.Add, self, _ => false)
                .WaitAsync(Bound));

        Assert.Equal(RemoteConnectionBase.RemoveDeployLockScript("mine-cancelled"), Assert.Single(host.Cleanup));
        Assert.False(DeployLockOwner.IsHeldByThisProcess("mine-cancelled"));
    }

    [Fact]
    public async Task AHeldLock_IsThisProcesss_UntilItIsReleased()
    {
        var host = new Host();
        host.Answers.Enqueue(() => RemoteConnectionBase.DeployLockHeldMarker);
        var self = Owner(token: "held-then-released");

        var held = await RemoteConnectionBase.TakeDeployLockAsync(host.Run, host.RunCleanup, host.Log.Add, self)
            .WaitAsync(Bound);
        Assert.True(DeployLockOwner.IsHeldByThisProcess(held!.Token));

        await RemoteConnectionBase.ReleaseDeployLockAsync(held, host.RunCleanup, host.Log.Add).WaitAsync(Bound);
        Assert.False(DeployLockOwner.IsHeldByThisProcess(held.Token));
    }

    [Fact]
    public void ALockInThisProcesssName_ThatItNoLongerHolds_IsAnOrphan()
    {
        // A connect cancelled while the host was still making the lock: the release found nothing,
        // then the mkdir landed. The holder's pid is alive — it is us — so the pid proof alone
        // never fired, and every later connect from this process waited five minutes on its ghost.
        const int thisPid = 4242;
        const long thisStart = 1_000_000_000;
        var orphan = Owner(token: "ghost", pid: thisPid, start: thisStart);

        Assert.True(DeployLockOwner.IsProvablyDead(orphan, ThisMachine, _ => thisStart,
            thisPid, thisStart, heldHere: _ => false));
        // Still acquiring or holding it: alive, however it looks.
        Assert.False(DeployLockOwner.IsProvablyDead(orphan, ThisMachine, _ => thisStart,
            thisPid, thisStart, heldHere: _ => true));
        // Another process that happens to have our pid number on another machine: not ours.
        Assert.False(DeployLockOwner.IsProvablyDead(Owner(machine: "otherbox.ffffffffffff", pid: thisPid, start: thisStart),
            ThisMachine, _ => thisStart, thisPid, thisStart, heldHere: _ => false));
    }

    [Fact]
    public void TheStaleSteal_IsARename_NeverAnRmOfTheSharedPath()
    {
        // Two contenders that both judged the lock stale both ran `rm -rf "$_LOCK"`: the second
        // removed the lock the first had just re-made, and both deployed.
        var script = RemoteConnectionBase.AcquireDeployLockScript(Owner(), RemoteConnectionBase.DeployLockWaitSeconds);

        Assert.Contains("mv \"$_LOCK\" \"$_S\"", script);
        Assert.DoesNotContain("rm -rf \"$_LOCK\"", script);
        // The moved directory is judged again, and a fresh one is put back.
        Assert.Contains("[ -e \"$_LOCK\" ] || mv \"$_S\" \"$_LOCK\"", script);
    }

    [SkippableFact]
    public void AStaleLock_IsStolenByRename_AndARenewedOneIsNot_InARealShell()
    {
        var sh = FindSh();
        Skip.If(sh is null, "no POSIX sh on this machine");
        var home = Directory.CreateTempSubdirectory("beagle-deploy-lock-").FullName;
        try
        {
            var shellHome = OperatingSystem.IsWindows() ? home.Replace('\\', '/') : home;
            var lockDir = Path.Combine(home, ".beagle-term.deploy.lock");
            var crashed = Owner(token: "crashed", pid: 11);
            var slow = Owner(token: "slow-but-alive", pid: 33);
            var next = Owner(token: "next", pid: 22);

            Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(
                RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(crashed, waitSeconds: 0))));
            Directory.SetLastWriteTimeUtc(lockDir, DateTime.UtcNow.AddMinutes(-10));

            var stolen = RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(next, waitSeconds: 0));
            Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(stolen), stolen);
            Assert.Contains("token=next ", File.ReadAllText(Path.Combine(lockDir, "owner")));
            Assert.Empty(Directory.GetDirectories(home, ".beagle-term.deploy.lock.stale.*"));

            // A renewal by someone else's token does not refresh the lock...
            RunSh(sh!, shellHome, RemoteConnectionBase.RemoveDeployLockScript(next.Token));
            RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(slow, waitSeconds: 0));
            Directory.SetLastWriteTimeUtc(lockDir, DateTime.UtcNow.AddMinutes(-10));
            RunSh(sh!, shellHome, RemoteConnectionBase.RenewDeployLockScript(next.Token));
            Assert.True(Directory.GetLastWriteTimeUtc(lockDir) < DateTime.UtcNow.AddMinutes(-5));

            // ...its holder's does, and a renewed lock is not stolen however long the deploy runs.
            RunSh(sh!, shellHome, RemoteConnectionBase.RenewDeployLockScript(slow.Token));
            var contended = RunSh(sh!, shellHome, RemoteConnectionBase.AcquireDeployLockScript(next, waitSeconds: 0));
            Assert.False(RemoteConnectionBase.ParseDeployLockAcquired(contended), contended);
            Assert.Equal(slow, DeployLockOwner.ParseBusyOutput(contended));
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task ADeployInProgress_RenewsItsLock_UntilItEnds()
    {
        var renewals = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var owner = Owner(token: "renewing");

        var renewal = RemoteConnectionBase.StartDeployLockRenewal(owner,
            (script, _) => { renewals.Enqueue(script); return Task.CompletedTask; },
            _ => { }, TimeSpan.FromMilliseconds(20));
        var deadline = DateTime.UtcNow + Bound;
        while (renewals.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await renewal.DisposeAsync().AsTask().WaitAsync(Bound);
        var afterStop = renewals.Count;
        await Task.Delay(100);

        Assert.True(afterStop >= 2, $"renewed {afterStop} times");
        Assert.All(renewals, script => Assert.Equal(RemoteConnectionBase.RenewDeployLockScript("renewing"), script));
        Assert.Equal(afterStop, renewals.Count);
    }

    [Fact]
    public void ARenewal_NeverCreatesTheLock_OnlyRefreshesADirectoryStillThere()
    {
        // `touch "$_LOCK"` after the release removed the lock (its grep had passed an instant
        // before) re-made the lock as a regular FILE: no mkdir could take it and no release
        // removed it, so every connect waited out the five-minute stale bound.
        var script = RemoteConnectionBase.RenewDeployLockScript("tok");

        Assert.Contains("[ -d \"$_LOCK\" ] && touch -c \"$_LOCK\"", script);
        Assert.DoesNotContain("then touch \"$_LOCK\"", script);
    }

    [Fact]
    public async Task StoppingTheRenewal_CancelsARenewalStillInFlight()
    {
        // DisposeAsync used to wait two seconds for an in-flight renewal and then walk away from
        // it, so the release that follows could be raced by a renewal landing after it.
        var inFlight = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewal = RemoteConnectionBase.StartDeployLockRenewal(Owner(token: "slow"),
            async (_, ct) =>
            {
                inFlight.TrySetResult(ct);
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { ended.TrySetResult(); }
            },
            _ => { }, TimeSpan.FromMilliseconds(10));

        var token = await inFlight.Task.WaitAsync(Bound);
        await renewal.DisposeAsync().AsTask().WaitAsync(Bound);

        Assert.True(token.IsCancellationRequested, "the renewal in flight was not cancelled");
        Assert.True(ended.Task.IsCompleted, "disposal returned before the in-flight renewal ended");
    }

    [Fact]
    public void EachDeployer_UploadsToItsOwnFile_WhichTheNextDeploySweeps()
    {
        using var _ = RemoteHostLayout.UseForTest(null);
        var a = WorkspaceConnection.UploadFileName(Owner(token: "aaaa"));
        var b = WorkspaceConnection.UploadFileName(Owner(token: "bbbb"));

        Assert.NotEqual(a, b);
        Assert.StartsWith(".beagle-term.upload-", a);
        Assert.EndsWith(".tar.gz", a);
        // Swept beside the install, once stale, by every deploy's prepare — never this deploy's own.
        var prepare = WorkspaceConnection.BuildPrepareScript(RemoteHostLayout.Current, "aaaa",
            "'/h/" + a + "'", useFd: false, "x", 1, null);
        Assert.Contains("\"$HOME\"/.beagle-term.upload-*.tar.gz", prepare);
        Assert.Contains("-mmin +10", prepare);
        Assert.Contains("[ \"$_p\" = \"${_TAR:-}\" ] && continue", prepare);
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
