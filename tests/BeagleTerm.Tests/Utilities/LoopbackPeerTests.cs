using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using BeagleTerm.PowerShell.Network;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests;

/// <summary>Whose process a loopback client is: the reading of the kernel's tables, and the real answer for this process.</summary>
public sealed class LoopbackPeerTests
{
    private const uint Me = 1000;
    private static readonly IPEndPoint Client = new(IPAddress.Loopback, 0xD431);
    private static readonly IPEndPoint Server = new(IPAddress.Loopback, 0x1F90);
    private const string Head = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n";

    private static string Row(string local, string remote, uint uid, ulong inode, string state = "01") =>
        $"   0: {local} {remote} {state} 00000000:00000000 00:00000000 00000000  {uid}        0 {inode} 1 0000000000000000 20 4 30 10 -1\n";

    private static LoopbackPeer.Owner Linux(string tcp, string? tcp6 = null) =>
        LoopbackPeer.OnLinux(Client, Server, Me, file => (file.EndsWith("tcp6", StringComparison.Ordinal) ? tcp6 : tcp) is { } table ? new StringReader(table) : null);

    [Theory]
    [InlineData(1000u, 77ul, "Ours")]
    [InlineData(1001u, 77ul, "AnotherUsers")]
    [InlineData(0u, 77ul, "Ours")]     // root
    [InlineData(0u, 0ul, "Unproven")]  // the process closed it
    [InlineData(1000u, 0ul, "Unproven")]  // the same, on a kernel that keeps the user
    [InlineData(65534u, 77ul, "Unproven")]  // a user this namespace has no number for
    public void Linux_TheClientsRowSaysWhose(uint uid, ulong inode, string expected)
    {
        // The server's own row (the same two ends, the other way round) is this user's and must not be taken for the client's.
        var table = Head + Row("0100007F:1F90", "0100007F:D431", Me, 5) + Row("0100007F:D431", "0100007F:1F90", uid, inode);
        Assert.Equal(expected, Linux(table).ToString());
    }

    [Fact]
    public void Linux_AnIpv4ClientOnAnIpv6Socket_IsFoundInTheOtherTable()
    {
        var mapped = Row("0000000000000000FFFF00000100007F:D431", "0000000000000000FFFF00000100007F:1F90", 1001, 9);
        Assert.Equal(LoopbackPeer.Owner.AnotherUsers, Linux(Head, Head + mapped));
        Assert.Equal(LoopbackPeer.Owner.Ours, Linux(Head, Head + mapped.Replace("1001", "1000")));
    }

    [Fact]
    public void Linux_AConnectionThatIsNotThere_IsUnproven_AndATableThatCannotBeRead_IsSaid()
    {
        // Same ports, another loopback address: another connection.
        Assert.Equal(LoopbackPeer.Owner.Unproven, Linux(Head + Row("0200007F:D431", "0100007F:1F90", Me, 5)));
        Assert.Equal(LoopbackPeer.Owner.Unreadable, LoopbackPeer.OnLinux(Client, Server, Me, _ => null));
        Assert.Equal(LoopbackPeer.Owner.Unreadable, LoopbackPeer.OnLinux(Client, Server, Me, _ => throw new UnauthorizedAccessException()));
        // Without IPv6 there is no second table, and the first is enough.
        Assert.Equal(LoopbackPeer.Owner.Unproven, Linux(Head));
        // A table that is there and could not be read, or not to its end, may hold the row.
        Assert.Equal(LoopbackPeer.Owner.Unreadable, LoopbackPeer.OnLinux(Client, Server, Me, file =>
            file.EndsWith("tcp6", StringComparison.Ordinal) ? throw new UnauthorizedAccessException() : new StringReader(Head)));
        Assert.Equal(LoopbackPeer.Owner.Unreadable, LoopbackPeer.OnLinux(Client, Server, Me, file =>
            file.EndsWith("tcp6", StringComparison.Ordinal) ? new StringReader(Head) : new EndlessTable()));
    }

