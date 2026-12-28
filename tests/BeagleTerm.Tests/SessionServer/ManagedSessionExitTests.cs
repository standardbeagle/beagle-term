using System.Reflection;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>session.*</c> terminals learn and report their exit exactly as <c>process.*</c> ones do
/// (<see cref="PtyExitTracker"/>). <see cref="ManagedSession"/> kept its own copy of the exit
/// logic, without either of the two fixes <see cref="ManagedProcess"/> had received.
/// </summary>
public class ManagedSessionExitTests
{
    /// <summary>
    /// The connection raised its exit before the session subscribed, so the event never arrives.
    /// The session waited out its 5s poll and then reported a made-up 0 for <c>exit 4</c>.
    /// </summary>
    [Fact]
    public async Task AnExitRaisedBeforeSubscribing_ReportsTheConnectionsRealCode()
    {
        var pty = new FakePty { Exited = true, Code = 4 };
        // A poll long enough that waiting it out could never pass for an answer.
        using var session = new ManagedSession("s-early", "sh", "sh", "/", pty) { ExitWaitPolls = 1000 };
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += (_, code) => reported.TrySetResult(code);

        session.StartReading();

        Assert.Equal(4, await reported.Task.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(4, session.ExitCode);
        Assert.NotNull(session.ExitedAt);
    }

    /// <summary>The same on Windows, where the output does not end with the program: the exit was never reported.</summary>
    [Fact]
    public async Task AnExitRaisedBeforeSubscribing_IsReported_WhenTheOutputNeverEnds()
    {
        var pty = new FakePty { Exited = true, Code = 4, ReaderStream = new NeverEndingStream() };
        using var session = new ManagedSession("s-early-open", "cmd", "cmd", "/", pty);
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += (_, code) => reported.TrySetResult(code);

        session.StartReading();

        Assert.Equal(4, await reported.Task.WaitAsync(TestTimeouts.Hang));
        Assert.NotNull(session.ExitedAt);
    }

    /// <summary>
    /// The code is known and the last output still on its way: a window that asks now is told "running", because "ended"
    /// would come without the code and read as a success.
    /// </summary>
    [Fact]
    public void UntilTheExitIsReported_TheSessionIsSaidToRun()
    {
        var pty = new FakePty { ReaderStream = new NeverEndingStream() };
        using var session = new ManagedSession("s-ending", "cmd", "cmd", "/", pty) { DrainClock = new FakeTimeProvider() };
        session.StartReading();
        Assert.True(session.EndNotReported);

        pty.ExitNow(4);

        Assert.False(session.IsRunning);
        Assert.True(session.EndNotReported);
        Assert.Null(session.ExitCode);
    }

    /// <summary>A live upgrade that is called off reads on: an end nobody told of meanwhile is asked for again.</summary>
    [Fact]
    public async Task AnExitMissedWhileFrozen_IsReportedAfterTheThaw()
    {
        var pty = new FakePty { Code = 4, ReaderStream = new NeverEndingStream(), SupportsCancellableRead = true };
        using var session = new ManagedSession("s-frozen", "cmd", "cmd", "/", pty);
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += (_, code) => reported.TrySetResult(code);
        session.StartReading();
        Assert.True(await session.FreezeAsync(TestTimeouts.Hang), "the read did not stop");

        pty.Exited = true;
        await session.ThawAsync();

        Assert.Equal(4, await reported.Task.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>
    /// The program was collected just as its terminal is packed for a live upgrade, and its exit event is still on its way.
    /// There is no pidfd to hand on then, so without the code the new daemon could only say "unknown".
    /// </summary>
    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, null)] // the new daemon asks the pidfd; nothing is waited for here
    public async Task AnExitNotHeardYet_IsHandedOverWithItsCode_WhenNobodyElseCanBeAsked(bool nobodyToAsk, int? handed)
    {
        var pty = new FakePty { Code = 4, ReaderStream = new NeverEndingStream(), SupportsCancellableRead = true };
        using var session = new ManagedSession("s-packed", "sh", "sh", "/", pty);
        session.StartReading();
        Assert.True(await session.FreezeAsync(TestTimeouts.Hang), "the read did not stop");

        pty.Exited = true;

        Assert.Equal(handed, session.ExitCodeToHand(nobodyToAsk));
    }

    /// <summary>
    /// Output reached EOF while the child lived on, and the child exited later. Only the read loop
    /// ever reported, and it had ended with nothing to report — so no <c>session.exited</c>, no
    /// <c>ExitedAt</c>, and a session the reaper never collects.
    /// </summary>
    [Fact]
    public async Task AnExitAfterTheReadLoopEnded_IsReported_Once()
    {
        var pty = new FakePty();
        using var session = new ManagedSession("s-late", "sh", "sh", "/", pty) { ExitWaitPolls = 1 };
        var reports = 0;
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += (_, code) =>
        {
            Interlocked.Increment(ref reports);
            reported.TrySetResult(code);
        };

        session.StartReading();
        // The read loop hits EOF, polls once, and ends knowing nothing.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!session.ReadEnded)
        {
            Assert.True(DateTime.UtcNow < deadline, "the read loop never ended");
            await Task.Delay(20);
        }
        Assert.False(reported.Task.IsCompleted);
        Assert.Null(session.ExitedAt);

        pty.ExitNow(9);

        Assert.Equal(9, await reported.Task.WaitAsync(TestTimeouts.Hang));
        Assert.NotNull(session.ExitedAt);
        Assert.False(session.IsRunning);
        pty.ExitNow(9); // a duplicate event changes nothing
        Assert.Equal(1, Volatile.Read(ref reports));
    }

    /// <summary>Output at EOF at once, unless the test gives another; the child has exited (or not) as the test says.</summary>
    private sealed class FakePty : IPtyConnection
    {
        public volatile bool Exited;
        public int Code;

        public Stream ReaderStream { get; init; } = Stream.Null;
        public bool SupportsCancellableRead { get; init; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4245;
        public int ExitCode => Code;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => Exited;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }

        public void ExitNow(int code)
        {
            Code = code;
            Exited = true;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!);
        }
    }
}
