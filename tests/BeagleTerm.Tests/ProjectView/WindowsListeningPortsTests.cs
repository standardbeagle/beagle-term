using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using Xunit;

namespace BeagleTerm.Tests.ProjectView;

/// <summary>
/// Windows port-to-process reading (GetExtendedTcpTable), so a dev server started from Serve on a Windows host gets
/// "open in browser" and a Server Ready offer as it does on Linux. The table parse runs everywhere; the live read
/// only on Windows.
/// </summary>
public sealed class WindowsListeningPortsTests
{
    private static byte[] Table4(params (uint State, int Port, uint Pid)[] rows)
    {
        var b = new byte[4 + rows.Length * WindowsListeningPorts.Row4Bytes];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var r = b.AsSpan(4 + i * WindowsListeningPorts.Row4Bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(r, rows[i].State);
            BinaryPrimitives.WriteUInt32LittleEndian(r[4..], 0x0100007F);                       // 127.0.0.1
            BinaryPrimitives.WriteUInt32LittleEndian(r[8..], NetworkOrder(rows[i].Port));
            BinaryPrimitives.WriteUInt32LittleEndian(r[20..], rows[i].Pid);
        }
        return b;
    }

    private static byte[] Table6(params (uint State, int Port, uint Pid)[] rows)
    {
        var b = new byte[4 + rows.Length * WindowsListeningPorts.Row6Bytes];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var r = b.AsSpan(4 + i * WindowsListeningPorts.Row6Bytes);
            r[15] = 1;                                                                          // ::1
            BinaryPrimitives.WriteUInt32LittleEndian(r[20..], NetworkOrder(rows[i].Port));
            BinaryPrimitives.WriteUInt32LittleEndian(r[48..], rows[i].State);
            BinaryPrimitives.WriteUInt32LittleEndian(r[52..], rows[i].Pid);
        }
        return b;
    }

    /// <summary>The DWORD as the table holds it: the port in network byte order in its low 16 bits.</summary>
    private static uint NetworkOrder(int port) => (uint)(((port & 0xFF) << 8) | ((port >> 8) & 0xFF));

    [Fact]
    public void Parse_ReadsListeningRows_Ipv4AndIpv6_PortInNetworkOrder()
    {
        Assert.Equal([(4242, 5173), (77, 8080)], WindowsListeningPorts.Parse(Table4((2, 5173, 4242), (2, 8080, 77)), ipv6: false));
        Assert.Equal([(4242, 5173)], WindowsListeningPorts.Parse(Table6((2, 5173, 4242)), ipv6: true));
    }

    [Fact]
    public void Parse_SkipsRowsThatAreNotListening_OrOwnedByNoProcess()
    {
        // 5 = ESTABLISHED; pid 0 = the system idle process.
        Assert.Equal([(9, 3000)], WindowsListeningPorts.Parse(Table4((5, 4000, 9), (2, 3000, 9), (2, 445, 0)), ipv6: false));
    }

    [Fact]
    public void Parse_NeverReadsPastTheBuffer_WhateverTheCountSays()
    {
        var b = Table4((2, 5173, 1));
        BinaryPrimitives.WriteUInt32LittleEndian(b, 1_000_000);
        Assert.Equal([(1, 5173)], WindowsListeningPorts.Parse(b, ipv6: false));
        Assert.Empty(WindowsListeningPorts.Parse(b.AsSpan(0, 3), ipv6: false));
        Assert.Empty(WindowsListeningPorts.Parse(b.AsSpan(0, 10), ipv6: true));
    }

    [Fact]
    public void ByPid_GroupsDistinctPortsInOrder()
    {
        var map = WindowsListeningPorts.ByPid([(1, 8080), (1, 3000), (1, 8080), (2, 5173)]);
        Assert.Equal([3000, 8080], map[1]);
        Assert.Equal([5173], map[2]);
    }

    [Fact]
    public void Read_ATreeWithPortsByPid_ReportsItsMembersPorts_AndMeasuresEachMember()
    {
        // A shell (10) running pnpm (11) running vite (12, listening); an unrelated server (20) is not this tree's.
        var host = new ProcessTreeProbe.HostSnapshot
        {
            Stats = new Dictionary<int, ProcessTreeProbe.Stat> { [10] = new(1, 0, 0), [11] = new(10, 0, 0), [12] = new(11, 0, 0), [20] = new(1, 0, 0) },
            Listening = new Dictionary<ulong, int>(),
            SocketInodes = _ => [],
            PortsByPid = new Dictionary<int, IReadOnlyList<int>> { [12] = [5173, 24678], [20] = [80] },
            Measure = (pid, st) => st with { Ticks = 100, RssBytes = 1000 * pid },
        };
        var r = ProcessTreeProbe.Read(10, host)!;
        Assert.Equal([5173, 24678], r.Ports);
        Assert.Equal(3, r.Procs);
        Assert.Equal(TimeSpan.FromSeconds(3), r.CpuTime);
        Assert.Equal(33_000, r.RssBytes);
    }

    [SkippableFact]
    public void Read_OnWindows_FindsAPortThisProcessListensOn()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "GetExtendedTcpTable is Windows-only");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var byPid = WindowsListeningPorts.Read();
            Assert.NotNull(byPid);
            Assert.Contains(port, byPid![Environment.ProcessId]);
            var reading = ProcessTreeProbe.Read(Environment.ProcessId, ProcessTreeProbe.Snapshot())!;
            Assert.Contains(port, reading.Ports);
        }
        finally { listener.Stop(); }
    }

    [SkippableFact]
    public void Read_OffWindows_IsNull()
    {
        Skip.If(OperatingSystem.IsWindows(), "the Windows read is the other test");
        Assert.Null(WindowsListeningPorts.Read());
    }
}
