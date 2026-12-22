using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The sweep removes a named instance's install only when no daemon of it runs, and looks for that daemon's pid file.
/// It had a copy of the rule for the directory's name, so it looked where the daemon was not.
/// </summary>
[Collection("LocalServerDiscoveryNamespace")]
public sealed class InstanceSweepLegacyDirTests : IDisposable
{
    private readonly PrivateTempNamespace _ns = new();

    public void Dispose() => _ns.Dispose();

    [Fact]
    public void ItLooksWhereThisBuildBinds_AndWhereAnEarlierOneDidUnderAnExportedUid()
    {
        Environment.SetEnvironmentVariable("UID", "4242");
        var bound = SocketPathBuilder.CandidateDirectories(
            SocketPathBuilder.CurrentInputs(PathSettings.Current) with { Instance = "old" });

        var looked = InstanceDirSweeper.SocketDirectoriesFor("old").ToList();

        Assert.All(bound, d => Assert.Contains(d, looked));
        Assert.Contains(Path.Combine(_ns.Temp, "beagle-term-4242-old"), looked);
    }
}
