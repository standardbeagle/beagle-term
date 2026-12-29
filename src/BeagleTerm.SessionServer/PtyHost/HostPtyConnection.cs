using System.Reflection;
using System.Text.Json.Nodes;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// A terminal whose pseudoconsole and child live in the PTY host, presented as the
/// <see cref="IPtyConnection"/> everything downstream already speaks (<see cref="ManagedProcess"/>,
/// <see cref="ManagedSession"/>, the screen, flow control).
///
/// <para>Reads are cancellable without losing a byte (<see cref="SupportsCancellableRead"/>): output is
/// queued as it arrives and only taken off the queue by a read that completes, and
/// <see cref="Consumed"/> is the session's absolute offset of the next byte no read has returned. That
/// offset is what a live upgrade hands on: the successor attaches from it, so the new daemon's screen
/// continues exactly where the old one's stops.</para>
///
/// <para>Output the host could not keep is a place in the queue, not a line in a log: the read that passes it
/// counts it (<see cref="TakeLost"/>), and the reader says it to the window, the screen and the record. Until a
/// read passes it <see cref="Consumed"/> stays in front of it, so whoever attaches next is told of it as well.</para>
///
/// <para>Three ways to stop holding a session, deliberately different: <see cref="Dispose"/> ends the
/// terminal (as disposing a Porta connection closes its PTY); <see cref="Release"/> lets go WITHOUT
/// ending it (the successor has it); being taken (<see cref="OnTaken"/>) is someone else attaching —
/// a read after that, which happens only when a failed handover thaws this daemon, attaches again from
/// <see cref="Consumed"/> and carries on.</para>
/// </summary>
internal sealed class HostPtyConnection : IPtyConnection, IPixelSizedPty, IExitStatusKnowledge
{
    private readonly PtyHostClient _client;
    private readonly object _lock = new();
    // Output in order; an entry with Lost > 0 stands where that many bytes are missing.
    private readonly Queue<(byte[] Data, long Lost)> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly ManualResetEventSlim _exited = new(false);
    private byte[]? _head;
    private int _headAt;
    private long _consumed;
    private long _received;
    private long _lost;
    private long _queued;
    private bool _overfullSaid;
    private bool _reading;
    private bool _taken;
    private bool _released;
    private bool _eof;
    private int _exitCode;
    private int _exitSignal;
    private int _disposed;

    /// <param name="wanted">The next byte the taker wants.</param>
    /// <param name="start">Where the host's output begins: past <paramref name="wanted"/> when it kept less than that.</param>
    internal HostPtyConnection(PtyHostClient client, uint session, int pid, long wanted, long start)
    {
        _client = client;
        Session = session;
        Pid = pid;
        _consumed = Math.Min(wanted, start);
        _received = _consumed;
        MissLocked(start);
        ReaderStream = new HostReader(this);
        WriterStream = new HostWriter(this);
    }

    public uint Session { get; }
    public string PipeName => _client.PipeName;
    public PtyHostClient Client => _client;

    /// <summary>The absolute offset of the next output byte no read has returned.</summary>
    public long Consumed { get { lock (_lock) return _consumed; } }

    /// <summary>How much output the reads since the last call passed that the host could not keep. Ask after every read, the last one too.</summary>
    internal long TakeLost()
    {
        lock (_lock)
        {
            var lost = _lost;
            _lost = 0;
            return lost;
        }
    }

    /// <summary>
    /// Output waiting to be read past which <see cref="Overfull"/> is asked. Only a host from before acknowledgements gets here:
    /// it sends what the pipe takes. One that knows them never has more under way than its ring.
    /// </summary>
    internal const long MostQueued = 8 * 1024 * 1024;

    /// <summary>
    /// Called when more than <see cref="MostQueued"/> waits to be read: the reader is to read on. True when it was waiting for
    /// its window until now.
    /// </summary>
    internal Func<bool>? Overfull { get; set; }

    /// <summary>
    /// Nothing reads now, and nobody knows for how long: a chat waits for its secrets. Past <see cref="MostQueued"/> what waits
    /// is given up and counts as lost, as a host that knows acknowledgements does itself.
    /// </summary>
    internal bool ReadingWaits { get => Volatile.Read(ref _readingWaits); set => Volatile.Write(ref _readingWaits, value); }
    private bool _readingWaits;

    /// <summary>
    /// Output is here that the screen does not show yet: it waits to be read (behind a slow window, for as long as that takes),
    /// or was read a moment ago. A gap is not output: nothing comes to draw for it.
    /// </summary>
    internal bool HoldsUndrawn => DrawnUpTo is null;

    /// <summary>How much output the screen shows, when it shows all there is; null while it does not (<see cref="HoldsUndrawn"/>).</summary>
    internal long? DrawnUpTo { get { lock (_lock) return _reading || _queued > 0 ? null : _consumed; } }

