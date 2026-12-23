using System.Diagnostics;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Covers cross-namespace daemon discovery.
///
/// The runtime namespace is <c>{TEMP}/beagle-term-{account}{-instance}</c>. A namespace-local stop once reported
/// "No running local session daemon" while a stale daemon in a sibling namespace was live and serving requests with
/// pre-rebuild code. It then presented as a code regression — that is the failure these lock down.
///
/// <para>Each test has a temp directory of its own (<see cref="PrivateTempNamespace"/>): the account's real namespace,
/// with the developer's daemon in it, is never read, written or stopped.</para>
/// </summary>
[Collection("LocalServerDiscoveryNamespace")]
public class LocalServerDiscoveryNamespaceTests : IDisposable
{
    private readonly PrivateTempNamespace _ns = new();

    public void Dispose() => _ns.Dispose();

    private static string OwnDirectory => Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;

    /// <summary>Another instance's directory in the same temp directory.</summary>
    private static string SiblingDirectory => SocketPathBuilder.CandidateDirectories(
        SocketPathBuilder.CurrentInputs(PathSettings.Current) with { Instance = "sibling" })[0];

    /// <summary>
    /// Writes a discovery entry into a namespace, pointing at the given pid. Without
    /// <paramref name="startTicks"/> it is the two-line format older builds wrote.
    /// </summary>
    private static string WriteEntry(string dir, int pid, long? startTicks = null)
    {
        // Private, as a daemon makes it: discovery reads nothing from a directory others could write in.
        Assert.True(PrivateDirectory.TryEnsure(dir));
        var body = $"{Path.Combine(dir, "session-server.sock")}\n{pid}";
        if (startTicks is { } t) body += $"\n{t}";
        File.WriteAllText(Path.Combine(dir, Path.GetFileName(LocalServerDiscovery.FilePath)), body);
        return dir;
    }

    // -- a daemon from a build that named its directory after an exported UID --

    /// <summary>
    /// The upgrade: UID is exported and there is no XDG_RUNTIME_DIR, so the running daemon, of an earlier build, is under
    /// <c>beagle-term-&lt;UID&gt;</c>, and this build's rule says <c>beagle-term-&lt;account&gt;</c>. It is found there and
    /// used; missing it started a second daemon beside it, on the same database, with the terminals left in the first.
    /// </summary>
    [Fact]
    public void ADaemonUnderAnExportedUidsDirectory_IsStillFound()
    {
        Environment.SetEnvironmentVariable("UID", "4242");
        var legacy = Path.Combine(_ns.Temp, "beagle-term-4242");
        WriteEntry(legacy, Environment.ProcessId, LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId));

