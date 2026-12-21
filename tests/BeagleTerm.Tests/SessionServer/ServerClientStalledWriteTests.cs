using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A stream-backed client (the in-process transport every daemon wire test speaks) survives a write that starts late.
///
/// <para>
/// On Windows an anonymous pipe is opened for synchronous I/O, so <c>PipeStream.WriteAsync</c> is async-over-sync: it
/// queues the write to the thread pool and, when the work item finally runs, throws if its token is already cancelled
/// (<c>AsyncOverSyncWithIoCancellation.RegisterCancellation</c>). The token was <c>ServerClient</c>'s 10s send timeout,
/// so a thread-pool stall of 10s or more cancelled the write of a frame to a healthy peer before it began, the client was
/// marked faulted, and every later frame to it was dropped without a word. On a loaded Windows CI runner (no test in the
/// process finished for ~8s) <c>CallBeforeListedTests</c>' window lost its <c>process.spawn</c> reply that way and waited
/// out its 2 minutes with only its auth reply in hand (2026-12-21).
/// </para>
/// <para>
/// The send timeout is a dead-peer check for a socket, where a half-open peer leaves a write blocked forever. A
/// stream-backed client writes to an in-process pipe or buffer, which has no peer that can go half-open.
/// </para>
/// </summary>
public sealed class ServerClientStalledWriteTests
{
    [Fact]
    public async Task AWriteTheThreadPoolStartsAfterTheSendTimeout_IsWritten_AndTheClientStaysUp()
    {
        var time = new FakeTimeProvider();
        var output = new AsyncOverSyncStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" }) { Time = time };

        var write = client.WriteLineAsync("{\"n\":1}", CancellationToken.None);
        await output.Queued.WaitAsync(TestTimeouts.Hang);
        time.Advance(TimeSpan.FromSeconds(11)); // the thread pool stalls past the send timeout
        output.RunQueued();
        await write.WaitAsync(TestTimeouts.Hang);

        Assert.False(client.IsFaulted, "a write that started late to a healthy peer faulted the client");
        Assert.Equal("{\"n\":1}\n", output.Text);

        await client.WriteLineAsync("{\"n\":2}", CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal("{\"n\":1}\n{\"n\":2}\n", output.Text);
    }

    /// <summary>
    /// A synchronous pipe as <c>PipeStream</c> writes one on Windows: the write is queued, and when it runs it first checks
    /// its token. The first write waits for <see cref="RunQueued"/>; later ones run at once.
    /// </summary>
    private sealed class AsyncOverSyncStream : Stream
    {
        private readonly TaskCompletionSource _queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _run = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _written = new();

        public Task Queued => _queued.Task;
        public void RunQueued() => _run.TrySetResult();
        public string Text { get { lock (_written) return Encoding.UTF8.GetString(_written.ToArray()); } }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _queued.TrySetResult();
            await _run.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_written) _written.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        // PipeStream.FlushAsync ignores its token and does nothing.
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) { lock (_written) _written.Write(buffer, offset, count); }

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
