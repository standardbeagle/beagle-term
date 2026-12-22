using Xunit;

namespace BeagleTerm.Tests.Hygiene;

public class TestThreadsTests
{
    [Theory]
    [InlineData(1, 2, 4)]      // 0.5x of a 2-core booking: the case that ran the Windows gate on one thread
    [InlineData(2, 4, 4)]
    [InlineData(3, 6, 4)]
    [InlineData(8, 16, 8)]     // above the floor: unchanged
    [InlineData(null, 2, 4)]   // xUnit's default is the processor count
    [InlineData(0, 12, 12)]
    public void RaisesTheCountToTheFloor_AndNeverLowersIt(int? configured, int processors, int expected) =>
        Assert.Equal(expected, TestThreads.Resolve(configured, processors, floorOverride: null));

    [Fact]
    public void Unlimited_StaysUnlimited() => Assert.Equal(-1, TestThreads.Resolve(-1, 2, null));

    [Theory]
    [InlineData("1", 1)]       // the diagnosis switch: the old count back
    [InlineData("6", 6)]
    [InlineData("zero", 4)]    // unreadable: the default floor
    [InlineData("-3", 4)]
    public void TheEnvironmentSetsTheFloor(string value, int expected) =>
        Assert.Equal(expected, TestThreads.Resolve(1, 2, value));
}
