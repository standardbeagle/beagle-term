using System.Collections.Concurrent;
using System.Reflection;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Reaping of exited PTY sessions (the <c>session.*</c> id-space) from the server's session map.
///
/// <c>SessionServer.SweepExitedProcesses</c> reaped exited <see cref="ManagedProcess"/>es but never
/// a <see cref="ManagedSession"/>: the only removal path for one was <c>session.close</c>, so a
/// shell that exited on its own stayed in <c>_sessions</c> — PTY master fd open, screen and ring
/// retained — for the daemon's lifetime. Same retention contract as the process reap: an exited
/// session is kept for the TTL so a reattaching GUI still learns the exit code, and only then
/// disposed.
/// </summary>
public class ExitedSessionReapTests
{
    [Fact]
    public async Task Reap_RemovesAndDisposesSessionsExitedBeforeCutoff_AndKeepsRunningOnes()
    {
        var sessions = new ConcurrentDictionary<string, ManagedSession>();
        var (gonePty, gone) = AddSession(sessions, "gone");
        var (runningPty, _) = AddSession(sessions, "running", keepRunning: true);

        await ExitAsync(gonePty, gone, exitCode: 7);

        // A cutoff in the future: anything exited is "old enough", anything running is untouchable.
        var reaped = SessionRpcHandler.ReapExitedSessions(
            sessions, cutoff: DateTime.UtcNow + TimeSpan.FromDays(1));

        Assert.Equal(1, reaped);
        Assert.False(sessions.ContainsKey("gone"));
        Assert.True(sessions.ContainsKey("running"));

        // The reap must release the OS resource, not merely drop the reference.
        Assert.True(gonePty.Disposed);
        Assert.False(runningPty.Disposed);

        sessions["running"].Dispose();
    }

    /// <summary>
    /// A detached session whose shell is still running is never swept, however old the cutoff:
    /// detach releases ownership, it does not end the work ("ownership is not lifetime").
    /// </summary>
    [Fact]
    public void Reap_NeverTakesADetachedRunningSession()
    {
        var sessions = new ConcurrentDictionary<string, ManagedSession>();
        var (pty, session) = AddSession(sessions, "detached", keepRunning: true);
        session.StartReading();
        session.Detach();

        var reaped = SessionRpcHandler.ReapExitedSessions(
            sessions, cutoff: DateTime.UtcNow + TimeSpan.FromDays(365));

        Assert.Equal(0, reaped);
        Assert.Same(session, sessions["detached"]);
        Assert.True(session.IsRunning);
        Assert.Null(session.AttachedClientId);
        Assert.False(pty.Disposed);

        session.Dispose();
    }

    [Fact]
    public async Task Reap_KeepsARecentlyExitedSession_SoAReattachingGuiStillLearnsTheExitCode()
    {
        var sessions = new ConcurrentDictionary<string, ManagedSession>();
        var (pty, session) = AddSession(sessions, "recent");
        await ExitAsync(pty, session, exitCode: 3);

        var reaped = SessionRpcHandler.ReapExitedSessions(
            sessions, cutoff: DateTime.UtcNow - TimeSpan.FromMinutes(5));

        Assert.Equal(0, reaped);
        Assert.True(sessions.ContainsKey("recent"));
        Assert.False(pty.Disposed);
        // And the exit code it retains is the REAL one — the read loop must observe the code the
        // exit event delivered rather than synthesizing 0 over it.
        Assert.Equal(3, session.ExitCode);

        session.Dispose();
    }

    [Fact]
    public async Task Reap_UnhooksTheCallerBeforeDisposing_AndIsIdempotent()
    {
        var sessions = new ConcurrentDictionary<string, ManagedSession>();
        var (pty, session) = AddSession(sessions, "gone");
        await ExitAsync(pty, session, exitCode: 0);

        var removed = new List<ManagedSession>();
        var cutoff = DateTime.UtcNow + TimeSpan.FromDays(1);

        Assert.Equal(1, SessionRpcHandler.ReapExitedSessions(sessions, cutoff, removed.Add));
        Assert.Same(session, Assert.Single(removed));
        Assert.Equal(0, SessionRpcHandler.ReapExitedSessions(sessions, cutoff, removed.Add));
        Assert.Empty(sessions);
        Assert.Single(removed);
    }

    // ---- helpers -----------------------------------------------------------

    private static (RecordingPty Pty, ManagedSession Session) AddSession(
        ConcurrentDictionary<string, ManagedSession> sessions, string id, bool keepRunning = false)
    {
        var pty = new RecordingPty(keepRunning);
        var session = new ManagedSession(id, id, "x", "/work", pty);
        sessions[id] = session;
        return (pty, session);
    }

    /// <summary>
    /// Drives a session to its finalised exit: the exit event lands BEFORE the read loop starts
    /// (the PTY slave closing before Porta.Pty delivers the event is the ordering the read loop
    /// already tolerates), the reader then reports EOF, and the loop stamps ExitCode/ExitedAt.
    /// </summary>
    private static async Task ExitAsync(RecordingPty pty, ManagedSession session, int exitCode)
    {
        pty.FireExited(exitCode);
        session.StartReading();

        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (session.ExitedAt is null && Environment.TickCount64 < deadline)
            await Task.Delay(10);

        Assert.NotNull(session.ExitedAt);
        Assert.False(session.IsRunning);
    }

    private sealed class RecordingPty : IPtyConnection
    {
        private readonly bool _keepRunning;

        public RecordingPty(bool keepRunning) => _keepRunning = keepRunning;

        public bool Disposed { get; private set; }
        // An empty reader reports EOF at once; a running session's reader blocks until disposed.
        public Stream ReaderStream => _keepRunning ? _blocking : Stream.Null;
        private readonly BlockingReader _blocking = new();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => !_keepRunning;
        public void Kill() { }
        public void Resize(int cols, int rows) { }

        public void FireExited(int code) => ProcessExited?.Invoke(this, MakeExitArgs(code));

        public void Dispose()
        {
            Disposed = true;
            _blocking.Dispose();
        }

        private static PtyExitedEventArgs MakeExitArgs(int code) =>
            (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!;
    }

    /// <summary>Blocks every read until disposed, then reports EOF — a live shell that prints nothing.</summary>
    private sealed class BlockingReader : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await _closed.Task.WaitAsync(ct);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            _closed.TrySetResult();
            base.Dispose(disposing);
        }

        public override int Read(byte[] b, int o, int c) =>
            ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
