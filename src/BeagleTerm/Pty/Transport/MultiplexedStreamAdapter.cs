using BeagleTerm.Utilities;
using Docker.DotNet;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Wraps Docker.DotNet's MultiplexedStream into a standard Stream for read/write.
/// With TTY=true, Docker sends raw bytes without framing headers.
///
/// <para>
/// Every call is bounded or cancellable. The synchronous <see cref="Read"/>/<see cref="Write"/>
/// used to block on the async call with <see cref="CancellationToken.None"/>: a wedged Docker
/// daemon (socket open, nothing moving) held the calling thread forever, and nothing — not
/// <c>Kill</c>, not <c>Dispose</c> — could release it. Now:
/// </para>
/// <list type="bullet">
///   <item>closing the adapter (<see cref="Stream.Dispose()"/>, which <c>Kill</c>/<c>Dispose</c>
///     of the transport reach) releases every read and write in flight — a read ends as end of
///     stream, a write fails — even when the underlying call ignores its token;</item>
///   <item>a write is bounded by <see cref="WriteTimeout"/> (default 30s): a keystroke that cannot
///     be delivered in that long is a dead channel, not a slow one;</item>
///   <item>a read has no timeout by default (<see cref="ReadTimeout"/> is infinite): a terminal
///     with nothing to say is not broken, and closing is what ends it.</item>
/// </list>
/// </summary>
public sealed class MultiplexedStreamAdapter : Stream
{
    internal const int DefaultWriteTimeoutMs = 30_000;

    private readonly Func<byte[], int, int, CancellationToken, Task<int>> _read;
    private readonly Func<byte[], int, int, CancellationToken, Task> _write;
    private readonly IDisposable _inner;
    private readonly CancellationTokenSource _closed = new();
    private int _disposed;

    public MultiplexedStreamAdapter(MultiplexedStream inner)
        : this(
            async (buffer, offset, count, ct) => (await inner.ReadOutputAsync(buffer, offset, count, ct).ConfigureAwait(false)).Count,
            (buffer, offset, count, ct) => inner.WriteAsync(buffer, offset, count, ct),
            inner)
    {
    }

    /// <summary>Test seam: the read/write calls of the stream being adapted.</summary>
    internal MultiplexedStreamAdapter(
        Func<byte[], int, int, CancellationToken, Task<int>> read,
        Func<byte[], int, int, CancellationToken, Task> write,
        IDisposable inner)
    {
        _read = read;
        _write = write;
        _inner = inner;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override bool CanTimeout => true;
    public override int ReadTimeout { get; set; } = Timeout.Infinite;
    public override int WriteTimeout { get; set; } = DefaultWriteTimeoutMs;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadBoundedAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadBoundedAsync(buffer, offset, count, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
        => WriteBoundedAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteBoundedAsync(buffer, offset, count, cancellationToken);

    private async Task<int> ReadBoundedAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (_closed.IsCancellationRequested) return 0;
        try
        {
            return await BoundedAsync(c => _read(buffer, offset, count, c), ReadTimeout, ct, "read")
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return 0; // closed underneath the read: end of stream, which ends the reader's loop
        }
        catch (ObjectDisposedException) when (_closed.IsCancellationRequested)
        {
            return 0;
        }
    }

    private async Task WriteBoundedAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_closed.IsCancellationRequested, this);
        try
        {
            await BoundedAsync(async c => { await _write(buffer, offset, count, c).ConfigureAwait(false); return 0; },
                WriteTimeout, ct, "write").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException("The Docker stream was closed during a write");
        }
    }

    /// <summary>
    /// Runs one call under the caller's token, this adapter's close, and an optional timeout —
    /// and waits for it through <see cref="Task.WaitAsync(TimeSpan, CancellationToken)"/>, so the
    /// bound holds even when the call itself ignores its token.
    /// </summary>
    private async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> call, int timeoutMs,
        CancellationToken ct, string what)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        if (timeoutMs != Timeout.Infinite) linked.CancelAfter(timeoutMs);

        var task = call(linked.Token);
        try
        {
            return timeoutMs == Timeout.Infinite
                ? await task.WaitAsync(linked.Token).ConfigureAwait(false)
                : await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException
                                   || (ex is OperationCanceledException
                                       && !ct.IsCancellationRequested && !_closed.IsCancellationRequested))
        {
            throw new IOException($"Docker stream {what} made no progress for {timeoutMs}ms");
        }
        finally
        {
            // Observe an abandoned call on EVERY way out — a timeout, the caller's cancel, this
            // adapter closing. Only the timeout used to, so a call abandoned by a cancel or close
            // that faulted later surfaced as an unobserved task exception.
            if (!task.IsCompletedSuccessfully) task.ObserveFault();
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // Release every call in flight first, then close what they were waiting on.
            // _closed is deliberately never disposed: a call racing this one still reads its token,
            // and a CTS whose wait handle was never touched holds nothing to release.
            _closed.Cancel();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
