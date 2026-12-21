using System.Diagnostics;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Covers cross-namespace daemon discovery.
///
/// The runtime namespace is <c>{TEMP}/beagle-term-{UID|UserName}</c>. An isolated E2E backend
/// sets <c>UID</c> to separate itself, so a namespace-local stop reported "No running local
/// session daemon" while a stale daemon was live and serving requests with pre-rebuild code.
/// It then presented as a code regression — that is the failure these lock down.
/// </summary>
[Collection("LocalServerDiscoveryNamespace")]
public class LocalServerDiscoveryNamespaceTests : IDisposable
{
    private readonly string? _priorUid;
    private readonly string? _priorXdg;
    private readonly List<string> _createdDirs = [];

    public LocalServerDiscoveryNamespaceTests()
    {
        _priorUid = Environment.GetEnvironmentVariable("UID");
        _priorXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        // XDG would short-circuit the temp-sibling scan these tests exercise.
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("UID", _priorUid);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _priorXdg);
        foreach (var dir in _createdDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Writes a discovery entry into a namespace, pointing at the given pid. Without
    /// <paramref name="startTicks"/> it is the two-line format older builds wrote.
    /// </summary>
    private string WriteEntry(string uid, int pid, long? startTicks = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        var body = $"{Path.Combine(dir, "session-server.sock")}\n{pid}";
        if (startTicks is { } t) body += $"\n{t}";
        File.WriteAllText(Path.Combine(dir, "local-server.info"), body);
        return dir;
    }

    // -- PID reuse: the start time is part of the identity --------------------

    [Fact]
    public void ReadLive_AcceptsAnEntryWhoseStartTimeMatches()
    {
        Environment.SetEnvironmentVariable("UID", UniqueUid());
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId);
        Assert.NotNull(actual);

        WriteEntry(Environment.GetEnvironmentVariable("UID")!, Environment.ProcessId, actual);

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
        Environment.SetEnvironmentVariable("UID", UniqueUid());
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;
        // "The daemon" started an hour before the process that now holds its PID (this one).
        var recordedForADeadDaemon = actual - TimeSpan.FromHours(1).Ticks;

        WriteEntry(Environment.GetEnvironmentVariable("UID")!, Environment.ProcessId, recordedForADeadDaemon);

        Assert.Null(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void ReadLive_ToleratesSubSecondStartTimeSkew()
    {
        Environment.SetEnvironmentVariable("UID", UniqueUid());
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;

        WriteEntry(Environment.GetEnvironmentVariable("UID")!, Environment.ProcessId,
            actual + TimeSpan.FromMilliseconds(500).Ticks);

        Assert.NotNull(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void ReadLive_AcceptsALegacyEntryWithoutAStartTime()
    {
        // Files written before the field existed: fall back to the PID check rather than
        // treating every existing daemon as stale after an upgrade.
        Environment.SetEnvironmentVariable("UID", UniqueUid());

        WriteEntry(Environment.GetEnvironmentVariable("UID")!, Environment.ProcessId);

        var live = LocalServerDiscovery.ReadLive();
        Assert.NotNull(live);
        Assert.Null(live!.StartTimeUtcTicks);
    }

    [Fact]
    public void Write_RecordsThisProcessesStartTime()
    {
        Environment.SetEnvironmentVariable("UID", UniqueUid());
        _createdDirs.Add(Path.GetDirectoryName(LocalServerDiscovery.FilePath)!);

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
        Environment.SetEnvironmentVariable("UID", UniqueUid());
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;
        WriteEntry(Environment.GetEnvironmentVariable("UID")!, Environment.ProcessId,
            actual - TimeSpan.FromHours(1).Ticks);

        var stopped = LocalServerDiscovery.StopRunning();

        Assert.False(stopped);
        Assert.False(File.Exists(LocalServerDiscovery.FilePath), "a stale entry is cleared");
    }

    private static string UniqueUid() => $"test-{Guid.NewGuid():N}"[..16];

    [Fact]
    public void FindAll_SeesADaemonInADifferentNamespace()
    {
        // The exact shape of the trap: current namespace is A, the live daemon is in B.
        var uidA = UniqueUid();
        var uidB = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uidA);

        // This test process is a convenient "live pid" that is genuinely ours.
        var dirB = WriteEntry(uidB, Environment.ProcessId);

        // Crossing the instance boundary is asked for, not assumed: the default scope is this
        // process's own namespace, so an E2E run cannot reap the developer's daemon.
        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dirB, StringComparison.OrdinalIgnoreCase));

        var found = LocalServerDiscovery.FindAll(allInstances: true);

        Assert.Contains(found, d =>
            string.Equals(d.Namespace, dirB, StringComparison.OrdinalIgnoreCase)
            && d.Endpoint.Pid == Environment.ProcessId);
    }

    [Fact]
    public void FindAll_ReadsADiscoveryFileWhoseNameTheSocketBuilderDerived()
    {
        // The file is named after SocketPathBuilder's output, which becomes a digest once the
        // path would exceed the sun_path budget. Enumerating with the literal "local-server.info"
        // saw nothing at all on such a host.
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        var expected = Path.GetFileName(LocalServerDiscovery.FilePath);
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, expected), $"{Path.Combine(dir, "x.sock")}\n{Environment.ProcessId}");

