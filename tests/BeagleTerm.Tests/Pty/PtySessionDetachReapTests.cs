using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Regression coverage for the GUI-side detach-reaping bug: PtySession.Detach() cancelled the
/// read loop but did not guard the drain tail, so a detached session fell through and fired
/// Exited(this, null). PtySessionManager.OnSessionExited then removed+disposed a session meant to
/// survive for reattach, and emitted a bogus null-code pty:exited.
///
/// Scenarios, driven deterministically via a fake transport injected through
/// PtySession.TransportOverrideForTest (consulted only by the attach path):
///   (a) plain detach → session stays alive, NO Exited fires, manager keeps it in the dictionary.
///   (b) process exits WHILE detached → exactly one Exited fires with the correct exit code.
///   (c) multi-session isolation: detaching one desktop's session doesn't reap another's.
/// </summary>
[Collection(PtyTransportOverrideCollection.Name)]
public sealed class PtySessionDetachReapTests : IDisposable
{
    private static readonly TransportConfig AnyConfig = new WorkspaceTransportConfig { Hostname = "test" };

    public void Dispose() => PtySession.TransportOverrideForTest = null;

    /// <summary>
    /// Minimal in-memory transport. ReaderStream blocks (honoring the token) until the read CTS is
    /// cancelled by Detach()/Dispose(), letting us unwind the read loop into the drain tail without
    /// a real process. ProcessExited/Disconnected can be raised on demand.
    /// </summary>
    private sealed class FakeTransport : IPtyTransport
    {
        private readonly BlockingReaderStream _reader = new();
        public int Pid => 4242;
        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public string TransportKind => "workspace";
        public string Host => "test";

        public event EventHandler<int>? ProcessExited;
#pragma warning disable CS0067 // required by IPtyTransport; this fake never raises it
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
#pragma warning restore CS0067

        public Task StartAsync(TransportStartOptions options, CancellationToken ct = default) => Task.CompletedTask;
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int timeoutMs) => true;

        public void RaiseProcessExited(int code) => ProcessExited?.Invoke(this, code);

        public void Dispose() => _reader.Dispose();

        // Read that never yields data but observes cancellation on the await.
        private sealed class BlockingReaderStream : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private static async Task WaitForReadLoopUnwind(PtySession session)
    {
        var task = session.ReadLoopTask;
        Assert.NotNull(task);
        // After Detach the read CTS is cancelled, so the drain tail returns promptly. Bound it so a
        // regression (falling through to fire Exited / awaiting the exit TCS) can't hang the suite.
        await task!.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task Detach_KeepsSessionAlive_DoesNotFireExited()
    {
        PtySession.TransportOverrideForTest = _ => new FakeTransport();

        var session = new PtySession("detach-alive");
        var exitFires = 0;
        session.Exited += (_, _) => Interlocked.Increment(ref exitFires);

        await session.StartAttachedAsync(AnyConfig, "remote-1", 80, 24);
        Assert.True(session.IsRunning);

        session.Detach();
        await WaitForReadLoopUnwind(session);

        Assert.True(session.IsDetached);
        Assert.Equal(0, exitFires);           // no bogus null-code exit
        Assert.Null(session.ExitCode);        // never reaped
    }

    [Fact]
    public async Task Detach_ThroughManager_SessionStaysInList_NotReaped()
    {
        PtySession.TransportOverrideForTest = _ => new FakeTransport();

        using var manager = new PtySessionManager();
        var managerExitFires = 0;
        manager.SessionExited += (_, _) => Interlocked.Increment(ref managerExitFires);

        var session = await manager.AttachRemoteSessionAsync(AnyConfig, "remote-1", sessionId: "detach-manager");

        Assert.True(manager.DetachSession(session.Id));
        await WaitForReadLoopUnwind(session);

        // The manager must NOT have removed+disposed the session — it survives for reattach.
        Assert.Same(session, manager.GetSession(session.Id));
        Assert.Equal(0, managerExitFires);
        Assert.True(session.IsDetached);
    }

    [Fact]
    public async Task ProcessExitsWhileDetached_FiresExactlyOneExit_WithCorrectCode()
    {
        var transport = new FakeTransport();
        PtySession.TransportOverrideForTest = _ => transport;

        var session = new PtySession("detach-then-exit");
        var exitFires = 0;
        int? observedCode = null;
        string? observedSessionId = null;
        session.Exited += (_, e) =>
        {
            Interlocked.Increment(ref exitFires);
            observedCode = e.ExitCode;
            observedSessionId = e.SessionId;
        };

        await session.StartAttachedAsync(AnyConfig, "remote-1", 80, 24);

        // Detach first (read loop cancelled + drain tail must early-return, no fire)...
        session.Detach();
        await WaitForReadLoopUnwind(session);
        Assert.Equal(0, exitFires);

        // ...then the process dies while detached: OnTransportProcessExited delivers the genuine
        // exit directly. Exactly one fire, correct code, correct session id — no double-fire.
        transport.RaiseProcessExited(7);

        Assert.Equal(1, exitFires);
        Assert.Equal(7, observedCode);
        Assert.Equal("detach-then-exit", observedSessionId);
        Assert.Equal(7, session.ExitCode);
    }

    [Fact]
    public async Task DetachingOneSession_DoesNotAffectAnother_MultiSessionIsolation()
    {
        // Multi-desktop isolation (.claude/rules/test-multi-desktop.md): detaching desktop A's
        // session must not fire an exit for — or reap — desktop B's independent session. Each
        // session gets its own fake transport so ids never cross.
        PtySession.TransportOverrideForTest = _ => new FakeTransport();

        using var manager = new PtySessionManager();
        var exitedSessionIds = new List<string>();
        manager.SessionExited += (_, e) => { lock (exitedSessionIds) exitedSessionIds.Add(e.SessionId); };

        var a = await manager.AttachRemoteSessionAsync(AnyConfig, "remote-a", sessionId: "desk-a");
        var b = await manager.AttachRemoteSessionAsync(AnyConfig, "remote-b", sessionId: "desk-b");

        Assert.True(manager.DetachSession(a.Id));
        await WaitForReadLoopUnwind(a);

        Assert.Same(a, manager.GetSession("desk-a"));
        Assert.Same(b, manager.GetSession("desk-b"));
        Assert.True(a.IsDetached);
        Assert.False(b.IsDetached);
        lock (exitedSessionIds)
            Assert.Empty(exitedSessionIds);
    }
}