    /// <summary>
    /// Everything the reads so far returned is in the screen and in the buffer for the window: the host need not keep it any
    /// longer, and reads on. Called after every read, whether a window is attached or not.
    /// A possible start of a secret counts too: the redactor holds it for 150 ms, and a server that goes in that time leaves it to
    /// the next one, which replays the output since the last note.
    /// </summary>
    internal void Stored()
    {
        long upTo;
        lock (_lock)
        {
            _reading = false;
            if (!_client.Has(PtyHostProtocol.Features.Ack)) return;
            if (_taken || _released) return; // the next holder says it now
            upTo = _consumed;
        }
        try { _client.SendControl(new JsonObject { ["op"] = "ack", ["session"] = Session, ["offset"] = upTo }); }
        catch (IOException) { /* the host is gone, and the terminal with it */ }
    }

    /// <summary>Passes a gap that is next in line now, as the next read would.</summary>
    internal void SkipGap()
    {
        lock (_lock) PassGapsLocked();
    }

    private void PassGapsLocked()
    {
        while (_head is null && _pending.TryPeek(out var next) && next.Lost > 0)
        {
            _pending.Dequeue();
            _consumed += next.Lost;
            _lost += next.Lost;
        }
    }

    /// <summary>The next output starts at <paramref name="offset"/>: anything before it that was not received is missing.</summary>
    private void MissLocked(long offset)
    {
        if (offset <= _received) return;
        ServerLog.Log($"ptyhost: session {Session} lost output {_received}..{offset}");
        _pending.Enqueue(([], offset - _received));
        _received = offset;
    }

    public event EventHandler<PtyExitedEventArgs>? ProcessExited;
    public Stream ReaderStream { get; }
    public Stream WriterStream { get; }
    public bool SupportsCancellableRead => true;
    public int Pid { get; }
    public int ExitCode => Volatile.Read(ref _exitCode);
    public int ExitSignal => Volatile.Read(ref _exitSignal);

    /// <summary>False when the host vanished before telling how the child ended.</summary>
    public bool ExitCodeKnown { get; private set; } = true;

    /// <summary>It ended because the PTY host did, not because its program did (<see cref="LostWithHost"/>).</summary>
    public bool HostLost { get; private set; }

