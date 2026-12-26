using System.Text.Json.Nodes;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>
/// A terminal on another computer, as the <see cref="IPtyConnection"/> the PTY host's server already serves. It keeps what is
/// on its way in both directions; <see cref="RemoteTerminalConnection"/> does the talking.
///
/// <para>Output is taken by offset: a repeat is dropped, a hole is asked for again from the last good byte, and what the other
/// computer no longer has is counted (<see cref="State"/>), never passed over in silence. An input keeps its number until the
/// other computer has said that it has it, so it arrives once.</para>
/// </summary>
internal sealed class RemotePtyConnection : IPtyConnection, ITerminalWithState
{
    /// <summary>Input waiting for the other computer; a writer waits beyond it.</summary>
    internal const int MaxWaitingInput = 1024 * 1024;

    /// <summary>The most input sent with one number.</summary>
    internal const int MaxInputPiece = 16 * 1024;

    private readonly RemoteTerminalConnection _owner;
    private readonly object _lock = new();
    private readonly Queue<byte[]> _output = new();
    private readonly SemaphoreSlim _arrived = new(0);
    private readonly ManualResetEventSlim _exited = new(false);
    private readonly Queue<byte[]> _input = new();
    private TaskCompletionSource? _inputRoom;
    private int _headAt;
    private long _next;
    private int _unread;
    private long _missing;
    private bool _eof;
    private bool _disposed;
    private int _inputWaiting;
    private byte[]? _sending;
    private long _number;
    private (int Cols, int Rows)? _size;
    private (int Cols, int Rows) _lastSize;
    private bool _askAgain;
    private bool _repaint;
    private bool _kill;
    private string? _lostBecause;

    public RemotePtyConnection(RemoteTerminalConnection owner, string id, int cols, int rows)
    {
        _owner = owner;
        Id = id;
        _lastSize = (cols, rows);
        ReaderStream = new Reader(this);
        WriterStream = new Writer(this);
    }

    /// <summary>Its name at the other computer.</summary>
    public string Id { get; }

    public event EventHandler<PtyExitedEventArgs>? ProcessExited;
    public Action? StateChanged { private get; set; }

    public Stream ReaderStream { get; }
    public Stream WriterStream { get; }
    public bool SupportsCancellableRead => true;

