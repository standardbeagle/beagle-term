using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A stop acts only on a daemon proven to be this user's own (<c>LocalDaemonProof</c>), and it never finds daemons by
/// listing a shared directory.
///
/// <para>The fault these pin: <c>--stop-local --all-instances</c> (what <c>tman stop-daemon</c> and uninstall run) listed
/// <c>beagle-term-*</c> and <c>bt-*</c> in the temp directory. On a shared <c>/tmp</c> those include every other user's
/// folders, and a discovery file in one of them could name any of this user's processes, start time included (it is
/// readable from <c>/proc</c>). The stop sent <c>server.shutdown</c> to whatever socket the file named and then
/// SIGKILLed the named pid's whole tree.</para>
///
/// <para>Each test points every location the rule reads at its own private directories (<c>TMPDIR</c>, the runtime and
/// data roots), so nothing here reads or writes a shared one.</para>
/// </summary>
[Collection("LocalServerDiscoveryNamespace")]
public sealed class LocalServerStopProofTests : IDisposable
{
    private static readonly string[] Vars =
        ["TMPDIR", "TMP", "UID", "XDG_RUNTIME_DIR", "BEAGLE_RUNTIME_DIR", "BEAGLE_DATA_DIR", BeagleTermPaths.InstanceVariable];

    private readonly Dictionary<string, string?> _prior = [];
    private readonly List<Process> _victims = [];
    private readonly ShortSocketDir _short;
    private readonly string _root;
    private readonly string _sharedTemp;

