using BeagleTerm.PowerShell.Network;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The port watcher pays for <c>ss -tlnp</c> (a walk of every process's open files on the host) only when the
/// kernel's table of listening ports changed. It used to run two <c>ss</c> every 1.5 s per watching window, which
/// on an agent host cost more CPU than the rest of the daemon. These count the snapshots instead of timing them.
/// </summary>
public class NetListenerTrackerTests
{
    private static NetRpcHandler.ForwardablePort Port(int p) => new() { Port = p, Protocol = "tcp", ProcessName = "node" };

    private sealed class Host
    {
        public HashSet<int>? Kernel = [3000];
        public List<NetRpcHandler.ForwardablePort> Ss = [Port(3000)];
        public IReadOnlySet<int>? Probe() => Kernel is null ? null : new HashSet<int>(Kernel);
        public Task<List<NetRpcHandler.ForwardablePort>> Snapshot(CancellationToken _) => Task.FromResult(Ss.ToList());
    }

    [Fact]
    public async Task AnUnchangedPortSet_RunsTheSnapshotOnce_OverManyPolls()
    {
        var host = new Host();
        var tracker = new NetRpcHandler.ListenerTracker(host.Probe, host.Snapshot);

        for (var i = 0; i < 100; i++)
            Assert.Equal([3000], (await tracker.NextAsync(CancellationToken.None)).Select(p => p.Port));

        Assert.Equal(1, tracker.Snapshots);
    }

    [Fact]
    public async Task APortAppearingOrGoing_RunsTheSnapshotAgain_AndReportsIt()
    {
        var host = new Host();
        var tracker = new NetRpcHandler.ListenerTracker(host.Probe, host.Snapshot);
        await tracker.NextAsync(CancellationToken.None);

        host.Kernel = [3000, 5173];
        host.Ss = [Port(3000), Port(5173)];
        Assert.Equal([3000, 5173], (await tracker.NextAsync(CancellationToken.None)).Select(p => p.Port));
        await tracker.NextAsync(CancellationToken.None);
        Assert.Equal(2, tracker.Snapshots);

        host.Kernel = [5173];
        host.Ss = [Port(5173)];
        Assert.Equal([5173], (await tracker.NextAsync(CancellationToken.None)).Select(p => p.Port));
        Assert.Equal(3, tracker.Snapshots);
    }

    [Fact]
    public async Task ASnapshotThatMissedAPortTheKernelHad_IsTakenAgainNextPoll()
    {
        // The port came up between the kernel read and ss: ss did not see it yet.
        var host = new Host { Kernel = [3000, 8080], Ss = [Port(3000)] };
        var tracker = new NetRpcHandler.ListenerTracker(host.Probe, host.Snapshot);
        await tracker.NextAsync(CancellationToken.None);

        host.Ss = [Port(3000), Port(8080)];
        Assert.Equal([3000, 8080], (await tracker.NextAsync(CancellationToken.None)).Select(p => p.Port));
        await tracker.NextAsync(CancellationToken.None);
        Assert.Equal(2, tracker.Snapshots);
    }

    [Fact]
    public async Task WhereTheKernelTableCannotBeRead_EveryPollTakesTheSnapshot()
    {
        var host = new Host { Kernel = null };
        var tracker = new NetRpcHandler.ListenerTracker(host.Probe, host.Snapshot);

        for (var i = 0; i < 5; i++) await tracker.NextAsync(CancellationToken.None);

        Assert.Equal(5, tracker.Snapshots);
    }

    [Theory]
    [InlineData(NetworkProtocol.Tcp, "127.0.0.1", 3000, true)]
    [InlineData(NetworkProtocol.Tcp, "127.0.0.53", 53, false)]
    [InlineData(NetworkProtocol.Tcp, "127.0.0.11", 38237, false)]
    [InlineData(NetworkProtocol.Tcp6, "::", 5173, true)]
    [InlineData(NetworkProtocol.Tcp, "0.0.0.0", 22, false)]
    [InlineData(NetworkProtocol.Tcp, "192.168.1.4", 3000, false)]
    [InlineData(NetworkProtocol.Udp, "127.0.0.1", 53, false)]
    public void TheProbeAndTheSnapshot_ShareOneFilter(NetworkProtocol protocol, string address, int port, bool forwardable) =>
        Assert.Equal(forwardable, NetRpcHandler.IsForwardable(new ListenerEntry { Protocol = protocol, Address = address, Port = port }));
}
