using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace BeagleTerm.SessionServer.ProgramQuestion;

/// <summary>
/// The Program Question endpoint (docs/protocols/program-question.md, Endpoint): a Unix socket beside the daemon's own
/// (0600, in the private socket directory) or, on Windows, a named pipe only the user can open. It is NOT the
/// daemon's RPC socket: it speaks only <c>hello</c>, <c>question.*</c> and <c>edit.*</c>, and every request carries
/// the terminal's token. Its path reaches programs as <c>PROGRAM_QUESTION_SOCKET</c> (<see cref="PtyEnvironment"/>).
///
/// <para>
/// One line is one message. Requests on a connection run concurrently (a <c>wait</c> must not hold up a
/// <c>withdraw</c>), replies are written whole under one lock. When the peer half-closes, outstanding waits still get
/// their reply; the connection then ends, and with it its connection-bound rounds (<c>owner-gone</c>). A peer that is
/// GONE (its process ended — Linux knows it from <c>SO_PEERCRED</c>; a pipe's EOF is a disconnect) cancels them.
/// </para>
/// </summary>
internal sealed class ProgramQuestionListener : IAsyncDisposable
{
    private readonly ProgramQuestionService _service;
    private readonly CancellationTokenSource _cts = new();
    private Socket? _socket;
    private Task? _accept;

    /// <summary>The endpoint programs connect to: a socket path, or <c>\\.\pipe\…</c>.</summary>
    internal string Endpoint { get; }

    internal ProgramQuestionListener(ProgramQuestionService service, string endpoint)
    {
        _service = service;
        Endpoint = endpoint;
    }

    /// <summary>The endpoint for this daemon: a socket named after the daemon's own, or a per-user, per-instance pipe.</summary>
    internal static string EndpointFor(string daemonSocketPath)
    {
        if (OperatingSystem.IsWindows())
            return $@"\\.\pipe\beagleterm-pq-{Environment.UserName}-{Path.GetFileNameWithoutExtension(daemonSocketPath)}-{Environment.ProcessId}";
        return Path.Combine(Path.GetDirectoryName(daemonSocketPath)!, "pq-" + Path.GetFileName(daemonSocketPath));
    }

