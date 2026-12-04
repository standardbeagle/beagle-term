using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Writes queued behind an in-flight send must RETURN when the client is disposed.
///
/// <para>
/// <c>ServerClient.DisposeAsync</c> used to dispose its write lock. A disposed
/// <see cref="SemaphoreSlim"/> discards its queued async waiters without completing them, so
/// every write parked behind the one in flight never returned. A PTY output pump is such a
/// writer, and it holds its deliver gate while it waits: that terminal's output stayed frozen
/// across every later reattach, and an <c>sm.exec</c> acknowledgement stuck the same way wedged
/// its manager's command queue.
/// </para>
/// </summary>
public sealed class ServerClientDisposeDrainTests
{
    [Fact]
    public async Task WritersParkedBehindAnInFlightSend_ReturnAfterDispose()
    {
        var stream = new GatedStream();
        var writer = new StreamWriter(stream) { AutoFlush = true };
        var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        // One send in flight inside the transport (a half-open peer), holding the write lock…
        var inFlight = client.WriteLineAsync("{\"n\":1}", CancellationToken.None);
        await stream.WriteStarted.WaitAsync(TestTimeouts.Hang);

        // …and two more parked on the lock behind it.
        var parked = new[]
        {
            client.WriteLineAsync("{\"n\":2}", CancellationToken.None),
            client.WriteLineAsync("{\"n\":3}", CancellationToken.None),
        };
        Assert.All(parked, t => Assert.False(t.IsCompleted));

        await client.DisposeAsync();
        stream.Release();

        // Bounded: before the fix these two tasks never completed at all.
        await Task.WhenAll(parked.Append(inFlight)).WaitAsync(TestTimeouts.Hang);
        Assert.True(client.IsFaulted);
    }

    /// <summary>A stream whose first asynchronous write blocks until released.</summary>
    private sealed class GatedStream : Stream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteStarted => _started.Task;
        public void Release() => _gate.TrySetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) { }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
