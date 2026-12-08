using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The pure half of a live upgrade's exit rule: a donor that handed its terminals on stops even when its requester
/// cannot be answered, and a refused upgrade never stops.
/// </summary>
public sealed class LiveUpgradeDonorExitTests
{
    [Fact]
    public async Task AnUpgradedDonor_StopsEvenWhenTheRequesterWentBeforeItsReply()
    {
        var stopped = false;
        await Daemon.ReplyThenStopAsync(() => Task.FromException(new OperationCanceledException()), upgraded: true,
            () => stopped = true);
        Assert.True(stopped);
    }

    [Fact]
    public async Task AnUpgradedDonor_StopsAfterItsReply()
    {
        var order = new List<string>();
        await Daemon.ReplyThenStopAsync(() => { order.Add("reply"); return Task.CompletedTask; }, upgraded: true,
            () => order.Add("stop"));
        Assert.Equal(["reply", "stop"], order);
    }

    [Fact]
    public async Task ARefusedUpgrade_NeverStops_AndAFailedReplyIsNotSwallowed()
    {
        var stopped = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Daemon.ReplyThenStopAsync(
            () => Task.FromException(new OperationCanceledException()), upgraded: false, () => stopped = true));
        Assert.False(stopped);
    }
}