    internal async Task StartAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            _accept = AcceptPipesAsync(_cts.Token);
            return;
        }
        BeagleTerm.Utilities.PrivateDirectory.EnsureSocketDirectory(Path.GetDirectoryName(Endpoint)!);
        await LocalSocketGuard.ClearStaleOrThrowAsync(Endpoint, m => ServerLog.Log(m), ct);
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _socket.Bind(new UnixDomainSocketEndPoint(Endpoint));
        File.SetUnixFileMode(Endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _socket.Listen(16);
        _accept = AcceptSocketsAsync(_cts.Token);
        ServerLog.Log($"program question: listening on {Endpoint}");
    }

    private async Task AcceptSocketsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket peer;
            try { peer = await _socket!.AcceptAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex)
            {
                ServerLog.Log($"program question: accept failed ({ex.SocketErrorCode})");
                continue;
            }
            var peerPid = PeerPid(peer, out var refuse);
            if (refuse is not null)
            {
                ServerLog.Log($"program question: refused a connection ({refuse})");
                peer.Dispose();
                continue;
            }
            var stream = new NetworkStream(peer, ownsSocket: true);
            _ = ServeAsync(stream, () => { try { peer.Shutdown(SocketShutdown.Send); } catch { } },
                peerPid is { } pid ? () => Directory.Exists($"/proc/{pid}") : null, halfCloses: true, ct);
        }
    }

    private async Task AcceptPipesAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(Endpoint["\\\\.\\pipe\\".Length..], PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(ct); }
            catch (Exception)
            {
                await pipe.DisposeAsync();
                if (ct.IsCancellationRequested) return;
                continue;
            }
            _ = ServeAsync(pipe, () => { }, null, halfCloses: false, ct);
        }
    }

    /// <summary>
    /// Linux: the peer's pid from <c>SO_PEERCRED</c>, refusing a peer of another uid (the 0600 socket already should)
    /// and a forwarder (<c>sshd</c> relaying a <c>-R</c> forward — remote programs are out of scope in 0.1).
    /// </summary>
    private static int? PeerPid(Socket peer, out string? refuse)
    {
        refuse = null;
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var cred = new byte[12];
            if (peer.GetRawSocketOption(1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, cred) < 12) return null;
            var pid = BitConverter.ToInt32(cred, 0);
            var uid = BitConverter.ToUInt32(cred, 4);
            if (uid != geteuid()) { refuse = "another user"; return null; }
            var comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
            if (comm is "sshd" or "sshd-session") { refuse = "a forwarded connection"; return null; }
            return pid;
        }
        catch (Exception) { return null; }
    }

    [DllImport("libc")] private static extern uint geteuid();

    private async Task ServeAsync(Stream stream, Action shutdownSend, Func<bool>? peerAlive, bool halfCloses, CancellationToken stop)
    {
        var conn = new PqConnection();
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var write = new SemaphoreSlim(1, 1);
        var inFlight = new List<Task>();
        var reader = new LineReader(stream, ProgramQuestionService.MaxMessageBytes);
        try
        {
            while (true)
            {
                string? line;
                try { line = await reader.ReadLineAsync(gone.Token); }
                catch (LineTooLongException)
                {
                    await WriteAsync(stream, write, """{"jsonrpc":"2.0","id":null,"error":{"code":-32602,"message":"Message too large","data":{"reason":"too-large"}}}""", gone.Token);
                    break;
                }
                catch (Exception) { gone.Cancel(); break; }
                if (line is null)
                {
                    // EOF. A pipe has no half-close: its EOF is the peer leaving.
                    if (!halfCloses) gone.Cancel();
                    break;
                }
                if (line.Length == 0) continue;
                var task = HandleAsync(line);
                lock (inFlight) { inFlight.RemoveAll(t => t.IsCompleted); inFlight.Add(task); }
            }
            Task[] pending;
            lock (inFlight) pending = inFlight.ToArray();
            // Half-closed: answer what was asked, while the peer is still there to read it.
            var all = Task.WhenAll(pending);
            while (!all.IsCompleted)
            {
                await Task.WhenAny(all, Task.Delay(1000, CancellationToken.None));
                if (peerAlive is not null && !peerAlive()) { gone.Cancel(); break; }
            }
            try { await all.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        finally
        {
            _service.ConnectionClosed(conn);
            try { shutdownSend(); } catch { }
            await stream.DisposeAsync();
            write.Dispose();
        }

        async Task HandleAsync(string line)
        {
            try
            {
                var reply = await _service.HandleLineAsync(conn, line, gone.Token);
                if (reply is not null) await WriteAsync(stream, write, reply, gone.Token);
            }
            catch (OperationCanceledException) when (gone.IsCancellationRequested)
            {
                // The peer left first: nothing to say, nobody to say it to.
            }
            catch (Exception ex)
            {
                // A write that fails means the peer is gone: end its waits too, and say so.
                ServerLog.Log($"program question: a reply was not written ({ex.GetType().Name}); the connection is closed");
                try { gone.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static async Task WriteAsync(Stream stream, SemaphoreSlim gate, string line, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await gate.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await stream.WriteAsync(bytes, timeout.Token);
            await stream.FlushAsync(timeout.Token);
        }
        finally { gate.Release(); }
    }

    public ValueTask DisposeAsync() => CloseAsync(leaveFile: false);

    /// <summary>Closes without touching the file at <see cref="Endpoint"/>: another server has the path by now.</summary>
    internal ValueTask LeaveAsync() => CloseAsync(leaveFile: true);

    private async ValueTask CloseAsync(bool leaveFile)
    {
        _cts.Cancel();
        if (leaveFile) SessionServer.AbandonListener(_socket);
        else _socket?.Dispose();
        if (_accept is not null) { try { await _accept.WaitAsync(TimeSpan.FromSeconds(2)); } catch { } }
        if (!leaveFile && !OperatingSystem.IsWindows()) { try { File.Delete(Endpoint); } catch { } }
        _cts.Dispose();
    }

    internal sealed class LineTooLongException : Exception;

    /// <summary>Frames lines by hand with a bound (a newline-less stream must not grow without limit).</summary>
    internal sealed class LineReader(Stream stream, int maxBytes)
    {
        private readonly byte[] _buf = new byte[16 * 1024];
        private int _start, _end;
        private readonly MemoryStream _line = new();

        internal async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            while (true)
            {
                var nl = Array.IndexOf(_buf, (byte)'\n', _start, _end - _start);
                if (nl >= 0)
                {
                    _line.Write(_buf, _start, nl - _start);
                    _start = nl + 1;
                    if (_line.Length > maxBytes) throw new LineTooLongException();
                    var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).TrimEnd('\r');
                    _line.SetLength(0);
                    return text;
                }
                _line.Write(_buf, _start, _end - _start);
                _start = _end = 0;
                if (_line.Length > maxBytes) throw new LineTooLongException();
                var n = await stream.ReadAsync(_buf, ct);
                if (n == 0)
                {
                    if (_line.Length == 0) return null;
                    // A last line without its newline (a client that half-closes right after writing) still counts.
                    var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length).TrimEnd('\r');
                    _line.SetLength(0);
                    return text;
                }
                _end = n;
            }
        }
    }
}
