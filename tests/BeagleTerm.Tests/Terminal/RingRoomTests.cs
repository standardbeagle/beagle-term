using BeagleTerm.PtyHost;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>When the PTY host may read more of a terminal's output (<see cref="RingRoom"/>).</summary>
public class RingRoomTests
{
    private const int Ring = 1000;
    private const int Next = 100;
    private static readonly TimeSpan JustUnder = RingRoom.Longest - TimeSpan.FromMilliseconds(1);
    private readonly FakeTimeProvider _clock = new();
    private readonly RingRoom _room;

    public RingRoomTests() => _room = new RingRoom(_clock, Ring);

    [Fact]
    public void AProgramIsHeldUpForAMinuteAtMost() => Assert.Equal(TimeSpan.FromSeconds(60), RingRoom.Longest);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(900, 0)]
    [InlineData(5900, 5000)]
    public void WithRoomForTheNextRead_NothingWaits(long end, long taken) => Assert.Null(_room.HoldFor(end, taken, Next));

    [Theory]
    [InlineData(901, 0)]
    [InlineData(1000, 0)]
    [InlineData(5901, 5000)]
    public void ARead_ThatWouldGoOverOutputNobodyTook_Waits(long end, long taken) =>
        Assert.Equal(RingRoom.Longest, _room.HoldFor(end, taken, Next));

    [Fact]
    public void TheLimitCountsFromWhenItIsFull_NotFromTheLastLook()
    {
        _clock.Advance(TimeSpan.FromHours(1)); // time with room says nothing
        Assert.Null(_room.HoldFor(900, 0, Next));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(RingRoom.Longest, _room.HoldFor(1000, 0, Next));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromSeconds(40), _room.HoldFor(1000, 0, Next));
        _clock.Advance(JustUnder - TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromMilliseconds(1), _room.HoldFor(1000, 0, Next));
        Assert.False(_room.RanOn);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(_room.HoldFor(1000, 0, Next));
        Assert.True(_room.RanOn);
    }

    [Fact]
    public void OnceItRanOn_ItDoesNotWaitAgain_UntilSomethingIsTaken()
    {
        _room.HoldFor(1000, 0, Next);
        _clock.Advance(RingRoom.Longest);
        Assert.Null(_room.HoldFor(1000, 0, Next));
        Assert.Null(_room.HoldFor(50_000, 0, Next));

        _room.Progress();
        Assert.Equal(RingRoom.Longest, _room.HoldFor(51_000, 50_000, Next));
    }

    [Fact]
    public void OutputTakenBeforeTheLimit_StartsTheMinuteAgain()
    {
        _room.HoldFor(1000, 0, Next);
        _clock.Advance(JustUnder);
        _room.Progress(); // some was taken, not enough for a whole read
        Assert.Equal(RingRoom.Longest, _room.HoldFor(1000, 10, Next));
    }
}
