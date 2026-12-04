using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The order a remote connection tears down its bridge and relay in, decided once in
/// <see cref="RemoteConnectionBase"/>. A relay read is a PIPE read that does not observe its
/// token, so the bridge's read loop ends only when the relay closes. Every transport used to
/// dispose the bridge first — SessionBridge.Dispose then waited its full 2s join on a read that
/// could not end — and close the relay after.
/// </summary>
public sealed class RelayTeardownTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    /// <summary>A connection whose relay is a read that ends only when the relay is closed.</summary>
    private sealed class PipeConnection : RemoteConnectionBase
    {
        private readonly TaskCompletionSource _relayClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _readEnded;
        public int CloseRelayCalls;

        public bool ReadEnded => Volatile.Read(ref _readEnded) == 1;

        public void Open() => WireBridge(new SessionBridge(
            async _ =>
            {
                // Ignores its token, like a read on an anonymous pipe.
                await _relayClosed.Task.ConfigureAwait(false);
                Volatile.Write(ref _readEnded, 1);
                return null;
            },
            (_, _) => Task.CompletedTask,
            "pipe"));

        protected override void CloseRelay()
        {
            Interlocked.Increment(ref CloseRelayCalls);
            _relayClosed.TrySetResult();
        }

        public override void Dispose() => TeardownBridge();

        public override string Host => "pipe";
        protected override bool IsConnected => true;
        protected override string NotConnectedMessage => "not connected";
        protected override int BridgeVerifyTimeoutMs => 1000;
        protected override void LogBridge(string message) { }
        protected override string WatchdogDeadReason => "watchdog";
        protected override string BridgeExitedImmediatelyMessage => "exited";
        protected override Exception BridgeVerifyFailure(string message) => new IOException(message);
        protected override bool OnDisconnecting(TransportDisconnectedEventArgs e) => true;
        protected override Task<bool?> ProbeSocketAliveAsync(CancellationToken ct) => Task.FromResult<bool?>(null);
    }

    [Fact]
    public void Teardown_ClosesTheRelayBeforeJoiningTheReadLoop_AndRaisesNoDisconnect()
    {
        var connection = new PipeConnection();
        connection.Open();
        var disconnects = 0;
        connection.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);

        connection.Dispose();

        // The join found a loop the closed relay had already ended — not one it gave up on.
        Assert.True(connection.ReadEnded, "the bridge was disposed before its relay was closed");
        Assert.Equal(1, connection.CloseRelayCalls);
        // Closing the relay ended the read loop, but a deliberate teardown is not a drop.
        Assert.Equal(0, Volatile.Read(ref disconnects));
    }

    [Fact]
    public async Task Teardown_CancelsWhatWasPending_AsItAlwaysDid()
    {
        var connection = new PipeConnection();
        connection.Open();
        var pending = connection.SendRequestAsync("never.answered");

        connection.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Bound));
    }

    [Fact]
    public void Teardown_WithNoBridgeEverWired_StillClosesTheRelay()
    {
        // A relay can be open with no bridge on it yet (a start that failed between the spawn and
        // the wiring): the teardown is the only thing that will close it.
        var connection = new PipeConnection();

        connection.Dispose();
        connection.Dispose();

        Assert.Equal(2, connection.CloseRelayCalls);
    }
}
