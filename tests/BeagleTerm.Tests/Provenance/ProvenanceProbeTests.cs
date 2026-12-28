using System.Net;
using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Provenance;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Provenance;

/// <summary>The stamp every terminal carries, and the two host probes: the process chain and the socket owner.</summary>
public class ProvenanceProbeTests
{
    // ---- the stamp ----------------------------------------------------------------------------------

    [Fact]
    public void Stamp_SetsTheOriginAndTheSameAsATmanLabel_ReplacingAnInheritedOne()
    {
        var env = new Dictionary<string, string> { ["TMAN_LABELS"] = "unit=leaked-from-ssh" };
        OriginStamp.Apply((k, v) => env[k] = v, "0fb48f8b3e174d9184d38bc66144d994");

        var origin = OriginStamp.HostId + "/0fb48f8b3e174d9184d38bc66144d994";
        Assert.Equal(origin, env["BEAGLE_ORIGIN"]);
        Assert.Equal("origin=" + origin, env["TMAN_LABELS"]);
        Assert.Equal((OriginStamp.HostId, "0fb48f8b3e174d9184d38bc66144d994"), OriginStamp.Parse(env["BEAGLE_ORIGIN"]));
        // fleet-run's label rule (dev-setup fleet-run.sh valid_label) accepts it as a value.
        Assert.Matches("^[A-Za-z0-9][A-Za-z0-9._:@/-]{0,127}$", origin);
    }

    [Theory]
    [InlineData("BASEHUB", "basehub")]
    [InlineData("Buildhost 3!", "buildhost3")]
    [InlineData("", "host")]
    public void Stamp_HostIsLabelSafe(string name, string expected) => Assert.Equal(expected, OriginStamp.CleanHost(name));

    [Theory]
    [InlineData("hub/p6", true)]
    [InlineData("hub/", false)]
    [InlineData("/p6", false)]
    [InlineData("Hub/p6", false)]   // not a cleaned host: not ours
    [InlineData("hub/p 6", false)]
    public void Stamp_ParseIsStrict(string origin, bool ok) => Assert.Equal(ok, OriginStamp.Parse(origin) is not null);

    [Fact]
    public void Stamp_LabelsParse_FirstWins()
    {
        var l = OriginStamp.ParseLabels("a=1, b=2,a=3,junk,=x");
        Assert.Equal("1", l["a"]);
        Assert.Equal("2", l["b"]);
        Assert.Equal(2, l.Count);
    }

    [Fact]
    public void Stamp_AnInvalidProcessId_SetsNothing()
    {
        var env = new Dictionary<string, string>();
        OriginStamp.Apply((k, v) => env[k] = v, "not an id");
        Assert.Empty(env);
    }