    [Fact]
    public void Linux_TheKernelIsAskedForTheClientsEnd()
    {
        if (!OperatingSystem.IsLinux()) return;
        var asked = new List<(IPEndPoint, IPEndPoint)>();
        var owner = LoopbackPeer.Of(Client, Server, (first, second) => { asked.Add((first, second)); return (65533, 9); });
        Assert.Equal(LoopbackPeer.Owner.AnotherUsers, owner);
        Assert.Equal([(Client, Server)], asked);
    }

    [Fact]
    public void Windows_TheTableIsSearchedForTheClientsEnd()
    {
        if (!OperatingSystem.IsWindows()) return;
        // This process, which started after the row's time: found, and not the one that made it. Unproven if not found.
        var table = Table((Client, Server, (uint)Environment.ProcessId));
        Assert.Equal(LoopbackPeer.Owner.AnotherUsers, LoopbackPeer.Of(Client, Server, (_, _) => null, () => table));
    }

    [Fact]
    public void Linux_ARowMissedOnce_IsLookedForAgain()
    {
        var reads = 0;
        var owner = LoopbackPeer.OnLinux(Client, Server, Me, file =>
            file.EndsWith("tcp6", StringComparison.Ordinal) ? null
            : new StringReader(++reads == 1 ? Head : Head + Row("0100007F:D431", "0100007F:1F90", Me, 5)));
        Assert.Equal(LoopbackPeer.Owner.Ours, owner);
    }

    [Fact]
    public void Linux_ALongTable_IsReadToTheRow_AndNoFurtherThanTheLimit()
    {
        var endless = new EndlessTable();
        Assert.Equal(LoopbackPeer.Owner.Unreadable, LoopbackPeer.OnLinux(Client, Server, Me, _ => endless));
        Assert.InRange(endless.Lines, 1, 4 * (LoopbackPeer.MaxLines + 1));

        var after = new EndlessTable { First = Row("0100007F:D431", "0100007F:1F90", Me, 5).TrimEnd() };
        Assert.Equal(LoopbackPeer.Owner.Ours, LoopbackPeer.OnLinux(Client, Server, Me, _ => after));
        Assert.Equal(1, after.Lines);
    }

    private sealed class EndlessTable : TextReader
    {
        public string? First { get; init; }
        public int Lines { get; private set; }
        public override string ReadLine() => ++Lines == 1 && First is { } first ? first : "0: x";
    }

    private const long MadeAt = 134_000_000_000_000_000;

