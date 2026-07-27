using Docker.DotNet;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Wraps Docker.DotNet's MultiplexedStream into a standard Stream for read/write.
/// With TTY=true, Docker sends raw bytes without framing headers.
/// </summary>
public sealed class MultiplexedStreamAdapter : Stream
{
    private readonly MultiplexedStream _inner;

    public MultiplexedStreamAdapter(MultiplexedStream inner)
    {
        _inner = inner;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var result = await _inner.ReadOutputAsync(buffer, offset, count, cancellationToken);
        return result.Count;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await _inner.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
