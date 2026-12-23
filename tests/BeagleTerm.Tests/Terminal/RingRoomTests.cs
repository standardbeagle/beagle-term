using BeagleTerm.PtyHost;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>How far the PTY host may read a terminal's output ahead (<see cref="RingRoom"/>).</summary>
public class RingRoomTests
{
    private const int Ring = 1024 * 1024;
    private const int OutputOnly = Ring - RingRoom.InputReserve;
    private const int Want = 64 * 1024;
    private static readonly TimeSpan JustUnder = RingRoom.Longest - TimeSpan.FromMilliseconds(1);
    private readonly FakeTimeProvider _clock = new();
    private readonly RingRoom _room;

    public RingRoomTests() => _room = new RingRoom(_clock, Ring);

    [Fact]
    public void TheNumbers()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), RingRoom.Longest);
        Assert.Equal(8 * 1024, RingRoom.InputAllowance);
        Assert.Equal(256 * 1024, RingRoom.InputReserve);
    }

    [Theory]
    [InlineData(0, 0, Want)]
    [InlineData(Ring - 100, 0, 100)]
    [InlineData(Ring, 0, 0)]
    [InlineData(5000 + Ring - 1, 5000, 1)]
    [InlineData(3 * Ring, 0, 0)] // a holder that wants output from further back
    public void FromAServerThatDoesNotAcknowledge_TheWholeRingIsForOutput(long end, long taken, int may)
    {
        Assert.Equal(may, _room.MayRead(end, taken, acknowledged: false, Want));
        _room.Input(end); // makes no difference there
        Assert.Equal(may, _room.MayRead(end, taken, acknowledged: false, Want));
    }

    [Theory]
    [InlineData(0, 0, Want)]
    [InlineData(OutputOnly - 100, 0, 100)]
    [InlineData(OutputOnly, 0, 0)]
    [InlineData(OutputOnly, 100, 100)]
    [InlineData(Ring, 0, 0)]
    public void OutputAlone_LeavesTheReserve(long end, long taken, int may) =>
        Assert.Equal(may, _room.MayRead(end, taken, acknowledged: true, Want));

    [Fact]
    public void EachInput_LetsTheHostReadALittleFurther_AndNoFurther()
    {
        _room.Input(OutputOnly);
        Assert.Equal(RingRoom.InputAllowance, MayRead(OutputOnly));
        Assert.Equal(100, MayRead(OutputOnly + RingRoom.InputAllowance - 100));
        Assert.Equal(0, MayRead(OutputOnly + RingRoom.InputAllowance));
    }

    [Fact]
    public void InputWhileItIsStillReading_TopsUp_AndDoesNotAdd()
    {
        for (var i = 0; i < 1000; i++) _room.Input(OutputOnly);
        Assert.Equal(RingRoom.InputAllowance, MayRead(OutputOnly));
        _room.Input(OutputOnly + 1000);
        Assert.Equal(RingRoom.InputAllowance, MayRead(OutputOnly + 1000));
    }

    [Fact]
    public void TheReserve_IsFor32Inputs_AndAnAcknowledgementFreesItFirst()
    {
        long end = OutputOnly;
        for (var i = 0; i < 32; i++)
        {
            _room.Input(end);
            end += MayRead(end);
        }
        Assert.Equal(Ring, end);
        _room.Input(end);
        Assert.Equal(0, MayRead(end));

        // Not enough to read output again, but what the last input was waiting for.
        Assert.Equal(RingRoom.InputAllowance, _room.MayRead(end, 10_000, acknowledged: true, Want));
        Assert.Equal(0, _room.MayRead(end + RingRoom.InputAllowance, 10_000, acknowledged: true, Want));
        Assert.Equal(1, _room.MayRead(end, RingRoom.InputReserve + 1, acknowledged: true, want: 1));
    }

    [Theory]
    [InlineData(Ring - 100, 0, 100, true)]
    [InlineData(Ring - 100, 0, 101, false)]
    public void WhatWasRead_IsOnlyKept_WhereNothingUntakenIsWrittenOver(long end, long taken, int read, bool fits) =>
        Assert.Equal(fits, _room.Fits(end, taken, read));

    [Fact]
    public void TheLimitCountsFromWhenItIsHeldUp_NotFromTheLastLook()
    {
        _clock.Advance(TimeSpan.FromHours(1)); // time with room says nothing
        Assert.Equal(RingRoom.Longest, _room.Hold());
        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromSeconds(40), _room.Hold());
        _room.Input(OutputOnly); // input does not lengthen it
        _clock.Advance(JustUnder - TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromMilliseconds(1), _room.Hold());
        Assert.False(_room.RanOn);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(_room.Hold());
        Assert.True(_room.RanOn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnceItRanOn_ItDoesNotWaitAgain_UntilSomethingIsTaken(bool acknowledged)
    {
        _room.Hold();
        _clock.Advance(RingRoom.Longest);
        Assert.Null(_room.Hold());
        Assert.Equal(Want, _room.MayRead(5 * Ring, 0, acknowledged, Want));
        Assert.True(_room.Fits(5 * Ring, 0, Want));

        _room.Progress();
        Assert.Equal(0, _room.MayRead(5 * Ring, 4 * Ring, acknowledged, Want));
        Assert.Equal(RingRoom.Longest, _room.Hold());
    }

    [Fact]
    public void OutputTakenBeforeTheLimit_StartsTheMinuteAgain()
    {
        _room.Hold();
        _clock.Advance(JustUnder);
        _room.Progress();
        Assert.Equal(RingRoom.Longest, _room.Hold());
    }

    private int MayRead(long end) => _room.MayRead(end, 0, acknowledged: true, Want);
}
