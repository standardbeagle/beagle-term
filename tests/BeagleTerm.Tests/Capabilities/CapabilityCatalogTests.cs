using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Phase 1 DoD: with no feature handlers registered the catalog advertises nothing
/// (capabilities.list == []), and a registered handler's precondition probe drives its
/// advertised availability.
/// </summary>
public class CapabilityCatalogTests
{
    [Fact]
    public async Task EmptyCatalog_ListsNoCapabilities()
    {
        var catalog = new CapabilityCatalog();

        var response = await catalog.ListAsync(CancellationToken.None);

        Assert.Empty(response.Capabilities);
    }

    [Fact]
    public async Task RegisteredHandler_AdvertisesIdVersionAndProbedAvailability()
    {
        var catalog = new CapabilityCatalog();
        catalog.Register(new FakeCapabilityHandler("alpha", version: 4, available: true));
        catalog.Register(new FakeCapabilityHandler("beta", version: 1, available: false));

        var response = await catalog.ListAsync(CancellationToken.None);

        Assert.Equal(2, response.Capabilities.Count);

        var alpha = Assert.Single(response.Capabilities, c => c.Id == "alpha");
        Assert.Equal(4, alpha.Version);
        Assert.True(alpha.Available);

        var beta = Assert.Single(response.Capabilities, c => c.Id == "beta");
        Assert.Equal(1, beta.Version);
        Assert.False(beta.Available);
    }

    [Fact]
    public async Task HandlerWhoseProbeThrows_IsAdvertisedUnavailable()
    {
        var catalog = new CapabilityCatalog();
        catalog.Register(new ThrowingCapabilityHandler("gamma"));

        var response = await catalog.ListAsync(CancellationToken.None);

        var gamma = Assert.Single(response.Capabilities);
        Assert.Equal("gamma", gamma.Id);
        Assert.False(gamma.Available);
    }

    [Fact]
    public async Task HandlerProbeCancelled_PropagatesOperationCanceled()
    {
        var catalog = new CapabilityCatalog();
        // A handler whose probe respects cancellation. ListAsync must let the
        // OperationCanceledException propagate rather than swallowing it into a stale
        // all-false list (the general catch maps other exceptions to available=false).
        catalog.Register(new CancelRespectingCapabilityHandler("delta"));
        // "alpha" is load-bearing: if ListAsync swallowed the OCE it would keep probing,
        // advertise alpha=true, and return a list — making ThrowsAnyAsync fail. So the test
        // proves cancellation aborts iteration rather than falling through to available=false.
        catalog.Register(new FakeCapabilityHandler("alpha", version: 1, available: true));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.ListAsync(cts.Token));
    }

    [Fact]
    public async Task GitHandler_IsCataloguedExactlyOnceWithVersionAndProbeResult()
    {
        var catalog = new CapabilityCatalog();
        catalog.Register(new GitRpcHandler(new GitService(
            (_, _, _, _) => Task.FromResult(("git version 2.51.0", "", 0)))));

        var response = await catalog.ListAsync(CancellationToken.None);

        var git = Assert.Single(response.Capabilities);
        Assert.Equal(CapabilityIds.Git, git.Id);
        Assert.Equal(1, git.Version);
        Assert.True(git.Available);
    }

    private sealed class FakeCapabilityHandler : ICapabilityHandler
    {
        private readonly bool _available;

        public FakeCapabilityHandler(string id, int version, bool available)
        {
            CapabilityId = id;
            Version = version;
            _available = available;
        }

        public string CapabilityId { get; }
        public int Version { get; }
        public CapabilityDetails? Details => null;

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_available);

        public Task HandleAsync(string method, ServerClient client, JsonRpcRequest request,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ThrowingCapabilityHandler : ICapabilityHandler
    {
        public ThrowingCapabilityHandler(string id) => CapabilityId = id;

        public string CapabilityId { get; }
        public int Version => 1;
        public CapabilityDetails? Details => null;

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("probe failed");

        public Task HandleAsync(string method, ServerClient client, JsonRpcRequest request,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CancelRespectingCapabilityHandler : ICapabilityHandler
    {
        public CancelRespectingCapabilityHandler(string id) => CapabilityId = id;

        public string CapabilityId { get; }
        public int Version => 1;
        public CapabilityDetails? Details => null;

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }

        public Task HandleAsync(string method, ServerClient client, JsonRpcRequest request,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
