using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>A start that is no longer waited for goes on; asking again must not make it two.</summary>
public sealed class AddonStartsTests
{
    private readonly AddonStarts _starts = new();
    private readonly TaskCompletionSource<string> _slow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _live = [];
    private int _started;

    private Task<string> RunAsync(TimeSpan wait) => _starts.RunAsync("addon:a", () =>
    {
        _started++;
        return _started == 1 ? _slow.Task : Task.FromResult("p" + _started);
    }, _live.Contains, wait, CancellationToken.None);

    private async Task GiveUpAsync() => await Assert.ThrowsAsync<AddonStartDeferred>(() => RunAsync(TimeSpan.Zero));

    [Fact]
    public async Task Asking_again_waits_for_the_start_that_is_still_going_on()
    {
        await GiveUpAsync();
        await GiveUpAsync();
        var again = RunAsync(TestTimeouts.Hang);
        _slow.SetResult("p1");
        Assert.Equal("p1", await again);
        Assert.Equal(1, _started);
    }

    [Theory]
    [InlineData(true, "p1")]
    [InlineData(false, "p2")]
    public async Task A_late_copy_is_the_answer_only_while_it_runs(bool lives, string expected)
    {
        await GiveUpAsync();
        if (lives) _live.Add("p1");
        _slow.SetResult("p1");
        Assert.Equal(expected, await RunAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task A_late_copy_that_may_run_only_once_is_the_answer_also_when_it_has_ended()
    {
        await GiveUpAsync();
        _slow.SetResult("p1");
        Assert.Equal("p1", await _starts.RunAsync("addon:a", () => Task.FromResult("again"), _live.Contains, TestTimeouts.Hang, CancellationToken.None, once: true));
    }

    [Fact]
    public async Task A_late_failure_is_forgotten()
    {
        await GiveUpAsync();
        _slow.SetException(new InvalidOperationException("no folder"));
        Assert.Equal("p2", await RunAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task A_late_doubt_is_told_and_a_start_asked_for_after_it_is_a_new_one()
    {
        await GiveUpAsync();
        _slow.SetException(new StartUnsureException("It may be running."));
        await Assert.ThrowsAsync<StartUnsureException>(() => RunAsync(TestTimeouts.Hang));
        Assert.Equal(1, _started);
        Assert.Equal("p2", await RunAsync(TestTimeouts.Hang));
    }
}
