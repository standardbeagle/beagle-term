using System.IO.Pipes;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A raw JSON-RPC line client for a <see cref="BeagleTerm.SessionServer.SessionServer"/>, for tests
/// that must see the wire rather than go through <c>SessionBridge</c>.
///
/// <para>
/// <b>The next line is not the reply.</b> The daemon heartbeats <c>$/progress</c> for every
/// in-flight request (<c>RequestProgress</c>: first tick after ~1s, then every 2s) and broadcasts
/// notifications such as <c>server.shuttingDown</c> on the same wire. A client that read "the next
/// line" as its answer passed whenever the machine was fast and failed whenever it was not:
/// <c>KeyNotFoundException("result")</c> on a heartbeat, or an observer whose <c>auth</c> swallowed a
/// heartbeat so that the later read got the auth reply instead of the notification it waited for.
/// So every line is read by ONE background loop and kept; a reply is found by its request id
/// (and must carry <c>result</c> or <c>error</c>), a notification by its method, and
/// <c>$/progress</c> is never mistaken for either.
/// </para>
/// <para>
/// Every wait is bounded, and a wait fails fast — naming what did arrive — when the server closes
/// the connection, rather than sitting out its budget.
/// </para>
/// </summary>
internal sealed class DaemonWireClient : IAsyncDisposable
{
    public static readonly TimeSpan DefaultTimeout = TestTimeouts.Hang;

    private readonly TextReader _reader;
    private readonly TextWriter _writer;
    private readonly List<IDisposable> _owned;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<JsonElement> _received = [];
    private readonly HashSet<int> _consumedNotifications = [];
    private TaskCompletionSource _arrival = NewSignal();
    private bool _closed;
    private readonly Task _readLoop;
    private int _nextId;
    private int _disposed;

    /// <summary>
    /// For a client attached in-process (<see cref="ConnectAsync"/>): the server's read loop for
    /// this client. Awaited on dispose, never abandoned, so no server task outlives its test.
    /// </summary>
    public Task? Served { get; private set; }

    private DaemonWireClient(TextReader reader, TextWriter writer, List<IDisposable> owned)
    {
        _reader = reader;
        _writer = writer;
        _owned = owned;
        _readLoop = ReadLoopAsync();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---------------------------------------------------------------- construction

    /// <summary>
    /// Attaches an in-process client over an anonymous pipe pair — no listener, no socket, nothing
    /// a sibling server could observe — and authenticates it when the server requires a key (a
    /// local-mode server trusts its clients and has none).
    /// </summary>
    /// <param name="beforeLine">Called with each line the server sends, before this client can read it.</param>
    public static async Task<DaemonWireClient> ConnectAsync(
        BeagleTerm.SessionServer.SessionServer server, TimeSpan? timeout = null, Action<ServerClient, string>? beforeLine = null)
    {
        var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
        var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.ClientSafePipeHandle);
        var c2s = new AnonymousPipeServerStream(PipeDirection.In);
        var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.ClientSafePipeHandle);

        ServerClient? serverClient = null;
        Stream sent = beforeLine is null ? s2c : new LineHook(s2c, line => beforeLine(serverClient!, line));
        serverClient = new ServerClient(
            new StreamReader(c2s), new StreamWriter(sent) { AutoFlush = true });

        var client = new DaemonWireClient(
            new StreamReader(s2cRead),
            new StreamWriter(c2sWrite) { AutoFlush = true },
            [s2c, s2cRead, c2s, c2sWrite]);
        client.Served = server.HandleStreamClientAsync(serverClient, client._cts.Token);

