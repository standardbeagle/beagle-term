using Xunit;
using BeagleTerm.PowerShell.Network;

namespace BeagleTerm.Tests.PowerShell.NetworkTests;

/// <summary>
/// The /proc/net fallback that port detection uses on hosts without <c>ss</c> (the SSH fixture
/// image is one: remote detection reported nothing there). Tables are real captures.
/// </summary>
public class ProcNetListenersTests
{
    private const string Tcp4 = """
          sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
           0: 00000000:4875 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 41871 1 0000000000000000 100 0 0 10 0
           1: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 41872 1 0000000000000000 100 0 0 10 0
           2: 0B0011AC:0016 010011AC:D3A2 01 00000000:00000000 02:000A7B1D 00000000     0        0 39221 2 0000000000000000 20 4 30 10 -1
        """;

    private const string Tcp6 = """
          sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
           0: 00000000000000000000000000000000:0016 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 30110 1 0000000000000000 100 0 0 10 0
           1: 00000000000000000000000001000000:1F91 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 41901 1 0000000000000000 100 0 0 10 0
        """;

    [Fact]
    public void Tcp_ListsOnlyListeningSockets_WithDecodedAddressAndPort()
    {
        var entries = ProcNetListeners.Parse(Tcp4, NetworkProtocol.Tcp);

        // The ESTABLISHED row (st 01, the SSH session itself) is a connection, not a listener.
        Assert.Equal(
            new[] { ("0.0.0.0", 0x4875), ("127.0.0.1", 8080) },
            entries.Select(e => (e.Address, e.Port)));
        Assert.All(entries, e => Assert.Equal(NetworkProtocol.Tcp, e.Protocol));
    }

    [Fact]
    public void Tcp6_DecodesWildcardAndLoopback()
    {
        var entries = ProcNetListeners.Parse(Tcp6, NetworkProtocol.Tcp6);

        Assert.Equal(new[] { ("::", 22), ("::1", 8081) }, entries.Select(e => (e.Address, e.Port)));
    }

    [Fact]
    public void Udp_ListsUnconnectedSockets()
    {
        const string udp = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode ref pointer drops
             12: 3500007F:0035 00000000:0000 07 00000000:00000000 00:00000000 00000000   101        0 18112 2 0000000000000000 0
             13: 0100007F:A1B2 0100007F:0035 01 00000000:00000000 00:00000000 00000000  1000        0 18200 2 0000000000000000 0
            """;

        var entries = ProcNetListeners.Parse(udp, NetworkProtocol.Udp);

        Assert.Equal(new[] { ("127.0.0.53", 53) }, entries.Select(e => (e.Address, e.Port)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("  sl  local_address rem_address   st")]
    [InlineData("   0: ZZZZZZZZ:0016 00000000:0000 0A")]
    [InlineData("   0: 0000:0016 00000000:0000 0A")]
    public void MalformedInput_YieldsNothing_NeverThrows(string table)
    {
        Assert.Empty(ProcNetListeners.Parse(table, NetworkProtocol.Tcp));
    }

    [Fact]
    public void ReadTcp_OnLinux_ReadsTheKernelTables_WithoutUdp()
    {
        if (!OperatingSystem.IsLinux()) return;
        var entries = ProcNetListeners.ReadTcp();
        Assert.NotNull(entries);
        Assert.All(entries!, e => Assert.True(e.Protocol is NetworkProtocol.Tcp or NetworkProtocol.Tcp6));
    }
}
