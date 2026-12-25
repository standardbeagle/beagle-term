using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// The test host runs with a compact heap (System.GC.ConserveMemory in BeagleTerm.Tests.csproj), which lowers what a
/// test run needs by about a fifth. Asked of the running host, so a setting that never reaches it fails here.
/// </summary>
public sealed class TestHostGcSettingsTests
{
    [Fact]
    public void TheTestHost_IsStartedWithACompactHeap() =>
        Assert.Equal("7", AppContext.GetData("System.GC.ConserveMemory")?.ToString());
}
