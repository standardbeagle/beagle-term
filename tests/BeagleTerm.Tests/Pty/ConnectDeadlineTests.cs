using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The connect budgets count machine time only: the clock stops while a person is answering and
/// resumes with whatever was left. A password typed at second 16 of a 15s budget is the case.
/// </summary>
[Collection("TimingSensitive")]
public class ConnectDeadlineTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    [Fact]
    public void Expires_WhenNeverSuspended()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(100));

        Assert.True(deadline.Token.WaitHandle.WaitOne(Generous));
        Assert.True(deadline.IsExpired);
    }

    [Fact]
    public async Task Suspended_DoesNotExpire_AndDoesNotAccrueElapsed()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(150));

        using (deadline.Suspend())
        {
            Assert.True(deadline.IsSuspended);
            await Task.Delay(500);
            Assert.False(deadline.IsExpired);
            // The clock stopped almost immediately; what ran before Suspend is all that counts.
            Assert.True(deadline.Elapsed < TimeSpan.FromMilliseconds(150),
                $"elapsed {deadline.Elapsed.TotalMilliseconds}ms should exclude the suspended interval");
        }

        Assert.False(deadline.IsSuspended);
    }

    [Fact]
    public async Task Resume_ContinuesWithTheRemainingBudget()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(300));

        var suspension = deadline.Suspend();
        await Task.Delay(600); // longer than the whole budget — a person taking their time
        suspension.Dispose();

        // Not expired at the moment of resume: nearly all 300ms are still available.
        Assert.False(deadline.IsExpired);
        // ...and the remainder runs out on its own.
        Assert.True(deadline.Token.WaitHandle.WaitOne(Generous));
    }

    [Fact]
    public async Task NestedSuspensions_RestartTheClockOnlyWhenTheOutermostIsReleased()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(150));

        var outer = deadline.Suspend();
        var inner = deadline.Suspend();

        inner.Dispose();
        Assert.True(deadline.IsSuspended);
        await Task.Delay(400);
        Assert.False(deadline.IsExpired);

        outer.Dispose();
        Assert.False(deadline.IsSuspended);
        Assert.True(deadline.Token.WaitHandle.WaitOne(Generous));
    }

    [Fact]
    public void DisposingASuspensionTwice_ReleasesOnce()
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromSeconds(30));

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
        using var deadline = new ConnectDeadline(TimeSpan.Zero);
        Assert.True(deadline.Token.WaitHandle.WaitOne(Generous));

        using (deadline.Suspend())
        {
            Assert.True(deadline.IsExpired);
        }

        Assert.True(deadline.IsExpired);
    }
}
