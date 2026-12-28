using System.Net.Sockets;
using BeagleTerm.Core.Utilities;

namespace BeagleTerm.Utilities;

/// <summary>
/// The stream over a connection of the session server's local socket. On Windows a read that is posted at the moment the
/// other side leaves can miss the end of the connection: it stays pending for good, although a new read reports the end at
/// once. Measured on Windows 11 (build 26300) with .NET 10.0.16: one connection in some hundreds to some thousands when both
/// happen together, whatever way the other side closes, and none when the read was already waiting. A server that misses it
/// keeps the place of a program that is gone; a client that misses it waits for ever.
/// So a read that waits looks at the socket now and then (<see cref="MissedEndReader"/>).
/// </summary>
/// <remarks>Covers the asynchronous reads. A synchronous <c>Read</c> is the plain one.</remarks>
internal sealed class LocalSocketStream : NetworkStream
{
    private readonly MissedEndReader _reader;

    private LocalSocketStream(Socket socket, bool ownsSocket) : base(socket, ownsSocket)
        => _reader = new MissedEndReader(base.ReadAsync, EndIsThere, TimeProvider.System);

    /// <summary>The stream for <paramref name="socket"/>: a plain one, unless it is a local socket on Windows.</summary>
    public static NetworkStream Over(Socket socket, bool ownsSocket)
        => OperatingSystem.IsWindows() && socket.AddressFamily == AddressFamily.Unix
            ? new LocalSocketStream(socket, ownsSocket)
            : new NetworkStream(socket, ownsSocket);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _reader.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return _reader.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>Readable with nothing to read is the end. A socket that fails has ended too: the next read reports how.</summary>
    private bool EndIsThere()
    {
        try { return Socket.Poll(0, SelectMode.SelectRead) && Socket.Available == 0; }
        catch (SocketException) { return true; }
        catch (ObjectDisposedException) { return false; } // the pending read reports it
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _reader.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// Reads for one reader at a time, and finds an end that the pending read missed: while a read waits, it asks whether the end
/// is there, after 200 ms, a second, then every five seconds. If it is, the read is cancelled and started again, and the new
/// one reports it. A look that comes too late or for nothing costs one more read and no data: a cancelled read has taken none,
/// and one that has taken some returns it.
/// Model: tests/Statewalk/models/checked/local-socket-end.kdl.
/// </summary>
internal sealed class MissedEndReader : IDisposable
{
    internal static readonly TimeSpan[] Looks = [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

    private readonly Func<Memory<byte>, CancellationToken, ValueTask<int>> _read;
    private readonly Func<bool> _endIsThere;
    private readonly ITimer _timer;
    private volatile CancellationTokenSource _stop = new();
    private volatile bool _waiting;
    private int _look;

    public MissedEndReader(Func<Memory<byte>, CancellationToken, ValueTask<int>> read, Func<bool> endIsThere, TimeProvider time)
    {
        _read = read;
        _endIsThere = endIsThere;
        _timer = time.CreateTimer(CallbackGuard.ForTimer("missed end look", m => CoreLog.Note("LocalSocketStream", m), Look, time),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stop.IsCancellationRequested) _stop = new CancellationTokenSource();
            var stop = _stop;
            using var callers = cancellationToken.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), stop);
            try
            {
                var read = _read(buffer, stop.Token);
                if (read.IsCompleted) return await read.ConfigureAwait(false);
                Volatile.Write(ref _look, 0);
                _waiting = true;
                _timer.Change(Looks[0], Timeout.InfiniteTimeSpan);
                try { return await read.ConfigureAwait(false); }
                finally
                {
                    _waiting = false;
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The caller's cancel leaves at the top of the loop; a look's reads again.
            }
        }
    }

    private void Look()
    {
        if (!_waiting) return;
        var stop = _stop;
        if (_endIsThere()) stop.Cancel();
        else _timer.Change(Looks[Math.Min(Interlocked.Increment(ref _look), Looks.Length - 1)], Timeout.InfiniteTimeSpan);
    }

    public void Dispose() => _timer.Dispose();
}
