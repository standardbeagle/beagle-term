using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Messaging;

/// <summary>tmux <c>wait-for</c> semantics, which the fake tmux used to answer as a no-op.</summary>
public class WaitChannelsTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task ASignalWithNobodyWaiting_IsKeptForTheNextWait()
    {
        var ch = new WaitChannels();
        Assert.Equal(WaitChannels.Outcome.Ok, ch.Signal("done"));
        Assert.Equal(WaitChannels.Outcome.Ok, await ch.WaitAsync("done", Long, CancellationToken.None).WaitAsync(Bound));
        // Consumed: the next wait waits.
        Assert.Equal(WaitChannels.Outcome.TimedOut,
            await ch.WaitAsync("done", TimeSpan.FromMilliseconds(20), CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(0, ch.Count);
    }

    [Fact]
    public async Task ASignal_WakesEveryWaiter()
    {
        var ch = new WaitChannels();
        var a = ch.WaitAsync("go", Long, CancellationToken.None);
        var b = ch.WaitAsync("go", Long, CancellationToken.None);
        Assert.False(a.IsCompleted || b.IsCompleted);
        ch.Signal("go");
        Assert.Equal([WaitChannels.Outcome.Ok, WaitChannels.Outcome.Ok], await Task.WhenAll(a, b).WaitAsync(Bound));
        Assert.Equal(0, ch.Count);
    }

    [Fact]
    public async Task ACancelledWait_LeavesNothingBehind()
    {
        var ch = new WaitChannels();
        using var cts = new CancellationTokenSource();
        var waiting = ch.WaitAsync("x", Long, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(0, ch.Count);
    }

    [Fact]
    public async Task ALock_IsHandedToWaitersInOrder()
    {
        var ch = new WaitChannels();
        Assert.Equal(WaitChannels.Outcome.Ok, await ch.LockAsync("l", Long, CancellationToken.None).WaitAsync(Bound));
        var second = ch.LockAsync("l", Long, CancellationToken.None);
        var third = ch.LockAsync("l", Long, CancellationToken.None);
        Assert.False(second.IsCompleted);

        Assert.Equal(WaitChannels.Outcome.Ok, ch.Unlock("l"));
        Assert.Equal(WaitChannels.Outcome.Ok, await second.WaitAsync(Bound));
        Assert.False(third.IsCompleted);
        Assert.Equal(WaitChannels.Outcome.Ok, ch.Unlock("l"));
        Assert.Equal(WaitChannels.Outcome.Ok, await third.WaitAsync(Bound));
        Assert.Equal(WaitChannels.Outcome.Ok, ch.Unlock("l"));
        Assert.Equal(WaitChannels.Outcome.NotLocked, ch.Unlock("l"));
        Assert.Equal(0, ch.Count);
    }

    [Fact]
    public async Task ALockWaitThatTimesOut_GivesUpItsPlace()
    {
        var ch = new WaitChannels();
        await ch.LockAsync("l", Long, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(WaitChannels.Outcome.TimedOut,
            await ch.LockAsync("l", TimeSpan.FromMilliseconds(20), CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(WaitChannels.Outcome.Ok, ch.Unlock("l"));
        Assert.Equal(0, ch.Count);
    }

    [Fact]
    public void TheNumberOfChannelsIsBounded()
    {
        var ch = new WaitChannels();
        for (var i = 0; i < WaitChannels.MaxChannels; i++) Assert.Equal(WaitChannels.Outcome.Ok, ch.Signal("c" + i));
        Assert.Equal(WaitChannels.Outcome.TooMany, ch.Signal("one-more"));
    }

    [Theory]
    [InlineData("build-done", true)]
    [InlineData("team:a.b_c", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("new\nline", false)]
    public void ChannelNames(string name, bool valid) => Assert.Equal(valid, WaitChannels.IsValidName(name));

    [Fact]
    public void AChannelNameHasALengthLimit() =>
        Assert.False(WaitChannels.IsValidName(new string('a', WaitChannels.MaxNameChars + 1)));
}
