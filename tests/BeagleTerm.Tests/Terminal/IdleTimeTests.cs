using BeagleTerm.PtyHost;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>When a PTY host that nobody uses exits (<see cref="IdleTime"/>).</summary>
public class IdleTimeTests
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(2);
    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void ItIsOver_OnceNothingWasThereForThatLong()
    {
        var idle = new IdleTime(_clock, Longest);
        _clock.Advance(Longest - TimeSpan.FromMilliseconds(1));
        Assert.False(idle.IsOver(inUse: false));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(idle.IsOver(inUse: false));
    }

    [Fact]
    public void ItCountsFromTheLastLookThatFoundItInUse()
    {
        var idle = new IdleTime(_clock, Longest);
        _clock.Advance(10 * Longest);
        Assert.False(idle.IsOver(inUse: true));
        _clock.Advance(Longest - TimeSpan.FromMilliseconds(1));
        Assert.False(idle.IsOver(inUse: false));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(idle.IsOver(inUse: false));
    }

    /// <summary>What dropped a connect: session servers that came and went between the looks, and no look ever saw one.</summary>
    [Fact]
    public void ItIsNotOver_WhileSessionServersComeAndGoBetweenTheLooks()
    {
        var idle = new IdleTime(_clock, Longest);
        for (var look = 0; look < 10; look++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            idle.Used();
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.False(idle.IsOver(inUse: false));
        }
    }
}
