using BeagleTerm.Pty.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The connect budgets count machine time only: the clock stops while a person is answering and
/// resumes with whatever was left. A password typed at second 16 of a 15s budget is the case.
///
/// <para>
/// Driven on a <see cref="FakeTimeProvider"/> (the deadline's clock and its cancellation timer
/// are both the provider's), so each claim is exact — "not expired one tick before the
/// remainder, expired at it" — where the real-clock version could only bound elapsed time loosely
/// and had to run in the serial TimingSensitive collection.
/// </para>
/// </summary>
public class ConnectDeadlineTests
{
    private readonly FakeTimeProvider _clock = new();
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void Expires_WhenNeverSuspended()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(100), _clock);

        _clock.Advance(TimeSpan.FromMilliseconds(100) - Tick);
        Assert.False(deadline.IsExpired);
        _clock.Advance(Tick);
        Assert.True(deadline.IsExpired);
        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public void Suspended_DoesNotExpire_AndDoesNotAccrueElapsed()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(150), _clock);
        _clock.Advance(TimeSpan.FromMilliseconds(40));

        using (deadline.Suspend())
        {
            Assert.True(deadline.IsSuspended);
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.False(deadline.IsExpired);
            // The clock stopped at Suspend; what ran before it is all that counts.
            Assert.Equal(TimeSpan.FromMilliseconds(40), deadline.Elapsed);
        }

        Assert.False(deadline.IsSuspended);
        Assert.Equal(TimeSpan.FromMilliseconds(40), deadline.Elapsed);
    }

    [Fact]
    public void Resume_ContinuesWithTheRemainingBudget()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(300), _clock);
        _clock.Advance(TimeSpan.FromMilliseconds(100));

        var suspension = deadline.Suspend();
        _clock.Advance(TimeSpan.FromMilliseconds(600)); // longer than the whole budget — a person taking their time
        suspension.Dispose();

        // Not expired at the moment of resume, and exactly the 200ms that were left remain.
        Assert.False(deadline.IsExpired);
        _clock.Advance(TimeSpan.FromMilliseconds(200) - Tick);
        Assert.False(deadline.IsExpired);
        _clock.Advance(Tick);
        Assert.True(deadline.IsExpired);
    }

    [Fact]
    public void NestedSuspensions_RestartTheClockOnlyWhenTheOutermostIsReleased()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(150), _clock);

        var outer = deadline.Suspend();
        var inner = deadline.Suspend();

        inner.Dispose();
        Assert.True(deadline.IsSuspended);
        _clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.False(deadline.IsExpired);

        outer.Dispose();
        Assert.False(deadline.IsSuspended);
        _clock.Advance(TimeSpan.FromMilliseconds(150) - Tick);
        Assert.False(deadline.IsExpired);
        _clock.Advance(Tick);
        Assert.True(deadline.IsExpired);
    }

    [Fact]
    public void DisposingASuspensionTwice_ReleasesOnce()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromSeconds(30), _clock);

        var outer = deadline.Suspend();
        var inner = deadline.Suspend();
        inner.Dispose();
        inner.Dispose(); // must not release the outer suspension

        Assert.True(deadline.IsSuspended);
        outer.Dispose();
        Assert.False(deadline.IsSuspended);
    }

    [Fact]
    public void AnExpiredDeadline_StaysExpired_ThroughSuspendAndResume()
    {
        using var deadline = new ConnectDeadline(TimeSpan.Zero, _clock);
        Assert.True(deadline.Token.WaitHandle.WaitOne(TestTimeouts.Hang));

        using (deadline.Suspend())
        {
            Assert.True(deadline.IsExpired);
        }

        Assert.True(deadline.IsExpired);
    }

    /// <summary>The default clock is the real one: a deadline still expires with nothing driving it.</summary>
    [Fact]
    public void WithTheSystemClock_ExpiresOnItsOwn()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(20));

        Assert.True(deadline.Token.WaitHandle.WaitOne(TestTimeouts.Hang));
        Assert.True(deadline.IsExpired);
    }
}