    /// <summary>0: the program is no process of this computer, and its number there would name someone else's here.</summary>
    public int Pid => 0;
    public int ExitCode { get; private set; }
    public int ExitSignal => 0;
    public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);

    public JsonObject? State
    {
        get
        {
            var link = _owner.Link;
            lock (_lock)
                return new JsonObject
                {
                    ["host"] = _owner.HostLabel,
                    ["link"] = _lostBecause is not null ? "lost" : link.SilentSince is null ? "up" : "silent",
                    ["silentSince"] = _lostBecause is null ? link.SilentSince : null,
                    ["silentBecause"] = _lostBecause is null ? link.Because : null,
                    ["signInRefused"] = _lostBecause is null && link.SignInRefused,
                    ["reason"] = _lostBecause,
                    ["missing"] = _missing,
                };
        }
    }

    /// <summary>Why the terminal was lost, or null while it was not.</summary>
    internal string? LostBecause { get { lock (_lock) return _lostBecause; } }

    internal void SayState()
    {
        try { StateChanged?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"remote-terminal: a state handler threw {ex.GetType().Name}", "remote-host"); }
    }

    public void Resize(int cols, int rows)
    {
        lock (_lock) { _size = (cols, rows); _lastSize = (cols, rows); }
        _owner.Kick();
    }

    public void Kill()
    {
        lock (_lock) _kill = true;
        _owner.Kick();
    }

    public Task KillAsync(bool entireProcessTree = true, TimeSpan? grace = null)
    {
        Kill();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _eof = true;
            _output.Clear();
            _headAt = 0;
            _unread = 0;
            _inputRoom?.TrySetResult();
        }
        _arrived.Release();
        _owner.Forget(this);
    }

    // ── from the other computer ──

    /// <summary>A record has come. On the transport's thread: it must not throw, which would break the session.</summary>
    internal void Take(RemoteRecord record)
    {
        var kick = false;
        var say = false;
        var over = false;
        lock (_lock)
        {
            if (_eof) return;
            switch (record.What)
            {
                case RemoteRecord.Kind.Gap when record.Number > _next:
                    _missing += record.Number - _next;
                    _next = record.Number;
                    // Whatever the screen shows was drawn without the lost part.
                    say = kick = _repaint = true;
                    break;
                case RemoteRecord.Kind.Bytes or RemoteRecord.Kind.Exit when record.Number > _next:
                    // Lost on the way: it is still kept there.
                    kick = _askAgain = true;
                    break;
                case RemoteRecord.Kind.Bytes when record.Number + record.Data.Length > _next:
                    var skip = (int)(_next - record.Number);
                    _next = record.Number + record.Data.Length;
                    _output.Enqueue(skip == 0 ? record.Data : record.Data[skip..]);
                    _unread += record.Data.Length - skip;
                    break;
                case RemoteRecord.Kind.Exit:
                    ExitCode = record.ExitCode;
                    over = _eof = true;
                    _inputRoom?.TrySetResult();
                    break;
                default:
                    return;
            }
        }
        _arrived.Release();
        if (say) SayState();
        if (kick) _owner.Kick();
        if (over) SayExit();
    }

    /// <summary>The terminal is gone at the other computer, or cannot be reached there any more.</summary>
    internal void Lose(string because)
    {
        lock (_lock)
        {
            if (_eof) return;
            _lostBecause = because;
            _eof = true;
            ExitCode = -1;
            _inputRoom?.TrySetResult();
        }
        // The reason first: who hears of the end asks for it.
        SayState();
        _arrived.Release();
        SayExit();
    }

    private void SayExit()
    {
        _exited.Set();
        try { ProcessExited?.Invoke(this, PortaEventArgs.Exited(ExitCode, 0)); }
        catch (Exception ex) { ServerLog.Log($"remote-terminal: an exit handler threw {ex.GetType().Name}", "remote-host"); }
    }

    // ── for the connection's one worker ──

    internal bool IsOver { get { lock (_lock) return _eof; } }

    /// <summary>Up to where the output was read here: what the other computer is told. What it no longer had counts as read.</summary>
    internal long Taken { get { lock (_lock) return _next - _unread; } }

    /// <summary>It is known at the other computer. The worker's.</summary>
    internal bool Started { get; set; }

    /// <summary>What the other computer was last told that was taken. The worker's.</summary>
    internal long Told { get => Volatile.Read(ref _told); set => Volatile.Write(ref _told, value); }
    private long _told;

    /// <summary>The same session is there again: what was on its way is not.</summary>
    internal void AskAgain() { lock (_lock) _askAgain = true; }

    /// <summary>What is to be done next at the other computer, taken off; null when nothing is.</summary>
    internal Work? NextWork()
    {
        lock (_lock)
        {
            if (_eof) return null;
            if (_kill) { _kill = false; return new Work.End(); }
            if (_askAgain) { _askAgain = false; return new Work.SendFrom(_next, _next - _unread); }
            if (_size is { } size) { _size = null; return new Work.Size(size.Cols, size.Rows); }
            if (_repaint)
            {
                // Another size and back makes the console there draw the whole screen again.
                _repaint = false;
                _size = _lastSize;
                return new Work.Size(Math.Max(1, _lastSize.Cols - 1), _lastSize.Rows);
            }
            if (_sending is null && _input.Count > 0)
            {
                _sending = NextInputLocked();
                _number++;
            }
            return _sending is null ? null : new Work.Input(_number, _sending);
        }
    }

    /// <summary>Work that failed is to be done again. An input stays by itself, under its number.</summary>
    internal void PutBack(Work work)
    {
        lock (_lock)
        {
            if (work is Work.End) _kill = true;
            else if (work is Work.SendFrom) _askAgain = true;
            // Not the wanted size: it was the first half of drawing the screen again, or a newer size waits.
            else if (work is Work.Size size && (size.Cols, size.Rows) != _lastSize) _repaint = true;
            else if (work is Work.Size) _size ??= _lastSize;
        }
    }

    /// <summary>The other computer has every input up to <paramref name="number"/>.</summary>
    internal bool InputTaken(long number)
    {
        lock (_lock)
        {
            if (_sending is null || number < _number) return false;
            _inputWaiting -= _sending.Length;
            _sending = null;
            if (_inputWaiting < MaxWaitingInput) _inputRoom?.TrySetResult();
            return true;
        }
    }

    internal abstract record Work
    {
        internal sealed record End : Work;
        internal sealed record SendFrom(long Offset, long Taken) : Work;
        internal sealed record Size(int Cols, int Rows) : Work;
        internal sealed record Input(long Number, byte[] Data) : Work;
    }

    /// <summary>What was typed while the last input was on its way goes together: one request each would lag behind the typing.</summary>
    private byte[] NextInputLocked()
    {
        var first = _input.Dequeue();
        if (_input.Count == 0 || first.Length >= MaxInputPiece) return first;
        using var together = new MemoryStream();
        together.Write(first);
        while (_input.TryPeek(out var next) && together.Length + next.Length <= MaxInputPiece) together.Write(_input.Dequeue());
        return together.ToArray();
    }

    // ── the streams ──

    private async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            lock (_lock)
            {
                if (_output.TryPeek(out var head))
                {
                    var n = Math.Min(buffer.Length, head.Length - _headAt);
                    head.AsSpan(_headAt, n).CopyTo(buffer.Span);
                    _headAt += n;
                    _unread -= n;
                    if (_headAt == head.Length) { _output.Dequeue(); _headAt = 0; }
                    _owner.TookOutput(this, _next - _unread);
                    return n;
                }
                if (_eof) return 0;
            }
            await _arrived.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        for (var at = 0; at < data.Length; at += MaxInputPiece)
        {
            var piece = data.Slice(at, Math.Min(MaxInputPiece, data.Length - at)).ToArray();
            while (true)
            {
                Task room;
                lock (_lock)
                {
                    if (_eof) throw new IOException("the terminal has ended");
                    if (_inputWaiting < MaxWaitingInput)
                    {
                        _input.Enqueue(piece);
                        _inputWaiting += piece.Length;
                        break;
                    }
                    if (_inputRoom is null || _inputRoom.Task.IsCompleted) _inputRoom = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    room = _inputRoom.Task;
                }
                await room.WaitAsync(ct).ConfigureAwait(false);
            }
            _owner.Kick();
        }
    }

    private sealed class Reader(RemotePtyConnection owner) : OneWayStream(reads: true)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            owner.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => owner.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => owner.ReadAsync(buffer, ct);
    }

    private sealed class Writer(RemotePtyConnection owner) : OneWayStream(reads: false)
    {
        public override void Write(byte[] buffer, int offset, int count) =>
            owner.WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => owner.WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => owner.WriteAsync(buffer, ct);
    }

    private abstract class OneWayStream(bool reads) : Stream
    {
        public override bool CanRead => reads;
        public override bool CanWrite => !reads;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