        if (!string.IsNullOrEmpty(server.AuthKey))
        {
            var auth = await client.RequestAsync("auth", new { key = server.AuthKey }, timeout);
            if (auth.TryGetProperty("error", out var error))
            {
                await client.DisposeAsync();
                throw new InvalidOperationException($"in-process auth failed: {error}");
            }
        }
        return client;
    }

    /// <summary>Connects to a started server's local Unix domain socket.</summary>
    public static async Task<DaemonWireClient> ConnectSocketAsync(string socketPath)
    {
        var stream = await UdsTestClient.ConnectAsync(socketPath);
        return Over(stream, ownsStream: true);
    }

    /// <summary>Speaks over an already-connected stream (a socket the test opened itself).</summary>
    public static DaemonWireClient Over(Stream stream, bool ownsStream = false)
    {
        var owned = new List<IDisposable>();
        var reader = new StreamReader(stream, leaveOpen: true);
        var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };
        owned.Add(writer);
        owned.Add(reader);
        if (ownsStream) owned.Add(stream);
        return new DaemonWireClient(reader, writer, owned);
    }

    /// <summary>Passes everything on, and says each line just before its end goes out.</summary>
    private sealed class LineHook(Stream to, Action<string> onLine) : Stream
    {
        private readonly List<byte> _line = [];

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                if (b != (byte)'\n') { _line.Add(b); continue; }
                onLine(System.Text.Encoding.UTF8.GetString([.. _line]));
                _line.Clear();
            }
            to.Write(bytes);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            Write(bytes.Span);
            return default;
        }

        public override void Flush() => to.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // ---------------------------------------------------------------- reading

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(_cts.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement element;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    element = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue; // not a frame this client can reason about
                }
                lock (_gate)
                {
                    _received.Add(element);
                    _arrival.TrySetResult();
                    _arrival = NewSignal();
                }
            }
        }
        catch { /* teardown, or the server dropped the connection */ }
        finally
        {
            lock (_gate)
            {
                _closed = true;
                _arrival.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Polls <paramref name="probe"/> under the lock on every arrival until it yields a value,
    /// the connection closes, or <paramref name="timeout"/> passes.
    /// </summary>
    private async Task<JsonElement> WaitForAsync(Func<JsonElement?> probe, TimeSpan? timeout, string what)
    {
        var budget = timeout ?? DefaultTimeout;
        var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (probe() is { } found) return found;
                if (_closed)
                    throw new IOException($"connection closed while waiting for {what}; received: {Describe()}");
                signal = _arrival.Task;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                lock (_gate)
                    throw new TimeoutException($"no {what} within {budget}; received: {Describe()}");
            }
            try { await signal.WaitAsync(TimeSpan.FromMilliseconds(remaining)); }
            catch (TimeoutException) { /* re-probe once more, then report */ }
        }
    }

    /// <summary>The last few frames, for a failure message that says what DID arrive. Caller holds the lock.</summary>
    private string Describe()
    {
        var tail = _received.Skip(Math.Max(0, _received.Count - 8)).Select(e => e.GetRawText());
        return _received.Count == 0 ? "(nothing)" : $"{_received.Count} frame(s), last: " + string.Join(" | ", tail);
    }

    private static bool IsReplyTo(JsonElement e, int id)
        => e.TryGetProperty("id", out var el)
           && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var got) && got == id
           && (e.TryGetProperty("result", out _) || e.TryGetProperty("error", out _));

    internal static string? MethodOf(JsonElement e)
        => e.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;

    public static bool IsProgress(JsonElement e) => MethodOf(e) == "$/progress";

    // ---------------------------------------------------------------- requests

    /// <summary>Sends a request and returns its id without waiting for the answer.</summary>
    public int Send(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        SendLine(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));
        return id;
    }

    /// <summary>Writes one raw frame (a notification, or a deliberately malformed line).</summary>
    public void SendLine(string line)
    {
        lock (_writer) _writer.WriteLine(line);
    }

    /// <summary>Sends a request and waits for ITS reply — the frame whose id matches.</summary>
    public async Task<JsonElement> RequestAsync(string method, object? parameters = null, TimeSpan? timeout = null)
        => await AwaitReplyAsync(Send(method, parameters), timeout);

    public Task<JsonElement> AwaitReplyAsync(int id, TimeSpan? timeout = null)
        => WaitForAsync(() => FindReply(id), timeout, $"reply to request {id}");

    /// <summary>The reply to <paramref name="id"/> if it has already arrived.</summary>
    public JsonElement? TryFindReply(int id)
    {
        lock (_gate) return FindReply(id);
    }

    private JsonElement? FindReply(int id)
    {
        foreach (var e in _received)
            if (IsReplyTo(e, id)) return e;
        return null;
    }

    /// <summary>
    /// Waits for the first frame (reply or notification) matching <paramref name="match"/> — for a
    /// frame neither an id nor a method identifies, such as the id-less error answering a line the
    /// server could not parse.
    /// </summary>
    public Task<JsonElement> WaitForFrameAsync(Func<JsonElement, bool> match, string what, TimeSpan? timeout = null)
        => WaitForAsync(() =>
        {
            foreach (var e in _received)
                if (match(e)) return e;
            return null;
        }, timeout, what);

    // ---------------------------------------------------------------- notifications

    /// <summary>
    /// Waits for the next notification named <paramref name="method"/> (optionally matching
    /// <paramref name="match"/>) that no earlier call has returned. Heartbeats and unrelated
    /// notifications are skipped, not consumed — another wait may be for them.
    /// </summary>
    public Task<JsonElement> WaitForNotificationAsync(
        string method, TimeSpan? timeout = null, Func<JsonElement, bool>? match = null)
        => WaitForAsync(() =>
        {
            for (var i = 0; i < _received.Count; i++)
            {
                var e = _received[i];
                if (MethodOf(e) != method || _consumedNotifications.Contains(i)) continue;
                if (match is not null && !match(e)) continue;
                _consumedNotifications.Add(i);
                return e;
            }
            return null;
        }, timeout, $"notification '{method}'");

    /// <summary>Every notification received so far, in arrival order, excluding <c>$/progress</c>.</summary>
    public List<JsonElement> Notifications()
    {
        lock (_gate)
            return _received.Where(e => MethodOf(e) is { } m && m != "$/progress").ToList();
    }

    /// <summary>The request id named by every <c>$/progress</c> heartbeat received so far.</summary>
    public List<int> ProgressIds()
    {
        lock (_gate)
        {
            var ids = new List<int>();
            foreach (var e in _received)
            {
                if (!IsProgress(e)) continue;
                if (e.TryGetProperty("params", out var p) && p.TryGetProperty("id", out var idEl)
                    && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var id))
                {
                    ids.Add(id);
                }
            }
            return ids;
        }
    }

    // ---------------------------------------------------------------- teardown

    /// <summary>
    /// Closes the connection as a client that ended does: the server reads the end of it, and what it runs for this client goes on.
    /// <see cref="DisposeAsync"/> also cancels the token the server runs an in-process client's requests under, which no client can.
    /// </summary>
    public void HangUp()
    {
        lock (_writer) _writer.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _cts.CancelAsync();
        // Closing the streams is what unblocks a pipe read that ignores cancellation.
        foreach (var d in _owned) { try { d.Dispose(); } catch { } }
        try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        if (Served is not null)
        {
            try { await Served.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        _cts.Dispose();
    }
}

/// <summary>
/// In-process daemons for tests. The seeded constructor is the test shape: a private socket name,
/// and a private temp directory for everything the daemon persists (registry, transcripts),
/// removed on dispose. The parameterless constructor is the PRODUCTION remote daemon — it writes
/// the developer's real <c>sessions.kdl</c> and transcript store, the <c>SessionStore()</c> trap.
/// </summary>
internal static class IsolatedDaemon
{
    private static int _nextSeed = Random.Shared.Next(20000, 40000);

    /// <summary>A new, unstarted, isolated daemon. Seeds never repeat within a process.</summary>
    public static BeagleTerm.SessionServer.SessionServer Create()
        => new(port: Interlocked.Increment(ref _nextSeed));
}
