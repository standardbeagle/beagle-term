using System.Runtime.Versioning;
using BeagleTerm.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// A terminal this daemon did not spawn: a PTY master and a pidfd another daemon handed over
/// (docs/design/live-upgrade.md). Everything the daemon asks of a terminal goes through
/// <see cref="IPtyConnection"/>, so a <see cref="ManagedProcess"/> or <see cref="ManagedSession"/>
/// built over this one behaves exactly as one built over a spawn.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reads are cancellable</b> (<see cref="SupportsCancellableRead"/>): the master is non-blocking and
/// a read waits on Porta.Pty's own poller, so a later upgrade can freeze this terminal again without a
/// read in flight consuming the next chunk.
/// </para>
/// <para>
/// <b>The exit</b> is watched on the pidfd, which the donor opened while it was still the child's
/// parent (so it names the right process, never a reused pid). This daemon is not that parent, so
/// <c>waitpid</c> answers <c>ECHILD</c>; the pidfd itself says how the program ended, once whoever is the parent (the donor,
/// or init after it) has collected it (<see cref="UnixHandles.PidfdExitStatus"/>, Linux 6.15). On an older kernel the
/// code is <see cref="UnknownExitCode"/>, unless the donor had already collected it (<c>knownExitCode</c>). The states are
/// modelled in tests/Statewalk/models/checked/exit-after-upgrade.kdl.
/// </para>
/// <para>
/// <b>Killing</b> follows Porta.Pty: SIGHUP to the child for <see cref="Kill"/>, the process group with
/// a SIGKILL after the grace for <see cref="KillAsync"/>. The child signal goes through the pidfd.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class AdoptedPtyConnection : IPtyConnection, IPixelSizedPty, IExitStatusKnowledge
{
    /// <summary>The exit code reported when this daemon could not learn it (it is not the child's parent).</summary>
    internal const int UnknownExitCode = -1;

    /// <summary>How long an ended program may stay uncollected before its end is reported without a code: longer than a donor takes to leave.</summary>
    private static readonly TimeSpan CollectLimit = TimeSpan.FromSeconds(30);

    /// <summary>The same once the donor has gone: whoever has it then collects at once, or never does (a container whose first process collects nothing).</summary>
    private static readonly TimeSpan ReaperLimit = TimeSpan.FromSeconds(2);

    /// <summary>How often a process the kernel no longer finds is asked for again: a few milliseconds cover the moment it is collected in.</summary>
    private const int GoneRetries = 6;

    private readonly int _master;
    private readonly int _pidfd;
    private readonly int _pid;
    private readonly CancellationTokenSource _watchStop = new();
    private readonly ManualResetEventSlim _exited = new(false);
    private readonly TaskCompletionSource _exitedTask = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int? _knownExitCode;
    private int _exitCode;
    private int _exitSignal;
    private int _disposed;
    private int _inFlight;
    private int _closed;

    public AdoptedPtyConnection(int master, int pidfd, int pid, int? knownExitCode = null)
    {
        if (!UnixHandles.SetNonBlocking(master))
            throw new IOException($"cannot make the adopted PTY master non-blocking (errno {UnixHandles.LastError})");
        UnixHandles.SetCloexec(master);
        if (pidfd >= 0) UnixHandles.SetCloexec(pidfd);
        _master = master;
        _pidfd = pidfd;
        _pid = pid;
        _knownExitCode = knownExitCode;
        ReaderStream = new AdoptedPtyStream(this, reading: true);
        WriterStream = new AdoptedPtyStream(this, reading: false);
        _ = WatchExitAsync();
    }

    public event EventHandler<PtyExitedEventArgs>? ProcessExited;

    public Stream ReaderStream { get; }
    public Stream WriterStream { get; }
    public bool SupportsCancellableRead => true;
    public int Pid => _pid;
    public int ExitCode => Volatile.Read(ref _exitCode);
    public int ExitSignal => Volatile.Read(ref _exitSignal);
    public bool HasExited => _exited.IsSet;

    /// <summary>The adopted master, for the handover after this one and for the winsize ioctl.</summary>
    internal int MasterFd => _master;

    /// <summary>The pidfd, for the handover after this one.</summary>
    internal int Pidfd => _pidfd;

    /// <summary>Whether the code reported at exit is the child's own (false: <see cref="UnknownExitCode"/>).</summary>
    public bool ExitCodeKnown { get; private set; }

    public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);

    private async Task WatchExitAsync()
    {
        if (_pidfd < 0)
        {
            // No pidfd (the donor could not open one: the child was already gone). Treat it as exited.
            MarkExited();
            return;
        }
        try
        {
            await PortaPoller.WaitReadableAsync(_pidfd, _watchStop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            ServerLog.Log($"live-upgrade: exit watch of adopted pid {_pid} failed ({ex.GetType().Name}); reporting it exited");
            MarkExited();
            return;
        }
        int? status;
        try { status = await AskHowItEndedAsync(_watchStop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; } // handed on: the next one asks
        MarkExited(status);
    }

    /// <summary>The wait status the pidfd tells, or null when nobody but the parent is told.</summary>
    private async Task<int?> AskHowItEndedAsync(CancellationToken ct)
    {
        if (_knownExitCode is not null) return null;
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        var limit = CollectLimit;
        var gone = 0;
        int? parent = null;
        for (var pause = 1; ; pause = Math.Min(pause * 2, 100))
        {
            var status = 0;
            var word = UnixHandles.ExitWord.Never;
            // Counted like a master transfer, as SignalChild: the number must not be reissued under the call.
            WithMaster(_ => (word = UnixHandles.PidfdExitStatus(_pidfd, out status)) == UnixHandles.ExitWord.Told);
            if (word == UnixHandles.ExitWord.Told) return status;
            // A child of this process after all is collected by MarkExited; nobody else will.
            if (word == UnixHandles.ExitWord.Never || (word == UnixHandles.ExitWord.Gone && ++gone > GoneRetries)) return null;
            if (ParentPid() is { } now)
            {
                if (now == Environment.ProcessId) return null;
                if (now != parent && (now == 1 || parent is not null))
                {
                    limit = ReaperLimit;
                    since = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                parent = now;
            }
            if (System.Diagnostics.Stopwatch.GetElapsedTime(since) > limit)
            {
                ServerLog.Log($"live-upgrade: adopted pid {_pid} ended and nobody collected it; reporting it without its code");
                return null;
            }
            await Task.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Its parent now: the donor, whoever has it after that, or this process (an in-process test, or children adopted back). Null once collected.</summary>
    private int? ParentPid()
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{_pid}/stat");
            return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void MarkExited(int? told = null)
    {
        if (_exited.IsSet) return;
        var code = UnknownExitCode;
        var signal = 0;
        var known = false;
        // Told: it has been collected, and its pid may be another's by now, so nobody is asked by that.
        if (told is { } word)
        {
            (code, signal) = UnixHandles.FromWaitStatus(word);
            known = true;
        }
        // A child of this process after all (an in-process test, or a daemon that adopted its own
        // children back): collect it, so it is not left a zombie and its code is the real one.
        else if (UnixHandles.waitpid(_pid, out var status, UnixHandles.WNoHang) == _pid)
        {
            (code, signal) = UnixHandles.FromWaitStatus(status);
            known = true;
        }
        else if (_knownExitCode is { } donorCollected)
        {
            code = donorCollected;
            known = true;
        }
        Volatile.Write(ref _exitCode, code);
        Volatile.Write(ref _exitSignal, signal);
        ExitCodeKnown = known;
        _exited.Set();
        _exitedTask.TrySetResult();
        try { ProcessExited?.Invoke(this, BeagleTerm.SessionServer.PtyHost.PortaEventArgs.Exited(code, signal)); }
        catch (Exception ex) { ServerLog.Log($"live-upgrade: adopted pid {_pid} exit handler threw {ex.GetType().Name}"); }
    }

    public void Kill()
    {
        if (HasExited) return;
        if (Signal(UnixHandles.SigHup, group: false) != 0 && UnixHandles.LastError != UnixHandles.ESrch)
            throw new InvalidOperationException($"Killing terminal failed with error {UnixHandles.LastError}");
    }

    public async Task KillAsync(bool entireProcessTree = true, TimeSpan? grace = null)
    {
        if (HasExited && !entireProcessTree) return;
        var wait = grace ?? TimeSpan.FromSeconds(1);
        Signal(UnixHandles.SigHup, entireProcessTree);
        await Task.WhenAny(_exitedTask.Task, Task.Delay(wait)).ConfigureAwait(false);
        if (!HasExited || entireProcessTree) Signal(UnixHandles.SigKill, entireProcessTree);
    }

    /// <summary>
    /// Signals the child through its pidfd, so never a reused pid; 0 only asks whether it still exists.
    /// False when it has gone, or there is no pidfd to name it by.
    /// </summary>
    internal bool SignalChild(int signal)
    {
        // Counted like a master transfer: Release closes the pidfd too, and its number must not be reissued under this.
        try { return _pidfd >= 0 && WithMaster(_ => UnixHandles.PidfdSendSignal(_pidfd, signal) == 0); }
        catch (ObjectDisposedException) { return false; }
    }

    private int Signal(int signal, bool group)
    {
        // forkpty made the child the leader of its own session and process group, so its pid is the
        // group's id. The group is signalled by pid (there is no pidfd for a group); only while the
        // leader has not exited, so the id cannot have been reissued.
        if (group && !HasExited && UnixHandles.kill(-_pid, signal) == 0) return 0;
        if (HasExited) return 0;
        return _pidfd >= 0 ? UnixHandles.PidfdSendSignal(_pidfd, signal) : UnixHandles.kill(_pid, signal);
    }

    public void Resize(int cols, int rows) => Resize(cols, rows, 0, 0);

    public void Resize(int cols, int rows, ushort xPixels, ushort yPixels)
    {
        var ws = PtyWinsize.Size(cols, rows, xPixels, yPixels);
        if (!WithMaster(fd => PtyWinsize.SetWinSize(fd, ref ws) == 0))
            throw new InvalidOperationException($"Resizing terminal failed with error {UnixHandles.LastError}");
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the master while it is guaranteed open: a close waits for
    /// every transfer inside one of these, so the number is never reissued under a syscall.
    /// </summary>
    internal bool WithMaster(Func<int, bool> action)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AdoptedPtyConnection));
            return action(_master);
        }
        finally
        {
            if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _disposed) != 0) CloseOnce();
        }
    }

    /// <summary>
    /// Closes this daemon's copies WITHOUT signalling the child: what a donor does with what it has
    /// handed on, and what an adopter does with what it gives back on a failed handover.
    /// </summary>
    internal void Release()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _watchStop.Cancel();
        if (Volatile.Read(ref _inFlight) == 0) CloseOnce();
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // Porta.Pty's contract, which ManagedProcess relies on: a dispose ends the child.
        try { Kill(); } catch { /* already gone */ }
        Release();
    }

    private void CloseOnce()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        PortaPoller.Unregister(_master);
        UnixHandles.close(_master);
        if (_pidfd >= 0)
        {
            PortaPoller.Unregister(_pidfd);
            UnixHandles.close(_pidfd);
        }
    }

    private sealed class AdoptedPtyStream(AdoptedPtyConnection owner, bool reading) : Stream
    {
        public override bool CanRead => reading;
        public override bool CanWrite => !reading;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!reading) throw new NotSupportedException();
            if (buffer.Length == 0) return 0;
            var direct = System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(buffer, out var own);
            var target = direct ? own : new ArraySegment<byte>(new byte[buffer.Length]);
            while (true)
            {
                // Cancellation is honoured only BEFORE a read: once read(2) has taken bytes they are returned.
                cancellationToken.ThrowIfCancellationRequested();
                nint n = 0;
                var error = 0;
                owner.WithMaster(fd =>
                {
                    n = UnixHandles.read(fd, ref target.Array![target.Offset], (nuint)target.Count);
                    if (n < 0) error = UnixHandles.LastError;
                    return true;
                });
                if (n > 0)
                {
                    if (!direct) target.AsSpan(0, (int)n).CopyTo(buffer.Span);
                    return (int)n;
                }
                if (n == 0) return 0;
                if (error == UnixHandles.EIntr) continue;
                // Linux: the slave side has gone (the last program exited) — the end of the stream.
                if (error == UnixHandles.EIo) return 0;
                if (error != UnixHandles.EAgain) throw new IOException($"Reading from the adopted pty failed with errno {error}");
                await PortaPoller.WaitReadableAsync(owner._master, cancellationToken).ConfigureAwait(false);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (reading) throw new NotSupportedException();
            while (count > 0)
            {
                nint n = 0;
                var error = 0;
                var off = offset;
                owner.WithMaster(fd =>
                {
                    n = UnixHandles.write(fd, ref buffer[off], (nuint)count);
                    if (n < 0) error = UnixHandles.LastError;
                    return true;
                });
                if (n > 0) { offset += (int)n; count -= (int)n; continue; }
                if (error == UnixHandles.EIntr || n == 0) continue;
                if (error != UnixHandles.EAgain) throw new IOException($"Writing to the adopted pty failed with errno {error}");
                // The program is not reading its input: wait for room, bounded, as a blocking write would.
                PortaPoller.WaitWritableAsync(owner._master, CancellationToken.None).Wait(TimeSpan.FromSeconds(30));
            }
        }
    }
}
