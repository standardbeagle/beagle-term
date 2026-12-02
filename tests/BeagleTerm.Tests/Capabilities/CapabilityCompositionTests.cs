using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public class CapabilityCompositionTests
{
    [Fact]
    public async Task Create_RegistersEachDispatchedCapabilityExactlyOnce()
    {
        using var composition = CapabilityComposition.Create();

        var response = await composition.Catalog.ListAsync(CancellationToken.None);

        Assert.Equal(7, response.Capabilities.Count);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.Http);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.CodeIntel);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.Paste);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.ProcessInfo);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.FileTree);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.Git);
        Assert.Single(response.Capabilities, capability => capability.Id == CapabilityIds.Database);
        Assert.IsType<CapabilitiesRpcHandler>(composition.Capabilities);
        Assert.IsType<FileTreeRpcHandler>(composition.FileTree);
        Assert.IsType<GitRpcHandler>(composition.Git);
        Assert.IsType<DbRpcHandler>(composition.Db);
        Assert.IsType<ProcessInfoRpcHandler>(composition.ProcessInfo);
        Assert.IsType<BeagleTerm.SessionServer.Capabilities.Http.HttpClientRpcHandler>(composition.Http);
        Assert.IsType<BeagleTerm.SessionServer.Capabilities.CodeIntel.CodeIntelRpcHandler>(composition.CodeIntel);
    }
}