    public LocalServerStopProofTests()
    {
        foreach (var v in Vars) _prior[v] = Environment.GetEnvironmentVariable(v);
        // A short private directory (the user's runtime directory when there is one), not the shared temp directory:
        // a socket path under the run's root would pass the 100-byte sun_path budget on a runner whose TMPDIR is
        // already deep. Made before XDG_RUNTIME_DIR is cleared below, which is what it reads.
        _short = ShortSocketDir.Create("bs");
        _root = _short.Path;
        Assert.True(PrivateDirectory.TryEnsure(_root));
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
        Environment.SetEnvironmentVariable("BEAGLE_RUNTIME_DIR", null);
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, null);
        Environment.SetEnvironmentVariable("UID", null);
        Environment.SetEnvironmentVariable("BEAGLE_DATA_DIR", Private("d"));
        // The "shared temp" of these tests: private to the test, so planting in it harms nobody.
        _sharedTemp = Directory.CreateDirectory(Path.Combine(_root, "t")).FullName;
        Environment.SetEnvironmentVariable("TMPDIR", _sharedTemp);
        Environment.SetEnvironmentVariable("TMP", _sharedTemp); // what Windows reads
    }

    public void Dispose()
    {
        foreach (var (k, v) in _prior) Environment.SetEnvironmentVariable(k, v);
        foreach (var p in _victims)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
        }
        _short.Dispose();
    }

    private string Private(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, PrivateDirectory.OwnerOnly);
        return dir;
    }

    private Process Victim()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 120 127.0.0.1") { WorkingDirectory = AppContext.BaseDirectory }
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 120\"") { WorkingDirectory = AppContext.BaseDirectory };
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        var p = Process.Start(psi)!;
        _victims.Add(p);
        return p;
    }

    private static void WriteInfo(string dir, string fileName, int pid, long? startTicks, string? socketPath = null)
    {
        var body = $"{socketPath ?? Path.Combine(dir, "local-server.sock")}\n{pid}";
        if (startTicks is { } t) body += $"\n{t}";
        File.WriteAllText(Path.Combine(dir, fileName), body);
    }

    /// <summary>The folder another user planted in the shared temp directory, in both shapes the old glob matched.</summary>
    [SkippableTheory]
    [InlineData("beagle-term-someone-else")]
    [InlineData("bt-0badc0de")]
    public void StopAll_AcrossInstances_NeverActsOnAFolderPlantedInSharedTemp(string planted)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows temp is per user; the shared /tmp is the Unix case");
        var victim = Victim();
        var dir = Directory.CreateDirectory(Path.Combine(_sharedTemp, planted)).FullName;
        // Everything the old check could ask for: a live pid and its true start time.
        WriteInfo(dir, "local-server.info", victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));

        var log = new List<string>();
        var stopped = LocalServerDiscovery.StopAll(allInstances: true, reason: "test", log: log.Add, immediately: true);

        Assert.Empty(stopped);
        Assert.False(victim.HasExited, $"a process named by a planted folder was stopped; log: {string.Join(" | ", log)}");
        Assert.DoesNotContain(LocalServerDiscovery.FindAll(allInstances: true),
            d => d.Namespace.StartsWith(dir, StringComparison.Ordinal));
    }

    /// <summary>A named instance is found because the user ran it (its data directory), not because a folder exists.</summary>
    [Fact]
    public void FindAll_AcrossInstances_FindsANamedInstanceThisUserHasRun()
    {
        const string other = "otherinst";
        Directory.CreateDirectory(BeagleTermPaths.DataDirectoryFor(other));
        var inputs = SocketPathBuilder.CurrentInputs(PathSettings.Current) with { Instance = other };
        var dir = SocketPathBuilder.CandidateDirectories(inputs)[0];
        Assert.True(PrivateDirectory.TryEnsure(dir));
        WriteInfo(dir, "local-server.info", Environment.ProcessId, LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId));

        Assert.DoesNotContain(LocalServerDiscovery.FindAll(), d => d.Namespace == dir);
        Assert.Contains(LocalServerDiscovery.FindAll(allInstances: true),
            d => d.Namespace == dir && d.Endpoint.Pid == Environment.ProcessId);
    }

    /// <summary>A record without a start time cannot be told from a process that reused the pid: refused, and said.</summary>
    [Fact]
    public void Stop_RefusesARecordWithoutAStartTime_AndSaysWhy()
    {
        var victim = Victim();
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        Assert.True(PrivateDirectory.TryEnsure(dir));
        WriteInfo(dir, Path.GetFileName(LocalServerDiscovery.FilePath), victim.Id, startTicks: null);

        var log = new List<string>();
        Assert.Empty(LocalServerDiscovery.StopAll(reason: "test", log: log.Add, immediately: true));
        Assert.False(victim.HasExited);
        Assert.Contains(log, l => l.Contains("start time", StringComparison.Ordinal));
    }

    /// <summary>This instance's own directory, made writable by others (or adopted from someone): nothing is read from it.</summary>
    [SkippableFact]
    public void Stop_RefusesADirectoryOthersCanWriteIn_AndSaysWhy()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix mode bits");
        var victim = Victim();
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, PrivateDirectory.OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
            UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        WriteInfo(dir, Path.GetFileName(LocalServerDiscovery.FilePath), victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));

        var log = new List<string>();
        Assert.Empty(LocalServerDiscovery.StopAll(reason: "test", log: log.Add, immediately: true));
        Assert.False(victim.HasExited);
        Assert.Contains(log, l => l.Contains("0700", StringComparison.Ordinal));
    }

    /// <summary>A private directory and a true start time are still not enough: the kernel must say the pid listens.</summary>
    [Fact]
    public void Stop_RefusesWhenNothingProvesThePidListensOnTheSocket()
    {
        var victim = Victim();
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        Assert.True(PrivateDirectory.TryEnsure(dir));
        WriteInfo(dir, Path.GetFileName(LocalServerDiscovery.FilePath), victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));

        var log = new List<string>();
        Assert.Empty(LocalServerDiscovery.StopAll(reason: "test", log: log.Add, immediately: true));
        Assert.False(victim.HasExited);
        Assert.Contains(log, l => l.Contains("not stopping", StringComparison.Ordinal));
    }

    /// <summary>A daemon proven ours that does not answer <c>server.shutdown</c> is killed, and the result says it was not graceful.</summary>
    [SkippableFact]
    public void Stop_KillsAProvenDaemonThatDoesNotAnswer_AndSaysItWasNotGraceful()
    {
        Skip.If(OperatingSystem.IsWindows(), "the listener stands in through a Unix socket in a 0700 directory");
        var victim = Victim();
        var dir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;
        Assert.True(PrivateDirectory.TryEnsure(dir));
        var socketPath = Path.Combine(dir, "local-server.sock");
        // Something must be bound for the socket entry to exist; the kernel's word on WHO listens is stood in for, as
        // a sleep cannot bind a socket. The real kernel path is WhyNotOurs_AcceptsThisProcessListeningOnItsOwnSocket.
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));
        listener.Listen(4);
        WriteInfo(dir, Path.GetFileName(LocalServerDiscovery.FilePath), victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id), socketPath);
        LocalDaemonProof.PeerOverrideForTests = path => path == socketPath ? new LocalDaemonProof.Peer(victim.Id, SameUser: true) : null;
        // It is asked twice (who serves the socket, then to stop) and never answers: 5 s of the product's own limits.
        LocalServerDiscovery.SilenceBudgetForTests = TimeSpan.FromMilliseconds(100);
        try
        {
            var entry = Assert.Single(LocalServerDiscovery.StopAll(reason: "test", immediately: true));
            Assert.Equal(victim.Id, entry.Pid);
            Assert.False(entry.Graceful);
            Assert.True(victim.WaitForExit(TestTimeouts.Hang));
        }
        finally
        {
            LocalServerDiscovery.SilenceBudgetForTests = null;
            LocalDaemonProof.PeerOverrideForTests = null;
        }
    }

    /// <summary>The kernel's own answer: this test process, listening on a socket in a private directory, is proven.</summary>
    [SkippableFact]
    public void WhyNotOurs_AcceptsThisProcessListeningOnItsOwnSocket_AndRefusesAnotherPid()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "SO_PEERCRED / LOCAL_PEERCRED");
        var dir = Private("k");
        var socketPath = Path.Combine(dir, "s.sock");
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));
        listener.Listen(4);
        var self = new LocalServerDiscovery.Endpoint(socketPath, Environment.ProcessId, LocalServerDiscovery.ProcessStartTicks(Environment.ProcessId));

        Assert.Null(LocalDaemonProof.WhyNotOurs(self, infoPath: null));

        var victim = Victim();
        var other = new LocalServerDiscovery.Endpoint(socketPath, victim.Id, LocalServerDiscovery.ProcessStartTicks(victim.Id));
        Assert.Contains("not the recorded pid", LocalDaemonProof.WhyNotOurs(other, infoPath: null));
    }

    /// <summary>A directory that is a link is refused even when what it points at is private: the link is what can be swapped.</summary>
    [SkippableFact]
    public void WhyNotPrivateDirectory_RefusesASymbolicLink()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix links");
        var target = Private("real");
        var link = Path.Combine(_root, "link");
        Directory.CreateSymbolicLink(link, target);

        Assert.Null(LocalDaemonProof.WhyNotPrivateDirectory(target));
        Assert.Contains("symbolic link", LocalDaemonProof.WhyNotPrivateDirectory(link));
    }
}
