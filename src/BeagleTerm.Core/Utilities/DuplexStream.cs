namespace BeagleTerm.Utilities;

/// <summary>
/// One duplex <see cref="Stream"/> over two halves: reads come from one source, writes go to a
/// writer, and <see cref="ShutdownWrite"/> half-closes the write side (EOF to the peer) while reads
/// carry on. A process's stdout + stdin is two streams; <see cref="TunnelRelay"/> wants one.
/// </summary>
public sealed class DuplexStream : Stream
{
    private readonly Stream _read;
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _write;
    private readonly Action? _shutdownWrite;
    private readonly IDisposable? _owner;
    private int _writeShut;
    private int _disposed;

    /// <param name="read">Where reads come from.</param>
    /// <param name="write">Where writes go.</param>
    /// <param name="shutdownWrite">Sends EOF on the write side; called at most once.</param>
    /// <param name="owner">Disposed with this stream (after <paramref name="read"/>), e.g. the process.</param>
    public DuplexStream(Stream read, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        Action? shutdownWrite = null, IDisposable? owner = null)
    {
        _read = read;
        _write = write;
        _shutdownWrite = shutdownWrite;
        _owner = owner;
    }

    /// <summary>Reads from <paramref name="read"/>, writes to <paramref name="write"/>; shutting down the write side closes it.</summary>
    public static DuplexStream Of(Stream read, Stream write)
        => new(read, (b, ct) => write.WriteAsync(b, ct), () => write.Dispose(), write);

    /// <summary>Half-closes the write side; idempotent.</summary>
    public void ShutdownWrite()
    {
        if (Interlocked.Exchange(ref _writeShut, 1) == 0) _shutdownWrite?.Invoke();
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => Volatile.Read(ref _writeShut) == 0;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => _read.ReadAsync(buffer, ct);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => _read.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
        => _write(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        => Volatile.Read(ref _writeShut) == 0 ? _write(buffer, ct) : throw new IOException("The write side is shut down");

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _read.Dispose(); } catch (Exception) { }
            try { _owner?.Dispose(); } catch (Exception) { }
        }
        base.Dispose(disposing);
    }
}
