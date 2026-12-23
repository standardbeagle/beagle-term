using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>Who reports an exit when the end of the output and the exit event come at the same moment.</summary>
public class PtyExitTrackerTests
{
    /// <summary>
    /// The connection knows its child's code before it raises the event, so the read loop can get there first and the
    /// event land while the loop is still winding up. It then reported the exit itself, too early: keys typed ahead were
    /// taken for read and lost without a word, about one time in fifteen.
    /// </summary>
    [Fact]
    public async Task AnExitEventDuringTheWindingUp_LeavesTheReportToTheReadLoop()
    {
        var tracker = new PtyExitTracker();
        var eventReports = new List<bool>();

        var known = await tracker.OnReadEndedAsync(new EndedPty(4), polls: 1, waitForEvent: true,
            beforeReport: () => eventReports.Add(tracker.OnExitEvent(4, out _)));

        Assert.Equal(4, known);
        Assert.Equal([false], eventReports);
        Assert.True(tracker.OnExitEvent(4, out _));
    }

    [Fact]
    public async Task AnExitNotKnownYet_IsNotWoundUp_AndIsLeftToTheEvent()
    {
        var tracker = new PtyExitTracker();
        var woundUp = false;

        Assert.Null(await tracker.OnReadEndedAsync(new EndedPty(null), polls: 1, waitForEvent: true, () => woundUp = true));

        Assert.False(woundUp);
        Assert.True(tracker.OnExitEvent(0, out _));
    }

    private sealed class EndedPty(int? code) : IPtyConnection
    {
        public Stream ReaderStream { get; } = Stream.Null;
        public Stream WriterStream { get; } = Stream.Null;
        public int Pid => 4242;
        public int ExitCode => code ?? 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited { add { } remove { } }
        public bool WaitForExit(int milliseconds) => code is not null;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }

    /// <summary>The end is found by asking and announced as well: the word of it buys the output that is left no more time.</summary>
    [Fact]
    public void AnEndKnownAlready_IsNotTheFirstWordOfIt()
    {
        var tracker = new PtyExitTracker();

        tracker.OnExitEvent(4, out var found);
        tracker.OnExitEvent(4, out var announced);

        Assert.True(found);
        Assert.False(announced);
    }
}