    private static byte[] Table(params (IPEndPoint Local, IPEndPoint Remote, uint Pid)[] rows)
    {
        var table = new byte[LoopbackPeer.HeadBytes + rows.Length * LoopbackPeer.RowBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(table, (uint)rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = table.AsSpan(LoopbackPeer.HeadBytes + i * LoopbackPeer.RowBytes, LoopbackPeer.RowBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(row, 5); // ESTABLISHED
            rows[i].Local.Address.TryWriteBytes(row[4..], out _);
            BinaryPrimitives.WriteUInt16BigEndian(row[8..], (ushort)rows[i].Local.Port);
            rows[i].Remote.Address.TryWriteBytes(row[12..], out _);
            BinaryPrimitives.WriteUInt16BigEndian(row[16..], (ushort)rows[i].Remote.Port);
            BinaryPrimitives.WriteUInt32LittleEndian(row[20..], rows[i].Pid);
            BinaryPrimitives.WriteInt64LittleEndian(row[24..], MadeAt);
        }
        return table;
    }

    [Theory]
    [InlineData(42u, true, "Ours")]
    [InlineData(42u, false, "AnotherUsers")]
    [InlineData(42u, null, "AnotherUsers")]  // its user cannot be read
    [InlineData(0u, true, "Unproven")]  // TIME_WAIT
    public void Windows_TheProcessOfTheClientsRowDecides(uint pid, bool? sameUser, string expected)
    {
        var table = Table((Server, Client, 7), (Client, Server, pid));
        var owner = LoopbackPeer.OnWindows(Client, Server, () => table, (asked, at) =>
        {
            Assert.Equal(42, asked); // never the server's own process
            Assert.Equal(MadeAt, at); // so that a process started since, under the same id, is told apart
            return sameUser;
        });
        Assert.Equal(expected, owner.ToString());
    }

    [Fact]
    public void Windows_ATableShorterThanItsCount_IsReadToItsEndOnly()
    {
        var table = Table((Server, Client, 7));
        BinaryPrimitives.WriteUInt32LittleEndian(table, 1000);
        Assert.Null(LoopbackPeer.FindInTable(table, Client, Server));
        Assert.Null(LoopbackPeer.FindInTable([], Client, Server));
        Assert.Equal(LoopbackPeer.Owner.Unreadable, LoopbackPeer.OnWindows(Client, Server, () => null, (_, _) => true));
    }

    [Theory]
    [InlineData(true)]   // the first table could not be read
    [InlineData(false)]  // the first table did not have the row yet
    public void Windows_ARowMissedOnce_IsLookedForAgain(bool unreadable)
    {
        var reads = 0;
        Assert.Equal(LoopbackPeer.Owner.Ours, LoopbackPeer.OnWindows(Client, Server,
            () => ++reads > 1 ? Table((Client, Server, 42)) : unreadable ? null : Table((Server, Client, 7)), (_, _) => true));
    }

    [Fact]
    public void Windows_AnIpv6AddressWithTheSameLastBytes_IsNotTheIpv4One()
    {
        var table = Table((Client, Server, 42));
        Assert.Null(LoopbackPeer.FindInTable(table, new IPEndPoint(IPAddress.Parse("fe80::7f00:1"), Client.Port), Server));
        Assert.NotNull(LoopbackPeer.FindInTable(table, new IPEndPoint(IPAddress.Loopback.MapToIPv6(), Client.Port), Server));
    }

    [Theory]
    [InlineData(-10, 0, false)]     // running before the connection
    [InlineData(0.5, 0, false)]     // a clock tick apart
    [InlineData(5, 0, true)]        // started since
    [InlineData(3590, 3600, false)] // the clock was set back an hour after the process started
    [InlineData(3700, 3600, true)]
    public void AProcessStartedAfter_WhenItIsLaterThanTheClockExplains(double secondsLater, int wentBack, bool after)
    {
        var clock = new SetClock(DateTime.FromFileTimeUtc(MadeAt).AddDays(1)); // both times are past
        clock.Set(TimeSpan.FromSeconds(-wentBack));
        Assert.Equal(after, LocalDaemonProof.StartedAfter(MadeAt + (long)(secondsLater * TimeSpan.TicksPerSecond), MadeAt, clock.Clock));
    }

    [Fact]
    public void AConnectionWithoutATime_IsNotOlderThanItsProcess() =>
        Assert.False(LocalDaemonProof.StartedAfter(MadeAt, 0, new SetClock(DateTime.FromFileTimeUtc(MadeAt)).Clock));

    [Theory]
    [InlineData(false)] // the browser and the setback both came before this process
    [InlineData(true)]  // the clock jumped ahead and back while this process ran: nothing is missing in the end
    public void ABrowserStartedOnAFastClock_MadeItsConnectionsAfterItWasSetBack(bool whileRunning)
    {
        var real = DateTime.FromFileTimeUtc(MadeAt);
        var clock = new SetClock(real);
        if (whileRunning) { clock.Set(TimeSpan.FromHours(1)); clock.Set(TimeSpan.FromHours(-1)); }
        var started = real.AddHours(1).ToFileTimeUtc();
        clock.Pass(TimeSpan.FromSeconds(10));
        Assert.False(LocalDaemonProof.StartedAfter(started, clock.Now.ToFileTimeUtc(), clock.Clock));
        // A connection a little later, asked about once the clock has passed the browser's start.
        clock.Pass(TimeSpan.FromMinutes(5));
        var second = clock.Now.ToFileTimeUtc();
        clock.Pass(TimeSpan.FromHours(2));
        Assert.False(LocalDaemonProof.StartedAfter(started, second, clock.Clock));
    }

    [Fact]
    public void AClockSetBack_IsRemembered_AndOneSetForwardIsNotCounted()
    {
        var clock = new SetClock(DateTime.FromFileTimeUtc(MadeAt));
        clock.Pass(TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.Zero, clock.Clock.WentBack(DateTime.MinValue));
        clock.Set(TimeSpan.FromHours(-1));
        Assert.Equal(TimeSpan.FromHours(1), clock.Clock.WentBack(DateTime.MinValue));
        clock.Set(TimeSpan.FromHours(3));
        Assert.Equal(TimeSpan.FromHours(1), clock.Clock.WentBack(DateTime.MinValue));
    }

    [Theory]
    [InlineData("src/BeagleTerm/Program.cs")]
    [InlineData("src/BeagleTerm.Web/Program.cs")]
    public void EveryProgramThatServesABrowserPanel_NotesTheClockAtItsStart(string program) =>
        Assert.Contains("WallClock.Note();", File.ReadAllText(Path.Combine(RepoRoot(), program)));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("BeagleTerm.sln was not found above the tests");
    }

    /// <summary>A wall clock that can be set, and the one beside it that cannot.</summary>
    private sealed class SetClock
    {
        private TimeSpan _running;

        public SetClock(DateTime now)
        {
            Now = now;
            Clock = new WallClock(() => Now, () => _running);
        }

        public DateTime Now { get; private set; }
        public WallClock Clock { get; }
        public void Set(TimeSpan by) => Now += by;
        public void Pass(TimeSpan time) { Now += time; _running += time; }
    }

    [Fact]
    public void Windows_AProcessThatStartedLater_DidNotMakeTheConnection()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var started = me.StartTime.ToFileTimeUtc();
        Assert.True(LocalDaemonProof.RanAsThisUserAt(me.Id, started + TimeSpan.TicksPerSecond));
        Assert.False(LocalDaemonProof.RanAsThisUserAt(me.Id, started - TimeSpan.TicksPerHour));
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public async Task ThisProcess_IsOurs_ByTheSystemsOwnWord(AddressFamily family)
    {
        if (OperatingSystem.IsMacOS()) return; // not checked there
        // http.sys and the managed listener both serve 127.0.0.1; a dual-mode socket reaches it as ::ffff:127.0.0.1.
        if (family == AddressFamily.InterNetworkV6 && (!Socket.OSSupportsIPv6 || OperatingSystem.IsWindows())) return;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new Socket(family, SocketType.Stream, ProtocolType.Tcp);
            if (family == AddressFamily.InterNetworkV6) client.DualMode = true;
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port).WaitAsync(TestTimeouts.Hang);
            using var accepted = await listener.AcceptSocketAsync().WaitAsync(TestTimeouts.Hang);
            var (theirs, ours) = ((IPEndPoint)accepted.RemoteEndPoint!, (IPEndPoint)accepted.LocalEndPoint!);
            Assert.Equal(LoopbackPeer.Owner.Ours, LoopbackPeer.Of(theirs, ours, SockDiag.HolderOf));
            // The tables say the same, where the kernel cannot be asked for one connection.
            Assert.Equal(LoopbackPeer.Owner.Ours, LoopbackPeer.Of(theirs, ours, (_, _) => null));
            if (OperatingSystem.IsLinux())
                Assert.Equal(LoopbackPeer.Owner.AnotherUsers, LoopbackPeer.Of(theirs, ours, (_, _) => (4_000_000_000, 5)));
        }
        finally { listener.Stop(); }
    }
}
