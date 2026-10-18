using System.Net;
using BeagleTerm.PowerShell.Network;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Network;

/// <summary>
/// Traceroute hop names are resolved after the trace, concurrently, each lookup bounded. They were
/// resolved inline with the synchronous <c>Dns.GetHostEntry</c>, one hop at a time, so a router
/// without a PTR record held up the next probe for the resolver's whole timeout.
/// </summary>
public sealed class TraceRouteNameResolutionTests
{
    private static readonly IPAddress A = IPAddress.Parse("10.0.0.1");
    private static readonly IPAddress B = IPAddress.Parse("10.0.0.2");
    private static readonly IPAddress C = IPAddress.Parse("10.0.0.3");

    [Fact]
    public async Task Lookups_RunConcurrently()
    {
        // Every lookup waits until ALL of them have started. One-at-a-time resolution can never
        // get past the first, which then times out and comes back unnamed.
        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IPHostEntry> Resolve(IPAddress address)
        {
            if (Interlocked.Increment(ref started) == 3) allStarted.TrySetResult();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return new IPHostEntry { HostName = $"host-{address}" };
        }

        var names = await NetworkService.ResolveHopNamesAsync([A, B, C], TimeSpan.FromSeconds(20), Resolve,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(["host-10.0.0.1", "host-10.0.0.2", "host-10.0.0.3"], names);
    }

    [Fact]
    public async Task ALookupThatNeverAnswers_LeavesItsHopUnnamed_WithoutHoldingUpTheOthers()
    {
        var never = new TaskCompletionSource<IPHostEntry>();
        Task<IPHostEntry> Resolve(IPAddress address) => address.Equals(B)
            ? never.Task
            : Task.FromResult(new IPHostEntry { HostName = $"host-{address}" });

        var names = await NetworkService.ResolveHopNamesAsync([A, B, C], TimeSpan.FromMilliseconds(200), Resolve,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["host-10.0.0.1", null, "host-10.0.0.3"], names);
    }

    [Fact]
    public async Task UnresolvedAndMissingHops_HaveNoName_AndARepeatedRouterIsLookedUpOnce()
    {
        var calls = 0;
        Task<IPHostEntry> Resolve(IPAddress address)
        {
            Interlocked.Increment(ref calls);
            if (address.Equals(C)) throw new System.Net.Sockets.SocketException(11001);
            // A resolver with no PTR record answers with the address itself.
            return Task.FromResult(new IPHostEntry { HostName = address.Equals(B) ? address.ToString() : "gw" });
        }

        var names = await NetworkService.ResolveHopNamesAsync([A, null, B, A, C], TimeSpan.FromSeconds(5), Resolve,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["gw", null, null, "gw", null], names);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var never = new TaskCompletionSource<IPHostEntry>();
        var resolving = NetworkService.ResolveHopNamesAsync([A], TimeSpan.FromSeconds(30), _ => never.Task, cts.Token);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolving.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
