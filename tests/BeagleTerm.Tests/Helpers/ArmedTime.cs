using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// Fake time that says how many timers were armed, so a test moves it only when a delay is waiting on it. A loop that
/// reads the clock and then starts a delay does both on the thread pool: time moved in between is not in the delay,
/// which then ends too late for the test, and no pause in the test rules that out.
/// </summary>
internal sealed class ArmedTime : FakeTimeProvider
{
    private int _armed;
    public int Armed => Volatile.Read(ref _armed);

    /// <summary>Runs just before a timer starts, with its number (the first is 1): what happens in that gap.</summary>
    public Action<int>? BeforeArming { get; set; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        BeforeArming?.Invoke(Armed + 1);
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _armed);
        return timer;
    }

    /// <summary>Waits until <paramref name="count"/> timers have been armed.</summary>
    public async Task UntilArmedAsync(int count)
    {
        using var hang = TestTimeouts.HangToken();
        while (Armed < count) await Task.Delay(10, hang.Token);
    }
}
