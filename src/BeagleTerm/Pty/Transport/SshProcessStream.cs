using System.Text;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Read-only stream adapter over <see cref="RemoteProcess.ReadAsync"/>.
/// Works around a Tmds.Ssh 0.19.0 bug where <c>ReadAsStream</c> throws
/// "IndexOutOfRangeException: Unhandled state: 0" for long-lived exec channels.
/// Provides both stdout and stderr buffers, discarding stderr data.
/// </summary>
internal sealed class SshProcessStream : Stream
{
    private readonly RemoteProcess _process;
    private readonly byte[] _stderrSink = new byte[4096];
    private readonly Action? _onEndOfStream;
    private int _eofSignaled;

    private readonly StringBuilder? _stderr;
    private const int MaxCapturedStderr = 8 * 1024;

    /// <param name="captureStderr">Keeps the first 8 KB of stderr here (for the log), instead of discarding it.</param>
    public SshProcessStream(RemoteProcess process, Action? onEndOfStream = null, StringBuilder? captureStderr = null)
    {
        _stderr = captureStderr;
        _process = process ?? throw new ArgumentNullException(nameof(process));
        // Invoked exactly once when stdout reaches EOF. At that point no read is in flight,
        // so the owner can safely call GetExitCodeAsync — which conflicts with concurrent
        // reads via Tmds.Ssh's _skippingStdout — to surface the real exit code.
        _onEndOfStream = onEndOfStream;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var (isStderr, bytesRead) = await _process.ReadAsync(
                stdoutBuffer: buffer, stderrBuffer: _stderrSink, cancellationToken);

            if (bytesRead == 0)
            {
                if (Interlocked.Exchange(ref _eofSignaled, 1) == 0)
                    _onEndOfStream?.Invoke();
                return 0; // EOF
            }

            if (!isStderr)
                return bytesRead;

            // Stderr data received — keep a bounded head if asked, then retry for stdout
            if (_stderr is not null && _stderr.Length < MaxCapturedStderr)
                _stderr.Append(Encoding.UTF8.GetString(_stderrSink, 0, Math.Min(bytesRead, MaxCapturedStderr - _stderr.Length)));
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync");
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