    [Fact]
    public void Spawn_StampsEveryTerminal_AfterTheCallersVariables()
    {
        // The spawn path writes the stamp after the extra env and the `env` prefix; a caller cannot name another origin.
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "BeagleTerm.SessionServer", "SessionManagerInstance.cs"));
        var stamp = source.IndexOf("Provenance.OriginStamp.Apply", StringComparison.Ordinal);
        Assert.True(stamp > source.IndexOf("SpawnCommandResolver.ApplyEnvPrefix(command, args, env)", StringComparison.Ordinal));
        Assert.True(stamp > source.IndexOf("foreach (var (k, v) in extraEnv) env[k] = v;", StringComparison.Ordinal));
        var host = File.ReadAllText(Path.Combine(RepoRoot(), "src", "BeagleTerm.SessionServer", "SessionHostTerminal.cs"));
        Assert.Contains("Provenance.OriginStamp.Apply", host);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "BeagleTerm.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    // ---- whose terminal ------------------------------------------------------------------------------

    /// <summary>
    /// A desktop kept on this host can show another host's terminals. Its row alone made this daemon answer for them, so
    /// every run started from such a terminal read as started on the computer the window runs on.
    /// </summary>
    [Fact]
    public void ADesktopsRow_IsNoProofThatATerminalRunsHere_ButStillNamesItsDesktop()
    {
        var processes = new ProcessRpcHandler(new(), new());
        var rows = new Dictionary<string, (string Id, string Name)> { ["far-pty"] = ("d1", "work"), ["ps-tab"] = ("d2", "shells") };
        var handler = new ProvenanceRpcHandler(processes, new MessageRpcHandler(processes), () => rows) { HoldsShell = id => id is "ps-tab" or "no-row" };

        Assert.Null(handler.DescribeLocal("far-pty"));
        Assert.Null(handler.DescribeLocal("nobodys"));
        var shell = handler.DescribeLocal("no-row")!; // its desktop is kept on another host, which completes this answer
        Assert.Equal((OriginStamp.HostId, (string?)null), (shell.Host, shell.DesktopId));
        var tab = handler.DescribeLocal("ps-tab")!;
        Assert.Equal((OriginStamp.HostId, "shells"), (tab.Host, tab.DesktopName));

        // Its own host answers for it; the desktop comes from here, unless that host knows one.
        var far = new TerminalInfo("buildhost3", "far-pty", "%4", "claude", "claude", null, null, null, null);
        Assert.Equal(("buildhost3", "d1", "work"), (handler.OnItsDesktop(far).Host, handler.OnItsDesktop(far).DesktopId, handler.OnItsDesktop(far).DesktopName));
        Assert.Equal("d9", handler.OnItsDesktop(far with { DesktopId = "d9", DesktopName = "theirs" }).DesktopId);
    }

    /// <summary>A PowerShell tab has neither a name nor a pane, and used to be read as a claim nobody answered for.</summary>
    [Fact]
    public void ARelayedAnswer_KeepsATabWithoutAName_AndAClaimStaysAClaim()
    {
        var tab = new TerminalInfo("hub", "ps-tab", null, null, null, null, null, null, null);
        ProvenanceAnswer Relayed(ProvenanceAnswer a) => ProvenanceRpcHandler.ReadAnswer(System.Text.Json.JsonSerializer.SerializeToElement(ProvenanceRpcHandler.Wire(a)));
        Assert.Equal("ps-tab", Relayed(new(ProvenanceAnswer.Label, tab, [])).Terminal?.ProcessId);
        var gone = Relayed(new(ProvenanceAnswer.Label, null, [], "that terminal is no longer running", "hub", "ps-tab"));
        Assert.Equal(((TerminalInfo?)null, "ps-tab"), (gone.Terminal, gone.ProcessId));
    }

    // ---- the chain probe ----------------------------------------------------------------------------

    [Fact]
    public void Chain_Parse_ReadsStepsAndOnlyTheListedVariables()
    {
        var chains = ProcChain.Parse(
            "B 500\nP 500 499 tman run\nE SSH_CLIENT=100.64.0.12 41522 22\nE BEAGLE_PROCESS_TOKEN=secret\nP 499 1 bash\n" +
            "B 7\nP 7 1 (sd-pam)\ngarbage\nE TMAN_LABELS=origin=hub/p6\n");
        Assert.Equal(2, chains.Count);
        Assert.Equal([500, 499], chains[0].Select(s => s.Pid));
        Assert.Equal("tman run", chains[0][0].Comm);
        Assert.Equal("100.64.0.12 41522 22", chains[0][0].Get("SSH_CLIENT"));
        Assert.Null(chains[0][0].Get("BEAGLE_PROCESS_TOKEN"));
        Assert.Empty(chains[0][1].Env);
        Assert.Equal("origin=hub/p6", chains[1][0].Get("TMAN_LABELS"));
    }

    [Fact]
    public void Chain_ParseByStart_KeysEachChainByItsStartPid_AndAGoneProcessIsAnEmptyChain()
    {
        var byStart = ProcChain.ParseByStart("B 500\nP 500 499 tman run\nP 499 1 bash\nB 9999\nB 7\nP 7 1 sh\nB 500\nP 500 1 later\n");
        Assert.Equal([500, 499], byStart[500].Select(s => s.Pid));   // the first chain printed for a start pid is kept
        Assert.Empty(byStart[9999]);                                    // printed no process: gone
        Assert.Equal([7], byStart[7].Select(s => s.Pid));
        Assert.Equal(3, byStart.Count);
    }

    [SkippableFact]
    public async Task Chain_Script_WalksAFixtureProcTree()
    {
        Skip.If(OperatingSystem.IsWindows(), "the probe is a POSIX sh script");
        using var rootTemp = TestTempDir.Create("proc-fixture");
        var root = rootTemp.Path;
        void Proc(int pid, int ppid, string comm, params string[] env)
        {
            var d = Directory.CreateDirectory(Path.Combine(root, pid.ToString())).FullName;
            // The command name may hold spaces and parentheses; the parent is the 2nd field after the LAST ") ".
            File.WriteAllText(Path.Combine(d, "stat"), $"{pid} ({comm}) S {ppid} {pid} {pid} 0 -1");
            File.WriteAllText(Path.Combine(d, "comm"), comm + "\n");
            File.WriteAllText(Path.Combine(d, "environ"), string.Join('\0', env.Append("HOME=/x").Append("BEAGLE_PROCESS_TOKEN=nope")) + "\0");
        }
        Proc(500, 400, "make (x) y", "SSH_CLIENT=10.0.0.1 40002 22", "SSH_CONNECTION=10.0.0.1 40002 10.0.0.3 22");
        Proc(400, 300, "bash", "TMAN_LABELS=origin=hub/p6");
        Proc(300, 1, "sshd");

        var chains = await ProcChain.ReadLocalAsync([500], CancellationToken.None, root);
        var c = Assert.Single(chains);
        Assert.Equal([500, 400, 300], c.Select(s => s.Pid));
        Assert.Equal("make (x) y", c[0].Comm);
        Assert.Equal("10.0.0.1 40002 10.0.0.3 22", c[0].Get("SSH_CONNECTION"));
        Assert.Null(c[0].Get("HOME"));
        Assert.Null(c[0].Get("BEAGLE_PROCESS_TOKEN"));
        Assert.Equal("origin=hub/p6", c[1].Get("TMAN_LABELS"));
    }

    [SkippableFact]
    public async Task Chain_Script_ReadsThisProcess()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "/proc");
        var chains = await ProcChain.ReadLocalAsync([Environment.ProcessId], CancellationToken.None);
        var c = Assert.Single(chains);
        Assert.Equal(Environment.ProcessId, c[0].Pid);
        Assert.True(c.Count >= 2);
    }

    // ---- the socket owner -----------------------------------------------------------------------------

    private const string Tcp =
        "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
        "   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 11111 1 0 100 0 0 10 0\n" +
        "   1: 16004064:A212 0387A864:0016 01 00000000:00000000 02:000A7B1F 00000000  1000        0 22222 2 0 20 4 30 10 -1\n" +
        "   2: 16004064:A212 0487A864:0016 01 00000000:00000000 02:000A7B1F 00000000  1000        0 33333 2 0 20 4 30 10 -1\n";

    [Fact]
    public void Socket_ParsesProcNetTcp()
    {
        var rows = SocketOwner.ParseTcp(Tcp).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(8080, rows[0].LocalPort);
        Assert.Equal(IPAddress.Loopback, rows[0].LocalIp);
        Assert.Equal(41490, rows[1].LocalPort);
        Assert.Equal(22, rows[1].RemotePort);
        Assert.Equal(IPAddress.Parse("100.64.0.22"), rows[1].LocalIp);
        Assert.Equal(IPAddress.Parse("100.168.135.3"), rows[1].RemoteIp);
        Assert.Equal(22222, rows[1].Inode);
    }

    [Fact]
    public void Socket_Ipv6AndMappedAddresses()
    {
        Assert.Equal(IPAddress.IPv6Loopback, SocketOwner.Address("00000000000000000000000001000000:0016"));
        Assert.Equal(IPAddress.Parse("10.0.0.1"), SocketOwner.Address("0000000000000000FFFF00000100000A:0016"));
    }

    [SkippableFact]
    public void Socket_FixtureProcRoot_FindsTheOwner_ByPortAndAddress()
    {
        Skip.If(OperatingSystem.IsWindows(), "symlinks");
        using var rootTemp = TestTempDir.Create("proc-net");
        var root = rootTemp.Path;
        Directory.CreateDirectory(Path.Combine(root, "net"));
        File.WriteAllText(Path.Combine(root, "net", "tcp"), Tcp);
        File.WriteAllText(Path.Combine(root, "net", "tcp6"), "header\n");
        foreach (var (pid, inode) in new[] { (900, 22222L), (901, 33333L) })
        {
            var fd = Directory.CreateDirectory(Path.Combine(root, pid.ToString(), "fd")).FullName;
            File.CreateSymbolicLink(Path.Combine(fd, "3"), $"socket:[{inode}]");
        }
        // Same local port, two servers: the server address tells them apart.
        Assert.Equal(900, SocketOwner.FindPid(41490, 22, "100.64.0.22", "100.168.135.3", root));
        Assert.Equal(901, SocketOwner.FindPid(41490, 22, null, "100.168.135.4", root));
        Assert.Null(SocketOwner.FindPid(41490, 2222, null, null, root));
        Assert.Null(SocketOwner.FindPid(8080, null, null, null, root)); // listening, not established
    }

    /// <summary>A real loopback TCP pair: the client end's local port finds THIS process.</summary>
    [SkippableFact]
    public async Task Socket_RealLoopbackConnection_FindsThisProcess()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "/proc/net/tcp");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serverPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, serverPort).WaitAsync(TestTimeouts.Hang);
        using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TestTimeouts.Hang);
        var clientPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

        var end = SocketOwner.ParseSsh($"127.0.0.1 {clientPort} 127.0.0.1 {serverPort}", null)!;
        Assert.Equal(Environment.ProcessId, SocketOwner.FindPid(end));
    }

    [Theory]
    [InlineData("100.64.0.12 41522 100.64.0.21 22", null, "100.64.0.12:41522 -> 100.64.0.21:22")]
    [InlineData(null, "100.64.0.12 41522 22", "100.64.0.12:41522 -> :22")]
    [InlineData("junk", "also junk", null)]
    public void Socket_ParsesSshVariables(string? connection, string? client, string? expected) =>
        Assert.Equal(expected, SocketOwner.ParseSsh(connection, client)?.ToString());
}
