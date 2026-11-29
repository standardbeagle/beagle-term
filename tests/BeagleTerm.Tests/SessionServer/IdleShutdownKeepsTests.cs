using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Idle self-shutdown keeps what the abandonment sweep keeps. A detached user shell (a PowerShell tab
/// whose window went away) is idle — no process, no command — but its runspace is state nothing can
/// rebuild, and the sweep keeps it until it is shut down. The idle check only counted live work, so an
/// idle daemon exited and took every such shell with it.
/// </summary>
public class IdleShutdownKeepsTests
{
    [Theory]
    [InlineData(false, false, false, false)] // a manager nobody owns, doing nothing: idle
    [InlineData(true, false, false, true)]   // a user's shell, idle: kept
    [InlineData(true, true, false, false)]   // a user's shell its owner already stopped: not kept for itself
    [InlineData(false, false, true, true)]   // live work: always kept
    [InlineData(true, true, true, true)]     // stopped shell with a live process left: the work keeps it
    public void IdleKeeps_AUserShellAndAnyLiveWork(bool userOwned, bool releaseWhenIdle, bool hasLiveWork, bool kept)
    {
        Assert.Equal(kept, BeagleTerm.SessionServer.SessionServer.IdleKeeps(userOwned, releaseWhenIdle, hasLiveWork) is not null);
    }
}
