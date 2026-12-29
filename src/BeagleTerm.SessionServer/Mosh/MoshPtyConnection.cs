using System.Text.Json.Nodes;
using BeagleTerm.Mosh;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer.Mosh;

/// <summary>
/// A terminal on a host with a stock <c>mosh-server</c>, as the <see cref="IPtyConnection"/> everything downstream already speaks.
/// The host sends what changes its screen, never more than the newest of it, so what scrolled by between two of its messages was
/// never here (docs/features/mosh.md). Silence does not end it; <see cref="State"/> says since when the host has been silent.
/// </summary>
internal sealed class MoshPtyConnection : IPtyConnection, ITerminalWithState, IExitStatusKnowledge
{
    /// <summary>A host with nothing to say speaks about every three seconds; after this long without a word it counts as silent.</summary>
    internal static readonly TimeSpan SilentAfter = TimeSpan.FromSeconds(10);

    /// <summary>Output nobody has read. Past it the host's messages are left unanswered, and it sends a newer screen later.</summary>
    internal const int MaxUnread = 8 * 1024 * 1024;

    /// <summary>What a piece of output takes beside its bytes, so that a great many small ones count too.</summary>
    private const int PerPiece = 64;

    private readonly MoshConnection _mosh;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _started;
    private readonly object _lock = new();
    private readonly Queue<byte[]> _output = new();
    private readonly SemaphoreSlim _arrived = new(0);
    private readonly ManualResetEventSlim _exited = new(false);
    private readonly ITimer _watch;
    private int _headAt;
    private int _unread;
    private bool _eof;
    private bool _silent;
    private int _disposed;

    private MoshPtyConnection(string hostLabel, MoshStart start, int cols, int rows, TimeProvider time)
    {
        HostLabel = hostLabel;
        _time = time;
        _started = time.GetUtcNow();
        _mosh = new MoshConnection(start.Key, start.Hosts, cols, rows, Changed, time)
        {
            Accepts = () => Volatile.Read(ref _unread) < MaxUnread,
            Heard = Watch,
        };
        _state = NewState(silent: false);
        ReaderStream = new Reader(this);
        WriterStream = new Writer(this);
        _watch = time.CreateTimer(CallbackGuard.ForTimer("mosh link state", m => ServerLog.Log(m), Watch), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Speaks to a server that was just started. Null when nothing came back in time: UDP does not get through.</summary>
    public static async Task<MoshPtyConnection?> OpenAsync(string hostLabel, MoshStart start, int cols, int rows, TimeSpan answerWithin,
        CancellationToken ct, TimeProvider? time = null)
    {
        var connection = new MoshPtyConnection(hostLabel, start, cols, rows, time ?? TimeProvider.System);
        var run = connection.RunAsync(answerWithin);
        try { await Task.WhenAny(connection._mosh.Answered, run).WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            connection.Dispose();
            throw;
        }
        if (connection._mosh.Answered.IsCompletedSuccessfully) return connection;
        connection.Dispose();
        return null;
    }

    public string HostLabel { get; }

    public event EventHandler<PtyExitedEventArgs>? ProcessExited;
    public Action? StateChanged { private get; set; }
    public Stream ReaderStream { get; }
    public Stream WriterStream { get; }
    public bool SupportsCancellableRead => true;

    /// <summary>0: the program is no process of this computer.</summary>
    public int Pid => 0;

    /// <summary>Mosh says that a program ended, not how.</summary>
    public bool ExitCodeKnown => false;
    public int ExitCode => -1;
    public int ExitSignal => 0;
    public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);
    internal bool HasEnded => _exited.IsSet;

    /// <summary>The same object until something changes: that is how a change is noticed.</summary>
    public JsonObject? State => Volatile.Read(ref _state);
    private JsonObject _state;

    private JsonObject NewState(bool silent) => new()
    {
        ["host"] = HostLabel,
        ["via"] = "mosh",
        ["link"] = silent ? "silent" : "up",
        ["silentSince"] = silent ? LastSign : null,
        ["signInRefused"] = false,
        ["missing"] = 0,
    };

    private DateTimeOffset LastSign => _mosh.LastHeard ?? _started;

    private void Watch()
    {
        if (_exited.IsSet) return;
        var silent = _time.GetUtcNow() - LastSign > SilentAfter;
        lock (_lock)
        {
            if (silent == _silent) return;
            _silent = silent;
            Volatile.Write(ref _state, NewState(silent));
        }
        try { StateChanged?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"a state handler threw {ex.GetType().Name}", "mosh"); }
    }

    private void Changed(MoshHostChange change)
    {
        if (change.Output.Length == 0) return;
        lock (_lock)
        {
            if (_eof) return;
            _output.Enqueue(change.Output);
            Volatile.Write(ref _unread, _unread + change.Output.Length + PerPiece);
        }
        _arrived.Release();
    }

    private async Task RunAsync(TimeSpan answerWithin)
    {
        var why = "closed";
        try { why = (await _mosh.RunAsync(answerWithin).ConfigureAwait(false)).ToString(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            why = ex.GetType().Name; // its message may quote what was received
        }
        ServerLog.Log($"terminal on {HostLabel} over: {why}", "mosh");
        lock (_lock) _eof = true;
        _watch.Dispose();
        _arrived.Release();
        _exited.Set();
        try { ProcessExited?.Invoke(this, PortaEventArgs.Exited(ExitCode, 0)); }
        catch (Exception ex) { ServerLog.Log($"an exit handler threw {ex.GetType().Name}", "mosh"); }
    }

    public void Resize(int cols, int rows) => _mosh.Resize(cols, rows);

    /// <summary>Asks the host to end the program, and goes on asking for a moment. A host that is away ends it when it has heard nothing for long.</summary>
    public void Kill() => _mosh.Close();

    public Task KillAsync(bool entireProcessTree = true, TimeSpan? grace = null)
    {
        Kill();
        return Task.CompletedTask;
    }

    /// <summary>Ends the terminal, as disposing any other does. The goodbye is said in the background.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_lock)
        {
            _eof = true;
            _output.Clear();
            _headAt = 0;
            Volatile.Write(ref _unread, 0);
        }
        _arrived.Release();
        _mosh.Close();
    }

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
                    var done = _headAt == head.Length;
                    Volatile.Write(ref _unread, _unread - n - (done ? PerPiece : 0));
                    if (done) { _output.Dequeue(); _headAt = 0; }
                    return n;
                }
                if (_eof) return 0;
            }
            await _arrived.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        lock (_lock) if (_eof) throw new IOException("the terminal has ended");
        if (!_mosh.TryType(data))
            throw new IOException($"{HostLabel} has not answered for a while, and no more typing can be kept for it");
    }

    private sealed class Reader(MoshPtyConnection owner) : OneWayStream(reads: true)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            owner.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => owner.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => owner.ReadAsync(buffer, ct);
    }

    private sealed class Writer(MoshPtyConnection owner) : OneWayStream(reads: false)
    {
        public override void Write(byte[] buffer, int offset, int count) => owner.Write(buffer.AsSpan(offset, count));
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
