using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using BeagleTerm.PowerShell.Network;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.NetworkTests;

/// <summary>Listening sockets asked of the kernel instead of read out of its whole connection table.</summary>
public class SockDiagTests
{
    /// <summary>A sandboxed kernel cannot be asked. CI's can: there, no answer is a request the kernel did not take.</summary>
    private static bool CanAsk()
    {
        if (!OperatingSystem.IsLinux()) return false;
        var answers = SockDiag.ListeningTcp() is not null;
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true") Assert.True(answers);
        return answers;
    }

    [Fact]
    public async Task ListeningTcp_NamesAListener_AsTheTableDoes_AndNotItsConnections()
    {
        if (!CanAsk()) return;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TestTimeouts.Hang);
        var clientPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

        var found = SockDiag.ListeningTcp()!;

        var ours = Assert.Single(found, l => l.Port == port && !l.V6);
        Assert.Equal(IPAddress.Loopback, ours.Address);
        Assert.NotEqual(0UL, ours.Inode);
        Assert.DoesNotContain(found, l => l.Port == clientPort && l.Address.Equals(IPAddress.Loopback) && !l.V6);
        Assert.Contains(ProcNetListeners.ReadTcpTables()!, e => e.Port == port && e.Address == "127.0.0.1");
        // The inode is the one the process's own descriptors carry, which is how a port is put to a terminal.
        var links = Directory.EnumerateFileSystemEntries("/proc/self/fd").Select(f => new FileInfo(f).LinkTarget);
        Assert.Contains($"socket:[{ours.Inode}]", links);

        listener.Stop();
        // A program that another test starts holds a copy of every open socket until its exec, and the kernel rightly names it.
        using var hang = TestTimeouts.HangToken();
        while (SockDiag.ListeningTcp()!.Any(l => l.Inode == ours.Inode)) await Task.Delay(10, hang.Token);
    }

    [Fact]
    public void ListeningTcp_ReadsAnIPv6Address()
    {
        if (!CanAsk() || !Socket.OSSupportsIPv6) return;
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        try { listener.Start(); }
        catch (SocketException) { return; } // the host has IPv6 switched off on loopback
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Assert.Contains(SockDiag.ListeningTcp()!, l => l.V6 && l.Port == port && l.Address.Equals(IPAddress.IPv6Loopback));
        Assert.Contains(ProcNetListeners.ReadTcp()!, e => e.Protocol == NetworkProtocol.Tcp6 && e.Port == port && e.Address == "::1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HolderOf_NamesTheClientsOwnSocket_AndNobodyForAConnectionThatIsNotThere(bool dualMode)
    {
        if (!CanAsk() || (dualMode && !Socket.OSSupportsIPv6)) return;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = (IPEndPoint)listener.LocalEndpoint;
        using var client = new Socket(dualMode ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (dualMode) client.DualMode = true;
        await client.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(TestTimeouts.Hang);
        using var accepted = await listener.AcceptSocketAsync().WaitAsync(TestTimeouts.Hang);

        var holder = SockDiag.HolderOf((IPEndPoint)accepted.RemoteEndPoint!, server);

        Assert.NotNull(holder);
        Assert.Equal(new FileInfo($"/proc/self/fd/{client.Handle}").LinkTarget, $"socket:[{holder.Value.Inode}]");
        Assert.Equal(BeagleTerm.Utilities.UnixStat.EffectiveUid, holder.Value.Uid);
        // The two ends are two sockets; and a listener is not the holder of a connection it does not have.
        Assert.NotEqual(holder, SockDiag.HolderOf(server, (IPEndPoint)accepted.RemoteEndPoint!));
        Assert.Null(SockDiag.HolderOf(server, new IPEndPoint(IPAddress.Loopback, 1)));
    }

    [Fact]
    public void HolderOf_AsksForIPv4Only() =>
        Assert.Null(SockDiag.HolderOf(new IPEndPoint(IPAddress.IPv6Loopback, 5), new IPEndPoint(IPAddress.IPv6Loopback, 6)));

    [Fact]
    public void ParseHolder_TakesTheAskedConnectionOnly()
    {
        IPEndPoint local = new(IPAddress.Loopback, 0xD431), remote = new(IPAddress.Loopback, 0x1F90);
        var m = Message(20, 0, 2, 72);
        new byte[] { 0xD4, 0x31, 0x1F, 0x90 }.CopyTo(m, 16 + 4);
        MemoryMarshal.Write(m.AsSpan(16 + 64), 1000u);
        MemoryMarshal.Write(m.AsSpan(16 + 68), 77u);
        Assert.Equal((1000u, 77ul), SockDiag.ParseHolder(m, local, remote));
        Assert.Null(SockDiag.ParseHolder(m, local, new IPEndPoint(IPAddress.Loopback, 0x1F91)));
        Assert.Null(SockDiag.ParseHolder(m.AsSpan(0, 80), local, remote));
        Assert.Null(SockDiag.ParseHolder(Message(2, 0, 2, 20), local, remote));
        Assert.Null(SockDiag.ParseHolder([], local, remote));
    }

    private static byte[] Message(ushort type, ushort flags, uint sequence, int bodyBytes)
    {
        var m = new byte[16 + bodyBytes];
        MemoryMarshal.Write(m, (uint)m.Length);
        MemoryMarshal.Write(m.AsSpan(4), type);
        MemoryMarshal.Write(m.AsSpan(6), flags);
        MemoryMarshal.Write(m.AsSpan(8), sequence);
        return m;
    }

    [Theory]
    [InlineData(2, 0, 7u, 20)]     // an error: the kernel has no such query
    [InlineData(20, 0x10, 7u, 72)] // the table changed during the dump
    [InlineData(20, 0, 8u, 72)]    // an answer to another question
    [InlineData(20, 0, 7u, 40)]    // shorter than a socket's record
    public void Parse_RefusesAnAnswerItCannotUse(ushort type, ushort flags, uint sequence, int bodyBytes) =>
        Assert.False(SockDiag.Parse(Message(type, flags, sequence, bodyBytes), 7, []));

    [Fact]
    public void Parse_AsksForMore_UntilTheDumpEnds()
    {
        var found = new List<SockDiag.Listener>();
        Assert.Null(SockDiag.Parse(Message(20, 0, 7, 72), 7, found));
        Assert.True(SockDiag.Parse(Message(3, 0, 7, 4), 7, found));
        Assert.Single(found);
    }

    [Theory]
    [InlineData(4, -2)] // -ENOENT: the kernel has the query but nothing for TCP
    [InlineData(0, 0)]  // no result at all
    public void Parse_ADumpThatEndsInAnError_IsNotAnEmptyTable(int bodyBytes, int result)
    {
        var m = Message(3, 0, 7, bodyBytes);
        if (bodyBytes > 0) MemoryMarshal.Write(m.AsSpan(16), result);
        Assert.False(SockDiag.Parse(m, 7, []));
    }

    [Fact]
    public void Parse_RefusesALengthPastTheDatagram()
    {
        var m = Message(20, 0, 7, 72);
        MemoryMarshal.Write(m, 4096u);
        Assert.False(SockDiag.Parse(m, 7, []));
    }
}