        Assert.Contains(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.InfoPath, Path.Combine(dir, expected), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReadLive_DoesNotSeeADaemonInADifferentNamespace()
    {
        // Documents the old behaviour that made the trap possible, so the contrast with
        // FindAll above is explicit rather than implied.
        var uidA = UniqueUid();
        var uidB = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uidA);

        WriteEntry(uidB, Environment.ProcessId);

        Assert.Null(LocalServerDiscovery.ReadLive());
    }

    [Fact]
    public void FindAll_IgnoresStaleEntriesWhoseProcessIsGone()
    {
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        // A pid that cannot be running: allocate one and let it exit.
        using var doomed = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                Arguments = OperatingSystem.IsWindows() ? "/c exit 0" : "-c 'exit 0'",
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
        doomed.WaitForExit();

        var dir = WriteEntry(uid, doomed.Id);

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindAll_IgnoresMalformedEntries()
    {
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        var dir = Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "local-server.info"), "garbage-with-no-pid");

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(),
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FindAll_ToleratesNamespaceDirsWithNoDiscoveryFile()
    {
        // Left behind by a daemon that shut down cleanly. Must not throw or be reported.
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        var dir = Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);

        var found = LocalServerDiscovery.FindAll();
        Assert.DoesNotContain(found,
            d => string.Equals(d.Namespace, dir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StopAll_ReturnsEmptyWhenNothingIsRunning()
    {
        Environment.SetEnvironmentVariable("UID", UniqueUid());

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
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);
        var actual = LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId)!.Value;

        // This process's OWN namespace, so the scoped stop below still sees the entry.
        WriteEntry(uid, Environment.ProcessId, actual - TimeSpan.FromHours(1).Ticks);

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
        var uidA = UniqueUid();
        var uidB = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uidA);

        using var victim = StartLongLivedProcess();
        try
        {
            var dirB = WriteEntry(uidB, victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));

            Assert.Empty(LocalServerDiscovery.StopAll());
            Assert.False(victim.HasExited, "a daemon in another instance's namespace must survive");

            // Left alone because it was out of scope, not because it could not be found.
            Assert.Contains(LocalServerDiscovery.FindAll(allInstances: true),
                d => string.Equals(d.Namespace, dirB, StringComparison.OrdinalIgnoreCase)
                    && d.Endpoint.Pid == victim.Id);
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
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        using var bystander = StartLongLivedProcess();
        try
        {
            WriteEntry(uid, bystander.Id, LocalServerDiscovery.ProcessStartTicks(bystander.Id));

            var stopped = LocalServerDiscovery.StopAll(onlyPids: new HashSet<int> { int.MaxValue });

            Assert.Empty(stopped);
            Assert.False(bystander.HasExited, "a daemon outside the verified set must survive");
        }
        finally
        {
            try { if (!bystander.HasExited) bystander.Kill(entireProcessTree: true); } catch { }
        }
    }

    /// <summary>
    /// A daemon that does not answer <c>server.shutdown</c> is killed, and the result says so.
    /// Reporting every stop as clean would hide the one case where it matters: a killed daemon's
    /// state is whatever its last save left.
    /// </summary>
    [Fact]
    public void StopAll_ReportsAKilledDaemonAsNotGraceful()
    {
        var uid = UniqueUid();
        Environment.SetEnvironmentVariable("UID", uid);

        using var victim = StartLongLivedProcess();
        try
        {
            // This test's OWN namespace, so the scoped stop reaches it and nothing else.
            var dir = WriteEntry(uid, victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));

            var entry = Assert.Single(LocalServerDiscovery.StopAll());

            Assert.Equal(dir, entry.Namespace, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(victim.Id, entry.Pid);
            // It speaks no JSON-RPC, so the graceful attempt fails and the kill fallback runs.
            Assert.False(entry.Graceful);
            Assert.True(victim.WaitForExit(TestTimeouts.Hang));
        }
        finally
        {
            try { if (!victim.HasExited) victim.Kill(entireProcessTree: true); } catch { }
        }
    }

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
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1")
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 60\"");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        return Process.Start(psi)!;
    }
}
