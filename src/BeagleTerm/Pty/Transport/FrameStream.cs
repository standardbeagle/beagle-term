using System.Text;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The reader a <see cref="SessionBridge"/> takes its frames from. A plain <see cref="StreamReader"/> stalls: when one
/// read of the stream fills its byte buffer exactly, it takes that to mean more is on its way and reads again before it
/// hands anything out. A reply of just that size, on a connection that then stays quiet, sat unread until its request timed
/// out. So the reader is given a stream whose reads always leave the last byte of the buffer free.
/// </summary>
internal static class FrameStream
{
    /// <summary>A UTF-8 reader over <paramref name="stream"/> that hands out what has arrived, whatever its size.</summary>
    public static StreamReader Reader(Stream stream, int bufferSize = 65536) =>
        new(new NeverFull(stream), Encoding.UTF8, bufferSize: bufferSize);

    private sealed class NeverFull(Stream inner) : Stream
    {
        private static int Short(int length) => Math.Max(1, length - 1);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            buffer.IsEmpty ? inner.ReadAsync(buffer, cancellationToken) : inner.ReadAsync(buffer[..Short(buffer.Length)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(Span<byte> buffer) => buffer.IsEmpty ? 0 : inner.Read(buffer[..Short(buffer.Length)]);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
