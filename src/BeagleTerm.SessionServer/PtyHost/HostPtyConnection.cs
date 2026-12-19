using System.Reflection;
using System.Text.Json.Nodes;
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
/// <para>Three ways to stop holding a session, deliberately different: <see cref="Dispose"/> ends the
/// terminal (as disposing a Porta connection closes its PTY); <see cref="Release"/> lets go WITHOUT
/// ending it (the successor has it); being taken (<see cref="OnTaken"/>) is someone else attaching —
/// a read after that, which happens only when a failed handover thaws this daemon, attaches again from
/// <see cref="Consumed"/> and carries on.</para>
/// </summary>
internal sealed class HostPtyConnection : IPtyConnection, IExitStatusKnowledge
{
    private readonly PtyHostClient _client;
    private readonly object _lock = new();
    private readonly Queue<byte[]> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly ManualResetEventSlim _exited = new(false);
    private byte[]? _head;
    private int _headAt;
    private long _consumed;
    private long _received;
    private bool _taken;
    private bool _released;
    private bool _eof;
    private int _exitCode;
    private int _exitSignal;
    private int _disposed;

    internal HostPtyConnection(PtyHostClient client, uint session, int pid, long consumed)
    {
        _client = client;
        Session = session;
        Pid = pid;
        _consumed = consumed;
        _received = consumed;
        ReaderStream = new HostReader(this);
        WriterStream = new HostWriter(this);
    }

    public uint Session { get; }
    public string PipeName => _client.PipeName;
    public PtyHostClient Client => _client;

    /// <summary>The absolute offset of the next output byte no read has returned.</summary>
    public long Consumed { get { lock (_lock) return _consumed; } }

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

    public void Resize(int cols, int rows)
    {
        if (Volatile.Read(ref _disposed) == 1) throw new ObjectDisposedException(nameof(HostPtyConnection));
        _client.SendControl(new JsonObject { ["op"] = "resize", ["session"] = Session, ["cols"] = cols, ["rows"] = rows });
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
    }

    // ── called by the client's reader ──

    internal void Deliver(long offset, ReadOnlyMemory<byte> data)
    {
        lock (_lock)
        {
            if (_released || _taken || _eof) return;
            var end = offset + data.Length;
            if (end <= _received) return;
            var skip = offset < _received ? (int)(_received - offset) : 0;
            if (offset > _received)
            {
                ServerLog.Log($"ptyhost: session {Session} skipped {offset - _received} byte(s) of output");
                _received = offset;
            }
            _pending.Enqueue(data[skip..].ToArray());
            _received = end;
        }
        _signal.Release();
    }

    internal void OnTaken()
    {
        lock (_lock)
        {
            if (_released) return;
            _taken = true;
            _pending.Clear();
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
            _head = null;
            if (offset > _consumed) ServerLog.Log($"ptyhost: session {Session} re-attached with a gap of {offset - _consumed} byte(s)");
            _consumed = Math.Max(_consumed, offset);
            _received = _consumed;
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
                    if (_head is null && _pending.Count > 0)
                    {
                        _head = _pending.Dequeue();
                        _headAt = 0;
                    }
                    if (_head is { } head)
                    {
                        var n = Math.Min(buffer.Length, head.Length - _headAt);
                        head.AsSpan(_headAt, n).CopyTo(buffer.Span);
                        _headAt += n;
                        if (_headAt == head.Length) _head = null;
                        _consumed += n;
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