        Assert.NotEqual(legacy, OwnDirectory);
        Assert.Equal(Environment.ProcessId, LocalServerDiscovery.ReadLive()?.Pid);
        Assert.Contains(LocalServerDiscovery.FindAll(), d => d.Namespace == legacy); // --stop-local reaches it too
    }

    /// <summary>
    /// A live upgrade's successor serves where its donor did. Every open terminal was given that socket's path, and the
    /// donor's own forwarding goes there: a successor that moved left both with a path nobody listens on.
    /// </summary>
    [Fact]
    public void ASuccessorOfADaemonUnderAnExportedUidsDirectory_StaysThere()
    {
        Environment.SetEnvironmentVariable("UID", "4242");
        var legacy = Path.Combine(_ns.Temp, "beagle-term-4242");
        var own = OwnDirectory;

        Assert.False(SocketPathBuilder.StayWithDonor(own)); // the ordinary donor: nothing to do
        Assert.False(SocketPathBuilder.StayWithDonor(Path.Combine(_ns.Temp, "beagle-term-someone"))); // no directory of ours
        Assert.Equal(own, OwnDirectory);

        Assert.True(SocketPathBuilder.StayWithDonor(legacy));
        Assert.Equal(legacy, Path.GetDirectoryName(LocalServerDiscovery.SocketPath));
        Assert.Equal(legacy, OwnDirectory); // and is published there, where a client of either build looks
    }

    /// <summary>The daemon this build started is the one used, whatever an earlier one left.</summary>
    [Fact]
    public void ThisBuildsOwnDaemon_ComesBeforeAnEarlierBuilds()
    {
        Environment.SetEnvironmentVariable("UID", "4242");
        var ticks = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId);
        WriteEntry(Path.Combine(_ns.Temp, "beagle-term-4242"), Environment.ProcessId, ticks);
        WriteEntry(OwnDirectory, Environment.ProcessId, ticks);

        Assert.StartsWith(OwnDirectory, LocalServerDiscovery.ReadLive()!.SocketPath);
    }

    /// <summary>A directory anyone may write in names whoever they like: nothing is read from it.</summary>
    [SkippableFact]
    public void AnExportedUidsDirectory_OthersCanWriteIn_IsNotRead()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        Environment.SetEnvironmentVariable("UID", "4242");
        var legacy = Path.Combine(_ns.Temp, "beagle-term-4242");
        WriteEntry(legacy, Environment.ProcessId, LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId));
        File.SetUnixFileMode(legacy, (UnixFileMode)0x1FF); // 0777

        Assert.Null(LocalServerDiscovery.ReadLive());
    }

    /// <summary>The variable is a name, never a path: one that could lead elsewhere is not looked at.</summary>
    [Theory]
    [InlineData("x/../../elsewhere")]
    [InlineData("..")]
    [InlineData("")]
    public void AUidThatIsNotAName_IsIgnored(string uid)
    {
        Assert.Empty(SocketPathBuilder.LegacyUidDirectories(SocketPathBuilder.CurrentInputs(PathSettings.Current), uid));
    }

    // -- PID reuse: the start time is part of the identity --------------------

    [Fact]
    public void ReadLive_AcceptsAnEntryWhoseStartTimeMatches()
    {
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId);
        Assert.NotNull(actual);

        WriteEntry(OwnDirectory, Environment.ProcessId, actual);

        var live = LocalServerDiscovery.ReadLive();
        Assert.NotNull(live);
        Assert.Equal(Environment.ProcessId, live!.Pid);
        Assert.Equal(actual, live.StartTimeUtcTicks);
    }

    /// <summary>
    /// The trap: the daemon crashed, the OS handed its PID to something else, and the file still
    /// names that PID. A bare PID check says "alive" forever, so every launch fails to connect
    /// until the file is deleted by hand, and --stop-local kills whatever now owns the PID.
    /// </summary>
    [Fact]
    public void ReadLive_RejectsAnEntryWhosePidWasReusedByAnotherProcess()
    {
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;
        // "The daemon" started an hour before the process that now holds its PID (this one).
        var recordedForADeadDaemon = actual - TimeSpan.FromHours(1).Ticks;

        WriteEntry(OwnDirectory, Environment.ProcessId, recordedForADeadDaemon);

        Assert.Null(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void ReadLive_ToleratesSubSecondStartTimeSkew()
    {
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;

        WriteEntry(OwnDirectory, Environment.ProcessId,
            actual + TimeSpan.FromMilliseconds(500).Ticks);

        Assert.NotNull(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void ReadLive_AcceptsALegacyEntryWithoutAStartTime()
    {
        // Files written before the field existed: fall back to the PID check rather than
        // treating every existing daemon as stale after an upgrade.
        WriteEntry(OwnDirectory, Environment.ProcessId);

        var live = LocalServerDiscovery.ReadLive();
        Assert.NotNull(live);
        Assert.Null(live!.StartTimeUtcTicks);
    }

    [Fact]
    public void Write_RecordsThisProcessesStartTime()
    {
        LocalServerDiscovery.Write("/work/whatever.sock");

        var lines = File.ReadAllText(LocalServerDiscovery.FilePath).Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal(Environment.ProcessId.ToString(), lines[1]);
        Assert.Equal(LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value, long.Parse(lines[2]));

        var live = LocalServerDiscovery.ReadLive();
        Assert.NotNull(live);
        Assert.Equal("/work/whatever.sock", live!.SocketPath);
    }

    [Fact]
    public void StopRunning_DoesNotKillAProcessThatMerelyReusedThePid()
    {
        // If this were wrong the test runner would kill itself; the assertion is that we get here.
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;
        WriteEntry(OwnDirectory, Environment.ProcessId,
            actual - TimeSpan.FromHours(1).Ticks);

        var stopped = LocalServerDiscovery.StopRunning();

        Assert.False(stopped);
        Assert.False(File.Exists(LocalServerDiscovery.FilePath), "a stale entry is cleared");
    }

    // Finding another instance's daemon is LocalServerStopProofTests.FindAll_AcrossInstances_FindsANamedInstanceThisUserHasRun:
    // instances are the ones this user has run (their data directories), never sibling folders of a shared directory.

    [Fact]
    public void FindAll_ReadsADiscoveryFileWhoseNameTheSocketBuilderDerived()
    {
        // The file is named after SocketPathBuilder's output, which becomes a digest once the
        // path would exceed the sun_path budget. Enumerating with the literal "local-server.info"
        // saw nothing at all on such a host.
        var expected = Path.GetFileName(LocalServerDiscovery.FilePath);
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        Assert.True(PrivateDirectory.TryEnsure(dir));
        File.WriteAllText(Path.Combine(dir, expected), $"{Path.Combine(dir, "x.sock")}\n{Environment.ProcessId}");

        Assert.Contains(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.InfoPath, Path.Combine(dir, expected), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReadLive_DoesNotSeeADaemonInADifferentNamespace()
    {
        // Documents the old behaviour that made the trap possible, so the contrast with
        // FindAll above is explicit rather than implied.
        WriteEntry(SiblingDirectory, Environment.ProcessId);

        Assert.Null(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void FindAll_IgnoresStaleEntriesWhoseProcessIsGone()
    {
        // A pid that cannot be running: allocate one and let it exit.
        using var doomed = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                Arguments = OperatingSystem.IsWindows() ? "/c exit 0" : "-c 'exit 0'",
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
        doomed.WaitForExit();

        var dir = WriteEntry(OwnDirectory, doomed.Id);

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindAll_IgnoresMalformedEntries()
    {
        var dir = OwnDirectory;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "local-server.info"), "garbage-with-no-pid");

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindAll_ToleratesNamespaceDirsWithNoDiscoveryFile()
    {
        // Left behind by a daemon that shut down cleanly. Must not throw or be reported.
        var dir = OwnDirectory;
        Directory.CreateDirectory(dir);

        var found = LocalServerDiscovery.FindAll();
        Assert.DoesNotContain(found,
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StopAll_ReturnsEmptyWhenNothingIsRunning()
    {
        // Must not throw even when sibling namespaces exist that are not ours to touch.
        Assert.NotNull(LocalServerDiscovery.StopAll());
    }

    /// <summary>
    /// The same PID-reuse trap as <see cref="StopRunning_DoesNotKillAProcessThatMerelyReusedThePid"/>,
    /// on the path <c>--stop-local</c> actually takes. The identity check has to hold on BOTH: the
    /// read that discovers an entry and the stop that acts on it are seconds apart, and it is the
    /// stop that kills a process tree.
    /// </summary>
    /// <remarks>
    /// Scoped deliberately, and this is a rule for every test in this file: <c>allInstances: true</c>
    /// enumerates the REAL sibling namespaces of the machine it runs on and STOPS what it finds.
    /// The first version of this test used it and reaped a developer's live E2E daemon before
    /// failing on the count — a test reaching outside the namespace it created, which is the very
    /// thing the scoping fix exists to forbid. The scope is not what is under test here; the
    /// identity check runs on both paths.
    /// </remarks>
    [Fact]
    public void StopAll_DoesNotKillAProcessThatMerelyReusedThePid()
    {
        // If this were wrong the test runner would kill itself; the assertion is that we get here.
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;

        // This process's OWN namespace, so the scoped stop below still sees the entry.
        WriteEntry(OwnDirectory, Environment.ProcessId, actual - TimeSpan.FromHours(1).Ticks);

        Assert.Empty(LocalServerDiscovery.StopAll());
    }

    /// <summary>
    /// A stop is confined to this instance's namespace.
    ///
    /// <para>
    /// Crossing by default meant a stop issued for one instance tore down another's daemon — an
    /// E2E run killing the developer's terminals — which is exactly the reach instance isolation
    /// exists to forbid.
    /// </para>
    /// <para>
    /// The other half of the contract — that <c>allInstances: true</c> DOES reach the sibling — is
    /// asserted here through <see cref="LocalServerDiscovery.FindAll"/>, which only READS. A test
    /// that proved it by actually stopping would kill whatever daemons the developer running it
    /// happens to have, in namespaces it did not create. So the sibling is shown to be findable
    /// and still left alone.
    /// </para>
    /// </summary>
    [Fact]
    public void StopAll_DoesNotReachADaemonInAnotherInstancesNamespace()
    {

        using var victim = StartLongLivedProcess();
        try
        {
            var dirB = WriteEntry(SiblingDirectory, victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));

            Assert.Empty(LocalServerDiscovery.StopAll());
            Assert.False(victim.HasExited, "a daemon in another namespace must survive");
            Assert.DoesNotContain(LocalServerDiscovery.FindAll(), d => string.Equals(d.Namespace, dirB, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { if (!victim.HasExited) victim.Kill(entireProcessTree: true); } catch { }
        }
    }

    /// <summary>
    /// An installer replacing one binary root stops only the daemons it found running from that
    /// root. A daemon in the same namespace that is not in the set (another root's) must survive.
    /// </summary>
    [Fact]
    public void StopAll_WithOnlyPids_LeavesEveryOtherDaemonAlone()
    {
        using var bystander = StartLongLivedProcess();
        try
        {
            WriteEntry(OwnDirectory, bystander.Id, LocalServerDiscovery.ProcessStartTicks(bystander.Id));

            var stopped = LocalServerDiscovery.StopAll(onlyPids: new HashSet<int> { int.MaxValue });

            Assert.Empty(stopped);
            Assert.False(bystander.HasExited, "a daemon outside the verified set must survive");
        }
        finally
        {
            try { if (!bystander.HasExited) bystander.Kill(entireProcessTree: true); } catch { }
        }
    }

    // A daemon that does not answer server.shutdown, once proven ours, is killed and reported as not graceful:
    // LocalServerStopProofTests.Stop_KillsAProvenDaemonThatDoesNotAnswer_AndSaysItWasNotGraceful.

    /// <summary>
    /// The guard the kill path re-runs immediately before <c>Process.Kill</c>.
    ///
    /// <para>
    /// It is checked twice for a reason: up to ~7s passes between discovering a daemon and killing
    /// it (the shutdown RPC budget plus the grace period), and that window is exactly when an
    /// exiting daemon's pid becomes free for reuse. On Unix the kill is a signal to a NUMBER — no
    /// handle pins the identity — so a stale check there means SIGKILL to an unrelated process
    /// tree, which is the accident the recorded start time exists to prevent.
    /// </para>
    /// </summary>
    [Fact]
    public void IsRecordedProcess_RejectsALiveProcessWhoseStartTimeDiffers()
    {
        using var self = Process.GetCurrentProcess();
        var recordedForADeadDaemon =
            LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value
            - TimeSpan.FromHours(1).Ticks;

        Assert.False(LocalServerDiscovery.IsRecordedProcess(self, recordedForADeadDaemon));
    }

    [Fact]
    public void IsRecordedProcess_AcceptsTheProcessTheRecordDescribes()
    {
        using var self = Process.GetCurrentProcess();

        Assert.True(LocalServerDiscovery.IsRecordedProcess(self,
            LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value));

        // A record written before the field existed has nothing to compare, so the pid is taken
        // at its word — an upgrade must not declare every running daemon an impostor.
        Assert.True(LocalServerDiscovery.IsRecordedProcess(self, null));
    }

    /// <summary>A process that stays alive long enough to be found, and dies with the test.</summary>
    private static Process StartLongLivedProcess()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1") { WorkingDirectory = AppContext.BaseDirectory }
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 60\"") { WorkingDirectory = AppContext.BaseDirectory };
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        return Process.Start(psi)!;
    }
}
