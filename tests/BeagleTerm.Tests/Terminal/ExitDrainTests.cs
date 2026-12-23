using BeagleTerm.PtyHost;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// When a program's output is all read (<see cref="ExitDrain"/>): only the time the terminal had nothing to give counts,
/// never the time since the exit.
/// </summary>
public class ExitDrainTests
{
    private readonly FakeTimeProvider _clock = new();
    private static readonly TimeSpan JustUnderQuiet = ExitDrain.Quiet - TimeSpan.FromMilliseconds(1);

    private ExitDrain New(bool mayFlood = true) => new(_clock, mayFlood);

    private static ValueTask<int> Bytes(ExitDrain drain, int n) => drain.ReadAsync(_ => new(n), CancellationToken.None);

    /// <summary>A read of a terminal that has nothing to give until the test says so.</summary>
    private static (Task<int> Read, TaskCompletionSource<int> Terminal) Wait(ExitDrain drain, CancellationToken caller = default)
    {
        var terminal = new TaskCompletionSource<int>();
        return (drain.ReadAsync(ct => new(terminal.Task.WaitAsync(ct)), caller).AsTask(), terminal);
    }

    private static Task EndsAsync(Task<int> read) =>
        Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TestTimeouts.Hang));

    [Fact]
    public void WhileTheProgramRuns_ASilentTerminalIsWaitedForWithoutLimit()
    {
        using var drain = New();
        var (read, _) = Wait(drain);

        _clock.Advance(TimeSpan.FromHours(3));

        Assert.False(read.IsCompleted);
    }

    [Fact]
    public async Task OnceTheProgramHasEnded_SilenceEndsTheOutput()
    {
        using var drain = New();
        var (read, _) = Wait(drain);
        _clock.Advance(TimeSpan.FromHours(1)); // silence before the end says nothing

        drain.Known();
        _clock.Advance(JustUnderQuiet);
        Assert.False(read.IsCompleted);
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        await EndsAsync(read);
    }

    /// <summary>The window is slow: the reader comes back for the next chunk long after the exit, and it is still read.</summary>
    [Fact]
    public async Task TimeTheReaderSpendsAwayFromTheTerminal_CostsNothing()
    {
        using var drain = New();
        drain.Known();

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(1000, await Bytes(drain, 1000));
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var (read, _) = Wait(drain);
        _clock.Advance(JustUnderQuiet);
        Assert.False(read.IsCompleted);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await EndsAsync(read);
    }

    [Fact]
    public async Task EveryByteStartsTheSilenceAgain_UpToTheTotalWait()
    {
        using var drain = New();
        drain.Known();
        // A child left behind that writes a little just in time, again and again.
        var spent = TimeSpan.Zero;
        while (spent + JustUnderQuiet < ExitDrain.EmptyLimit)
        {
            var (read, terminal) = Wait(drain);
            _clock.Advance(JustUnderQuiet);
            Assert.False(read.IsCompleted);
            terminal.SetResult(1);
            Assert.Equal(1, await read.WaitAsync(TestTimeouts.Hang));
            spent += JustUnderQuiet;
        }

        var (last, _) = Wait(drain);
        _clock.Advance(ExitDrain.EmptyLimit - spent);

        await EndsAsync(last);
        await EndsAsync(Bytes(drain, 1).AsTask());
    }

    [Fact]
    public async Task ATerminalSomethingStillWritesTo_IsReadUpToAnAmount()
    {
        using var drain = New();
        drain.Known();
        Assert.Equal((int)ExitDrain.MaxAfterExit, await Bytes(drain, (int)ExitDrain.MaxAfterExit));
        Assert.Equal(1, await Bytes(drain, 1));

        await EndsAsync(Bytes(drain, 1).AsTask());
    }

    [Fact]
    public async Task OutputCollectedBefore_IsReadToItsEnd_HoweverMuch()
    {
        using var drain = New(mayFlood: false);
        drain.Known();

        for (var i = 0; i < 10; i++)
            Assert.Equal((int)ExitDrain.MaxAfterExit, await Bytes(drain, (int)ExitDrain.MaxAfterExit));
    }

    [Fact]
    public async Task BeingToldTwice_DoesNotStartTheSilenceAgain()
    {
        using var drain = New();
        var (read, _) = Wait(drain);
        drain.Known();
        _clock.Advance(JustUnderQuiet);

        drain.Known();
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        await EndsAsync(read);
    }

    [Fact]
    public async Task TheCaller_CanGiveUp_AndReadOnUnderAnotherToken()
    {
        using var drain = New();
        using var frozen = new CancellationTokenSource();
        var (read, _) = Wait(drain, frozen.Token);
        frozen.Cancel();
        await EndsAsync(read);

        Assert.Equal(7, await Bytes(drain, 7));
    }

    [Fact]
    public void AfterItsEnd_NewsOfTheExit_IsHarmless()
    {
        var drain = New();
        drain.Dispose();
        drain.Known();
        drain.Dispose();
    }
}