    public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);

    public void Kill()
    {
        if (Volatile.Read(ref _disposed) == 1 || _exited.IsSet) return;
        _ = KillQuietlyAsync(tree: false, grace: null);
    }

    public Task KillAsync(bool entireProcessTree = true, TimeSpan? grace = null) =>
        Volatile.Read(ref _disposed) == 1 || _exited.IsSet ? Task.CompletedTask : _client.KillAsync(Session, entireProcessTree, grace, CancellationToken.None);

    private async Task KillQuietlyAsync(bool tree, TimeSpan? grace)
    {
        try { await _client.KillAsync(Session, tree, grace, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"ptyhost: kill of session {Session} failed: {ex.GetType().Name}"); }
    }

    public void Resize(int cols, int rows) => Resize(cols, rows, 0, 0);

    public void Resize(int cols, int rows, ushort xPixels, ushort yPixels)
    {
        if (Volatile.Read(ref _disposed) == 1) throw new ObjectDisposedException(nameof(HostPtyConnection));
        var request = new JsonObject { ["op"] = "resize", ["session"] = Session, ["cols"] = cols, ["rows"] = rows };
        _client.AddPixels(request, xPixels, yPixels);
        _client.SendControl(request);
    }

    /// <summary>The donor's let-go after a live upgrade: stop routing, never signal, never close.</summary>
    public void Release()
    {
        lock (_lock)
        {
            if (_released) return;
            _released = true;
        }
        _client.Forget(Session, this, detach: false);
        _signal.Release();
        _client.GivenBack();
    }

    /// <summary>Lets go of a terminal this server took but cannot keep: the host has it again, unheld and running.</summary>
    internal void ReleaseToHost()
    {
        lock (_lock)
        {
            if (_released) return;
            _released = true;
        }
        _client.Forget(Session, this, detach: true);
        _signal.Release();
        _client.GivenBack();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        bool released;
        lock (_lock)
        {
            released = _released;
            _released = true;
            _eof = true;
        }
        _signal.Release();
        if (released) return;
        _client.Forget(Session, this, detach: false);
        // Ends the terminal if it still runs, and lets the host forget it either way.
        try { _client.SendControl(new JsonObject { ["op"] = "close", ["session"] = Session }); }
        catch (IOException) { /* the host is gone, and the terminal with it */ }
        _client.GivenBack();
    }

    // ── called by the client's reader ──

    internal void Deliver(long offset, ReadOnlyMemory<byte> data)
    {
        bool full;
        lock (_lock)
        {
            if (_released || _taken || _eof) return;
            var end = offset + data.Length;
            if (end <= _received) return;
            var skip = offset < _received ? (int)(_received - offset) : 0;
            MissLocked(offset);
            _pending.Enqueue((data[skip..].ToArray(), 0));
            _queued += data.Length - skip;
            _received = end;
            full = _queued > MostQueued;
            if (full && ReadingWaits)
            {
                GiveUpWaitingLocked();
                full = false;
            }
        }
        _signal.Release();
        if (full && Overfull?.Invoke() == true && !_overfullSaid)
        {
            _overfullSaid = true;
            ServerLog.Log($"ptyhost: session {Session} has {MostQueued / (1024 * 1024)} MiB waiting for a window that reads slowly; " +
                "reading on without it, which may leave a gap there");
        }
    }

    private void GiveUpWaitingLocked()
    {
        var lost = _pending.Sum(p => p.Lost + p.Data.Length) + (_head?.Length - _headAt ?? 0);
        _pending.Clear();
        _head = null;
        _queued = 0;
        _pending.Enqueue(([], lost));
        ServerLog.Log($"ptyhost: session {Session} gave up {lost} bytes nobody may read yet");
    }

    internal void OnTaken()
    {
        lock (_lock)
        {
            if (_released) return;
            _taken = true;
            _pending.Clear();
            _queued = 0;
            _head = null;
            _received = _consumed;
        }
        _signal.Release();
    }

    internal void OnReattached(long offset)
    {
        lock (_lock)
        {
            _taken = false;
            _pending.Clear();
            _queued = 0;
            _head = null;
            _received = _consumed;
            MissLocked(offset);
        }
        _signal.Release();
    }

    internal void OnExited(int code, int signal, bool known)
    {
        lock (_lock)
        {
            if (_exited.IsSet) return;
            _eof = true;
        }
        Volatile.Write(ref _exitCode, code);
        Volatile.Write(ref _exitSignal, signal);
        ExitCodeKnown = known;
        _exited.Set();
        _signal.Release();
        try { ProcessExited?.Invoke(this, PortaEventArgs.Exited(code, signal)); }
        catch (Exception ex) { ServerLog.Log($"ptyhost: session {Session} exit handler threw {ex.GetType().Name}"); }
    }

    /// <summary>What a terminal on another computer says beside its output (RemoteTerminalState); null for one of this computer.</summary>
    internal JsonObject? State => Volatile.Read(ref _state);
    private JsonObject? _state;

    /// <summary>Raised on the host connection's reader after <see cref="State"/> has changed.</summary>
    internal event Action? StateChanged;

    internal void OnState(JsonObject state)
    {
        Volatile.Write(ref _state, state);
        try { StateChanged?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"ptyhost: session {Session} state handler threw {ex.GetType().Name}"); }
    }

    internal void OnHostLost()
    {
        if (_exited.IsSet || _released) return;
        HostLost = true;
        OnExited(-1, 0, known: false);
    }

    private async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            bool reattach;
            lock (_lock)
            {
                reattach = _taken && !_released && !_eof;
                if (!reattach)
                {
                    // A gap is passed with the output after it, or at the end: a read that is cancelled has passed nothing.
                    if (_pending.Count > 1 || _eof) PassGapsLocked();
                    if (_head is null && _pending.TryPeek(out var next) && next.Lost == 0)
                    {
                        _head = _pending.Dequeue().Data;
                        _headAt = 0;
                    }
                    if (_head is { } head)
                    {
                        var n = Math.Min(buffer.Length, head.Length - _headAt);
                        head.AsSpan(_headAt, n).CopyTo(buffer.Span);
                        _headAt += n;
                        if (_headAt == head.Length) _head = null;
                        _consumed += n;
                        _queued -= n;
                        _reading = true;
                        if (_queued == 0) _overfullSaid = false;
                        return n;
                    }
                    if (_eof || _released) return 0;
                }
            }
            if (reattach)
            {
                await _client.ReattachAsync(this, ct).ConfigureAwait(false);
                continue;
            }
            await _signal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _disposed) == 1 || _released) throw new IOException("the terminal is closed");
        _client.SendInput(Session, data);
    }

    private sealed class HostReader(HostPtyConnection owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            owner.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            owner.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => owner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HostWriter(HostPtyConnection owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => owner.Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => owner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            owner.Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            owner.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Porta's event args have internal constructors; a connection of our own builds them as Porta's do.</summary>
internal static class PortaEventArgs
{
    private static readonly ConstructorInfo ExitedCtor = typeof(PtyExitedEventArgs).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic, [typeof(int), typeof(int)])
        ?? throw new MissingMethodException(nameof(PtyExitedEventArgs), ".ctor(int, int)");

    public static PtyExitedEventArgs Exited(int code, int signal) => (PtyExitedEventArgs)ExitedCtor.Invoke([code, signal]);
}
