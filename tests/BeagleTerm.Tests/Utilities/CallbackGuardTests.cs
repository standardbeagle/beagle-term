using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests;

/// <summary><see cref="CallbackGuard"/>: what a callback throws is said, in a bounded way, and goes no further.</summary>
public sealed class CallbackGuardTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _said = [];

    [Fact]
    public void ATimer_WhoseCallbackThrows_SaysSoByName_AndTicksAgain()
    {
        var ticks = 0;
        using var timer = _time.CreateTimer(
            CallbackGuard.ForTimer("test sweep", _said.Add, () => { ticks++; throw new InvalidOperationException("boom"); }, _time),
            null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        for (var i = 0; i < 3; i++) _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(3, ticks);
        var said = Assert.Single(_said);
        Assert.StartsWith("test sweep failed", said);
        Assert.Contains("boom", said);
    }

    [Fact]
    public void ARepeatingFailure_IsSaidAgainLater_WithHowManyWentUnsaid()
    {
        var guard = new CallbackGuard("test sweep", _said.Add, _time);
        void Fail() => guard.Invoke(() => throw new InvalidOperationException("boom"));

        Fail(); Fail(); Fail();
        _time.Advance(CallbackGuard.SayEvery);
        Fail();
        _time.Advance(CallbackGuard.SayEvery);
        Fail();

        Assert.Equal(3, _said.Count);
        Assert.Contains("2 more failures since the last one logged", _said[1]);
        Assert.DoesNotContain("more failures", _said[2]);
    }

    [Fact]
    public void ACancellation_PassesWithoutAWord()
    {
        CallbackGuard.Run("test sweep", _said.Add, () => throw new OperationCanceledException());
        CallbackGuard.Run("test sweep", _said.Add, () => throw new TaskCanceledException());
        Assert.Empty(_said);
    }

    [Fact]
    public void RunningOutOfMemory_IsNotCaught() =>
        Assert.Throws<OutOfMemoryException>(() => CallbackGuard.Run("test sweep", _said.Add, () => throw new OutOfMemoryException()));

    [Fact]
    public void ALogThatThrows_DoesNotEndTheCallbackEither() =>
        CallbackGuard.Run("test sweep", _ => throw new IOException("disk full"), () => throw new InvalidOperationException());
}
