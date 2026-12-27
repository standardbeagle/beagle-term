using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>The wait for a terminal's read loop to end, with a clock the test holds (<see cref="ReadLoopStop"/>).</summary>
public sealed class ReadLoopStopTests
{
    [Theory]
    [InlineData(1, true)] // the machine stood still: the first part was over before the loop had run
    [InlineData(ReadLoopStop.Looks - 1, true)]
    [InlineData(int.MaxValue, false)] // it does not end
    public async Task ALoopThatEndsAfterSomePartsOfTheWait_HasStopped(int partsBefore, bool stopped)
    {
        var loop = new TaskCompletionSource();
        var waited = new List<TimeSpan>();

        var ended = await ReadLoopStop.WithinAsync(loop.Task, TimeSpan.FromSeconds(2), part =>
        {
            if (waited.Count == partsBefore) loop.SetResult();
            waited.Add(part);
            return Task.CompletedTask;
        });

        Assert.Equal(stopped, ended);
        Assert.True(waited.Aggregate(TimeSpan.Zero, (sum, part) => sum + part) <= TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ALoopThatHasEnded_IsNotWaitedFor() =>
        Assert.True(await ReadLoopStop.WithinAsync(Task.CompletedTask, TimeSpan.FromSeconds(2), _ => throw new InvalidOperationException("waited")));
}
