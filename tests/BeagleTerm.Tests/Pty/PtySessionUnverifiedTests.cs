using BeagleTerm.App;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// "Could not VERIFY" must reach the GUI as its own message and must NOT be reported as an exit.
///
/// <para><c>WorkspacePtyTransport.SessionUnverified</c> was split out of the synthetic
/// <c>ProcessExited(-1)</c> precisely because an exit DELETES the session record downstream —
/// and nothing subscribed the new event, so a refused re-attach or an exhausted reconnect went
/// completely silent instead. These tests pin both halves: the signal arrives as
/// <c>pty:unverified</c>, and no <c>pty:exited</c> rides along with it.</para>
/// </summary>
[Collection(PtyTransportOverrideCollection.Name)]
public sealed class PtySessionUnverifiedTests : IDisposable
{
    private static readonly TransportConfig AnyConfig = new WorkspaceTransportConfig { Hostname = "test" };

    public void Dispose() => PtySession.TransportOverrideForTest = null;

    /// <summary>Transport that can report an unverified session on demand.</summary>
    private sealed class UnverifiableTransport : IPtyTransport, ISessionVerifyingTransport
    {
        private readonly BlockingReaderStream _reader = new();
        public int Pid => 4242;
        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public string TransportKind => "workspace";
        public string Host => "test";

        public event EventHandler<int>? ProcessExited;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public event EventHandler<TransportDisconnectedEventArgs>? SessionUnverified;

        public Task StartAsync(TransportStartOptions options, CancellationToken ct = default) => Task.CompletedTask;
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int timeoutMs) => true;

        /// <summary>Never re-attaches: these tests are about the report, not the recovery.</summary>
        public Task<bool> TryReattachAsync(CancellationToken ct = default) => Task.FromResult(false);

        public void RaiseUnverified(string reason)
            => SessionUnverified?.Invoke(this, new TransportDisconnectedEventArgs(reason));

        public void RaiseProcessExited(int code) => ProcessExited?.Invoke(this, code);

        public void RaiseDisconnected(string reason)
            => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs(reason));

        public void Dispose() => _reader.Dispose();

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

    [Fact]
    public async Task SessionUnverified_SurfacesOnTheSession_NotAsAnExit()
    {
        var transport = new UnverifiableTransport();
        PtySession.TransportOverrideForTest = _ => transport;

        var session = new PtySession("unverified-1");
        var exits = 0;
        PtyUnverifiedEventArgs? observed = null;
        session.Exited += (_, _) => Interlocked.Increment(ref exits);
        session.Unverified += (_, e) => observed = e;

        await session.StartAttachedAsync(AnyConfig, "remote-1", 80, 24);

        transport.RaiseUnverified("Could not re-attach to the session after reconnect");

        Assert.NotNull(observed);
        Assert.Equal("unverified-1", observed!.SessionId);
        Assert.Contains("re-attach", observed.Reason);
        Assert.Equal(0, exits);
        Assert.Null(session.ExitCode);
    }

    [Fact]
    public async Task SessionUnverified_ReachesTheWire_AsPtyUnverified_AndNeverPtyExited()
    {
        var transport = new UnverifiableTransport();
        PtySession.TransportOverrideForTest = _ => transport;

        using var manager = new PtySessionManager();
        var sent = new List<(string Type, object Payload)>();
        using var coordinator = new PtyEventCoordinator(
            manager,
            (type, payload) => { lock (sent) sent.Add((type, payload)); },
            _ => Assert.Fail("an unverified session must NOT be unregistered — it is not dead"));

        var session = await manager.AttachRemoteSessionAsync(AnyConfig, "remote-1", sessionId: "unverified-wire");
        coordinator.MarkPtyCreatedSent(session.Id);

        transport.RaiseUnverified("Connection lost and reconnect gave up");

        (string Type, object Payload) message;
        lock (sent) message = Assert.Single(sent);
        Assert.Equal("pty:unverified", message.Type);

        var payload = message.Payload.GetType();
        Assert.Equal("unverified-wire",
            payload.GetProperty("sessionId")!.GetValue(message.Payload));
        Assert.Equal("Connection lost and reconnect gave up",
            payload.GetProperty("reason")!.GetValue(message.Payload));

        // Release, not close: the record survives for a later reattach, and the created-marker is
        // untouched (an exit would have consumed it).
        Assert.Same(session, manager.GetSession("unverified-wire"));
        Assert.True(coordinator.PtyCreatedSent.ContainsKey("unverified-wire"));
        lock (sent) Assert.DoesNotContain(sent, m => m.Type == "pty:exited");
    }

    [Fact]
    public async Task GenuineExit_StillReaps_SoTheTwoPathsStayDistinct()
    {
        var transport = new UnverifiableTransport();
        PtySession.TransportOverrideForTest = _ => transport;

        using var manager = new PtySessionManager();
        var sent = new List<string>();
        var unregistered = new List<string>();
        using var coordinator = new PtyEventCoordinator(
            manager,
            (type, _) => { lock (sent) sent.Add(type); },
            id => { lock (unregistered) unregistered.Add(id); });

        var session = await manager.AttachRemoteSessionAsync(AnyConfig, "remote-1", sessionId: "exit-wire");
        coordinator.MarkPtyCreatedSent(session.Id);
        manager.DetachSession(session.Id); // exit-while-detached delivers ProcessExited directly

        transport.RaiseProcessExited(3);

        lock (sent) Assert.Contains("pty:exited", sent);
        lock (unregistered) Assert.Contains("exit-wire", unregistered);
        Assert.Null(manager.GetSession("exit-wire"));
    }
}
